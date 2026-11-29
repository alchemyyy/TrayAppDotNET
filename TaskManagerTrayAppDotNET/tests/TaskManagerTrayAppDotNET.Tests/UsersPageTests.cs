using System.Globalization;
using System.Reflection;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.Services;
using TaskManagerTrayAppDotNET.UI;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

[Collection(TaskManagerTableViewStateTestCollection.CollectionName)]
public sealed class UsersPageTests
{
    [Fact]
    public void RefreshedRowsKeepUnchangedRowsAndTextWhileShowingNewValues() =>
        AvaloniaTestHost.RunWithFluentTheme(static () =>
        {
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            using ProcessSnapshotService snapshotService = new();
            using ProcessIconService processIconService = new();
            UsersPage page = new(
                snapshotService,
                processIconService,
                new WindowsUserSessionService(),
                new AppSettings(),
                TestPalettes.Default(),
                new TaskManagerWindowResources(),
                isLightTheme: false,
                static _ => false,
                static _ => Task.FromResult(false),
                static (_, _) => { },
                static _ => Task.FromResult(true));
            try
            {
                SystemPerformanceSample systemSample = new(
                    CPUAveragePercent: 12.5,
                    CPUHighestCorePercent: 40,
                    MemoryPercent: 55.25);
                Populate(page, Snapshot(changedCPUPercent: 1.25), systemSample);
                TaskManagerTableRow[] first = [.. RenderRows(page)];
                Populate(page, Snapshot(changedCPUPercent: 2.5), systemSample);
                TaskManagerTableRow[] second = [.. RenderRows(page)];

                Assert.Equal(["user:1", "process:10:5", "process:11:5"], second.Select(static row => row.Key));
                Assert.Equal(
                    [
                        "alchemy (2)", TestLocalization.L(nameof(Localization.Strings.Users_SessionState_Active)), "3.8%",
                        "2.0 MB", "0 MB/s", "0 Mbps"
                    ],
                    second[0].Cells.Select(static cell => cell.Text));
                Assert.Equal(["Idle", "", "0%", "1.0 MB", "", ""], second[1].Cells.Select(static cell => cell.Text));
                Assert.Equal(["Busy", "", "2.5%", "1.0 MB", "", ""], second[2].Cells.Select(static cell => cell.Text));

                // The unchanged process keeps its row; the changed one keeps its key and unchanged cell text
                Assert.Same(first[1], second[1]);
                Assert.NotSame(first[2], second[2]);
                Assert.Same(first[2].Key, second[2].Key);
                Assert.Same(first[2].Cells[3].Text, second[2].Cells[3].Text);
                Assert.Same(first[0].Key, second[0].Key);
                Assert.Same(second[0].Key, second[2].ParentKey);

                Assert.Equal(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        TestLocalization.L(nameof(Localization.Strings.Users_HeaderFormat)),
                        "12.5%",
                        TestLocalization.L(nameof(Localization.Strings.Users_Column_CPU))),
                    HeaderText(page, fieldName: "_CPUHeader"));
            }
            finally
            {
                page.Dispose();
                CultureInfo.CurrentCulture = previousCulture;
            }
        });

    private static UserSnapshot Snapshot(double changedCPUPercent)
    {
        UserSessionInfo session = new(
            SessionID: 1,
            UserName: "alchemy",
            DomainName: "DOMAIN",
            StationName: "Console",
            UserSessionState.Active);
        UserProcessSnapshot[] processes =
        [
            Process(processID: 10, name: "Idle", cpuPercent: 0),
            Process(processID: 11, name: "Busy", changedCPUPercent)
        ];
        return new UserSnapshot(
        [
            new UserGroupSnapshot(
                session,
                processes,
                CPUPercent: 1.25 + changedCPUPercent,
                WorkingSetBytes: 2 * 1_048_576,
                HasDiskUsage: true,
                DiskBytesPerSecond: 0,
                HasNetworkUsage: true,
                NetworkBytesPerSecond: 0)
        ]);
    }

    private static UserProcessSnapshot Process(int processID, string name, double cpuPercent) =>
        new(
            new ProcessInstanceKey(processID, CreationTimeTicks: 5),
            ImageKey: name,
            name,
            IconSource: default,
            SessionID: 1,
            cpuPercent,
            WorkingSetBytes: 1_048_576,
            HasDiskUsage: false,
            DiskBytesPerSecond: 0,
            HasNetworkUsage: false,
            NetworkBytesPerSecond: 0);

    private static void Populate(UsersPage page, UserSnapshot snapshot, SystemPerformanceSample systemSample) =>
        typeof(UsersPage)
            .GetMethod("PopulateRenderData", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, [snapshot, systemSample]);

    private static List<TaskManagerTableRow> RenderRows(UsersPage page) =>
        Assert.IsType<List<TaskManagerTableRow>>(
            typeof(UsersPage)
                .GetField("_renderRows", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(page));

    private static string? HeaderText(UsersPage page, string fieldName)
    {
        object header = typeof(UsersPage)
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(page)!;
        return (string?)header.GetType().GetProperty("Text")!.GetValue(header);
    }
}
