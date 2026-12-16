from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path
from types import ModuleType, SimpleNamespace
from unittest import mock
from zipfile import ZipFile


def load_publish_module() -> ModuleType:
    script_path = Path(__file__).resolve().parents[1] / "publish.py"
    specification = importlib.util.spec_from_file_location("trayapp_publish", script_path)
    if specification is None or specification.loader is None:
        raise RuntimeError(f"Could not load publish script: {script_path}")

    module = importlib.util.module_from_spec(specification)
    sys.modules[specification.name] = module
    specification.loader.exec_module(module)
    return module


PUBLISH = load_publish_module()


def command_output_path(command: list[str]) -> Path:
    return Path(command[command.index("--output") + 1])


FACTORY_BYTES = b"factory"
# A stamped installer has to clear PUBLISH.INSTALLER_MINIMUM_SIZE_BYTES, so the fake image is padded
# past that floor.
STAMPED_INSTALLER_BYTES = b"installer-with-payload".ljust(
    PUBLISH.INSTALLER_MINIMUM_SIZE_BYTES + 1, b"\0"
)
VERIFY_INSTALLER_STDOUT = "verified 1 payload(s)\n"
VERIFY_INSTALLER_STDERR = "payload directory hash mismatch\n"
# The installer factory is a .NET Framework 4.8 build, so none of these .NET publishing
# properties may appear on its restore or publish command line.
INSTALLER_REMOVED_PROPERTY_PREFIXES = (
    "-p:PublishAot=",
    "-p:SelfContained=",
    "-p:UseAppHost=",
    "-p:EnableWindowsTargeting=",
    "-p:PublishSingleFile=",
    "-p:RuntimeIdentifier=",
)


def command_payload_paths(command: list[str]) -> list[str]:
    return [
        command[index + 1]
        for index, argument in enumerate(command)
        if argument == "--payload"
    ]


def installer_verify_command(factory_path: Path, output_path: Path) -> list[str]:
    return [
        str(factory_path.resolve()),
        "--verify-installer",
        "--image",
        str(output_path.resolve()),
    ]


def write_fake_installer_factory_publish(
    command: list[str], extra_file_names: tuple[str, ...]
) -> None:
    publish_dir = command_output_path(command)
    publish_dir.mkdir(parents=True, exist_ok=True)
    (publish_dir / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME).write_bytes(FACTORY_BYTES)
    for extra_file_name in extra_file_names:
        extra_path = publish_dir / extra_file_name
        extra_path.parent.mkdir(parents=True, exist_ok=True)
        extra_path.write_bytes(b"extra")


def write_fake_stamped_installer(command: list[str], installer_bytes: bytes) -> None:
    output_path = command_output_path(command)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_bytes(installer_bytes)


def fake_installer_run(
    extra_file_names: tuple[str, ...] = (),
    installer_bytes: bytes = STAMPED_INSTALLER_BYTES,
    verify_returncode: int = 0,
) -> tuple[list[list[str]], object]:
    """Fakes the factory publish, every factory stamp and every factory verification."""
    commands: list[list[str]] = []

    def run(cmd: list[str], **_keyword_arguments) -> SimpleNamespace:
        commands.append(cmd)
        if cmd[0] == "dotnet" and cmd[1] == "publish":
            write_fake_installer_factory_publish(cmd, extra_file_names)
        elif "--make-installer" in cmd:
            write_fake_stamped_installer(cmd, installer_bytes)
        elif "--verify-installer" in cmd and verify_returncode != 0:
            return SimpleNamespace(
                returncode=verify_returncode,
                stdout="",
                stderr=VERIFY_INSTALLER_STDERR,
            )
        elif "--verify-installer" in cmd:
            return SimpleNamespace(
                returncode=0, stdout=VERIFY_INSTALLER_STDOUT, stderr=""
            )
        return SimpleNamespace(returncode=0, stdout="", stderr="")

    return commands, run


def write_fake_native_aot_publish(publish_dir: Path, app: PUBLISH.App, version: str = "1.0") -> Path:
    legal_names = [
        *PUBLISH.REQUIRED_LEGAL_ARCHIVE_FILES,
        *PUBLISH.third_party_notice_archive_files(app.name),
    ]
    for legal_name in legal_names:
        legal_path = publish_dir / legal_name
        legal_path.parent.mkdir(parents=True, exist_ok=True)
        legal_path.write_bytes(b"legal")
    (publish_dir / f"{app.name}.exe").write_bytes(b"exe")
    native_dir = publish_dir / "SharedLibs" / "Avalonia" / version
    native_dir.mkdir(parents=True)
    (native_dir / f"{app.name}.ref").write_bytes(f"{version}\r\n".encode("ascii"))
    for dll_name in PUBLISH.shared_native_dll_names():
        (native_dir / dll_name).write_bytes(f"{dll_name} {version}".encode("ascii"))
    return native_dir


def package_native_app(root: Path, app: PUBLISH.App, version: str) -> Path:
    publish_dir = root / app.name
    native_dir = write_fake_native_aot_publish(publish_dir, app, version)
    if app.name == "FanControlTrayAppDotNET":
        (native_dir / "libMonoPosixHelper.dll").write_bytes(b"optional")
        (publish_dir / "LibreHardwareMonitorLib.dll").write_bytes(b"fan")
    zip_path = root / f"{app.name}.zip"
    renames = PUBLISH.validate_publish_dir(app, publish_dir, PUBLISH.PROFILES["release"])
    PUBLISH.zip_directory(publish_dir, zip_path, renames=renames, extra_entries=PUBLISH.app_install_entries(app.name))
    return zip_path


def write_collected_app_manifest(
    app_root: Path,
    app: PUBLISH.App,
    version: int,
    *,
    write_installer: bool = True,
    include_installer_fields: bool = True,
) -> Path:
    app_root.mkdir(parents=True, exist_ok=True)
    zip_name = f"{app.name}_{version}.zip"
    with ZipFile(app_root / zip_name, "w"):
        pass
    installer_name = PUBLISH.installer_asset_name(app.name, version)
    if write_installer:
        (app_root / installer_name).write_bytes(b"installer")

    app_data = {
        "appId": app.name,
        "version": version,
        "fileName": zip_name,
        "sha256": "test",
        "size": 0,
        "source": "test",
    }
    if include_installer_fields:
        app_data["installerFileName"] = installer_name
        app_data["installerSha256"] = "installer-test"
        app_data["installerSize"] = len(b"installer")

    manifest = {"profile": "release", "displayName": "Release", "app": app_data}
    manifest_path = app_root / f"app-release-{app.name}.json"
    manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    return manifest_path


def planned_apps(outputs: dict[str, str]) -> dict[str, tuple[str, str]]:
    """Reads plan-publish's release matrix as app name -> (build or reuse, version); left-out apps are absent."""
    return {
        entry["name"]: ("reuse" if entry["reuse"] else "build", str(entry["version"]))
        for entry in json.loads(outputs["release_matrix"])
    }


