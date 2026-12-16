using System.Runtime.ExceptionServices;
using TrayAppDotNETCommon.Contracts;
using TrayAppDotNETCommon.Interop;
using TrayAppDotNETCommon.Models;
using TrayAppDotNETCommon.Services.Install;
using TrayAppDotNETCommon.Utils;
using Xunit;

namespace TrayAppDotNETCommon.Tests;

public sealed class InstallationServiceTests
{
    private const string SharedFileName = "shared.dll";
    private const string SharedDirectoryName = ".notices";

    [Fact]
    public void InstallOptionsLeaveBothShortcutsAsTheyAreByDefault()
    {
        TrayAppDotNETInstallOptions installOptions = new();

        Assert.Null(installOptions.CreateDesktopShortcut);
        Assert.Null(installOptions.CreateStartMenuShortcut);
    }

    [Fact]
    public void DefaultPayloadsInstallLegalMaterials()
    {
        TrayAppDotNETInstallPayload[] payloads =
        [
            TrayAppDotNETInstallPayload.ManagedApp("TestTrayAppDotNET"),
            TrayAppDotNETInstallPayload.NativeAOTApp("TestTrayAppDotNET")
        ];

        foreach (TrayAppDotNETInstallPayload payload in payloads)
        {
            string[] requiredFileNames = payload.RequiredFiles.Select(file => file.Name).ToArray();
            string[] requiredDirectoryNames = payload.RequiredDirectories.Select(directory => directory.Name).ToArray();

            Assert.Contains("LICENSE.txt", requiredFileNames);
            Assert.Contains("NOTICE", requiredFileNames);
            Assert.Contains(".notices", requiredDirectoryNames);
        }
    }

