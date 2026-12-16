using System.IO.Compression;
using System.Text;
using TrayAppDotNETInstaller.Services;
using Xunit;

namespace TrayAppDotNETInstaller.Tests;

public sealed class InstallEngineExtractionTests : IDisposable
{
    private const string FirstApplicationName = "FirstTrayAppDotNET";
    private const string SecondApplicationName = "SecondTrayAppDotNET";
    private const string ThirdApplicationName = "ThirdTrayAppDotNET";
    private const string FanControlApp = "FanControlTrayAppDotNET";
    private const string VolumeApp = "VolumeTrayAppDotNET";
    private const string FirstLibraries = "12.2.0-skia.4.158.0-harfbuzz.15.0.0";
    private const string SecondLibraries = "12.2.1-skia.4.158.0-harfbuzz.15.0.0";
    private const int PackageVersion = 1;
    private const string SharedEntryName = "LICENSE.txt";
    private const string SharedEntryContent = "shared license";
    private static readonly TimeSpan ConcurrencyWaitTimeout = TimeSpan.FromSeconds(30);
    private static readonly IEnumerable<string> NativeLibraryNames =
        TrayAppDotNETInstallContract.SharedNativeDllNames.Concat(TrayAppDotNETInstallContract.OptionalSharedNativeDllNames);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "TrayAppDotNETInstaller.Tests",
        Guid.NewGuid().ToString("N"));

    public InstallEngineExtractionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Temp leftovers are harmless for the test outcome
        }
    }

    [Fact]
    public void ExtractArchive_SkipsTheRootInstallScriptButKeepsNestedOnes()
    {
        string zipPath = CreateZip("with-script.zip",
            ("install.bat", "batch installer"),
            ("VolumeTrayAppDotNET.exe", "app"),
            ("tools/install.bat", "nested"));
        string destination = Path.Combine(_root, "script-out");
        List<TrayAppDotNETInstallProgress> reports = [];

        int files;
        using (FileStream stream = File.OpenRead(zipPath))
        {
            files = InstallEngine.ExtractArchive(
                stream,
                destination,
                "VolumeTrayAppDotNET",
                new ProgressSlice(0, 50),
                new ListProgress(reports),
                CancellationToken.None);
        }

        Assert.Equal(2, files);
        Assert.False(File.Exists(Path.Combine(destination, "install.bat")));
        Assert.True(File.Exists(Path.Combine(destination, "VolumeTrayAppDotNET.exe")));
        // A nested script is part of the app's own layout and must survive
        Assert.Equal("nested", File.ReadAllText(Path.Combine(destination, "tools", "install.bat")));
        Assert.DoesNotContain(reports, report => report.Message.Contains(
            "install.bat",
            StringComparison.OrdinalIgnoreCase) && !report.Message.Contains(
            "tools/install.bat",
            StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ExtractArchive_WritesEntriesAndReportsProgressInsideSlice()
    {
        string zipPath = CreateZip("valid.zip",
            ("readme.txt", "hello"),
            ("sub/", null),
            ("sub/inner.txt", "inner"));
        string destination = Path.Combine(_root, "out");
        List<TrayAppDotNETInstallProgress> reports = [];
        ProgressSlice slice = new(0, 50);

        int files;
        using (FileStream stream = File.OpenRead(zipPath))
        {
            files = InstallEngine.ExtractArchive(stream, destination, "Fake", slice, new ListProgress(reports), CancellationToken.None);
        }

        Assert.Equal(2, files);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(destination, "readme.txt")));
        Assert.Equal("inner", File.ReadAllText(Path.Combine(destination, "sub", "inner.txt")));
        // One report per entry plus the completion report
        Assert.Equal(4, reports.Count);
        Assert.All(reports, report => Assert.False(report.IsFailure));
        Assert.All(reports, report => Assert.InRange(report.Percent, slice.StartPercent, slice.EndPercent));
        Assert.Equal(slice.EndPercent, reports[^1].Percent);
        for (int index = 1; index < reports.Count; index++)
            Assert.True(reports[index].Percent >= reports[index - 1].Percent, "progress must not go backwards");
        Assert.Contains("readme.txt", reports[0].Message);
    }

    [Fact]
    public void ExtractArchive_RejectsPathTraversalEntries()
    {
        string zipPath = CreateZip("evil.zip",
            ("ok.txt", "fine"),
            ("../evil.txt", "escaped"));
        string destination = Path.Combine(_root, "victim");
        List<TrayAppDotNETInstallProgress> reports = [];

        using FileStream stream = File.OpenRead(zipPath);
        InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
            InstallEngine.ExtractArchive(stream, destination, "Fake", ProgressSlice.Full, new ListProgress(reports), CancellationToken.None));

        Assert.Contains("evil.txt", exception.Message);
        Assert.False(File.Exists(Path.Combine(_root, "evil.txt")));
        Assert.True(File.Exists(Path.Combine(destination, "ok.txt")));
        Assert.Single(reports);
    }

    [Fact]
    public void ExtractArchive_RejectsAbsoluteEntries()
    {
        string zipPath = CreateZip("absolute.zip", (@"C:\Windows\Temp\absolute.txt", "escaped"));
        string destination = Path.Combine(_root, "victim");

        using FileStream stream = File.OpenRead(zipPath);
        Assert.Throws<InvalidDataException>(() =>
            InstallEngine.ExtractArchive(stream, destination, "Fake", ProgressSlice.Full, new ListProgress([]), CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_PortableExtractsIntoTargetDirectoryAndReportsCompletion()
    {
        string zipPath = CreateZip("FakeTrayAppDotNET_1.zip",
            ("FakeTrayAppDotNET.exe", "not really an exe"),
            ("LICENSE.txt", "license"));
        EmbeddedPayload payload = new("FakeTrayAppDotNET", 1, "FakeTrayAppDotNET_1.zip");
        string target = Path.Combine(_root, "portable");
        InstallPlan plan = new(InstallMode.Portable, target, [payload], CreateDesktopShortcut: false, CreateStartMenuShortcut: false, RunAsAdministrator: null);
        List<TrayAppDotNETInstallProgress> reports = [];
        List<InstallApplicationStatus> statuses = [];

        InstallOutcome outcome = await InstallEngine.RunAsync(
            plan,
            _ => File.OpenRead(zipPath),
            new ListProgress(reports),
            new StatusListProgress(statuses),
            InstallEngine.DefaultMaximumConcurrentApplications,
            CancellationToken.None);

        Assert.True(outcome.Success, outcome.ErrorMessage);
        Assert.Null(outcome.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(target, "FakeTrayAppDotNET.exe")));
        Assert.True(File.Exists(Path.Combine(target, "LICENSE.txt")));
        Assert.Equal([Path.Combine(target, "FakeTrayAppDotNET.exe")], outcome.InstalledExecutables);
        Assert.True(reports[^1].IsComplete);
        Assert.Equal(
            [
                new InstallApplicationStatus("FakeTrayAppDotNET", InstallApplicationState.Installing),
                new InstallApplicationStatus("FakeTrayAppDotNET", InstallApplicationState.Installed)
            ],
            statuses);
    }

    [Fact]
    public async Task RunAsync_PortableCombinesReleaseAndNativePublishWithDifferentLibraryVersions()
    {
        string target = Path.Combine(_root, "portable");
        CreateNativePackage(FanControlApp, FirstLibraries);
        CreateNativePackage(VolumeApp, SecondLibraries, nativePublish: true);

        InstallOutcome outcome = await RunPortableAsync(target, FanControlApp, VolumeApp);

        Assert.True(outcome.Success, outcome.ErrorMessage);
        AssertInstalledLibraries(target, FanControlApp, FirstLibraries);
        AssertInstalledLibraries(target, VolumeApp, SecondLibraries);
        Assert.False(File.Exists(Path.Combine(target, FanControlApp + ".avalonia.version")));
        foreach (string name in NativeLibraryNames)
            Assert.False(File.Exists(Path.Combine(target, name)));

        Assert.Equal("hardware", File.ReadAllText(Path.Combine(target, "LibreHardwareMonitorLib.dll")));
        Assert.Equal("private", File.ReadAllText(Path.Combine(target, "tools", "libSkiaSharp.dll")));
    }

    [Fact]
    public async Task RunAsync_PortablePrunesTheOldVersionOnlyAfterItsLastUserUpgrades()
    {
        string target = Path.Combine(_root, "portable");
        CreateNativePackage(FanControlApp, FirstLibraries);
        CreateNativePackage(VolumeApp, FirstLibraries);
        InstallOutcome initial = await RunPortableAsync(target, FanControlApp, VolumeApp);
        Assert.True(initial.Success, initial.ErrorMessage);
        string oldDirectory = LibraryDirectory(target, FirstLibraries);

        CreateNativePackage(FanControlApp, SecondLibraries);
        InstallOutcome firstUpgrade = await RunPortableAsync(target, FanControlApp);

        Assert.True(firstUpgrade.Success, firstUpgrade.ErrorMessage);
        Assert.False(File.Exists(Path.Combine(oldDirectory, FanControlApp + ".ref")));
        AssertInstalledLibraries(target, FanControlApp, SecondLibraries);
        AssertInstalledLibraries(target, VolumeApp, FirstLibraries);

        CreateNativePackage(VolumeApp, SecondLibraries);
        InstallOutcome lastUpgrade = await RunPortableAsync(target, VolumeApp);

        Assert.True(lastUpgrade.Success, lastUpgrade.ErrorMessage);
        Assert.False(Directory.Exists(oldDirectory));
        AssertInstalledLibraries(target, VolumeApp, SecondLibraries);
        AssertInstalledLibraries(target, FanControlApp, SecondLibraries);
    }

    [Fact]
    public async Task RunAsync_PortableReusesMatchingLibrariesWhileAnotherApplicationHoldsThemOpen()
    {
        string target = Path.Combine(_root, "portable");
        CreateNativePackage(FanControlApp, FirstLibraries);
        InstallOutcome initial = await RunPortableAsync(target, FanControlApp);
        Assert.True(initial.Success, initial.ErrorMessage);
        using FileStream inUse = File.OpenRead(Path.Combine(LibraryDirectory(target, FirstLibraries), "libSkiaSharp.dll"));
        CreateNativePackage(VolumeApp, FirstLibraries, nativePublish: true);

        InstallOutcome outcome = await RunPortableAsync(target, VolumeApp);

        Assert.True(outcome.Success, outcome.ErrorMessage);
        AssertInstalledLibraries(target, FanControlApp, FirstLibraries);
        AssertInstalledLibraries(target, VolumeApp, FirstLibraries);
    }

    [Theory]
    [InlineData(FanControlApp + ".exe")]
    [InlineData("LibreHardwareMonitorLib.dll")]
    public async Task RunAsync_PortableKeepsOnlyTheOriginalReferenceWhenACopyFails(string lockedFile)
    {
        string target = Path.Combine(_root, "portable");
        CreateNativePackage(FanControlApp, FirstLibraries);
        InstallOutcome initial = await RunPortableAsync(target, FanControlApp);
        Assert.True(initial.Success, initial.ErrorMessage);
        using FileStream inUse = File.OpenRead(Path.Combine(target, lockedFile));
        CreateNativePackage(FanControlApp, SecondLibraries);

        InstallOutcome outcome = await RunPortableAsync(target, FanControlApp);

        Assert.False(outcome.Success);
        AssertInstalledLibraries(target, FanControlApp, FirstLibraries);
        Assert.False(File.Exists(Path.Combine(LibraryDirectory(target, SecondLibraries), FanControlApp + ".ref")));
    }

    [Fact]
    public async Task RunAsync_PortableRejectsANestedPackageWithoutItsAppsReference()
    {
        string target = Path.Combine(_root, "portable");
        CreateZip(PackageName(VolumeApp),
            (ExecutableName(VolumeApp), "broken"),
            ($"SharedLibs/Avalonia/{FirstLibraries}/libSkiaSharp.dll", "skia"));

        InstallOutcome outcome = await RunPortableAsync(target, VolumeApp);

        Assert.False(outcome.Success);
        Assert.False(File.Exists(Path.Combine(target, ExecutableName(VolumeApp))));
    }

    [Fact]
    public async Task RunAsync_PortableKeepsLegacyRootLibrariesBesideVersionedApplications()
    {
        string target = Path.Combine(_root, "portable");
        CreateNativePackage(FanControlApp, version: null);
        InstallOutcome legacy = await RunPortableAsync(target, FanControlApp);
        Assert.True(legacy.Success, legacy.ErrorMessage);
        CreateNativePackage(VolumeApp, FirstLibraries);

        InstallOutcome outcome = await RunPortableAsync(target, VolumeApp);

        Assert.True(outcome.Success, outcome.ErrorMessage);
        AssertInstalledLibraries(target, VolumeApp, FirstLibraries);
        foreach (string name in TrayAppDotNETInstallContract.SharedNativeDllNames)
            Assert.Equal("legacy", File.ReadAllText(Path.Combine(target, name)));
    }

    [Fact]
    public async Task RunAsync_LocalFailsWhenPackageLacksExecutable()
    {
        string zipPath = CreateZip("FakeTrayAppDotNET_1.zip", ("readme.txt", "nothing to run"));
        EmbeddedPayload payload = new("FakeTrayAppDotNET", 1, "FakeTrayAppDotNET_1.zip");
        InstallPlan plan = new(InstallMode.Local, Path.Combine(_root, "local"), [payload], CreateDesktopShortcut: false, CreateStartMenuShortcut: true, RunAsAdministrator: null);
        List<TrayAppDotNETInstallProgress> reports = [];
        List<InstallApplicationStatus> statuses = [];

        InstallOutcome outcome = await InstallEngine.RunAsync(
            plan,
            _ => File.OpenRead(zipPath),
            new ListProgress(reports),
            new StatusListProgress(statuses),
            InstallEngine.DefaultMaximumConcurrentApplications,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.NotNull(outcome.ErrorMessage);
        Assert.Contains("FakeTrayAppDotNET.exe", outcome.ErrorMessage);
        Assert.True(reports[^1].IsFailure);
        Assert.Empty(outcome.InstalledExecutables);
        Assert.Equal(
            [
                new InstallApplicationStatus("FakeTrayAppDotNET", InstallApplicationState.Installing),
                new InstallApplicationStatus("FakeTrayAppDotNET", InstallApplicationState.Failed)
            ],
            statuses);
    }

    [Fact]
    public async Task RunAsync_OneAtATimeAFailureStopsTheQueuedApplications()
    {
        string[] applicationNames = [FirstApplicationName, SecondApplicationName, ThirdApplicationName];
        // The middle package escapes its destination, which the engine surfaces as an exception
        Dictionary<string, string> zipPaths = new(StringComparer.Ordinal)
        {
            [FirstApplicationName] = CreatePackage(FirstApplicationName),
            [SecondApplicationName] = CreatePackage(SecondApplicationName, (EntryName: "../escaped.txt", Content: "escaped")),
            [ThirdApplicationName] = CreatePackage(ThirdApplicationName)
        };
        string target = Path.Combine(_root, "suite");
        InstallPlan plan = CreateSuitePlan(target, applicationNames);
        List<TrayAppDotNETInstallProgress> reports = [];
        List<InstallApplicationStatus> statuses = [];

        InstallOutcome outcome = await InstallEngine.RunAsync(
            plan,
            payload => File.OpenRead(zipPaths[payload.ApplicationName]),
            new ListProgress(reports),
            new StatusListProgress(statuses),
            maximumConcurrentApplications: 1,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.True(reports[^1].IsFailure);
        Assert.Equal([Path.Combine(target, ExecutableName(FirstApplicationName))], outcome.InstalledExecutables);
        Assert.False(File.Exists(Path.Combine(target, ExecutableName(ThirdApplicationName))));
        Assert.Equal(
            [
                new InstallApplicationStatus(FirstApplicationName, InstallApplicationState.Installing),
                new InstallApplicationStatus(FirstApplicationName, InstallApplicationState.Installed),
                new InstallApplicationStatus(SecondApplicationName, InstallApplicationState.Installing),
                new InstallApplicationStatus(SecondApplicationName, InstallApplicationState.Failed)
            ],
            statuses);
    }

    [Fact]
    public async Task RunAsync_CancelledBetweenApplicationsBlamesNoneOfThem()
    {
        string[] applicationNames = [FirstApplicationName, SecondApplicationName];
        Dictionary<string, string> zipPaths = new(StringComparer.Ordinal)
        {
            [FirstApplicationName] = CreatePackage(FirstApplicationName),
            [SecondApplicationName] = CreatePackage(SecondApplicationName)
        };
        InstallPlan plan = CreateSuitePlan(Path.Combine(_root, "cancelled"), applicationNames);
        List<TrayAppDotNETInstallProgress> reports = [];
        List<InstallApplicationStatus> statuses = [];
        using CancellationTokenSource cancellation = new();
        // Cancelling as the first application finishes stops the run between the two applications
        StatusListProgress statusProgress = new(statuses, status =>
        {
            if (status.State == InstallApplicationState.Installed) cancellation.Cancel();
        });

        InstallOutcome outcome = await InstallEngine.RunAsync(
            plan,
            payload => File.OpenRead(zipPaths[payload.ApplicationName]),
            new ListProgress(reports),
            statusProgress,
            maximumConcurrentApplications: 1,
            cancellation.Token);

        Assert.False(outcome.Success);
        Assert.True(reports[^1].IsFailure);
        Assert.Equal(
            [
                new InstallApplicationStatus(FirstApplicationName, InstallApplicationState.Installing),
                new InstallApplicationStatus(FirstApplicationName, InstallApplicationState.Installed)
            ],
            statuses);
    }

    [Fact]
    public async Task RunAsync_InstallsEveryApplicationAtOnce()
    {
        string[] applicationNames = [FirstApplicationName, SecondApplicationName, ThirdApplicationName];
        Dictionary<string, string> zipPaths = new(StringComparer.Ordinal);
        foreach (string applicationName in applicationNames)
            zipPaths[applicationName] = CreatePackage(applicationName, (EntryName: SharedEntryName, Content: SharedEntryContent));

        string target = Path.Combine(_root, "concurrent");
        List<TrayAppDotNETInstallProgress> reports = [];
        List<InstallApplicationStatus> statuses = [];
        // Every payload open waits for all of them, so a run that installs one at a time never gets past the first
        using CountdownEvent opened = new(applicationNames.Length);

        InstallOutcome outcome = await InstallEngine.RunAsync(
            CreateSuitePlan(target, applicationNames),
            payload => OpenOnceAllAreRunning(opened, zipPaths[payload.ApplicationName]),
            new ListProgress(reports),
            new StatusListProgress(statuses),
            maximumConcurrentApplications: applicationNames.Length,
            CancellationToken.None);

        Assert.True(outcome.Success, outcome.ErrorMessage);
        // Results keep the plan order however the applications finished
        Assert.Equal(
            [
                Path.Combine(target, ExecutableName(FirstApplicationName)),
                Path.Combine(target, ExecutableName(SecondApplicationName)),
                Path.Combine(target, ExecutableName(ThirdApplicationName))
            ],
            outcome.InstalledExecutables);
        // The file every package shares reaches the folder intact despite three writers
        Assert.Equal(SharedEntryContent, File.ReadAllText(Path.Combine(target, SharedEntryName)));
        Assert.True(reports[^1].IsComplete);
        for (int index = 1; index < reports.Count; index++)
            Assert.True(reports[index].Percent >= reports[index - 1].Percent, "progress must not go backwards");
        foreach (string applicationName in applicationNames)
        {
            Assert.Equal(
                [InstallApplicationState.Installing, InstallApplicationState.Installed],
                StatesOf(statuses, applicationName));
        }
    }

    [Fact]
    public async Task RunAsync_AFailureLetsTheRunningApplicationsFinish()
    {
        string[] applicationNames = [FirstApplicationName, SecondApplicationName, ThirdApplicationName];
        Dictionary<string, string> zipPaths = new(StringComparer.Ordinal)
        {
            [FirstApplicationName] = CreatePackage(FirstApplicationName),
            [SecondApplicationName] = CreatePackage(SecondApplicationName, (EntryName: "../escaped.txt", Content: "escaped")),
            [ThirdApplicationName] = CreatePackage(ThirdApplicationName)
        };
        string target = Path.Combine(_root, "partial");
        List<TrayAppDotNETInstallProgress> reports = [];
        List<InstallApplicationStatus> statuses = [];
        // All three are running before the middle one fails
        using CountdownEvent opened = new(applicationNames.Length);

        InstallOutcome outcome = await InstallEngine.RunAsync(
            CreateSuitePlan(target, applicationNames),
            payload => OpenOnceAllAreRunning(opened, zipPaths[payload.ApplicationName]),
            new ListProgress(reports),
            new StatusListProgress(statuses),
            maximumConcurrentApplications: applicationNames.Length,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Contains("escaped.txt", outcome.ErrorMessage);
        Assert.True(reports[^1].IsFailure);
        Assert.Single(reports, report => report.IsFailure);
        Assert.Equal(
            [
                Path.Combine(target, ExecutableName(FirstApplicationName)),
                Path.Combine(target, ExecutableName(ThirdApplicationName))
            ],
            outcome.InstalledExecutables);
        Assert.Equal([InstallApplicationState.Installing, InstallApplicationState.Installed], StatesOf(statuses, FirstApplicationName));
        Assert.Equal([InstallApplicationState.Installing, InstallApplicationState.Failed], StatesOf(statuses, SecondApplicationName));
        Assert.Equal([InstallApplicationState.Installing, InstallApplicationState.Installed], StatesOf(statuses, ThirdApplicationName));
        // The failed package stopped while still staging, so none of it reaches the folder
        Assert.False(File.Exists(Path.Combine(target, ExecutableName(SecondApplicationName))));
    }

    [Fact]
    public async Task RunAsync_EmptyPlanFails()
    {
        InstallPlan plan = new(InstallMode.Portable, _root, [], CreateDesktopShortcut: false, CreateStartMenuShortcut: false, RunAsAdministrator: null);
        List<TrayAppDotNETInstallProgress> reports = [];
        List<InstallApplicationStatus> statuses = [];

        InstallOutcome outcome = await InstallEngine.RunAsync(
            plan,
            _ => throw new InvalidOperationException("unreachable"),
            new ListProgress(reports),
            new StatusListProgress(statuses),
            InstallEngine.DefaultMaximumConcurrentApplications,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Single(reports);
        Assert.True(reports[0].IsFailure);
        // No application was reached, so none is blamed
        Assert.Empty(statuses);
    }

    private string CreateZip(string fileName, params (string EntryName, string? Content)[] entries)
    {
        string zipPath = Path.Combine(_root, fileName);
        using FileStream stream = new(zipPath, FileMode.Create, FileAccess.ReadWrite);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        foreach ((string entryName, string? content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryName);
            if (content == null) continue;

            using Stream entryStream = entry.Open();
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            entryStream.Write(bytes, 0, bytes.Length);
        }

        return zipPath;
    }

    /// <summary>A release-style package holding the application's executable plus any extra entries.</summary>
    private string CreatePackage(string applicationName, params (string EntryName, string? Content)[] extraEntries)
    {
        List<(string EntryName, string? Content)> entries = [(ExecutableName(applicationName), applicationName)];
        entries.AddRange(extraEntries);
        return CreateZip(PackageName(applicationName), [.. entries]);
    }

    private void CreateNativePackage(string applicationName, string? version, bool nativePublish = false)
    {
        string content = version ?? "legacy";
        string prefix = nativePublish ? $"SharedLibs/Avalonia/{version}/" : string.Empty;
        List<(string EntryName, string? Content)> entries = [(ExecutableName(applicationName), content)];
        if (version != null)
        {
            string marker = nativePublish ? prefix + applicationName + ".ref" : applicationName + ".avalonia.version";
            entries.Add((marker, version + Environment.NewLine));
        }

        foreach (string name in NativeLibraryNames)
            entries.Add((prefix + name, content));

        if (applicationName == FanControlApp)
        {
            entries.Add(("LibreHardwareMonitorLib.dll", "hardware"));
            entries.Add(("tools/libSkiaSharp.dll", "private"));
        }

        CreateZip(PackageName(applicationName), [.. entries]);
    }

    private Task<InstallOutcome> RunPortableAsync(string target, params string[] applicationNames) =>
        InstallEngine.RunAsync(
            CreateSuitePlan(target, applicationNames),
            payload => File.OpenRead(Path.Combine(_root, payload.FileName)),
            new ListProgress([]),
            new StatusListProgress([]),
            maximumConcurrentApplications: applicationNames.Length,
            CancellationToken.None);

    private static string LibraryDirectory(string target, string version) => Path.Combine(target, "SharedLibs", "Avalonia", version);

    private static void AssertInstalledLibraries(string target, string applicationName, string version)
    {
        string directory = LibraryDirectory(target, version);
        Assert.Equal(version, File.ReadAllText(Path.Combine(target, ExecutableName(applicationName))));
        Assert.Equal(version + Environment.NewLine, File.ReadAllText(Path.Combine(directory, applicationName + ".ref")));
        foreach (string name in NativeLibraryNames)
            Assert.Equal(version, File.ReadAllText(Path.Combine(directory, name)));
    }

    private static InstallPlan CreateSuitePlan(string target, IEnumerable<string> applicationNames)
    {
        List<EmbeddedPayload> payloads = [];
        foreach (string applicationName in applicationNames)
            payloads.Add(new EmbeddedPayload(applicationName, PackageVersion, PackageName(applicationName)));

        return new InstallPlan(
            InstallMode.Portable,
            target,
            payloads,
            CreateDesktopShortcut: false,
            CreateStartMenuShortcut: false,
            RunAsAdministrator: null);
    }

    private static string ExecutableName(string applicationName) => applicationName + ".exe";

    /// <summary>Opens the package only once every application of the run has asked for its own.</summary>
    private static FileStream OpenOnceAllAreRunning(CountdownEvent opened, string zipPath)
    {
        opened.Signal();
        if (!opened.Wait(ConcurrencyWaitTimeout)) throw new TimeoutException("The applications did not run at once.");

        return File.OpenRead(zipPath);
    }

    private static List<InstallApplicationState> StatesOf(List<InstallApplicationStatus> statuses, string applicationName)
    {
        List<InstallApplicationState> states = [];
        lock (statuses)
        {
            foreach (InstallApplicationStatus status in statuses)
            {
                if (status.ApplicationName == applicationName) states.Add(status.State);
            }
        }

        return states;
    }

    private static string PackageName(string applicationName) => $"{applicationName}_{PackageVersion}.zip";

    // Applications report from several threads at once, so both recorders lock their list
    private sealed class ListProgress(List<TrayAppDotNETInstallProgress> lines) : IProgress<TrayAppDotNETInstallProgress>
    {
        public void Report(TrayAppDotNETInstallProgress value)
        {
            lock (lines) lines.Add(value);
        }
    }

    private sealed class StatusListProgress(
        List<InstallApplicationStatus> statuses,
        Action<InstallApplicationStatus>? statusReported = null) : IProgress<InstallApplicationStatus>
    {
        public void Report(InstallApplicationStatus value)
        {
            lock (statuses) statuses.Add(value);
            statusReported?.Invoke(value);
        }
    }
}