class PublishScriptTests(unittest.TestCase):
    def test_native_aot_apps_use_sdk_selected_ilcompiler(self) -> None:
        # App package references live in the app projects and in the shared MSBuild files they import
        shared_build_files = [
            PUBLISH.REPO_ROOT / "Directory.Build.props",
            PUBLISH.REPO_ROOT / "TrayAppDotNET.Parent.props",
            PUBLISH.REPO_ROOT / "TrayAppDotNET.Parent.targets",
        ]
        project_paths = [*(PUBLISH.REPO_ROOT / app.project for app in PUBLISH.APPS), *shared_build_files]
        for project_path in project_paths:
            project_root: ET.Element = ET.parse(project_path).getroot()
            package_references: list[str] = [
                package_reference.attrib.get("Include", "")
                for package_reference in project_root.findall(".//PackageReference")
            ]

            self.assertNotIn(
                "Microsoft.DotNet.ILCompiler",
                package_references,
                f"{project_path.name} must leave the ILCompiler to the active .NET SDK.",
            )

    def test_native_aot_restore_matches_publish_properties(self) -> None:
        app = next(
            app for app in PUBLISH.APPS if app.name == "FanControlTrayAppDotNET"
        )

        command = PUBLISH.restore_command(app, PUBLISH.PROFILES["release"])

        self.assertIn("-p:Configuration=Release", command)
        self.assertIn("-p:PublishAot=true", command)

    def test_generator_restores_match_publish_configuration(self) -> None:
        commands = PUBLISH.generator_restore_commands()

        self.assertTrue(commands)
        for command in commands:
            self.assertIn("-p:Configuration=Release", command)

    def test_publish_command_embeds_ephemeral_version_and_commit_hash(self) -> None:
        app = PUBLISH.APPS[0]
        commit_hash = "a" * 40

        command = PUBLISH.publish_command(
            app,
            Path("publish"),
            PUBLISH.PROFILES["release"],
            321,
            commit_hash,
        )

        self.assertIn("-p:BuildNumber=321", command)
        self.assertIn(f"-p:TrayAppDotNETCommitHash={commit_hash}", command)

    def test_versions_manifest_supplies_reused_app_commit_hash(self) -> None:
        app = PUBLISH.APPS[0]
        commit_hash = "b" * 40
        with tempfile.TemporaryDirectory() as temporary_directory:
            manifest_path = Path(temporary_directory) / "versions.xml"
            manifest_path.write_text(
                """<?xml version="1.0" encoding="utf-8"?>
<versions>
  <artifacts>
    <artifact profile="release" kind="app" appId="BatteryTrayAppDotNET"
              version="7" commitHash="bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" />
  </artifacts>
</versions>
""",
                encoding="utf-8",
            )

            actual_commit_hash = PUBLISH.app_commit_hash_from_versions_manifest(
                manifest_path,
                app,
                PUBLISH.PROFILES["release"],
                7,
            )

        self.assertEqual(commit_hash, actual_commit_hash)

    def test_latest_app_asset_can_come_from_older_release(self) -> None:
        app = PUBLISH.APPS[0]
        releases = [
            {
                "tag_name": "TrayAppDotNET_101",
                "assets": [{"name": "BrightnessTrayAppDotNET_8.zip"}],
            },
            {
                "tag_name": "TrayAppDotNET_100",
                "assets": [{"name": f"{app.name}_7.zip", "digest": "sha256:abc"}],
            },
        ]

        asset = PUBLISH.latest_published_app_asset(
            releases,
            app,
            PUBLISH.PROFILES["release"],
        )

        self.assertIsNotNone(asset)
        self.assertEqual("TrayAppDotNET_100", asset.release_tag)
        self.assertEqual(7, asset.version)
        self.assertEqual("sha256:abc", asset.digest)

    def test_latest_tray_release_requires_an_aggregate_asset(self) -> None:
        releases = [
            {
                "tag_name": "TrayAppDotNET_101",
                "assets": [{"name": "BatteryTrayAppDotNET_8.zip"}],
            },
            {
                "tag_name": "TrayAppDotNET_100",
                "assets": [{"name": "TrayAppDotNET_100.zip"}],
            },
        ]

        release = PUBLISH.latest_published_tray_release(
            releases,
            PUBLISH.PROFILES["release"],
        )

        self.assertIsNotNone(release)
        self.assertEqual("TrayAppDotNET_100", release["tag_name"])

    def test_default_tray_version_has_200_floor(self) -> None:
        releases = (
            None,
            {"tag_name": "TrayAppDotNET_127"},
            {"tag_name": "TrayAppDotNET_200"},
        )
        expected_versions = (200, 200, 201)

        for release, expected_version in zip(releases, expected_versions, strict=True):
            with self.subTest(release=release):
                self.assertEqual(expected_version, PUBLISH.default_tray_version(release))

    def test_latest_reachable_release_tag_uses_highest_numeric_version(self) -> None:
        result = SimpleNamespace(
            returncode=0,
            stdout=(
                "TrayAppDotNET_9\n"
                "TrayAppDotNET_127\n"
                "TrayAppDotNET_invalid\n"
                "TrayAppDotNET_126\n"
            ),
        )

        with mock.patch.object(PUBLISH, "run", return_value=result) as run:
            tag = PUBLISH.latest_reachable_release_tag("target")

        self.assertEqual("TrayAppDotNET_127", tag)
        run.assert_called_once_with(
            [
                "git",
                "tag",
                "--merged",
                "target",
                "--list",
                "TrayAppDotNET_*",
            ],
            capture=True,
            check=False,
        )

    def test_change_detection_stops_after_one_commit_and_excludes_paths(self) -> None:
        result = SimpleNamespace(stdout="changed-commit\n")
        with mock.patch.object(PUBLISH, "run", return_value=result) as run:
            changed = PUBLISH.has_changes_since(
                "base",
                "target",
                ["FirstTrayAppDotNET"],
                ["FirstTrayAppDotNET/buildnumber.txt"],
            )

        self.assertTrue(changed)
        run.assert_called_once_with(
            [
                "git",
                "rev-list",
                "--max-count=1",
                "base..target",
                "--",
                "FirstTrayAppDotNET",
                ":(exclude)FirstTrayAppDotNET/buildnumber.txt",
            ],
            capture=True,
        )

    def test_plan_starts_unpublished_apps_at_version_200(self) -> None:
        app = PUBLISH.App(
            "FirstTrayAppDotNET",
            "first",
            "First",
        )
        arguments = SimpleNamespace(
            force_apps="",
            skip_apps="",
            target="HEAD",
            repo="owner/repository",
            force_rebuild=False,
        )

        with tempfile.TemporaryDirectory() as temporary_directory:
            original_directory = Path.cwd()
            os.chdir(temporary_directory)
            try:
                buildnumber_path = Path(app.buildnumber)
                buildnumber_path.parent.mkdir(parents=True, exist_ok=True)
                buildnumber_path.write_text("0", encoding="utf-8")
                outputs: dict[str, str] = {}

                with (
                    mock.patch.object(PUBLISH, "APPS", [app]),
                    mock.patch.object(PUBLISH, "published_releases", return_value=[]),
                    mock.patch.object(PUBLISH, "resolve_git_commit", return_value="target"),
                    mock.patch.object(
                        PUBLISH,
                        "set_github_output",
                        side_effect=lambda name, value: outputs.__setitem__(name, value),
                    ),
                ):
                    self.assertEqual(0, PUBLISH.plan_publish(arguments))

                self.assertEqual("0", buildnumber_path.read_text(encoding="utf-8"))
                self.assertEqual(("build", "200"), planned_apps(outputs)[app.name])
            finally:
                os.chdir(original_directory)

    def test_plan_is_idempotent_and_supports_force_reuse_and_skip(self) -> None:
        first_app = PUBLISH.App(
            "FirstTrayAppDotNET",
            "first",
            "First",
        )
        second_app = PUBLISH.App(
            "SecondTrayAppDotNET",
            "second",
            "Second",
        )
        releases = [
            {
                "tag_name": "TrayAppDotNET_100",
                "assets": [
                    {"name": "TrayAppDotNET_100.zip"},
                    {"name": "FirstTrayAppDotNET_10.zip"},
                    {"name": "SecondTrayAppDotNET_7.zip"},
                ],
            }
        ]
        arguments = SimpleNamespace(
            force_apps="FirstTrayAppDotNET,SecondTrayAppDotNET",
            skip_apps="SecondTrayAppDotNET",
            target="HEAD",
            repo="owner/repository",
            force_rebuild=False,
        )

        with tempfile.TemporaryDirectory() as temporary_directory:
            original_directory = Path.cwd()
            os.chdir(temporary_directory)
            try:
                for app, version in ((first_app, 10), (second_app, 7)):
                    buildnumber_path = Path(app.buildnumber)
                    buildnumber_path.parent.mkdir(parents=True, exist_ok=True)
                    buildnumber_path.write_text(str(version), encoding="utf-8")

                changed_paths = {
                    first_app.name: True,
                }
                outputs: dict[str, str] = {}
                with (
                    mock.patch.object(PUBLISH, "APPS", [first_app, second_app]),
                    mock.patch.object(PUBLISH, "published_releases", return_value=releases),
                    mock.patch.object(
                        PUBLISH,
                        "resolve_git_commit",
                        side_effect=lambda reference: "target" if reference == "HEAD" else "base",
                    ),
                    mock.patch.object(PUBLISH, "require_ancestor"),
                    mock.patch.object(
                        PUBLISH, "published_app_build_commit", return_value="base"
                    ),
                    mock.patch.object(
                        PUBLISH,
                        "has_changes_since",
                        side_effect=lambda base, target, included, excluded: any(
                            changed_paths.get(path, False) for path in included
                        ),
                    ),
                    mock.patch.object(
                        PUBLISH,
                        "set_github_output",
                        side_effect=lambda name, value: outputs.__setitem__(name, value),
                    ),
                ):
                    self.assertEqual(0, PUBLISH.plan_publish(arguments))
                    self.assertEqual("10", Path(first_app.buildnumber).read_text(encoding="utf-8"))
                    self.assertEqual(("build", "11"), planned_apps(outputs)[first_app.name])
                    # Skip outranks force and carries the published package forward
                    self.assertEqual(("reuse", "7"), planned_apps(outputs)[second_app.name])
                    self.assertEqual(
                        f"{first_app.name},{second_app.name}", outputs["included_apps"]
                    )
                    self.assertEqual("target", outputs["source_sha"])

                    outputs.clear()
                    self.assertEqual(0, PUBLISH.plan_publish(arguments))
                    self.assertEqual("10", Path(first_app.buildnumber).read_text(encoding="utf-8"))
                    self.assertEqual(("build", "11"), planned_apps(outputs)[first_app.name])

                    changed_paths.clear()
                    outputs.clear()
                    self.assertEqual(0, PUBLISH.plan_publish(arguments))
                    self.assertEqual(("build", "10"), planned_apps(outputs)[first_app.name])
                    self.assertEqual("reuse", planned_apps(outputs)[second_app.name][0])

                    arguments.force_apps = ""
                    outputs.clear()
                    self.assertEqual(0, PUBLISH.plan_publish(arguments))
                    self.assertEqual(("reuse", "10"), planned_apps(outputs)[first_app.name])
            finally:
                os.chdir(original_directory)

    def test_common_change_builds_every_app_without_app_history_queries(self) -> None:
        first_app = PUBLISH.App(
            "FirstTrayAppDotNET",
            "first",
            "First",
        )
        second_app = PUBLISH.App(
            "SecondTrayAppDotNET",
            "second",
            "Second",
        )
        releases = [
            {
                "tag_name": "TrayAppDotNET_100",
                "assets": [
                    {"name": "TrayAppDotNET_100.zip"},
                    {"name": "FirstTrayAppDotNET_10.zip"},
                    {"name": "SecondTrayAppDotNET_7.zip"},
                ],
            }
        ]
        arguments = SimpleNamespace(
            force_apps="",
            skip_apps="",
            target="HEAD",
            repo="owner/repository",
            force_rebuild=False,
        )

        with tempfile.TemporaryDirectory() as temporary_directory:
            original_directory = Path.cwd()
            os.chdir(temporary_directory)
            try:
                for app, version in ((first_app, 0), (second_app, 0)):
                    buildnumber_path = Path(app.buildnumber)
                    buildnumber_path.parent.mkdir(parents=True, exist_ok=True)
                    buildnumber_path.write_text(str(version), encoding="utf-8")

                outputs: dict[str, str] = {}
                with (
                    mock.patch.object(PUBLISH, "APPS", [first_app, second_app]),
                    mock.patch.object(PUBLISH, "published_releases", return_value=releases),
                    mock.patch.object(
                        PUBLISH,
                        "resolve_git_commit",
                        side_effect=lambda reference: "target" if reference == "HEAD" else "tray-base",
                    ) as resolve_git_commit,
                    mock.patch.object(PUBLISH, "require_ancestor"),
                    mock.patch.object(PUBLISH, "has_changes_since", return_value=True) as has_changes,
                    mock.patch.object(
                        PUBLISH,
                        "set_github_output",
                        side_effect=lambda name, value: outputs.__setitem__(name, value),
                    ),
                ):
                    self.assertEqual(0, PUBLISH.plan_publish(arguments))

                self.assertEqual("0", Path(first_app.buildnumber).read_text(encoding="utf-8"))
                self.assertEqual("0", Path(second_app.buildnumber).read_text(encoding="utf-8"))
                self.assertEqual(("build", "11"), planned_apps(outputs)[first_app.name])
                self.assertEqual(("build", "8"), planned_apps(outputs)[second_app.name])
                has_changes.assert_called_once_with(
                    "tray-base",
                    "target",
                    PUBLISH.SHARED_RELEASE_INPUT_PATHS,
                    [],
                )
                self.assertEqual(
                    [mock.call("HEAD"), mock.call("TrayAppDotNET_100")],
                    resolve_git_commit.call_args_list,
                )
            finally:
                os.chdir(original_directory)

    def test_unchanged_common_checks_each_app_from_its_build_commit(self) -> None:
        first_app = PUBLISH.App(
            "FirstTrayAppDotNET",
            "first",
            "First",
        )
        second_app = PUBLISH.App(
            "SecondTrayAppDotNET",
            "second",
            "Second",
        )
        releases = [
            {
                "tag_name": "TrayAppDotNET_100",
                "assets": [
                    {"name": "TrayAppDotNET_100.zip"},
                    {"name": "FirstTrayAppDotNET_10.zip"},
                ],
            },
            {
                "tag_name": "TrayAppDotNET_99",
                "assets": [
                    {"name": "TrayAppDotNET_99.zip"},
                    {"name": "SecondTrayAppDotNET_7.zip"},
                ],
            },
        ]
        arguments = SimpleNamespace(
            force_apps="",
            skip_apps="",
            target="HEAD",
            repo="owner/repository",
            force_rebuild=False,
        )

        with tempfile.TemporaryDirectory() as temporary_directory:
            original_directory = Path.cwd()
            os.chdir(temporary_directory)
            try:
                for app, version in ((first_app, 10), (second_app, 7)):
                    buildnumber_path = Path(app.buildnumber)
                    buildnumber_path.parent.mkdir(parents=True, exist_ok=True)
                    buildnumber_path.write_text(str(version), encoding="utf-8")

                outputs: dict[str, str] = {}
                change_results = iter([False, True, False])
                build_commits = {
                    "TrayAppDotNET_100": "base",
                    "TrayAppDotNET_99": "older-base",
                }
                with (
                    mock.patch.object(PUBLISH, "APPS", [first_app, second_app]),
                    mock.patch.object(PUBLISH, "published_releases", return_value=releases),
                    mock.patch.object(
                        PUBLISH,
                        "resolve_git_commit",
                        side_effect=lambda reference: "target" if reference == "HEAD" else "base",
                    ),
                    mock.patch.object(PUBLISH, "require_ancestor"),
                    mock.patch.object(
                        PUBLISH,
                        "published_app_build_commit",
                        side_effect=lambda repository, asset, app, profile: build_commits[
                            asset.release_tag
                        ],
                    ),
                    mock.patch.object(
                        PUBLISH,
                        "has_changes_since",
                        side_effect=lambda *arguments: next(change_results),
                    ) as has_changes,
                    mock.patch.object(
                        PUBLISH,
                        "set_github_output",
                        side_effect=lambda name, value: outputs.__setitem__(name, value),
                    ),
                ):
                    self.assertEqual(0, PUBLISH.plan_publish(arguments))

                self.assertEqual("10", Path(first_app.buildnumber).read_text(encoding="utf-8"))
                self.assertEqual("7", Path(second_app.buildnumber).read_text(encoding="utf-8"))
                self.assertEqual(("build", "11"), planned_apps(outputs)[first_app.name])
                self.assertEqual(("reuse", "7"), planned_apps(outputs)[second_app.name])
                self.assertEqual(
                    [
                        mock.call(
                            "base",
                            "target",
                            PUBLISH.SHARED_RELEASE_INPUT_PATHS,
                            [],
                        ),
                        mock.call(
                            "base",
                            "target",
                            [first_app.name],
                            [first_app.buildnumber],
                        ),
                        mock.call(
                            "older-base",
                            "target",
                            [second_app.name, *PUBLISH.SHARED_RELEASE_INPUT_PATHS],
                            [second_app.buildnumber],
                        ),
                    ],
                    has_changes.call_args_list,
                )
            finally:
                os.chdir(original_directory)

    def test_plan_counts_changes_from_the_build_commit_of_a_carried_forward_package(
        self,
    ) -> None:
        app = PUBLISH.App(
            "FirstTrayAppDotNET",
            "first",
            "First",
        )
        # Release 101 skipped the app, so its package from release 100 was carried into it
        releases = [
            {
                "tag_name": "TrayAppDotNET_101",
                "assets": [
                    {"name": "TrayAppDotNET_101.zip"},
                    {"name": "FirstTrayAppDotNET_10.zip"},
                ],
            },
            {
                "tag_name": "TrayAppDotNET_100",
                "assets": [
                    {"name": "TrayAppDotNET_100.zip"},
                    {"name": "FirstTrayAppDotNET_10.zip"},
                ],
            },
        ]
        arguments = SimpleNamespace(
            force_apps="",
            skip_apps="",
            target="HEAD",
            repo="owner/repository",
            force_rebuild=False,
        )

        with tempfile.TemporaryDirectory() as temporary_directory:
            original_directory = Path.cwd()
            os.chdir(temporary_directory)
            try:
                buildnumber_path = Path(app.buildnumber)
                buildnumber_path.parent.mkdir(parents=True, exist_ok=True)
                buildnumber_path.write_text("10", encoding="utf-8")

                outputs: dict[str, str] = {}
                with (
                    mock.patch.object(PUBLISH, "APPS", [app]),
                    mock.patch.object(PUBLISH, "published_releases", return_value=releases),
                    mock.patch.object(
                        PUBLISH,
                        "resolve_git_commit",
                        side_effect=lambda reference: "target" if reference == "HEAD" else "commit-101",
                    ),
                    mock.patch.object(PUBLISH, "require_ancestor"),
                    mock.patch.object(
                        PUBLISH, "published_app_build_commit", return_value="commit-100"
                    ) as published_app_build_commit,
                    # The skipped changes landed between releases 100 and 101
                    mock.patch.object(
                        PUBLISH,
                        "has_changes_since",
                        side_effect=lambda base, target, included, excluded: (
                            base == "commit-100" and app.name in included
                        ),
                    ) as has_changes,
                    mock.patch.object(
                        PUBLISH,
                        "set_github_output",
                        side_effect=lambda name, value: outputs.__setitem__(name, value),
                    ),
                ):
                    self.assertEqual(0, PUBLISH.plan_publish(arguments))

                self.assertEqual(
                    "TrayAppDotNET_101",
                    published_app_build_commit.call_args.args[1].release_tag,
                )
                self.assertEqual(("build", "11"), planned_apps(outputs)[app.name])
                self.assertEqual(
                    mock.call(
                        "commit-100",
                        "target",
                        [app.name, *PUBLISH.SHARED_RELEASE_INPUT_PATHS],
                        [app.buildnumber],
                    ),
                    has_changes.call_args_list[-1],
                )
            finally:
                os.chdir(original_directory)

    def test_plan_carries_skipped_apps_forward_and_omits_unpublished_ones(self) -> None:
        published_app = PUBLISH.App(
            "FirstTrayAppDotNET",
            "first",
            "First",
        )
        unpublished_app = PUBLISH.App(
            "SecondTrayAppDotNET",
            "second",
            "Second",
        )
        built_app = PUBLISH.App(
            "ThirdTrayAppDotNET",
            "third",
            "Third",
        )
        releases = [
            {
                "tag_name": "TrayAppDotNET_100",
                "assets": [
                    {"name": "TrayAppDotNET_100.zip"},
                    {"name": "FirstTrayAppDotNET_10.zip"},
                    {"name": "ThirdTrayAppDotNET_4.zip"},
                ],
            }
        ]
        arguments = SimpleNamespace(
            force_apps="",
            skip_apps=f"{published_app.name},{unpublished_app.name}",
            target="HEAD",
            repo="owner/repository",
            force_rebuild=False,
        )

        with tempfile.TemporaryDirectory() as temporary_directory:
            original_directory = Path.cwd()
            os.chdir(temporary_directory)
            try:
                for app in (published_app, unpublished_app, built_app):
                    buildnumber_path = Path(app.buildnumber)
                    buildnumber_path.parent.mkdir(parents=True, exist_ok=True)
                    buildnumber_path.write_text("0", encoding="utf-8")

                outputs: dict[str, str] = {}
                with (
                    mock.patch.object(
                        PUBLISH, "APPS", [published_app, unpublished_app, built_app]
                    ),
                    mock.patch.object(PUBLISH, "published_releases", return_value=releases),
                    mock.patch.object(
                        PUBLISH,
                        "resolve_git_commit",
                        side_effect=lambda reference: "target" if reference == "HEAD" else "base",
                    ),
                    mock.patch.object(PUBLISH, "require_ancestor"),
                    mock.patch.object(PUBLISH, "has_changes_since", return_value=True),
                    mock.patch.object(
                        PUBLISH,
                        "set_github_output",
                        side_effect=lambda name, value: outputs.__setitem__(name, value),
                    ),
                ):
                    self.assertEqual(0, PUBLISH.plan_publish(arguments))

                    arguments.skip_apps = ",".join(
                        app.name for app in (published_app, unpublished_app, built_app)
                    )
                    with self.assertRaisesRegex(SystemExit, r"cannot skip every app"):
                        PUBLISH.plan_publish(arguments)

                planned = planned_apps(outputs)
                self.assertEqual(("reuse", "10"), planned[published_app.name])
                self.assertNotIn(unpublished_app.name, planned)
                self.assertEqual(("build", "5"), planned[built_app.name])
                self.assertEqual(
                    f"{published_app.name},{built_app.name}", outputs["included_apps"]
                )
            finally:
                os.chdir(original_directory)

    def test_published_app_build_commit_falls_back_to_the_release_tag(self) -> None:
        app = PUBLISH.APPS[0]
        profile = PUBLISH.PROFILES["release"]
        asset = PUBLISH.PublishedAppAsset("TrayAppDotNET_101", 10, f"{app.name}_10.zip", "")
        recorded_commit = "c" * 40
        known_commits = {recorded_commit: recorded_commit, "TrayAppDotNET_101": "d" * 40}

        with (
            mock.patch.object(
                PUBLISH, "published_app_commit_hash", return_value=recorded_commit
            ),
            mock.patch.object(
                PUBLISH,
                "try_resolve_git_commit",
                side_effect=lambda reference: known_commits.get(reference, ""),
            ),
        ):
            self.assertEqual(
                recorded_commit,
                PUBLISH.published_app_build_commit("owner/repository", asset, app, profile),
            )

            # A recorded commit missing from the clone falls back to the release tag
            del known_commits[recorded_commit]
            self.assertEqual(
                "d" * 40,
                PUBLISH.published_app_build_commit("owner/repository", asset, app, profile),
            )

    def test_reuse_downloads_the_published_package_instead_of_building(self) -> None:
        expected_package = mock.sentinel.package
        app = PUBLISH.APPS[0]
        profile = PUBLISH.PROFILES["release"]

        with (
            mock.patch.object(
                PUBLISH,
                "download_published_app",
                return_value=expected_package,
            ) as download,
            mock.patch.object(PUBLISH, "build_app") as build,
        ):
            package = PUBLISH.selected_app_package(
                "owner/repository",
                Path("output"),
                True,
                profile,
                app,
                None,
                "a" * 40,
            )

        build.assert_not_called()

        self.assertIs(expected_package, package)
        download.assert_called_once_with(
            "owner/repository",
            Path("output"),
            profile,
            app,
        )

    def test_selected_app_collection_ignores_unselected_manifests(self) -> None:
        selected_app = PUBLISH.APPS[0]
        unselected_app = PUBLISH.APPS[1]

        with tempfile.TemporaryDirectory() as temporary_directory:
            input_root = Path(temporary_directory)
            for app, version in ((selected_app, 10), (unselected_app, 20)):
                write_collected_app_manifest(input_root / app.name, app, version)

            groups = PUBLISH.load_collected_profiles(
                input_root,
                ["release"],
                [selected_app],
            )

        self.assertEqual(
            [selected_app.name],
            [app["appId"] for app in groups["release"]["apps"]],
        )
        self.assertEqual(
            input_root
            / selected_app.name
            / PUBLISH.installer_asset_name(selected_app.name, 10),
            groups["release"]["apps"][0]["installerPath"],
        )

    def test_selected_app_collection_requires_installer_fields_and_exe(self) -> None:
        app = PUBLISH.APPS[0]

        with tempfile.TemporaryDirectory() as temporary_directory:
            input_root = Path(temporary_directory)
            write_collected_app_manifest(
                input_root / app.name, app, 10, write_installer=False
            )
            with self.assertRaisesRegex(SystemExit, r"Missing built installer"):
                PUBLISH.load_collected_profiles(input_root, ["release"], [app])

            write_collected_app_manifest(
                input_root / app.name, app, 10, include_installer_fields=False
            )
            with self.assertRaisesRegex(
                SystemExit, r"installerFileName, installerSha256, installerSize"
            ):
                PUBLISH.load_collected_profiles(input_root, ["release"], [app])

    def test_legal_archive_validation_requires_license_notices_and_license_texts(self) -> None:
        fan_notices = PUBLISH.third_party_notice_archive_files("FanControlTrayAppDotNET")
        valid_entries = ["LICENSE.txt", "NOTICE", *fan_notices]
        PUBLISH.validate_legal_archive_entries(valid_entries, "test archive", fan_notices)

        with self.assertRaisesRegex(SystemExit, r"\.notices/"):
            PUBLISH.validate_legal_archive_entries(
                ["LICENSE.txt", "NOTICE"],
                "test archive",
                fan_notices,
            )

        # An app's own notices ship with that app only, and repository notices never ship
        self.assertIn(".notices/FanControlTrayAppDotNET/pci.ids-BSD-3-Clause.txt", fan_notices)
        self.assertNotIn(
            ".notices/FanControlTrayAppDotNET/pci.ids-BSD-3-Clause.txt",
            PUBLISH.third_party_notice_archive_files("BrightnessTrayAppDotNET"),
        )
        with self.assertRaisesRegex(SystemExit, r"repository-only notice"):
            PUBLISH.validate_legal_archive_entries(
                [*valid_entries, ".notices/repository/PlantUML-MIT.txt"],
                "test archive",
                fan_notices,
            )

    def test_every_notice_file_is_listed_by_the_notice_that_ships_with_it(self) -> None:
        # The root NOTICE lists the shared texts, and the NOTICE in an app or repository folder lists that folder's texts
        license_paths = [
            path
            for path in PUBLISH.THIRD_PARTY_NOTICE_DIRECTORY.rglob("*")
            if path.is_file() and path.name != "NOTICE"
        ]

        self.assertTrue(license_paths)
        for path in license_paths:
            relative_path = path.relative_to(PUBLISH.THIRD_PARTY_NOTICE_DIRECTORY)
            listing_path = (
                PUBLISH.REPO_ROOT / "NOTICE"
                if len(relative_path.parts) == 1
                else PUBLISH.THIRD_PARTY_NOTICE_DIRECTORY / relative_path.parts[0] / "NOTICE"
            )
            archive_name = PUBLISH.THIRD_PARTY_NOTICE_ARCHIVE_PREFIX + relative_path.as_posix()
            with self.subTest(notice=archive_name):
                self.assertTrue(listing_path.is_file(), f"{listing_path} must exist to list {archive_name}")
                self.assertIn(archive_name, listing_path.read_text(encoding="utf-8"))

    def test_package_notices_list_nothing_from_another_package(self) -> None:
        # A package carries the root NOTICE and its app's own NOTICE. Neither may name another app or a notice file
        # the package does not carry.
        notice_names = {
            PUBLISH.THIRD_PARTY_NOTICE_ARCHIVE_PREFIX + path.relative_to(PUBLISH.THIRD_PARTY_NOTICE_DIRECTORY).as_posix()
            for path in PUBLISH.THIRD_PARTY_NOTICE_DIRECTORY.rglob("*")
            if path.is_file() and path.name != "NOTICE"
        }
        app_names = {app.name for app in PUBLISH.APPS}

        for app in PUBLISH.APPS:
            notice_text = "\n".join(
                path.read_text(encoding="utf-8")
                for path in (PUBLISH.REPO_ROOT / "NOTICE", PUBLISH.THIRD_PARTY_NOTICE_DIRECTORY / app.name / "NOTICE")
                if path.is_file()
            )
            foreign_notice_names = notice_names - set(PUBLISH.third_party_notice_archive_files(app.name))
            with self.subTest(app=app.name):
                self.assertEqual([], sorted(name for name in app_names - {app.name} if name in notice_text))
                self.assertEqual([], sorted(name for name in foreign_notice_names if name in notice_text))

    def test_notice_subfolders_are_catalog_apps_or_the_repository_set(self) -> None:
        allowed = {app.name for app in PUBLISH.APPS} | {PUBLISH.REPOSITORY_NOTICE_DIRECTORY_NAME}
        folders = {path.name for path in PUBLISH.THIRD_PARTY_NOTICE_DIRECTORY.iterdir() if path.is_dir()}

        self.assertLessEqual(folders, allowed)

    def test_release_notes_include_checksums_and_pull_requests(self) -> None:
        rows = [
            {
                "profile": "Release",
                "kind": "app",
                "appId": "BatteryTrayAppDotNET",
                "version": 10,
                "fileName": "BatteryTrayAppDotNET_10.zip",
                "sha256": "abc123",
                "source": "built-windows-native-aot",
                "commitHash": "a" * 40,
            }
        ]
        pull_requests = [
            PUBLISH.PullRequestEntry(
                42,
                "Fix release logic",
                "author",
                "https://github.com/owner/repository/pull/42",
            )
        ]

        with tempfile.TemporaryDirectory() as temporary_directory:
            notes_path = Path(temporary_directory) / "release-notes.md"
            PUBLISH.write_notes(
                notes_path,
                rows,
                "owner/repository",
                {"tag_name": "TrayAppDotNET_100"},
                PUBLISH.release_note_sections([], {}),
                pull_requests,
            )
            notes = notes_path.read_text(encoding="utf-8")

        self.assertIn("## Version Info", notes)
        self.assertIn("| Asset | Commit Hash |", notes)
        self.assertNotIn("SHA-256", notes)
        self.assertIn(f"`{'a' * 40}`", notes)
        self.assertNotIn("`abc123`", notes)
        self.assertIn("## Pull Requests", notes)
        self.assertNotIn("## Source Code", notes)
        self.assertNotIn("TrayAppDotNET_Source_", notes)
        self.assertIn(
            "- Fix release logic by author in https://github.com/owner/repository/pull/42",
            notes,
        )

    def test_release_notes_are_truncated_below_github_limit(self) -> None:
        rows = [
            {
                "profile": "Release",
                "kind": "aggregate",
                "appId": "TrayAppDotNET",
                "version": 200,
                "fileName": "TrayAppDotNET_200.zip",
                "sha256": "abc123",
                "source": "built-windows-native-aot",
                "commitHash": "a" * 40,
            }
        ]
        global_paths = tuple(
            ["TrayAppDotNETCommon/src/Common.cs"]
            + [f"{app.name}/src/App.cs" for app in PUBLISH.APPS]
        )
        commits = [
            PUBLISH.CommitEntry(
                f"{index:040x}",
                f"{index:07x}",
                f"Large commit {index} " + "x" * 500,
                global_paths,
            )
            for index in range(500)
        ]

        with tempfile.TemporaryDirectory() as temporary_directory:
            notes_path = Path(temporary_directory) / "release-notes.md"
            PUBLISH.write_notes(
                notes_path,
                rows,
                "owner/repository",
                None,
                PUBLISH.release_note_sections(commits, {}),
                [],
            )
            notes = notes_path.read_text(encoding="utf-8")

        self.assertLessEqual(len(notes), PUBLISH.MAX_RELEASE_NOTES_CHARACTERS)
        self.assertIn(PUBLISH.RELEASE_NOTES_TRUNCATION_NOTICE, notes)
        self.assertIn("## Version Info", notes)

    def test_release_notes_group_commits_by_common_and_app(self) -> None:
        common_commit = PUBLISH.CommitEntry(
            "a" * 40,
            "a" * 7,
            "Change shared behavior",
            ("TrayAppDotNETCommon/src/Common.cs",),
        )
        multi_app_commit = PUBLISH.CommitEntry(
            "b" * 40,
            "b" * 7,
            "Change battery and volume",
            (
                "BatteryTrayAppDotNET/src/Battery.cs",
                "VolumeTrayAppDotNET/src/Volume.cs",
            ),
        )
        global_commit = PUBLISH.CommitEntry(
            "c" * 40,
            "c" * 7,
            "Change every app and common",
            tuple(
                ["TrayAppDotNETCommon/src/Common.cs"]
                + [f"{app.name}/src/App.cs" for app in PUBLISH.APPS]
            ),
        )

        commits = [common_commit, multi_app_commit, global_commit]
        sections = "\n".join(
            PUBLISH.commit_sections(
                "owner/repository",
                PUBLISH.release_note_sections(
                    commits, {app.name: commits for app in PUBLISH.APPS}
                ),
            )
        )

        headings = [
            line for line in sections.splitlines() if line.startswith("<div><b>")
        ]
        self.assertEqual(
            [
                "<div><b>Global</b></div>",
                "<div><b>Common</b></div>",
                "<div><b>BatteryTrayAppDotNET</b></div>",
                "<div><b>BrightnessTrayAppDotNET</b></div>",
                "<div><b>FanControlTrayAppDotNET</b></div>",
                "<div><b>NetworkTrayAppDotNET</b></div>",
                "<div><b>TaskManagerTrayAppDotNET</b></div>",
                "<div><b>VolumeTrayAppDotNET</b></div>",
            ],
            headings,
        )
        self.assertIn("<ul>", sections)
        self.assertIn("  <li>No commits.</li>", sections)
        self.assertIn(
            '<li><a href="https://github.com/owner/repository/commit/',
            sections,
        )
        self.assertIn("<code>aaaaaaa</code></a> Change shared behavior</li>", sections)
        self.assertEqual(1, sections.count("Change shared behavior"))
        self.assertEqual(2, sections.count("Change battery and volume"))
        self.assertEqual(1, sections.count("Change every app and common"))
        global_section, common_section = sections.split(
            "<div><b>Common</b></div>", 1
        )
        self.assertIn("Change every app and common", global_section)
        self.assertNotIn("Change every app and common", common_section)

    def test_release_notes_list_no_commits_for_carried_forward_apps(self) -> None:
        withheld_commit = PUBLISH.CommitEntry(
            "a" * 40,
            "a" * 7,
            "Change network only",
            ("NetworkTrayAppDotNET/src/Network.cs",),
        )
        shared_commit = PUBLISH.CommitEntry(
            "b" * 40,
            "b" * 7,
            "Change battery, volume and common",
            (
                "BatteryTrayAppDotNET/src/Battery.cs",
                "VolumeTrayAppDotNET/src/Volume.cs",
                "TrayAppDotNETCommon/src/Common.cs",
            ),
        )
        workflow_commit = PUBLISH.CommitEntry(
            "c" * 40,
            "c" * 7,
            "Change the publish workflow",
            (".github/workflows/publish.yml",),
        )
        # Volume was skipped by the previous release, so its commits reach back past it
        held_back_commit = PUBLISH.CommitEntry(
            "d" * 40,
            "d" * 7,
            "Change volume before the previous release",
            ("VolumeTrayAppDotNET/src/Volume.cs",),
        )
        commits = [withheld_commit, shared_commit, workflow_commit]

        sections = PUBLISH.release_note_sections(
            commits,
            {"VolumeTrayAppDotNET": [*commits, held_back_commit]},
        )
        subjects_by_heading = {
            heading: [commit.subject for commit in section_commits]
            for heading, section_commits in sections
        }

        self.assertEqual(["Change battery, volume and common"], subjects_by_heading["Common"])
        self.assertEqual([], subjects_by_heading["BatteryTrayAppDotNET"])
        self.assertEqual([], subjects_by_heading["NetworkTrayAppDotNET"])
        self.assertEqual(
            [
                "Change battery, volume and common",
                "Change volume before the previous release",
            ],
            subjects_by_heading["VolumeTrayAppDotNET"],
        )
        self.assertEqual(
            [shared_commit, held_back_commit, workflow_commit],
            PUBLISH.pull_request_commits(commits, sections),
        )

    def test_released_app_commits_reach_back_to_the_replaced_build(self) -> None:
        recent_commit = PUBLISH.CommitEntry(
            "a" * 40, "a" * 7, "Recent", ("BatteryTrayAppDotNET/src/Battery.cs",)
        )
        held_back_commit = PUBLISH.CommitEntry(
            "b" * 40, "b" * 7, "Held back", ("BatteryTrayAppDotNET/src/Battery.cs",)
        )
        groups = {
            "release": {
                "apps": [
                    {"appId": "BatteryTrayAppDotNET", "source": "built-windows-native-aot"},
                    {"appId": "BrightnessTrayAppDotNET", "source": "built-windows-native-aot"},
                    {"appId": "VolumeTrayAppDotNET", "source": "reused-TrayAppDotNET_101"},
                ]
            }
        }
        releases = [
            {
                "tag_name": "TrayAppDotNET_101",
                "assets": [
                    {"name": "TrayAppDotNET_101.zip"},
                    {"name": "BatteryTrayAppDotNET_7.zip"},
                    {"name": "VolumeTrayAppDotNET_4.zip"},
                ],
            }
        ]

        with (
            mock.patch.object(PUBLISH, "published_releases", return_value=releases),
            mock.patch.object(
                PUBLISH, "published_app_build_commit", return_value="commit-100"
            ) as published_app_build_commit,
            mock.patch.object(
                PUBLISH, "commit_log", return_value=[recent_commit, held_back_commit]
            ) as commit_log,
        ):
            app_commits = PUBLISH.released_app_commits(
                "owner/repository", groups, [recent_commit], "target"
            )

        # Brightness has no published package, so it falls back to the commits since the previous release
        self.assertEqual(
            {
                "BatteryTrayAppDotNET": [recent_commit, held_back_commit],
                "BrightnessTrayAppDotNET": [recent_commit],
            },
            app_commits,
        )
        self.assertEqual(
            "BatteryTrayAppDotNET", published_app_build_commit.call_args.args[2].name
        )
        commit_log.assert_called_once_with("commit-100..target")

    def test_commits_since_release_collects_changed_paths(self) -> None:
        result = SimpleNamespace(
            returncode=0,
            stdout=(
                "\x1e" + "a" * 40 + "\taaaaaaa\tFirst commit\n\n"
                "BatteryTrayAppDotNET/src/First.cs\n"
                "VolumeTrayAppDotNET/src/Second.cs\n"
                "\x1e" + "b" * 40 + "\tbbbbbbb\tSecond commit\n\n"
                "TrayAppDotNETCommon/src/Common.cs\n"
            ),
        )
        with mock.patch.object(PUBLISH, "run", return_value=result):
            commits = PUBLISH.commits_since_release(
                {"tag_name": "TrayAppDotNET_100"},
                "target",
            )

        self.assertEqual(
            (
                "BatteryTrayAppDotNET/src/First.cs",
                "VolumeTrayAppDotNET/src/Second.cs",
            ),
            commits[0].paths,
        )
        self.assertEqual(("TrayAppDotNETCommon/src/Common.cs",), commits[1].paths)

    def test_every_app_has_an_installer_icon(self) -> None:
        # The factory picks the icon itself, but it can only do so while every app ships one.
        for app in PUBLISH.APPS:
            icon_path = PUBLISH.REPO_ROOT / app.name / "app.ico"
            self.assertTrue(
                icon_path.is_file(),
                f"{app.name} is missing app.ico for its installer.",
            )

    def test_installer_asset_names_carry_the_prefix_and_the_version(self) -> None:
        self.assertEqual(
            "Installer_BrightnessTrayAppDotNET_210.exe",
            PUBLISH.installer_asset_name("BrightnessTrayAppDotNET", 210),
        )
        self.assertEqual(
            "Installer_TrayAppDotNET_305.exe",
            PUBLISH.installer_asset_name(PUBLISH.BUNDLE_INSTALLER_NAME, 305),
        )

    def test_installer_restore_command_matches_publish_properties(self) -> None:
        command = PUBLISH.installer_restore_command()

        self.assertEqual(["dotnet", "restore", PUBLISH.INSTALLER_PROJECT], command[:3])
        self.assertIn("-p:Configuration=Release", command)
        # The installer targets .NET Framework 4.8, so the restore graph has no runtime identifier
        # and none of the .NET publishing properties the applications restore with.
        self.assertNotIn("--runtime", command)
        self.assertNotIn("win-x64", command)
        for removed_prefix in INSTALLER_REMOVED_PROPERTY_PREFIXES:
            self.assertFalse(
                any(argument.startswith(removed_prefix) for argument in command),
                f"The installer restore must not pass {removed_prefix}.",
            )

    def test_installer_project_references_no_generator(self) -> None:
        # The generator restores belong to the application path only while this holds.
        project_root: ET.Element = ET.parse(
            PUBLISH.REPO_ROOT / PUBLISH.INSTALLER_PROJECT
        ).getroot()
        referenced_projects: list[str] = [
            project_reference.attrib.get("Include", "").replace("\\", "/")
            for project_reference in project_root.findall(".//ProjectReference")
        ]

        for generator_project in PUBLISH.GENERATOR_PROJECTS:
            generator_file_name = Path(generator_project).name
            self.assertFalse(
                any(
                    referenced_project.endswith(generator_file_name)
                    for referenced_project in referenced_projects
                ),
                f"The installer must not reference {generator_file_name}.",
            )

    def test_installer_factory_publish_command_carries_no_payload_or_icon(self) -> None:
        publish_dir = Path("installer") / "factory" / "publish"
        commit_hash = "c" * 40

        command = PUBLISH.installer_factory_publish_command(publish_dir, commit_hash)

        self.assertEqual(
            ["dotnet", "publish", PUBLISH.INSTALLER_PROJECT, "--no-restore"],
            command[:4],
        )
        self.assertEqual(str(publish_dir), command[command.index("--output") + 1])
        self.assertIn("-p:DebugType=none", command)
        self.assertIn("-p:DebugSymbols=false", command)
        self.assertIn("-p:ContinuousIntegrationBuild=true", command)
        self.assertIn(f"-p:TrayAppDotNETCommitHash={commit_hash}", command)
        for removed_prefix in (
            "-p:AssemblyName=",
            "-p:TrayAppDotNETInstallerPayloads=",
            "-p:TrayAppDotNETInstallerIcon=",
        ):
            self.assertFalse(
                any(argument.startswith(removed_prefix) for argument in command),
                f"The installer factory publish must not pass {removed_prefix}.",
            )

    def test_installer_factory_publish_command_has_no_runtime_or_aot_properties(
        self,
    ) -> None:
        command = PUBLISH.installer_factory_publish_command(Path("publish"), "d" * 40)

        # A plain .NET Framework 4.8 publish: no runtime identifier, no self-contained runtime
        # and no ahead-of-time compilation.
        for removed_argument in ("--runtime", "--self-contained", "win-x64"):
            self.assertNotIn(removed_argument, command)
        for removed_prefix in INSTALLER_REMOVED_PROPERTY_PREFIXES:
            self.assertFalse(
                any(argument.startswith(removed_prefix) for argument in command),
                f"The installer factory publish must not pass {removed_prefix}.",
            )

    def test_installer_factory_publish_command_omits_unknown_commit_hash(self) -> None:
        command = PUBLISH.installer_factory_publish_command(Path("publish"), "")

        self.assertFalse(
            any(
                argument.startswith("-p:TrayAppDotNETCommitHash=")
                for argument in command
            )
        )

    def test_build_installer_factory_publishes_a_single_file_exe(self) -> None:
        profile = PUBLISH.PROFILES["release"]
        commit_hash = "d" * 40

        with tempfile.TemporaryDirectory() as temporary_directory:
            output_root = Path(temporary_directory) / "output"
            commands, run = fake_installer_run(("TrayAppDotNETInstaller.pdb",))

            with mock.patch.object(PUBLISH, "run", side_effect=run):
                factory_path = PUBLISH.build_installer_factory(
                    output_root, profile, commit_hash
                )

            expected_publish_dir = (
                output_root / "release" / "installer" / "factory" / "publish"
            )
            self.assertEqual(
                expected_publish_dir / "TrayAppDotNETInstaller.exe", factory_path
            )
            self.assertEqual(FACTORY_BYTES, factory_path.read_bytes())
            self.assertFalse(
                (expected_publish_dir / "TrayAppDotNETInstaller.pdb").exists()
            )

        # The installer references no generator, so its own restore is the only one that runs.
        self.assertEqual(
            [
                PUBLISH.installer_restore_command(),
                PUBLISH.installer_factory_publish_command(
                    expected_publish_dir, commit_hash
                ),
            ],
            commands,
        )
        for generator_restore_command in PUBLISH.generator_restore_commands():
            self.assertNotIn(generator_restore_command, commands)

    def test_build_installer_factory_rejects_publish_with_leftover_dll(self) -> None:
        profile = PUBLISH.PROFILES["release"]

        with tempfile.TemporaryDirectory() as temporary_directory:
            output_root = Path(temporary_directory) / "output"
            _commands, run = fake_installer_run(
                ("TrayAppDotNETInstaller.resources.dll",)
            )

            with (
                mock.patch.object(PUBLISH, "run", side_effect=run),
                self.assertRaisesRegex(
                    SystemExit, r"TrayAppDotNETInstaller\.resources\.dll"
                ),
            ):
                PUBLISH.build_installer_factory(output_root, profile, "")

    def test_stamp_installer_runs_the_factory_with_one_payload(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            factory_path = root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            factory_path.write_bytes(FACTORY_BYTES)
            payload_path = root / "BatteryTrayAppDotNET_10.zip"
            payload_path.write_bytes(b"zip")
            output_path = root / "packages" / "Installer_BatteryTrayAppDotNET_10.exe"
            commands, run = fake_installer_run()

            with mock.patch.object(PUBLISH, "run", side_effect=run):
                installer_path = PUBLISH.stamp_installer(
                    factory_path,
                    "BatteryTrayAppDotNET",
                    [payload_path],
                    output_path,
                )

            self.assertEqual(output_path, installer_path)
            self.assertEqual(STAMPED_INSTALLER_BYTES, installer_path.read_bytes())
            self.assertEqual(
                [
                    [
                        str(factory_path.resolve()),
                        "--make-installer",
                        "--output",
                        str(output_path.resolve()),
                        "--payload",
                        str(payload_path.resolve()),
                    ],
                    installer_verify_command(factory_path, output_path),
                ],
                commands,
            )

    def test_stamp_installer_passes_every_payload_in_order(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            factory_path = root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            factory_path.write_bytes(FACTORY_BYTES)
            payload_paths = []
            for file_name in (
                "BatteryTrayAppDotNET_10.zip",
                "BrightnessTrayAppDotNET_7.zip",
                "VolumeTrayAppDotNET_3.zip",
            ):
                payload_path = root / file_name
                payload_path.write_bytes(b"zip")
                payload_paths.append(payload_path)
            output_path = root / "_release" / "Installer_TrayAppDotNET_200.exe"
            commands, run = fake_installer_run()

            with mock.patch.object(PUBLISH, "run", side_effect=run):
                PUBLISH.stamp_installer(
                    factory_path,
                    PUBLISH.BUNDLE_INSTALLER_NAME,
                    payload_paths,
                    output_path,
                )

            self.assertEqual(2, len(commands))
            self.assertEqual(
                [str(payload_path.resolve()) for payload_path in payload_paths],
                command_payload_paths(commands[0]),
            )
            self.assertEqual(
                installer_verify_command(factory_path, output_path), commands[1]
            )
            self.assertTrue(output_path.is_file())

    def test_stamp_installer_requires_the_factory_executable(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            payload_path = root / "BatteryTrayAppDotNET_10.zip"
            payload_path.write_bytes(b"zip")

            with (
                mock.patch.object(PUBLISH, "run") as run,
                self.assertRaisesRegex(SystemExit, r"installer factory not found"),
            ):
                PUBLISH.stamp_installer(
                    root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME,
                    "BatteryTrayAppDotNET",
                    [payload_path],
                    root / "Installer_BatteryTrayAppDotNET_10.exe",
                )

        run.assert_not_called()

    def test_stamp_installer_requires_every_payload(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            factory_path = root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            factory_path.write_bytes(FACTORY_BYTES)
            present_payload_path = root / "BatteryTrayAppDotNET_10.zip"
            present_payload_path.write_bytes(b"zip")
            missing_payload_path = root / "VolumeTrayAppDotNET_7.zip"
            output_path = root / "Installer_TrayAppDotNET_200.exe"

            with mock.patch.object(PUBLISH, "run") as run:
                with self.assertRaisesRegex(SystemExit, r"at least one payload zip"):
                    PUBLISH.stamp_installer(
                        factory_path,
                        PUBLISH.BUNDLE_INSTALLER_NAME,
                        [],
                        output_path,
                    )
                with self.assertRaisesRegex(SystemExit, r"VolumeTrayAppDotNET_7\.zip"):
                    PUBLISH.stamp_installer(
                        factory_path,
                        PUBLISH.BUNDLE_INSTALLER_NAME,
                        [present_payload_path, missing_payload_path],
                        output_path,
                    )

            self.assertFalse(output_path.exists())

        run.assert_not_called()

    def test_stamp_installer_rejects_a_failed_verification(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            factory_path = root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            factory_path.write_bytes(FACTORY_BYTES)
            payload_path = root / "BatteryTrayAppDotNET_10.zip"
            payload_path.write_bytes(b"zip")
            output_path = root / "Installer_BatteryTrayAppDotNET_10.exe"
            commands, run = fake_installer_run(verify_returncode=3)

            with (
                mock.patch.object(PUBLISH, "run", side_effect=run),
                self.assertRaisesRegex(
                    SystemExit, r"failed payload verification \(exit code 3\)"
                ),
            ):
                PUBLISH.stamp_installer(
                    factory_path,
                    "BatteryTrayAppDotNET",
                    [payload_path],
                    output_path,
                )

            self.assertEqual(
                installer_verify_command(factory_path, output_path), commands[-1]
            )

    def test_stamp_installer_accepts_an_installer_smaller_than_its_payloads(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            factory_path = root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            factory_path.write_bytes(FACTORY_BYTES)
            payload_path = root / "BatteryTrayAppDotNET_10.zip"
            # The payloads are LZMA-recompressed while stamping, so a correct installer is routinely
            # smaller than the zips it was built from.
            payload_path.write_bytes(b"z" * (len(STAMPED_INSTALLER_BYTES) * 4))
            output_path = root / "Installer_BatteryTrayAppDotNET_10.exe"
            commands, run = fake_installer_run()

            with mock.patch.object(PUBLISH, "run", side_effect=run):
                installer_path = PUBLISH.stamp_installer(
                    factory_path,
                    "BatteryTrayAppDotNET",
                    [payload_path],
                    output_path,
                )

            self.assertEqual(output_path, installer_path)
            self.assertLess(
                installer_path.stat().st_size, payload_path.stat().st_size
            )
            self.assertEqual(
                installer_verify_command(factory_path, output_path), commands[-1]
            )

    def test_stamp_installer_rejects_an_undersized_installer(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            factory_path = root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            factory_path.write_bytes(FACTORY_BYTES)
            payload_path = root / "BatteryTrayAppDotNET_10.zip"
            payload_path.write_bytes(b"zip")
            commands, run = fake_installer_run(
                installer_bytes=b"t" * PUBLISH.INSTALLER_MINIMUM_SIZE_BYTES
            )

            with (
                mock.patch.object(PUBLISH, "run", side_effect=run),
                self.assertRaisesRegex(
                    SystemExit, r"Refusing to publish a truncated installer"
                ),
            ):
                PUBLISH.stamp_installer(
                    factory_path,
                    "BatteryTrayAppDotNET",
                    [payload_path],
                    root / "Installer_BatteryTrayAppDotNET_10.exe",
                )

            # The floor is cheap, so it runs before the factory is asked to verify anything.
            self.assertNotIn("--verify-installer", commands[-1])

    def test_build_bundle_installer_stamps_every_app_zip(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            factory_path = root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            factory_path.write_bytes(FACTORY_BYTES)
            payload_paths = []
            for file_name in (
                "BatteryTrayAppDotNET_10.zip",
                "VolumeTrayAppDotNET_7.zip",
            ):
                payload_path = root / file_name
                payload_path.write_bytes(b"zip")
                payload_paths.append(payload_path)
            final_dir = root / "_release"
            commands, run = fake_installer_run()

            with mock.patch.object(PUBLISH, "run", side_effect=run):
                bundle_installer_path = PUBLISH.build_bundle_installer(
                    factory_path, payload_paths, final_dir, 305
                )

            # The suite installer carries the tray version, matching the aggregate zip
            self.assertEqual(
                final_dir / "Installer_TrayAppDotNET_305.exe", bundle_installer_path
            )
            self.assertEqual(
                [str(payload_path.resolve()) for payload_path in payload_paths],
                command_payload_paths(commands[0]),
            )

    def test_resolve_installer_factory_prefers_a_supplied_factory(self) -> None:
        profile = PUBLISH.PROFILES["release"]

        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            factory_path = root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            factory_path.write_bytes(FACTORY_BYTES)
            built_factory_path = root / "built" / "TrayAppDotNETInstaller.exe"

            with mock.patch.object(
                PUBLISH, "build_installer_factory", return_value=built_factory_path
            ) as build_installer_factory:
                self.assertEqual(
                    factory_path,
                    PUBLISH.resolve_installer_factory(
                        str(factory_path), root, profile, "a" * 40
                    ),
                )
                build_installer_factory.assert_not_called()

                for requested_factory in ("", str(root / "missing.exe")):
                    self.assertEqual(
                        built_factory_path,
                        PUBLISH.resolve_installer_factory(
                            requested_factory, root, profile, "a" * 40
                        ),
                    )

                self.assertEqual(
                    [mock.call(root, profile, "a" * 40)] * 2,
                    build_installer_factory.call_args_list,
                )

    def test_build_app_profile_stamps_installer_with_a_supplied_factory(self) -> None:
        app = PUBLISH.APPS[0]
        profile = PUBLISH.PROFILES["release"]
        commit_hash = "e" * 40

        with tempfile.TemporaryDirectory() as temporary_directory:
            output_root = Path(temporary_directory)
            package_dir = output_root / "release" / "packages"
            package_dir.mkdir(parents=True)
            zip_path = package_dir / f"{app.name}_5.zip"
            zip_path.write_bytes(b"zip")
            package = PUBLISH.AppPackage(
                app, profile, 5, zip_path, profile.build_source, commit_hash
            )
            factory_path = output_root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            factory_path.write_bytes(FACTORY_BYTES)
            installer_path = package_dir / PUBLISH.installer_asset_name(app.name, 5)
            arguments = SimpleNamespace(
                app_name=app.name,
                profile="release",
                output_root=str(output_root),
                installer_factory=str(factory_path),
                app_version="5",
                repo="owner/repository",
                force_rebuild=False,
                reuse_latest=False,
            )
            commands, run = fake_installer_run()

            with (
                mock.patch.object(
                    PUBLISH, "try_resolve_git_commit", return_value=commit_hash
                ),
                mock.patch.object(
                    PUBLISH, "build_app", return_value=package
                ) as build_app,
                mock.patch.object(
                    PUBLISH, "build_installer_factory"
                ) as build_installer_factory,
                mock.patch.object(PUBLISH, "run", side_effect=run),
            ):
                self.assertEqual(0, PUBLISH.build_app_profile(arguments))

            manifest = json.loads(
                (package_dir / f"app-release-{app.name}.json").read_text(
                    encoding="utf-8"
                )
            )

            build_app.assert_called_once_with(app, 5, output_root, profile, commit_hash)
            build_installer_factory.assert_not_called()
            self.assertEqual(
                [
                    [
                        str(factory_path.resolve()),
                        "--make-installer",
                        "--output",
                        str(installer_path.resolve()),
                        "--payload",
                        str(zip_path.resolve()),
                    ],
                    installer_verify_command(factory_path, installer_path),
                ],
                commands,
            )
            self.assertEqual(zip_path.name, manifest["app"]["fileName"])
            self.assertEqual(installer_path.name, manifest["app"]["installerFileName"])
            self.assertEqual(
                hashlib.sha256(STAMPED_INSTALLER_BYTES).hexdigest(),
                manifest["app"]["installerSha256"],
            )
            self.assertEqual(
                len(STAMPED_INSTALLER_BYTES), manifest["app"]["installerSize"]
            )

    def test_build_app_profile_builds_a_factory_for_a_reused_package(self) -> None:
        app = PUBLISH.APPS[0]
        profile = PUBLISH.PROFILES["release"]
        head_commit_hash = "e" * 40
        reused_commit_hash = "f" * 40

        with tempfile.TemporaryDirectory() as temporary_directory:
            output_root = Path(temporary_directory)
            package_dir = output_root / "release" / "packages"
            package_dir.mkdir(parents=True)
            zip_path = package_dir / f"{app.name}_5.zip"
            zip_path.write_bytes(b"zip")
            package = PUBLISH.AppPackage(
                app,
                profile,
                5,
                zip_path,
                "reused-TrayAppDotNET_100",
                reused_commit_hash,
            )
            factory_path = output_root / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            installer_path = package_dir / PUBLISH.installer_asset_name(app.name, 5)
            arguments = SimpleNamespace(
                app_name=app.name,
                profile="release",
                output_root=str(output_root),
                installer_factory="",
                app_version="",
                repo="owner/repository",
                force_rebuild=False,
                reuse_latest=True,
            )
            commands, run = fake_installer_run()

            def fake_build_installer_factory(*_positional_arguments) -> Path:
                factory_path.write_bytes(FACTORY_BYTES)
                return factory_path

            with (
                mock.patch.object(
                    PUBLISH, "try_resolve_git_commit", return_value=head_commit_hash
                ),
                mock.patch.object(
                    PUBLISH, "download_published_app", return_value=package
                ) as download,
                mock.patch.object(PUBLISH, "build_app") as build_app,
                mock.patch.object(
                    PUBLISH,
                    "build_installer_factory",
                    side_effect=fake_build_installer_factory,
                ) as build_installer_factory,
                mock.patch.object(PUBLISH, "run", side_effect=run),
            ):
                self.assertEqual(0, PUBLISH.build_app_profile(arguments))

            manifest = json.loads(
                (package_dir / f"app-release-{app.name}.json").read_text(
                    encoding="utf-8"
                )
            )

            download.assert_called_once_with(
                "owner/repository", output_root, profile, app
            )
            build_app.assert_not_called()
            build_installer_factory.assert_called_once_with(
                output_root, profile, head_commit_hash
            )
            self.assertEqual(
                [
                    [
                        str(factory_path.resolve()),
                        "--make-installer",
                        "--output",
                        str(installer_path.resolve()),
                        "--payload",
                        str(zip_path.resolve()),
                    ],
                    installer_verify_command(factory_path, installer_path),
                ],
                commands,
            )
            self.assertEqual("reused-TrayAppDotNET_100", manifest["app"]["source"])
            self.assertEqual(reused_commit_hash, manifest["app"]["commitHash"])
            self.assertEqual(installer_path.name, manifest["app"]["installerFileName"])

    def test_profile_manifest_from_group_carries_installer_fields(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            final_dir = Path(temporary_directory)
            aggregate_zip = final_dir / "TrayAppDotNET_200.zip"
            aggregate_zip.write_bytes(b"aggregate")
            bundle_installer_path = final_dir / "Installer_TrayAppDotNET_200.exe"
            bundle_installer_path.write_bytes(b"bundle")
            zip_path = final_dir / "BatteryTrayAppDotNET_10.zip"
            zip_path.write_bytes(b"zip")
            installer_path = final_dir / "Installer_BatteryTrayAppDotNET_10.exe"
            installer_path.write_bytes(b"installer")
            group = {
                "profile": "release",
                "displayName": "Release",
                "runtime": "win-x64",
                "apps": [
                    {
                        "appId": "BatteryTrayAppDotNET",
                        "version": 10,
                        "fileName": zip_path.name,
                        "sha256": "app-sha",
                        "size": 3,
                        "source": "built-windows-native-aot",
                        "commitHash": "b" * 40,
                        "installerFileName": installer_path.name,
                        "installerSha256": "installer-sha",
                        "installerSize": 9,
                        "zipPath": zip_path,
                        "installerPath": installer_path,
                    }
                ],
            }

            manifest = PUBLISH.profile_manifest_from_group(
                group,
                aggregate_zip,
                "aggregate-sha",
                200,
                "a" * 40,
                bundle_installer_path,
            )

        self.assertEqual(
            {
                "fileName": "Installer_TrayAppDotNET_200.exe",
                "sha256": hashlib.sha256(b"bundle").hexdigest(),
                "size": len(b"bundle"),
            },
            manifest["bundleInstaller"],
        )
        self.assertEqual(
            "Installer_BatteryTrayAppDotNET_10.exe",
            manifest["apps"][0]["installerFileName"],
        )
        self.assertEqual("installer-sha", manifest["apps"][0]["installerSha256"])
        self.assertEqual(9, manifest["apps"][0]["installerSize"])

    def test_artifact_rows_include_installer_rows_after_package_rows(self) -> None:
        manifest = {
            "profile": "release",
            "displayName": "Release",
            "version": 200,
            "aggregate": {
                "fileName": "TrayAppDotNET_200.zip",
                "sha256": "aggregate-sha",
                "size": 1,
                "source": "built-windows-native-aot",
                "commitHash": "a" * 40,
            },
            "bundleInstaller": {
                "fileName": "Installer_TrayAppDotNET_200.exe",
                "sha256": "bundle-sha",
                "size": 2,
            },
            "apps": [
                {
                    "appId": "BatteryTrayAppDotNET",
                    "version": 10,
                    "fileName": "BatteryTrayAppDotNET_10.zip",
                    "sha256": "app-sha",
                    "size": 3,
                    "source": "reused-TrayAppDotNET_100",
                    "commitHash": "b" * 40,
                    "installerFileName": "Installer_BatteryTrayAppDotNET_10.exe",
                    "installerSha256": "installer-sha",
                    "installerSize": 4,
                }
            ],
        }

        rows = PUBLISH.artifact_rows([manifest])

        self.assertEqual(
            ["aggregate", "app", "installer", "installer"],
            [row["kind"] for row in rows],
        )
        app_installer_row = rows[2]
        self.assertEqual("BatteryTrayAppDotNET", app_installer_row["appId"])
        self.assertEqual(10, app_installer_row["version"])
        self.assertEqual(
            "Installer_BatteryTrayAppDotNET_10.exe", app_installer_row["fileName"]
        )
        self.assertEqual("installer-sha", app_installer_row["sha256"])
        self.assertEqual(4, app_installer_row["size"])
        self.assertEqual("built-windows-native-aot", app_installer_row["source"])
        self.assertEqual("a" * 40, app_installer_row["commitHash"])
        bundle_installer_row = rows[3]
        self.assertEqual("TrayAppDotNET", bundle_installer_row["appId"])
        self.assertEqual(200, bundle_installer_row["version"])
        self.assertEqual(
            "Installer_TrayAppDotNET_200.exe", bundle_installer_row["fileName"]
        )
        self.assertEqual("bundle-sha", bundle_installer_row["sha256"])
        self.assertEqual(2, bundle_installer_row["size"])
        self.assertEqual("a" * 40, bundle_installer_row["commitHash"])

        with tempfile.TemporaryDirectory() as temporary_directory:
            versions_path = Path(temporary_directory) / "versions.xml"
            PUBLISH.write_versions_manifest(
                versions_path, rows, 200, "owner/repository", "TrayAppDotNET_200"
            )
            root = ET.parse(versions_path).getroot()
            artifacts = root.findall("./artifacts/artifact")
            declared_apps = [
                application.get("appId") for application in root.findall("./applications/application")
            ]

        # Only app rows declare the apps the endpoint must serve; aggregate and installer rows do not
        self.assertEqual(["BatteryTrayAppDotNET"], declared_apps)

        self.assertEqual(
            ["aggregate", "app", "installer", "installer"],
            [artifact.get("kind") for artifact in artifacts],
        )
        self.assertEqual(
            ["Installer_BatteryTrayAppDotNET_10.exe", "Installer_TrayAppDotNET_200.exe"],
            [
                artifact.get("fileName")
                for artifact in artifacts
                if artifact.get("kind") == "installer"
            ],
        )

    def test_publish_release_uploads_app_and_bundle_installers(self) -> None:
        # Deliberately reversed so the bundle payload order proves the appId sort.
        first_app = PUBLISH.APPS[1]
        second_app = PUBLISH.APPS[0]
        arguments = SimpleNamespace(
            input_root="",
            output_root="",
            installer_factory="",
            profiles="release",
            apps=f"{first_app.name},{second_app.name}",
            repo="owner/repository",
            tray_version="200",
            release_tag="",
            target="HEAD",
        )

        with tempfile.TemporaryDirectory() as temporary_directory:
            input_root = Path(temporary_directory) / "collected"
            package_root = input_root / "release"
            for app, version in ((first_app, 10), (second_app, 7)):
                write_collected_app_manifest(package_root, app, version)
            arguments.input_root = str(input_root)
            output_root = Path(temporary_directory) / "publish"
            arguments.output_root = str(output_root)
            factory_path = (
                Path(temporary_directory) / PUBLISH.INSTALLER_FACTORY_EXECUTABLE_NAME
            )
            factory_path.write_bytes(FACTORY_BYTES)
            arguments.installer_factory = str(factory_path)
            final_dir = input_root / "_release"
            bundle_installer_path = final_dir / "Installer_TrayAppDotNET_200.exe"

            def fake_build_bundle_installer(*_positional_arguments) -> Path:
                bundle_installer_path.write_bytes(b"bundle")
                return bundle_installer_path

            with (
                mock.patch.object(PUBLISH, "latest_release", return_value=None),
                mock.patch.object(
                    PUBLISH, "try_resolve_git_commit", return_value="a" * 40
                ),
                mock.patch.object(
                    PUBLISH, "latest_reachable_release_tag", return_value=""
                ),
                mock.patch.object(PUBLISH, "commits_since_release", return_value=[]),
                mock.patch.object(PUBLISH, "published_releases", return_value=[]),
                mock.patch.object(
                    PUBLISH, "pull_requests_for_commits", return_value=[]
                ),
                mock.patch.object(
                    PUBLISH,
                    "build_bundle_installer",
                    side_effect=fake_build_bundle_installer,
                ) as build_bundle_installer,
                mock.patch.object(
                    PUBLISH, "build_installer_factory"
                ) as build_installer_factory,
                mock.patch.object(PUBLISH, "ensure_release"),
                mock.patch.object(
                    PUBLISH, "prune_release_assets"
                ) as prune_release_assets,
                mock.patch.object(PUBLISH, "run") as run,
            ):
                self.assertEqual(0, PUBLISH.publish_release(arguments))

            artifacts = (
                ET.parse(final_dir / "versions.xml")
                .getroot()
                .findall("./artifacts/artifact")
            )

        build_installer_factory.assert_not_called()
        build_bundle_installer.assert_called_once_with(
            factory_path,
            [
                package_root / f"{second_app.name}_7.zip",
                package_root / f"{first_app.name}_10.zip",
            ],
            final_dir,
            200,
        )
        keep_names = prune_release_assets.call_args.args[2]
        self.assertIn("Installer_TrayAppDotNET_200.exe", keep_names)
        self.assertIn(f"Installer_{first_app.name}_10.exe", keep_names)
        self.assertIn(f"Installer_{second_app.name}_7.exe", keep_names)
        upload_command = run.call_args.args[0]
        self.assertEqual(
            ["gh", "release", "upload", "TrayAppDotNET_200"], upload_command[:4]
        )
        self.assertIn(str(bundle_installer_path), upload_command)
        self.assertIn(
            str(package_root / f"Installer_{first_app.name}_10.exe"), upload_command
        )
        self.assertIn(
            str(package_root / f"Installer_{second_app.name}_7.exe"), upload_command
        )
        # Each app installer carries its own package version; the suite one carries the tray version
        self.assertEqual(
            [
                "Installer_BatteryTrayAppDotNET_7.exe",
                "Installer_BrightnessTrayAppDotNET_10.exe",
                "Installer_TrayAppDotNET_200.exe",
            ],
            [
                artifact.get("fileName")
                for artifact in artifacts
                if artifact.get("kind") == "installer"
            ],
        )

    def test_native_aot_publish_requires_native_dlls_in_the_referenced_version(self) -> None:
        app = PUBLISH.APPS[0]
        profile = PUBLISH.PROFILES["release"]

        with tempfile.TemporaryDirectory() as temporary_directory:
            publish_dir = Path(temporary_directory)
            native_dir = write_fake_native_aot_publish(publish_dir, app)
            PUBLISH.validate_publish_dir(app, publish_dir, profile)

            (native_dir / "libSkiaSharp.dll").rename(publish_dir / "libSkiaSharp.dll")
            with self.assertRaisesRegex(SystemExit, r"libSkiaSharp\.dll") as context:
                PUBLISH.validate_publish_dir(app, publish_dir, profile)

        self.assertNotIn("libHarfBuzzSharp.dll", str(context.exception))
        self.assertNotIn("av_libglesv2.dll", str(context.exception))

    def test_publish_requires_one_marker_matching_the_version_directory(self) -> None:
        app = PUBLISH.APPS[0]
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            native_dir = write_fake_native_aot_publish(root, app, "1.2")
            reference = native_dir / f"{app.name}.ref"
            extra_marker = root / f"{app.name}.avalonia.version"
            extra_marker.write_bytes(b"1.2\n")
            with self.assertRaisesRegex(SystemExit, "exactly one Avalonia version marker"):
                PUBLISH.validate_publish_dir(app, root, PUBLISH.PROFILES["release"])
            extra_marker.unlink()
            reference.write_bytes(b"1.3\n")
            with self.assertRaisesRegex(SystemExit, "expected SharedLibs/Avalonia/1.3/"):
                PUBLISH.validate_publish_dir(app, root, PUBLISH.PROFILES["release"])
            reference.unlink()
            with self.assertRaisesRegex(SystemExit, "exactly one Avalonia version marker"):
                PUBLISH.validate_publish_dir(app, root, PUBLISH.PROFILES["release"])

    def test_single_app_zip_keeps_flat_dlls_for_old_updaters_without_changing_publish(self) -> None:
        app = PUBLISH.app_by_name("FanControlTrayAppDotNET")
        version = "1.2-rc.1+build-skia.3-harfbuzz.4"
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            with ZipFile(package_native_app(root, app, version)) as archive:
                self.assertEqual(f"{version}\r\n".encode("ascii"), archive.read(f"{app.name}.avalonia.version"))
                self.assertFalse(any(name.startswith("SharedLibs/") for name in archive.namelist()))
                for name in PUBLISH.shared_native_dll_names():
                    self.assertEqual(f"{name} {version}".encode("ascii"), archive.read(name))
                self.assertEqual(b"optional", archive.read("libMonoPosixHelper.dll"))
                self.assertEqual(b"fan", archive.read("LibreHardwareMonitorLib.dll"))
            native_dir = root / app.name / "SharedLibs" / "Avalonia" / version
            self.assertTrue((native_dir / f"{app.name}.ref").is_file())
            self.assertFalse((root / app.name / "libSkiaSharp.dll").exists())

    def test_aggregate_groups_native_dlls_by_version_and_preserves_legacy_apps(self) -> None:
        apps = [
            (PUBLISH.app_by_name("BatteryTrayAppDotNET"), "1.0"),
            (PUBLISH.app_by_name("FanControlTrayAppDotNET"), "1.0"),
            (PUBLISH.app_by_name("NetworkTrayAppDotNET"), "2.0"),
        ]
        legacy = "VolumeTrayAppDotNET"
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            app_zips = [(app.name, package_native_app(root, app, version)) for app, version in apps]
            legacy_zip = root / f"{legacy}.zip"
            with ZipFile(legacy_zip, "w") as archive:
                archive.writestr(f"{legacy}.exe", b"legacy")
                archive.writestr("libSkiaSharp.dll", b"legacy dll")
            aggregate_zip = root / "aggregate.zip"
            PUBLISH.create_flat_aggregate([*app_zips, (legacy, legacy_zip)], aggregate_zip)

            with ZipFile(aggregate_zip) as archive:
                names = archive.namelist()
                for app, version in apps:
                    prefix = f"SharedLibs/Avalonia/{version}/"
                    self.assertEqual(f"{version}\r\n".encode("ascii"), archive.read(f"{prefix}{app.name}.ref"))
                    self.assertNotIn(f"{app.name}.avalonia.version", names)
                    for name in PUBLISH.shared_native_dll_names():
                        self.assertEqual(1, names.count(prefix + name))
                        self.assertEqual(f"{name} {version}".encode("ascii"), archive.read(prefix + name))
                self.assertEqual(b"optional", archive.read("SharedLibs/Avalonia/1.0/libMonoPosixHelper.dll"))
                self.assertNotIn("libMonoPosixHelper.dll", names)
                self.assertEqual(b"fan", archive.read("LibreHardwareMonitorLib.dll"))
                self.assertEqual(b"legacy dll", archive.read("libSkiaSharp.dll"))
                self.assertFalse(any(name.endswith(f"/{legacy}.ref") for name in names))

    def test_aggregate_refuses_different_binaries_for_the_same_version(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            app_zips = []
            for app in PUBLISH.APPS[:2]:
                path = root / f"{app.name}.zip"
                with ZipFile(path, "w") as archive:
                    archive.writestr(f"{app.name}.avalonia.version", b"1.2\n")
                    for name in PUBLISH.shared_native_dll_names():
                        archive.writestr(name, app.name if name == "libSkiaSharp.dll" else "common")
                app_zips.append((app.name, path))
            with self.assertRaisesRegex(SystemExit, "collision for SharedLibs/Avalonia/1.2/libSkiaSharp.dll"):
                PUBLISH.create_flat_aggregate(app_zips, root / "aggregate.zip")

    def test_aggregate_rejects_unsafe_versions_and_missing_dlls_in_marked_zips(self) -> None:
        app = PUBLISH.APPS[0]
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            path = root / f"{app.name}.zip"
            for version in ("../1", "1/2", "1\\2", "1.", "v1", "１２", "1\n2", "1.2"):
                with ZipFile(path, "w") as archive:
                    archive.writestr(f"{app.name}.avalonia.version", f"{version}\n")
                error = "libSkiaSharp.dll" if version == "1.2" else "Invalid Avalonia version"
                with self.subTest(version=version), self.assertRaisesRegex(SystemExit, error):
                    PUBLISH.create_flat_aggregate([(app.name, path)], root / "aggregate.zip")

    def test_app_install_script_is_generated_for_the_app_exe(self) -> None:
        for app in PUBLISH.APPS:
            script = PUBLISH.app_install_script(app.name).decode("ascii")

            with self.subTest(app=app.name):
                self.assertIn(f'set "APP={app.name}.exe"', script)
                self.assertNotIn(PUBLISH.APP_INSTALL_SCRIPT_EXE_PLACEHOLDER, script)
                self.assertIn("--installlocal", script)
                self.assertIn("--installsystem", script)
                self.assertNotIn("shortcut", script)
                self.assertIn("exit /b 2", script)
                self.assertTrue(script.startswith("@echo off\r\n"))
                self.assertNotIn("\r\r", script)

    def test_install_scripts_compare_the_captured_errorlevel(self) -> None:
        scripts = {
            "install.bat": PUBLISH.app_install_script(PUBLISH.APPS[0].name).decode("ascii"),
            "install-all.bat": PUBLISH.install_all_script([PUBLISH.APPS[0].name]).decode("ascii"),
        }
        for name, script in scripts.items():
            with self.subTest(script=name):
                self.assertNotIn("if errorlevel", script.lower())
                self.assertIn('set "INSTALL_EXIT_CODE=%ERRORLEVEL%"', script)
                self.assertIn('if not "%INSTALL_EXIT_CODE%"=="0" (', script)

    def test_app_zip_root_carries_the_generated_install_script(self) -> None:
        app = PUBLISH.APPS[0]
        with tempfile.TemporaryDirectory() as temporary_directory:
            source_dir = Path(temporary_directory) / "publish"
            source_dir.mkdir()
            (source_dir / f"{app.name}.exe").write_bytes(b"exe")
            zip_path = PUBLISH.zip_directory(
                source_dir,
                Path(temporary_directory) / "app.zip",
                extra_entries=PUBLISH.app_install_entries(app.name),
            )

            with ZipFile(zip_path) as archive:
                self.assertEqual(
                    PUBLISH.app_install_script(app.name),
                    archive.read("install.bat"),
                )

    def test_aggregate_carries_per_app_install_scripts_but_not_app_roots(self) -> None:
        apps = PUBLISH.APPS[:2]
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            app_zips = []
            for app in apps:
                app_zip = root / f"{app.name}.zip"
                with ZipFile(app_zip, "w") as archive:
                    archive.writestr("install.bat", PUBLISH.app_install_script(app.name))
                    archive.writestr(f"{app.name}.exe", b"exe")
                    archive.writestr("libSkiaSharp.dll", b"shared")
                app_zips.append((app.name, app_zip))
            aggregate_zip = root / "aggregate.zip"

            PUBLISH.create_flat_aggregate(app_zips, aggregate_zip)

            with ZipFile(aggregate_zip) as archive:
                names = archive.namelist()
                install_all = archive.read("install-all.bat")
                for app in apps:
                    self.assertEqual(
                        PUBLISH.app_install_script(app.name),
                        archive.read(f"install-{app.name}.bat"),
                    )
        self.assertNotIn("install.bat", names)
        self.assertEqual(
            PUBLISH.install_all_script([app.name for app in apps]),
            install_all,
        )
        self.assertEqual(1, names.count("libSkiaSharp.dll"))

    def test_aggregate_takes_legal_files_from_the_release_commit_not_carried_forward_packages(self) -> None:
        apps = PUBLISH.APPS[:2]
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            app_zips = []
            for index, app in enumerate(apps):
                app_zip = root / f"{app.name}.zip"
                with ZipFile(app_zip, "w") as archive:
                    archive.writestr(f"{app.name}.exe", b"exe")
                    archive.writestr("libSkiaSharp.dll", b"shared")
                    # A package carried forward from an older release has older legal files
                    archive.writestr("NOTICE", f"notice {index}".encode())
                    archive.writestr(".notices/dotnet-runtime-MIT.txt", f"license {index}".encode())
                app_zips.append((app.name, app_zip))
            aggregate_zip = root / "aggregate.zip"

            PUBLISH.create_flat_aggregate(app_zips, aggregate_zip)

            with ZipFile(aggregate_zip) as archive:
                self.assertEqual((PUBLISH.REPO_ROOT / "NOTICE").read_bytes(), archive.read("NOTICE"))
                self.assertEqual((PUBLISH.REPO_ROOT / "LICENSE").read_bytes(), archive.read("LICENSE.txt"))
                for name in PUBLISH.third_party_notice_archive_files(apps[1].name):
                    self.assertIn(name, archive.namelist())

    def test_aggregate_still_refuses_differing_shared_binaries(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            root = Path(temporary_directory)
            app_zips = []
            for index, app in enumerate(PUBLISH.APPS[:2]):
                app_zip = root / f"{app.name}.zip"
                with ZipFile(app_zip, "w") as archive:
                    archive.writestr("libSkiaSharp.dll", f"build {index}".encode())
                app_zips.append((app.name, app_zip))

            with self.assertRaisesRegex(SystemExit, "collision for libSkiaSharp.dll"):
                PUBLISH.create_flat_aggregate(app_zips, root / "aggregate.zip")

    def test_install_all_script_installs_exactly_the_given_apps(self) -> None:
        script = PUBLISH.install_all_script(["FirstTrayAppDotNET", "SecondTrayAppDotNET"]).decode("ascii")

        self.assertEqual(
            ['call :InstallApp "FirstTrayAppDotNET.exe"', 'call :InstallApp "SecondTrayAppDotNET.exe"'],
            [line for line in script.split("\r\n") if line.startswith("call :InstallApp")],
        )
        self.assertNotIn(PUBLISH.INSTALL_ALL_APP_CALLS_PLACEHOLDER, script)
        self.assertTrue(script.startswith("@echo off\r\n"))
        self.assertNotIn("\r\r", script)

    def test_app_catalog_json_matches_the_msbuild_app_items(self) -> None:
        props = ET.parse(PUBLISH.REPO_ROOT / "TrayAppDotNET.Apps.props").getroot()
        items = [
            PUBLISH.App(
                name=item.get("Include"),
                slug=item.get("Slug"),
                display_name=item.get("DisplayName"),
                first_release=int(item.get("FirstRelease")),
                checkout_submodules=item.get("CheckoutSubmodules") == "true",
                requires_msvc=item.get("RequiresMsvc") == "true",
            )
            for item in props.iter("TrayAppDotNETApp")
        ]

        # apps.json is generated from the MSBuild items when TrayAppDotNETCommon builds
        self.assertEqual(items, PUBLISH.load_app_catalog())
        for app in items:
            with self.subTest(app=app.name):
                self.assertTrue((PUBLISH.REPO_ROOT / app.project).is_file())
                self.assertTrue((PUBLISH.REPO_ROOT / ".github" / "workflows" / f"{app.slug}-debug.yml").is_file())

    def test_app_catalog_rejects_duplicate_names(self) -> None:
        entry = {
            "name": "FirstTrayAppDotNET",
            "displayName": "First",
            "slug": "first",
            "firstRelease": 100,
            "checkoutSubmodules": False,
            "requiresMsvc": False,
        }
        with tempfile.TemporaryDirectory() as temporary_directory:
            catalog_path = Path(temporary_directory) / "apps.json"
            catalog_path.write_text(json.dumps({"apps": [entry, entry]}), encoding="utf-8")
            with self.assertRaisesRegex(SystemExit, "each name and slug once"):
                PUBLISH.load_app_catalog(catalog_path)

    def test_describe_app_writes_the_catalog_settings_for_ci(self) -> None:
        app = PUBLISH.App("FirstTrayAppDotNET", "first", "First", checkout_submodules=True)
        outputs: dict[str, str] = {}
        with (
            mock.patch.object(PUBLISH, "APPS", [app]),
            mock.patch.object(
                PUBLISH,
                "set_github_output",
                side_effect=lambda name, value: outputs.__setitem__(name, value),
            ),
        ):
            self.assertEqual(0, PUBLISH.describe_app(SimpleNamespace(app_name=" FirstTrayAppDotNET ")))
            with self.assertRaisesRegex(SystemExit, "Unknown app name"):
                PUBLISH.describe_app(SimpleNamespace(app_name="OtherTrayAppDotNET"))

        self.assertEqual(
            {
                "name": "FirstTrayAppDotNET",
                "slug": "first",
                "display_name": "First",
                "checkout_submodules": "true",
                "requires_msvc": "false",
            },
            outputs,
        )

    def test_ci_prunes_the_native_aot_sidecars_the_shared_publish_target_prunes(self) -> None:
        files, directories = PUBLISH.native_aot_prune_lists()
        self.assertIn("Dia2Lib.dll", files)
        self.assertIn("win-x64", directories)

        with tempfile.TemporaryDirectory() as temporary_directory:
            publish_dir = Path(temporary_directory)
            for name in files:
                (publish_dir / name).write_bytes(b"sidecar")
            for name in directories:
                (publish_dir / name).mkdir()
                (publish_dir / name / "native.dll").write_bytes(b"sidecar")
            (publish_dir / "App.exe").write_bytes(b"exe")

            PUBLISH.remove_native_aot_sidecars(publish_dir)

            self.assertEqual(["App.exe"], [path.name for path in publish_dir.iterdir()])

    def test_zip_collision_with_different_content_fails(self) -> None:
        for name in ("libSkiaSharp.dll", "App.exe", "LICENSE.txt"):
            with self.subTest(name=name), tempfile.TemporaryDirectory() as temporary_directory:
                with ZipFile(Path(temporary_directory) / "out.zip", "w") as archive:
                    seen: dict[str, str] = {}
                    PUBLISH.write_unique_zip_entry(archive, seen, name, b"first")
                    PUBLISH.write_unique_zip_entry(archive, seen, name, b"first")
                    with self.assertRaisesRegex(SystemExit, "collision"):
                        PUBLISH.write_unique_zip_entry(archive, seen, name, b"second")

    def test_release_tag_must_match_the_endpoint_rule(self) -> None:
        for tag, version in (("TrayAppDotNET_100", 100), ("TrayAppDotNET_250", 250)):
            with self.subTest(tag=tag):
                self.assertEqual(tag, PUBLISH.validate_release_tag(tag, version))
        for tag in ("TrayAppDotNET_99", "v200", "TrayAppDotNET_200-rc", "trayappdotnet_200", ""):
            with self.subTest(tag=tag), self.assertRaisesRegex(SystemExit, "Invalid release tag"):
                PUBLISH.validate_release_tag(tag, 200)
        # The endpoint refuses a release whose tag names another version than versions@version
        with self.assertRaisesRegex(SystemExit, "requires TrayAppDotNET_201"):
            PUBLISH.validate_release_tag("TrayAppDotNET_250", 201)

    def test_publish_release_rejects_a_tag_for_another_version_before_building(self) -> None:
        arguments = SimpleNamespace(
            input_root="",
            output_root="",
            installer_factory="",
            profiles="release",
            apps=PUBLISH.APPS[0].name,
            repo="owner/repository",
            tray_version="201",
            release_tag="TrayAppDotNET_250",
            target="HEAD",
        )
        with tempfile.TemporaryDirectory() as temporary_directory:
            input_root = Path(temporary_directory) / "collected"
            write_collected_app_manifest(input_root / "release", PUBLISH.APPS[0], 10)
            arguments.input_root = str(input_root)
            with (
                mock.patch.object(PUBLISH, "latest_release", return_value=None),
                mock.patch.object(PUBLISH, "create_flat_aggregate") as create_flat_aggregate,
                self.assertRaisesRegex(SystemExit, "requires TrayAppDotNET_201"),
            ):
                PUBLISH.publish_release(arguments)

        create_flat_aggregate.assert_not_called()

    def test_publish_release_rejects_an_invalid_release_tag_before_building(self) -> None:
        arguments = SimpleNamespace(
            input_root="",
            output_root="",
            installer_factory="",
            profiles="release",
            apps=PUBLISH.APPS[0].name,
            repo="owner/repository",
            tray_version="200",
            release_tag="release-200",
            target="HEAD",
        )
        with tempfile.TemporaryDirectory() as temporary_directory:
            input_root = Path(temporary_directory) / "collected"
            write_collected_app_manifest(input_root / "release", PUBLISH.APPS[0], 10)
            arguments.input_root = str(input_root)
            with (
                mock.patch.object(PUBLISH, "latest_release", return_value=None),
                mock.patch.object(PUBLISH, "create_flat_aggregate") as create_flat_aggregate,
                self.assertRaisesRegex(SystemExit, "Invalid release tag 'release-200'"),
            ):
                PUBLISH.publish_release(arguments)

        create_flat_aggregate.assert_not_called()

    def test_carried_forward_asset_without_digest_fails(self) -> None:
        app = PUBLISH.APPS[0]
        profile = PUBLISH.PROFILES["release"]
        asset = PUBLISH.PublishedAppAsset(
            release_tag="TrayAppDotNET_200",
            version=7,
            file_name=f"{app.name}_7.zip",
            digest="",
        )

        def fake_download(cmd: list[str], **_keyword_arguments) -> SimpleNamespace:
            output = command_output_path(cmd)
            with ZipFile(output, "w") as archive:
                for legal_name in (
                    *PUBLISH.REQUIRED_LEGAL_ARCHIVE_FILES,
                    *PUBLISH.SHARED_THIRD_PARTY_LICENSE_ARCHIVE_FILES,
                ):
                    archive.writestr(legal_name, b"legal")
            return SimpleNamespace(returncode=0, stdout="", stderr="")

        with (
            tempfile.TemporaryDirectory() as temporary_directory,
            mock.patch.object(PUBLISH, "published_releases", return_value=[]),
            mock.patch.object(PUBLISH, "latest_published_app_asset", return_value=asset),
            mock.patch.object(PUBLISH, "run", side_effect=fake_download),
            self.assertRaisesRegex(SystemExit, "no GitHub sha256 digest"),
        ):
            PUBLISH.download_published_app("owner/repository", Path(temporary_directory), profile, app)

    def test_shared_native_dll_names_come_from_the_install_contract(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            contract = Path(temporary_directory) / "InstallContract.cs"
            contract.write_text(
                "public static class InstallContract\n{\n"
                "    public static readonly string[] SharedNativeDllNames =\n    {\n"
                '        "a.dll",\n        "b.dll",\n    };\n}\n',
                encoding="utf-8",
            )
            self.assertEqual(("a.dll", "b.dll"), PUBLISH.shared_native_dll_names(contract))

            contract.write_text("SharedNativeDllNames = { };", encoding="utf-8")
            with self.assertRaisesRegex(SystemExit, "empty SharedNativeDllNames"):
                PUBLISH.shared_native_dll_names(contract)

            contract.write_text("public static class InstallContract { }", encoding="utf-8")
            with self.assertRaisesRegex(SystemExit, "does not define SharedNativeDllNames"):
                PUBLISH.shared_native_dll_names(contract)

            with self.assertRaisesRegex(SystemExit, "Missing install contract"):
                PUBLISH.shared_native_dll_names(Path(temporary_directory) / "missing.cs")

    def test_repository_install_contract_lists_the_shared_native_dlls(self) -> None:
        self.assertEqual(
            ("av_libglesv2.dll", "libHarfBuzzSharp.dll", "libSkiaSharp.dll"),
            PUBLISH.shared_native_dll_names(),
        )

    def test_dead_staging_phases_are_gone(self) -> None:
        with (
            mock.patch.object(sys, "argv", ["publish.py", "--phase", "build-profile"]),
            mock.patch("sys.stderr"),
            self.assertRaises(SystemExit),
        ):
            PUBLISH.parse_args()

if __name__ == "__main__":
    unittest.main()