    [Fact]
    public void LayoutPlacesLocalInstallsInTheAppsFolderBesideTheSettingsDirectories()
    {
        string localAppDataRoot = Path.Combine(Path.GetTempPath(), path2: "TrayAppDotNET");

        TrayAppDotNETInstallLayout layout = TrayAppDotNETInstallLayout.Create(
            applicationName: "TestTrayAppDotNET",
            sharedRootFolderName: "TrayAppDotNET",
            localAppDataRoot);

        Assert.Equal(Path.Combine(localAppDataRoot, path2: "apps"), layout.LocalAppDataInstallDirectory);
        Assert.Equal(
            Path.Combine(localAppDataRoot, path2: "apps", path3: "TestTrayAppDotNET.exe"),
            layout.LocalAppDataInstallExecutable);
        // Other user profiles are probed through this relative path, so it must carry the same folder
        Assert.Equal(
            Path.Combine("AppData", "Local", "TrayAppDotNET", "apps", "TestTrayAppDotNET.exe"),
            layout.LocalAppDataExecutableProfileRelativePath);
        // The system scope keeps its flat directory; only LocalAppData is shared with settings
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), path2: "TrayAppDotNET"),
            layout.ProgramFilesInstallDirectory);
    }

    [Fact]
    public void ElevatedInstallArgumentsCarryExplicitInstallChoices()
    {
        TrayAppDotNETInstallOptions installOptions = new(
            CreateDesktopShortcut: true,
            CreateStartMenuShortcut: false,
            RunAsAdministrator: false);

        string arguments = TrayAppDotNETInstallationService.BuildElevatedInstallArguments(
            sourceExecutable: @"C:\staging folder\TestTrayAppDotNET.exe",
            buildNumber: 42,
            installOptions);

        Assert.Equal(
            "--install-system --source \"C:\\staging folder\\TestTrayAppDotNET.exe\" --build 42 "
            + "--desktop-shortcut true --start-menu-shortcut false --run-as-administrator false",
            arguments);
    }

    [Fact]
    public void ElevatedInstallArgumentsAppendProgressPipeOnlyWhenRequested()
    {
        string withoutPipe = TrayAppDotNETInstallationService.BuildElevatedInstallArguments(
            sourceExecutable: @"C:\staging\TestTrayAppDotNET.exe",
            buildNumber: 7,
            installOptions: null);
        string withPipe = TrayAppDotNETInstallationService.BuildElevatedInstallArguments(
            sourceExecutable: @"C:\staging\TestTrayAppDotNET.exe",
            buildNumber: 7,
            installOptions: null,
            progressPipeName: "TrayAppDotNET.Progress.Test.1.abc");

        Assert.Equal("--install-system --source \"C:\\staging\\TestTrayAppDotNET.exe\" --build 7", withoutPipe);
        Assert.Equal(withoutPipe + " --progress-pipe TrayAppDotNET.Progress.Test.1.abc", withPipe);
    }

    [Fact]
    public void AnInstallWithoutShortcutChoicesKeepsTheDesktopShortcutAndSyncsTheStartMenu()
    {
        using InstallationFixture fixture = new();
        File.WriteAllText(fixture.LocalDesktopShortcutPath, contents: "existing shortcut");

        TrayAppDotNETInstallResult result = fixture.Service.ApplyInstallOptions(
            InstallScope.LocalAppData,
            allUsers: false,
            new TrayAppDotNETInstallOptions(),
            scopeWasInstalled: false);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(File.Exists(fixture.LocalDesktopShortcutPath));
        Assert.True(fixture.LastStartMenuSync.HasValue);
        Assert.Null(fixture.LastStartMenuSync.Value.Scope);
        Assert.False(fixture.LastStartMenuSync.Value.AllUsers);
    }

    [Fact]
    public void ReinstallingWithoutAStartMenuChoiceDoesNotRestoreEntriesTheUserRemoved()
    {
        using InstallationFixture fixture = new();

        // The fixture's app name has no Start Menu entry, as after the user removed it from an installed copy
        TrayAppDotNETInstallResult result = fixture.Service.ApplyInstallOptions(
            InstallScope.LocalAppData,
            allUsers: false,
            installOptions: null,
            scopeWasInstalled: true);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(InstallScope.LocalAppData, fixture.LastStartMenuSync?.Scope);
    }

    [Fact]
    public void ExplicitOptionsRemoveUnselectedShellEntries()
    {
        using InstallationFixture fixture = new();
        File.WriteAllText(fixture.LocalDesktopShortcutPath, contents: "existing shortcut");
        TrayAppDotNETInstallOptions installOptions = new(
            CreateDesktopShortcut: false,
            CreateStartMenuShortcut: false);

        TrayAppDotNETInstallResult result = fixture.Service.ApplyInstallOptions(
            InstallScope.LocalAppData,
            allUsers: false,
            installOptions,
            scopeWasInstalled: true);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(File.Exists(fixture.LocalDesktopShortcutPath));
        Assert.True(fixture.LastStartMenuSync.HasValue);
        Assert.Equal(InstallScope.LocalAppData, fixture.LastStartMenuSync.Value.Scope);
        Assert.False(fixture.LastStartMenuSync.Value.AllUsers);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASystemInstallAppliesAnExplicitRunAsAdministratorChoice(bool runAsAdministrator)
    {
        using InstallationFixture fixture = new();

        TrayAppDotNETInstallResult result = fixture.Service.ApplyInstallOptions(
            InstallScope.ProgramFiles,
            allUsers: true,
            new TrayAppDotNETInstallOptions(RunAsAdministrator: runAsAdministrator),
            scopeWasInstalled: false);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([runAsAdministrator], fixture.RunAsAdministratorChanges);
    }

    [Fact]
    public void RunAsAdministratorIsLeftAloneWithoutAChoiceOrOutsideTheSystemScope()
    {
        using InstallationFixture fixture = new();

        fixture.Service.ApplyInstallOptions(
            InstallScope.ProgramFiles,
            allUsers: true,
            new TrayAppDotNETInstallOptions(),
            scopeWasInstalled: true);
        // A per-user copy is writable by any program the user runs, so it must never start elevated without a prompt
        fixture.Service.ApplyInstallOptions(
            InstallScope.LocalAppData,
            allUsers: false,
            new TrayAppDotNETInstallOptions(RunAsAdministrator: true),
            scopeWasInstalled: false);

        Assert.Empty(fixture.RunAsAdministratorChanges);
    }

    [Fact]
    public void ASystemInstallAlwaysTurnsOnARequiredRunAsAdministrator()
    {
        using InstallationFixture fixture = new(runAsAdministratorRequired: true);

        fixture.Service.ApplyInstallOptions(
            InstallScope.ProgramFiles,
            allUsers: true,
            new TrayAppDotNETInstallOptions(),
            scopeWasInstalled: true);
        fixture.Service.ApplyInstallOptions(
            InstallScope.ProgramFiles,
            allUsers: true,
            new TrayAppDotNETInstallOptions(RunAsAdministrator: false),
            scopeWasInstalled: true);
        // Still never for a per-user copy
        fixture.Service.ApplyInstallOptions(
            InstallScope.LocalAppData,
            allUsers: false,
            new TrayAppDotNETInstallOptions(),
            scopeWasInstalled: false);

        Assert.Equal([true, true], fixture.RunAsAdministratorChanges);
    }

    [Fact]
    public void AFailedRunAsAdministratorChangeFailsTheInstallAfterTheFilesAreIn()
    {
        using InstallationFixture fixture = new(runAsAdministratorSucceeds: false);

        TrayAppDotNETInstallResult result = fixture.Service.ApplyInstallOptions(
            InstallScope.ProgramFiles,
            allUsers: true,
            new TrayAppDotNETInstallOptions(RunAsAdministrator: true),
            scopeWasInstalled: false);

        Assert.False(result.Success);
        Assert.Contains("Always run as administrator", result.ErrorMessage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"D:\Profiles\José & Co\100%\settings")]
    public void UninstallHelperArgumentsForwardTheSettingsFolderOverride(string? settingsDirectory)
    {
        List<string> arguments = TrayAppDotNETInstallationService.BuildHelperArguments(
            InstallScope.ProgramFiles,
            deleteSettings: true,
            settingsDirectory,
            progressPipeName: "TrayAppDotNET.Progress.Test");

        Assert.Equal("--uninstall-prepare", arguments[0]);
        Assert.Equal(["--scope", "system"], arguments[1..3]);
        Assert.Equal("true", arguments[arguments.IndexOf("--delete-settings") + 1]);
        Assert.Equal("TrayAppDotNET.Progress.Test", arguments[arguments.IndexOf("--progress-pipe") + 1]);
        if (settingsDirectory == null)
            Assert.DoesNotContain(TrayAppDotNETProgram.SettingsDirectoryArgument, arguments);
        else
            Assert.Equal(settingsDirectory, arguments[arguments.IndexOf(TrayAppDotNETProgram.SettingsDirectoryArgument) + 1]);
    }

    [Fact]
    public void InstallAndUninstallKeepTheVersionUsedByASiblingAndLeaveAppSpecificFilesAtTheRoot()
    {
        const string hardware = "LibreHardwareMonitorLib.dll";
        TrayAppDotNETInstallPayload payload = TrayAppDotNETInstallPayload.NativeAOTApp("TestTrayAppDotNET");
        using InstallationFixture fixture = new(payload with { RequiredFiles = [.. payload.RequiredFiles, new(hardware)] });
        string source = Path.Combine(fixture.RootDirectory, "download");
        string target = fixture.Layout.LocalAppDataInstallDirectory;
        string sourceExe = Path.Combine(source, fixture.Layout.InstalledExecutableFileName);
        Directory.CreateDirectory(Path.Combine(source, ".notices"));
        File.WriteAllText(Path.Combine(source, hardware), "hardware");
        File.WriteAllText(Path.Combine(source, "LICENSE.txt"), "license");
        File.WriteAllText(Path.Combine(source, "NOTICE"), "notice");
        string first = Install("12.1.0");
        File.WriteAllText(Path.Combine(first, "OtherTrayAppDotNET.ref"), "12.1.0");
        File.WriteAllText(Path.Combine(target, "OtherTrayAppDotNET.exe"), "other");

        using FileStream inUse = File.OpenRead(Path.Combine(first, "libSkiaSharp.dll"));
        string second = Install("12.2.0");

        Assert.False(File.Exists(Path.Combine(first, "TestTrayAppDotNET.ref")));
        Assert.Equal("12.1.0", File.ReadAllText(Path.Combine(first, "libSkiaSharp.dll")));
        Assert.Equal("12.2.0", File.ReadAllText(Path.Combine(second, "libSkiaSharp.dll")));
        Assert.Equal("hardware", File.ReadAllText(Path.Combine(target, hardware)));
        Assert.False(File.Exists(Path.Combine(second, hardware)));
        Assert.False(File.Exists(Path.Combine(target, "libSkiaSharp.dll")));

        TrayAppDotNETInstallResult result = PrepareLocalUninstall(fixture);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(Directory.Exists(second));
        Assert.True(File.Exists(Path.Combine(first, "OtherTrayAppDotNET.ref")));
        Assert.True(File.Exists(Path.Combine(target, "NOTICE")));
        Assert.False(File.Exists(Path.Combine(target, hardware)));

        string Install(string version)
        {
            File.WriteAllText(sourceExe, version);
            File.WriteAllText(Path.Combine(source, "TestTrayAppDotNET.avalonia.version"), version);
            foreach (string name in TrayAppDotNETInstallContract.SharedNativeDllNames)
                File.WriteAllText(Path.Combine(source, name), version);

            TrayAppDotNETInstallResult copy = fixture.Service.CopyInstallPayload(sourceExe, target, fixture.Layout.LocalAppDataInstallExecutable);
            Assert.True(copy.Success, copy.ErrorMessage);
            Assert.Equal(version, File.ReadAllText(fixture.Layout.LocalAppDataInstallExecutable));
            return Path.Combine(target, "SharedLibs", "Avalonia", version);
        }
    }

    [Fact]
    public void InstallFromASuiteCopiesOnlyThisAppsStackAndRemovesTheFinalLegacyCopies()
    {
        using InstallationFixture fixture = new(TrayAppDotNETInstallPayload.NativeAOTApp("TestTrayAppDotNET"));
        string source = Path.Combine(fixture.RootDirectory, "suite");
        string target = fixture.Layout.ProgramFilesInstallDirectory;
        string sourceExe = Path.Combine(source, fixture.Layout.InstalledExecutableFileName);
        Directory.CreateDirectory(Path.Combine(source, ".notices"));
        File.WriteAllText(sourceExe, "new");
        File.WriteAllText(Path.Combine(source, "LICENSE.txt"), "license");
        File.WriteAllText(Path.Combine(source, "NOTICE"), "notice");
        File.WriteAllText(fixture.Layout.ProgramFilesInstallExecutable, "legacy");
        File.WriteAllText(Path.Combine(target, "libSkiaSharp.dll"), "loose");
        string relativeRoot = Path.Combine("SharedLibs", "Avalonia");
        foreach ((string owner, string version) in new[] { ("TestTrayAppDotNET", "12.1.0"), ("OtherTrayAppDotNET", "12.2.0") })
        {
            string directory = Path.Combine(source, relativeRoot, version);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, owner + ".ref"), version);
            foreach (string name in TrayAppDotNETInstallContract.SharedNativeDllNames)
                File.WriteAllText(Path.Combine(directory, name), version);
        }

        TrayAppDotNETInstallResult result = fixture.Service.CopyInstallPayload(sourceExe, target, fixture.Layout.ProgramFilesInstallExecutable);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(File.Exists(Path.Combine(target, "libSkiaSharp.dll")));
        Assert.False(Directory.Exists(Path.Combine(target, relativeRoot, "12.2.0")));
        Assert.Equal("12.1.0", File.ReadAllText(Path.Combine(target, relativeRoot, "12.1.0", "libSkiaSharp.dll")));
    }

    [Fact]
    public void PrepareUninstallRemovesTheAppFilesAndSchedulesWhatTheHelperStillHolds()
    {
        TrayAppDotNETInstallPayload payload = new(
            [new TrayAppDotNETInstallFile("TestTrayAppDotNET.dat")],
            [],
            [new TrayAppDotNETInstallDirectory("assets", RemoveOnlyWhenInstallRootHasNoExe: false)],
            []);
        using InstallationFixture fixture = new(payload);
        string installDirectory = fixture.Layout.LocalAppDataInstallDirectory;
        File.WriteAllText(fixture.Layout.LocalAppDataInstallExecutable, "test executable");
        File.WriteAllText(Path.Combine(installDirectory, "TestTrayAppDotNET.dat"), "data");
        Directory.CreateDirectory(Path.Combine(installDirectory, "assets"));
        File.WriteAllText(UpdateFileTransaction.LockPath(installDirectory, "TestTrayAppDotNET"), string.Empty);
        // Another app in the folder keeps the shared files
        File.WriteAllText(Path.Combine(installDirectory, "OtherTrayAppDotNET.exe"), "other app");

        TrayAppDotNETInstallResult? result = null;
        RunOnStaThread(() => result = fixture.Service.PrepareUninstall(InstallScope.LocalAppData, deleteSettings: true));

        Assert.True(result!.Success, result.ErrorMessage);
        Assert.False(File.Exists(Path.Combine(installDirectory, "TestTrayAppDotNET.dat")));
        Assert.False(Directory.Exists(Path.Combine(installDirectory, "assets")));
        Assert.False(File.Exists(UpdateFileTransaction.LockPath(installDirectory, "TestTrayAppDotNET")));
        IReadOnlyList<DetachedCleanupTarget> scheduled = Assert.Single(fixture.ScheduledRemovals);
        Assert.Contains(scheduled, target => target.Path == TrayAppDotNETInstallLayout.PendingRemovalExecutablePath(fixture.Layout.LocalAppDataInstallExecutable));
        Assert.Contains(scheduled, target => target.Path == fixture.SettingsDirectory
                                             && target.Action == DetachedCleanupAction.DeleteDirectoryTree);
        Assert.Contains(scheduled, target => target.Path == installDirectory
                                             && target.Action == DetachedCleanupAction.RemoveDirectoryIfEmpty);
    }

    [Fact]
    public void DesktopShortcutReportsMissingInstalledExecutable()
    {
        using InstallationFixture fixture = new();

        TrayAppDotNETInstallResult result = fixture.Service.DesktopShortcut.SetEnabled(
            InstallScope.LocalAppData,
            enabled: true);

        Assert.False(result.Success);
        Assert.Contains(expectedSubstring: "installed executable is missing", result.ErrorMessage ?? string.Empty);
        Assert.False(File.Exists(fixture.LocalDesktopShortcutPath));
    }

    [Fact]
    public void DesktopShortcutCreatesAndRemovesLocalShortcut()
    {
        using InstallationFixture fixture = new();
        File.WriteAllText(fixture.Layout.LocalAppDataInstallExecutable, contents: "test executable");

        RunOnStaThread(() =>
        {
            TrayAppDotNETInstallResult createResult = fixture.Service.DesktopShortcut.SetEnabled(
                InstallScope.LocalAppData,
                enabled: true);

            Assert.True(createResult.Success, createResult.ErrorMessage);
            Assert.True(File.Exists(fixture.LocalDesktopShortcutPath));
            string? target = ShellLink.TryRead(fixture.LocalDesktopShortcutPath);
            Assert.Equal(
                Path.GetFullPath(fixture.Layout.LocalAppDataInstallExecutable),
                Path.GetFullPath(target ?? string.Empty),
                ignoreCase: true);

            TrayAppDotNETInstallResult removeResult = fixture.Service.DesktopShortcut.SetEnabled(
                InstallScope.LocalAppData,
                enabled: false);

            Assert.True(removeResult.Success, removeResult.ErrorMessage);
            Assert.False(File.Exists(fixture.LocalDesktopShortcutPath));
        });
    }

    [Fact]
    public void PrepareUninstallRemovesSharedFilesWhenTheAppIsTheLastOne()
    {
        using InstallationFixture fixture = new(SharedPayload());
        WriteInstalledLayout(fixture);

        TrayAppDotNETInstallResult result = PrepareLocalUninstall(fixture);

        Assert.True(result.Success, result.ErrorMessage);
        string installDirectory = fixture.Layout.LocalAppDataInstallDirectory;
        Assert.False(File.Exists(Path.Combine(installDirectory, SharedFileName)));
        Assert.False(Directory.Exists(Path.Combine(installDirectory, SharedDirectoryName)));
        // The exe waits under a name outside "*.exe" for the detached removal to delete it
        Assert.False(File.Exists(fixture.Layout.LocalAppDataInstallExecutable));
        Assert.True(File.Exists(TrayAppDotNETInstallLayout.PendingRemovalExecutablePath(fixture.Layout.LocalAppDataInstallExecutable)));
    }

    [Fact]
    public void PrepareUninstallKeepsSharedFilesWhileAnotherAppIsInstalled()
    {
        using InstallationFixture fixture = new(SharedPayload());
        WriteInstalledLayout(fixture);
        string installDirectory = fixture.Layout.LocalAppDataInstallDirectory;
        File.WriteAllText(Path.Combine(installDirectory, "OtherTrayAppDotNET.exe"), contents: "other app");

        TrayAppDotNETInstallResult result = PrepareLocalUninstall(fixture);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(installDirectory, SharedFileName)));
        Assert.True(Directory.Exists(Path.Combine(installDirectory, SharedDirectoryName)));
        Assert.True(File.Exists(TrayAppDotNETInstallLayout.PendingRemovalExecutablePath(fixture.Layout.LocalAppDataInstallExecutable)));
    }

    [Fact]
    public void ConcurrentUninstallsLeaveTheLastOneToRemoveTheSharedFiles()
    {
        using InstallationFixture first = new(SharedPayload());
        WriteInstalledLayout(first);
        string installDirectory = first.Layout.LocalAppDataInstallDirectory;
        // A second app in the same folder whose uninstall has already renamed its exe away
        string otherExecutable = Path.Combine(installDirectory, "OtherTrayAppDotNET.exe");
        File.WriteAllText(TrayAppDotNETInstallLayout.PendingRemovalExecutablePath(otherExecutable), contents: "other app");

        TrayAppDotNETInstallResult result = PrepareLocalUninstall(first);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(File.Exists(Path.Combine(installDirectory, SharedFileName)));
    }

    private static TrayAppDotNETInstallPayload SharedPayload() =>
        new(
            [new TrayAppDotNETInstallFile(SharedFileName, RemoveOnlyWhenInstallRootHasNoExe: true)],
            [],
            [new TrayAppDotNETInstallDirectory(SharedDirectoryName, RemoveOnlyWhenInstallRootHasNoExe: true)],
            []);

    private static void WriteInstalledLayout(InstallationFixture fixture)
    {
        string installDirectory = fixture.Layout.LocalAppDataInstallDirectory;
        File.WriteAllText(fixture.Layout.LocalAppDataInstallExecutable, contents: "test executable");
        File.WriteAllText(Path.Combine(installDirectory, SharedFileName), contents: "shared library");
        Directory.CreateDirectory(Path.Combine(installDirectory, SharedDirectoryName));
        File.WriteAllText(Path.Combine(installDirectory, SharedDirectoryName, "notice.txt"), contents: "notice");
    }

    private static TrayAppDotNETInstallResult PrepareLocalUninstall(InstallationFixture fixture)
    {
        TrayAppDotNETInstallResult? result = null;
        // The desktop shortcut step goes through shell COM
        RunOnStaThread(() => result = fixture.Service.PrepareUninstall(InstallScope.LocalAppData));
        return result!;
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? exception = null;
        Thread thread = new(() =>
        {
            try
            {
                action();
            }
            catch (Exception caughtException)
            {
                exception = caughtException;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception != null) ExceptionDispatchInfo.Capture(exception).Throw();
    }

    private sealed class InstallationFixture : IDisposable
    {
        public InstallationFixture(
            TrayAppDotNETInstallPayload? payload = null,
            bool runAsAdministratorSucceeds = true,
            bool runAsAdministratorRequired = false)
        {
            RootDirectory = Path.Combine(
                Path.GetTempPath(),
                path2: "TrayAppDotNET-install-service-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(RootDirectory);

            string localDirectory = Path.Combine(RootDirectory, path2: "local");
            string systemDirectory = Path.Combine(RootDirectory, path2: "system");
            Directory.CreateDirectory(localDirectory);
            Directory.CreateDirectory(systemDirectory);

            Layout = new TrayAppDotNETInstallLayout(
                ApplicationName: "TestTrayAppDotNET",
                SharedRootFolderName: "TrayAppDotNET",
                localDirectory,
                systemDirectory,
                InstalledExecutableFileName: "TestTrayAppDotNET.exe");
            LocalDesktopShortcutPath = Path.Combine(RootDirectory, path2: "local-desktop.lnk");
            string systemDesktopShortcutPath = Path.Combine(RootDirectory, path2: "system-desktop.lnk");

            SettingsDirectory = Path.Combine(RootDirectory, path2: "settings");
            TrayAppDotNETInstallIdentity identity = new(
                Layout.ApplicationName,
                Publisher: "Test Publisher",
                HelpLink: null,
                SettingsDirectory,
                Path.Combine(RootDirectory, path2: "startup.lnk"),
                LegacyRunKeyRegistryPath: @"Software\TrayAppDotNETTests",
                Log: null);
            TrayAppDotNETDesktopShortcutOptions desktopOptions = new(
                Layout.ApplicationName,
                Layout)
            {
                LocalShortcutPath = LocalDesktopShortcutPath, SystemShortcutPath = systemDesktopShortcutPath
            };
            TrayAppDotNETInstallationOptions serviceOptions = new(
                identity,
                Layout,
                payload ?? new TrayAppDotNETInstallPayload([], [], [], []),
                CurrentBuildNumber: 1,
                (scope, allUsers) => LastStartMenuSync = (scope, allUsers),
                DesktopShortcutOptions: desktopOptions)
            {
                RunAsAdministrator = new TrayAppDotNETRunAsAdministratorOption
                {
                    IsRequired = runAsAdministratorRequired,
                    Title = static () => "Title",
                    Warning = static () => "Warning",
                    SetEnabled = enable =>
                    {
                        RunAsAdministratorChanges.Add(enable);
                        return runAsAdministratorSucceeds;
                    }
                },
                // The real removal would run cmd.exe against the fixture folder after the test asserts
                ScheduleRemovalAfterExit = (targets, _) =>
                {
                    ScheduledRemovals.Add(targets);
                    return null;
                }
            };
            Service = new TrayAppDotNETInstallationService(serviceOptions);
        }

        public string RootDirectory { get; }

        public TrayAppDotNETInstallLayout Layout { get; }

        public string LocalDesktopShortcutPath { get; }

        public TrayAppDotNETInstallationService Service { get; }

        public string SettingsDirectory { get; }

        public List<IReadOnlyList<DetachedCleanupTarget>> ScheduledRemovals { get; } = [];

        public (InstallScope? Scope, bool AllUsers)? LastStartMenuSync { get; private set; }

        public List<bool> RunAsAdministratorChanges { get; } = [];

        public void Dispose()
        {
            if (Directory.Exists(RootDirectory)) Directory.Delete(RootDirectory, recursive: true);
        }
    }
}
