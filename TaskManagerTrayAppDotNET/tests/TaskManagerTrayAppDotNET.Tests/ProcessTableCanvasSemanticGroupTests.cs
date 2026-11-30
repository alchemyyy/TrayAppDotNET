using System.Reflection;
using Avalonia;
using Avalonia.Input;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.Services;
using TaskManagerTrayAppDotNET.UI;
using TaskManagerTrayAppDotNET.UI.ProcessesPage;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

[CollectionDefinition(CollectionName, DisableParallelization = true)]
public sealed class ProcessTableCanvasSemanticGroupTestCollection
{
    public const string CollectionName = "Process table canvas semantic group tests";
}

/// <summary>Drives the painted Processes table through semantic grouping with a seeded snapshot.</summary>
[Collection(ProcessTableCanvasSemanticGroupTestCollection.CollectionName)]
public sealed class ProcessTableCanvasSemanticGroupTests
{
    private const string UserSID = "S-1-5-21-1000";
    private const string BrowserPath = @"C:\Apps\Browser\browser.exe";
    private const string AlphaPath = @"C:\Apps\Browser\alpha.exe";
    private const string ZetaPath = @"C:\Apps\Browser\zeta.exe";
    private const string GammaPath = @"C:\Apps\Browser\gamma.exe";
    private const string OtherPath = @"C:\Apps\Other\other.exe";
    private const string ServicePath = @"C:\Apps\Service\service.exe";
    private const int AppSpacerProcessID = -1;
    private const int AppHeaderProcessID = -2;
    private const int BackgroundSpacerProcessID = -3;
    private const int BackgroundHeaderProcessID = -4;
    private const int WindowsSpacerProcessID = -5;
    private const int WindowsHeaderProcessID = -6;
    private const int GroupRowProcessID = SemanticProcessSections.FirstGroupSyntheticProcessID;
    private const int SubgroupRootLineProcessID = GroupRowProcessID - 1;
    private const long BrowserRootPrivateBytes = 100;
    private const long BrowserWindowPrivateBytes = 200;
    private const long AlphaPrivateBytes = 400;
    private const long ZetaPrivateBytes = 800;
    private const long GammaPrivateBytes = 3_200;
    private const long GroupPrivateBytes =
        BrowserRootPrivateBytes + BrowserWindowPrivateBytes + AlphaPrivateBytes + ZetaPrivateBytes;
    private const long RootBasePriority = 8;
    private const long WindowBasePriority = 13;

    [Fact]
    public void SubgroupHeadsShowSubtreeTotalsAboveTheirOwnRootLine() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true,
            useRootProcessForSemanticSubgroups: true,
            CreateRowsWithGrandchild());

        Assert.Equal(
        [
            ("", AppSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Apps), 2), AppHeaderProcessID),
            ("browser.exe", 10),
            ("Root", GroupRowProcessID),
            ("alpha.exe", 12),
            ("Root", SubgroupRootLineProcessID),
            ("gamma.exe", 14),
            ("browser.exe", 11),
            ("zeta.exe", 13),
            ("other.exe", 20)
        ], GetVisibleRows(canvas));
        Assert.Equal(GroupPrivateBytes + GammaPrivateBytes, GetVisiblePrivateBytes(canvas, visibleIndex: 2));
        Assert.Equal(AlphaPrivateBytes + GammaPrivateBytes, GetVisiblePrivateBytes(canvas, visibleIndex: 4));
        Assert.Equal(AlphaPrivateBytes, GetVisiblePrivateBytes(canvas, visibleIndex: 5));
        Assert.Equal(
            string.Empty,
            GetVisibleCellText(canvas, visibleIndex: 4, ProcessTableColumnKind.Status));
        Assert.Equal(
            ProcessStatusFunctions.SuspendedText,
            GetVisibleCellText(canvas, visibleIndex: 5, ProcessTableColumnKind.Status));

        InvokePrivate(canvas, methodName: "ApplyPointerSelection", 4, KeyModifiers.None);
        ProcessEndTaskRequest? subgroupRequest = canvas.SelectedEndTaskRequest;
        InvokePrivate(canvas, methodName: "ApplyPointerSelection", 5, KeyModifiers.None);
        ProcessEndTaskRequest? subgroupRootLineRequest = canvas.SelectedEndTaskRequest;
        Assert.NotNull(subgroupRequest);
        Assert.Equal([12, 14], subgroupRequest.Processes.Select(static process => process.Target.ProcessID));
        Assert.NotNull(subgroupRootLineRequest);
        Assert.Equal(
            [12],
            subgroupRootLineRequest.Processes.Select(static process => process.Target.ProcessID));
    });

    [Fact]
    public void SubgroupHeadsKeepTheirOwnUsageByDefault() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true,
            useRootProcessForSemanticSubgroups: false,
            CreateRowsWithGrandchild());

        Assert.Equal(
        [
            ("", AppSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Apps), 2), AppHeaderProcessID),
            ("browser.exe", 10),
            ("Root", GroupRowProcessID),
            ("alpha.exe", 12),
            ("gamma.exe", 14),
            ("browser.exe", 11),
            ("zeta.exe", 13),
            ("other.exe", 20)
        ], GetVisibleRows(canvas));
        Assert.Equal(AlphaPrivateBytes, GetVisiblePrivateBytes(canvas, visibleIndex: 4));
        Assert.Equal(
            ProcessStatusFunctions.SuspendedText,
            GetVisibleCellText(canvas, visibleIndex: 4, ProcessTableColumnKind.Status));
    });

    [Fact]
    public void RootProcessRowShowsGroupTotalsAboveItsRootLine() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true);

        // Ascending names would otherwise place alpha.exe and browser.exe ahead of the Root line
        Assert.Equal(
        [
            ("", AppSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Apps), 2), AppHeaderProcessID),
            ("browser.exe", 10),
            ("Root", GroupRowProcessID),
            ("alpha.exe", 12),
            ("browser.exe", 11),
            ("zeta.exe", 13),
            ("other.exe", 20)
        ], GetVisibleRows(canvas));
        Assert.Equal(GroupPrivateBytes, GetVisiblePrivateBytes(canvas, visibleIndex: 2));
        Assert.Equal(BrowserRootPrivateBytes, GetVisiblePrivateBytes(canvas, visibleIndex: 3));
        Assert.Equal(
            "10",
            GetVisibleCellText(canvas, visibleIndex: 2, ProcessTableColumnKind.ProcessID));
        Assert.Equal(
            string.Empty,
            GetVisibleCellText(canvas, visibleIndex: 3, ProcessTableColumnKind.ProcessID));

        // A column that cannot be summed shows the root process rather than the windowed representative
        Assert.Equal(
            RootBasePriority.ToString(),
            GetVisibleCellText(canvas, visibleIndex: 2, ProcessTableColumnKind.BasePriority));
        Assert.Equal(
            RootBasePriority.ToString(),
            GetVisibleCellText(canvas, visibleIndex: 3, ProcessTableColumnKind.BasePriority));
    });

    [Fact]
    public void RootProcessRowShowsNoStatusWhileRootLineKeepsTheRootsOwn() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true);

        Assert.Equal(
            string.Empty,
            GetVisibleCellText(canvas, visibleIndex: 2, ProcessTableColumnKind.Status));
        Assert.Equal(
            ProcessStatusFunctions.EfficiencyModeText,
            GetVisibleCellText(canvas, visibleIndex: 3, ProcessTableColumnKind.Status));
        Assert.Equal(
            ProcessStatusFunctions.SuspendedText,
            GetVisibleCellText(canvas, visibleIndex: 5, ProcessTableColumnKind.Status));
    });

    [Fact]
    public void RootLineStaysFirstWhenTheSortReverses() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true);

        // A second click on the sorted Name header reverses it, which would put zeta.exe first
        InvokePrivate(canvas, methodName: "SortFromHeader", 1.0);

        Assert.Equal(
        [
            ("", AppSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Apps), 2), AppHeaderProcessID),
            ("other.exe", 20),
            ("browser.exe", 10),
            ("Root", GroupRowProcessID),
            ("zeta.exe", 13),
            ("browser.exe", 11),
            ("alpha.exe", 12)
        ], GetVisibleRows(canvas));
    });

    [Fact]
    public void RootLineFollowsItsRootProcessIntoSearchResults() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true);

        canvas.SetFilter("alpha");

        Assert.Equal(
        [
            ("", AppSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Apps), 2), AppHeaderProcessID),
            ("browser.exe", 10),
            ("Root", GroupRowProcessID),
            ("alpha.exe", 12)
        ], GetVisibleRows(canvas));
    });

    [Fact]
    public void SearchResultsCollapseWithoutChangingTheTreeOutsideTheSearch() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true);
        List<(string Name, int ProcessID)> unfilteredRows = GetVisibleRows(canvas);
        List<(string Name, int ProcessID)> searchRows =
        [
            ("", AppSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Apps), 2), AppHeaderProcessID),
            ("browser.exe", 10),
            ("Root", GroupRowProcessID),
            ("alpha.exe", 12)
        ];

        canvas.SetFilter("alpha");
        Assert.Equal(searchRows, GetVisibleRows(canvas));

        ClickTreeRow(canvas, visibleIndex: 2);
        Assert.Equal(searchRows[..3], GetVisibleRows(canvas));

        ClickTreeRow(canvas, visibleIndex: 1);
        Assert.Equal(searchRows[..2], GetVisibleRows(canvas));

        // Collapsing inside a search leaves the unfiltered tree as it was
        canvas.SetFilter(filterText: null);
        Assert.Equal(unfilteredRows, GetVisibleRows(canvas));

        // A new search starts expanded again so every match shows
        canvas.SetFilter("alpha");
        Assert.Equal(searchRows, GetVisibleRows(canvas));
    });

    [Fact]
    public void CtrlClickTogglesTheWholeSubtree() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true,
            useRootProcessForSemanticSubgroups: true,
            CreateRowsWithGrandchild());
        List<(string Name, int ProcessID)> expandedRows = GetVisibleRows(canvas);
        List<(string Name, int ProcessID)> collapsedRows =
            [expandedRows[0], expandedRows[1], ("browser.exe", 10), ("other.exe", 20)];
        // One level down: alpha.exe keeps its subgroup collapsed
        List<(string Name, int ProcessID)> oneLevelRows =
            [.. expandedRows[..5], .. expandedRows[7..]];

        ClickTreeRow(canvas, visibleIndex: 2, KeyModifiers.Control);
        Assert.Equal(collapsedRows, GetVisibleRows(canvas));

        ClickTreeRow(canvas, visibleIndex: 2);
        Assert.Equal(oneLevelRows, GetVisibleRows(canvas));

        ClickTreeRow(canvas, visibleIndex: 2);
        Assert.Equal(collapsedRows, GetVisibleRows(canvas));

        ClickTreeRow(canvas, visibleIndex: 2, KeyModifiers.Control);
        Assert.Equal(expandedRows, GetVisibleRows(canvas));
    });

    [Fact]
    public void LiveRefreshFollowsTheSelectionOnlyWithinItsSection() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        ProcessRow other = new(20, 400, -1, "other.exe", OtherPath, ProcessIndependentWindowState.Qualifying,
            PrivateBytes: 1_600, RootBasePriority);
        ProcessRow service = new(40, 600, -1, "service.exe", ServicePath, ProcessIndependentWindowState.None,
            PrivateBytes: 6_400, RootBasePriority);
        ProcessRow browser = new(10, 100, -1, "browser.exe", BrowserPath, ProcessIndependentWindowState.Qualifying,
            BrowserWindowPrivateBytes, WindowBasePriority);
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true,
            rows: [other, service]);
        canvas.Measure(Size.Infinity);
        canvas.Arrange(new Rect(x: 0, y: 0, width: 800, height: 600));
        InvokePrivate(canvas, methodName: "ApplyPointerSelection", 2, KeyModifiers.None);

        // browser.exe sorts ahead of other.exe, which moves down within Apps
        Assert.True(LiveRefreshRaisesViewportAdjustment(canvas, version: 1, other, service, browser));
        Assert.Equal(("other.exe", 20), GetVisibleRows(canvas)[3]);

        // End task closing the window reclassifies other.exe into Background processes before it exits
        Assert.False(LiveRefreshRaisesViewportAdjustment(
            canvas,
            version: 2,
            other with { WindowState = ProcessIndependentWindowState.None },
            service,
            browser));
        Assert.Equal(("other.exe", 20), GetVisibleRows(canvas)[5]);
    });

    [Fact]
    public void RootProcessRowEndsTheGroupWhileRootLineEndsOnlyTheRoot() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true);

        InvokePrivate(canvas, methodName: "ApplyPointerSelection", 2, KeyModifiers.None);
        ProcessEndTaskRequest? groupRequest = canvas.SelectedEndTaskRequest;
        int groupSelectionCount = canvas.SelectedProcessCount;
        InvokePrivate(canvas, methodName: "ApplyPointerSelection", 3, KeyModifiers.None);
        ProcessEndTaskRequest? rootLineRequest = canvas.SelectedEndTaskRequest;
        int rootLineSelectionCount = canvas.SelectedProcessCount;

        // The root leads the group request, so single-target menu actions act on the process shown
        Assert.NotNull(groupRequest);
        Assert.Equal(
            [10, 11, 12, 13],
            groupRequest.Processes.Select(static process => process.Target.ProcessID));
        Assert.Equal(expected: 4, groupSelectionCount);
        Assert.NotNull(rootLineRequest);
        Assert.Equal([10], rootLineRequest.Processes.Select(static process => process.Target.ProcessID));
        Assert.Equal(expected: 1, rootLineSelectionCount);
    });

    [Fact]
    public void SyntheticGroupRowRemainsTheDefault() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: false);

        Assert.Equal(
        [
            ("", AppSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Apps), 2), AppHeaderProcessID),
            ("browser.exe (4)", GroupRowProcessID),
            ("browser.exe", 10),
            ("alpha.exe", 12),
            ("browser.exe", 11),
            ("zeta.exe", 13),
            ("other.exe", 20)
        ], GetVisibleRows(canvas));
        Assert.Equal(GroupPrivateBytes, GetVisiblePrivateBytes(canvas, visibleIndex: 2));
        Assert.Equal(BrowserRootPrivateBytes, GetVisiblePrivateBytes(canvas, visibleIndex: 3));
        Assert.Equal(
            ProcessStatusFunctions.EfficiencyModeText,
            GetVisibleCellText(canvas, visibleIndex: 2, ProcessTableColumnKind.Status));
        Assert.Equal(
            WindowBasePriority.ToString(),
            GetVisibleCellText(canvas, visibleIndex: 2, ProcessTableColumnKind.BasePriority));
    });

    [Fact]
    public void LiveTotalsSumOnlyTheProcessesTheSearchMatches() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true,
            rows: CreateKibibyteRows());
        ShowPrivateMemoryLiveTotalInKibibytes(canvas);

        Assert.Equal("31 K", GetPrivateMemoryLiveTotal(canvas));

        // browser.exe stays listed above alpha.exe and shows the group's sum, but only alpha.exe matches
        canvas.SetFilter("alpha");

        Assert.Equal("4 K", GetPrivateMemoryLiveTotal(canvas));

        canvas.SetFilter(null);

        Assert.Equal("31 K", GetPrivateMemoryLiveTotal(canvas));
    });

    [Fact]
    public void LiveTotalsRowSharesTheFirstSectionSpacerRowOrTakesItsOwnSlot() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        TaskManagerWindowResources resources = new();
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas canvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true,
            rows: CreateKibibyteRows());

        Assert.Equal(canvas.HeaderHeight, canvas.RowHoverGeometry.RowsTop);

        ShowPrivateMemoryLiveTotalInKibibytes(canvas);

        Assert.Equal(resources.AxamlProcessTable.HeaderHeight, canvas.HeaderHeight);
        Assert.Equal(canvas.HeaderHeight, canvas.RowHoverGeometry.RowsTop);

        canvas.SetProcessGroupingStyle(ProcessGroupingStyle.None);

        Assert.Equal(resources.AxamlProcessTable.HeaderHeight, canvas.HeaderHeight);
        Assert.Equal(canvas.HeaderHeight + canvas.RowHeight, canvas.RowHoverGeometry.RowsTop);
    });

    [Fact]
    public void WindowsProcessesGetTheirOwnSectionOnlyWhenEnabled() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        using ProcessTableCanvas groupedCanvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true,
            rows: CreateRowsWithWindowsProcess(),
            groupWindowsProcesses: true);
        using ProcessTableCanvas ungroupedCanvas = CreateSemanticCanvas(
            processIconService,
            useRootProcessForSemanticGroups: true,
            rows: CreateRowsWithWindowsProcess());

        Assert.Equal(
        [
            ("", AppSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Apps), 1), AppHeaderProcessID),
            ("other.exe", 20),
            ("", BackgroundSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Background), 1), BackgroundHeaderProcessID),
            ("service.exe", 40),
            ("", WindowsSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Windows), 1), WindowsHeaderProcessID),
            ("svchost.exe", 30)
        ], GetVisibleRows(groupedCanvas));
        Assert.Equal(
        [
            ("", AppSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Apps), 1), AppHeaderProcessID),
            ("other.exe", 20),
            ("", BackgroundSpacerProcessID),
            (SemanticProcessSectionsTests.SectionTitle(nameof(Localization.Strings.Processes_Section_Background), 2), BackgroundHeaderProcessID),
            ("service.exe", 40),
            ("svchost.exe", 30)
        ], GetVisibleRows(ungroupedCanvas));
    });

    /// <summary>
    /// Builds a canvas over one four-process browser group and one singleton unless other rows are given. The
    /// windowed browser child is the group representative, so the root process must be found by walking up from it.
    /// </summary>
    private static ProcessTableCanvas CreateSemanticCanvas(
        ProcessIconService processIconService,
        bool useRootProcessForSemanticGroups,
        bool useRootProcessForSemanticSubgroups = false,
        ProcessRow[]? rows = null,
        bool groupWindowsProcesses = false)
    {
        List<ProcessColumnSetting> columnSettings = CreateColumnSettings();
        ProcessDataSchema schema = ProcessDataSchema.Create(columnSettings, ProcessTableColumnKind.Name);
        ProcessTableCanvas canvas = new(
            processIconService,
            schema,
            columnSettings,
            enableLiveColumnResizing: false,
            ProcessTreeDefaultState.Expanded,
            expandSemanticSectionsByDefault: true,
            useRootProcessForSemanticGroups,
            useRootProcessForSemanticSubgroups,
            groupWindowsProcesses,
            AppSettings.GridFontSizeDefault,
            TaskManagerGridFontWeight.Normal,
            AppSettings.GridRowSpacingDefault,
            TestPalettes.Default(),
            new TaskManagerWindowResources(),
            isLightTheme: false);
        try
        {
            ProcessSnapshotBuffer sourceSnapshot = GetPrivateField<ProcessSnapshotBuffer>(canvas, "_sourceSnapshot");
            WriteRows(sourceSnapshot, schema, rows ?? CreateRows());

            canvas.SetProcessGroupingStyle(ProcessGroupingStyle.Semantic);
            return canvas;
        }
        catch
        {
            canvas.Dispose();
            throw;
        }
    }

    private static ProcessRow[] CreateRows() =>
    [
        new(10, 100, -1, "browser.exe", BrowserPath, ProcessIndependentWindowState.None,
            BrowserRootPrivateBytes, RootBasePriority, ProcessStatus.EfficiencyMode),
        new(11, 200, 10, "browser.exe", BrowserPath, ProcessIndependentWindowState.Qualifying,
            BrowserWindowPrivateBytes, WindowBasePriority, ProcessStatus.Suspended),
        new(12, 300, 10, "alpha.exe", AlphaPath, ProcessIndependentWindowState.None,
            AlphaPrivateBytes, RootBasePriority),
        new(13, 350, 10, "zeta.exe", ZetaPath, ProcessIndependentWindowState.None,
            ZetaPrivateBytes, RootBasePriority),
        new(20, 400, -1, "other.exe", OtherPath, ProcessIndependentWindowState.Qualifying,
            PrivateBytes: 1_600, RootBasePriority)
    ];

    /// <summary>The default browser group and singleton with private memory in whole, distinct kibibytes.</summary>
    private static ProcessRow[] CreateKibibyteRows() =>
    [
        new(10, 100, -1, "browser.exe", BrowserPath, ProcessIndependentWindowState.None,
            PrivateBytes: 1 * 1_024, RootBasePriority),
        new(11, 200, 10, "browser.exe", BrowserPath, ProcessIndependentWindowState.Qualifying,
            PrivateBytes: 2 * 1_024, WindowBasePriority),
        new(12, 300, 10, "alpha.exe", AlphaPath, ProcessIndependentWindowState.None,
            PrivateBytes: 4 * 1_024, RootBasePriority),
        new(13, 350, 10, "zeta.exe", ZetaPath, ProcessIndependentWindowState.None,
            PrivateBytes: 8 * 1_024, RootBasePriority),
        new(20, 400, -1, "other.exe", OtherPath, ProcessIndependentWindowState.Qualifying,
            PrivateBytes: 16 * 1_024, RootBasePriority)
    ];

    private static void ShowPrivateMemoryLiveTotalInKibibytes(ProcessTableCanvas canvas)
    {
        ProcessColumnSetting setting = canvas.GetColumnSetting(ProcessTableColumnKind.PrivateMemory);
        setting.ShowLiveTotal = true;
        setting.MemoryUnit = ProcessMemoryUnit.Kilobytes;
        setting.MemorySuffix = "K";
        canvas.ApplyColumnProperties(setting);
    }

    private static string? GetPrivateMemoryLiveTotal(ProcessTableCanvas canvas) =>
        GetPrivateField<string?[]>(canvas, "_liveTotalTextsByColumn")[(int)ProcessTableColumnKind.PrivateMemory];

    /// <summary>Adds a child beneath alpha.exe, so alpha.exe heads a subgroup, and suspends alpha.exe.</summary>
    private static ProcessRow[] CreateRowsWithGrandchild() =>
    [
        new(10, 100, -1, "browser.exe", BrowserPath, ProcessIndependentWindowState.None,
            BrowserRootPrivateBytes, RootBasePriority, ProcessStatus.EfficiencyMode),
        new(11, 200, 10, "browser.exe", BrowserPath, ProcessIndependentWindowState.Qualifying,
            BrowserWindowPrivateBytes, WindowBasePriority),
        new(12, 300, 10, "alpha.exe", AlphaPath, ProcessIndependentWindowState.None,
            AlphaPrivateBytes, RootBasePriority, ProcessStatus.Suspended),
        new(13, 350, 10, "zeta.exe", ZetaPath, ProcessIndependentWindowState.None,
            ZetaPrivateBytes, RootBasePriority),
        new(14, 380, 12, "gamma.exe", GammaPath, ProcessIndependentWindowState.None,
            GammaPrivateBytes, RootBasePriority),
        new(20, 400, -1, "other.exe", OtherPath, ProcessIndependentWindowState.Qualifying,
            PrivateBytes: 1_600, RootBasePriority)
    ];

    /// <summary>One windowed app, one headless service and one svchost.exe from the system directory.</summary>
    private static ProcessRow[] CreateRowsWithWindowsProcess() =>
    [
        new(20, 400, -1, "other.exe", OtherPath, ProcessIndependentWindowState.Qualifying,
            PrivateBytes: 1_600, RootBasePriority),
        new(30, 500, -1, "svchost.exe", Path.Combine(Environment.SystemDirectory, "svchost.exe"),
            ProcessIndependentWindowState.None, PrivateBytes: 3_200, RootBasePriority),
        new(40, 600, -1, "service.exe", ServicePath, ProcessIndependentWindowState.None,
            PrivateBytes: 6_400, RootBasePriority)
    ];

    private static List<ProcessColumnSetting> CreateColumnSettings()
    {
        List<ProcessColumnSetting> settings = ProcessColumnSettings.CreateDefault();
        foreach (ProcessColumnSetting setting in settings)
        {
            setting.Visible = setting.Column is ProcessTableColumnKind.Name
                or ProcessTableColumnKind.ProcessID
                or ProcessTableColumnKind.Status
                or ProcessTableColumnKind.BasePriority
                or ProcessTableColumnKind.PrivateMemory;
        }

        return settings;
    }

    private static void WriteRows(ProcessSnapshotBuffer snapshot, ProcessDataSchema schema, ProcessRow[] rows)
    {
        snapshot.BeginWrite(schema, rows.Length);
        for (int rowIndex = 0; rowIndex < rows.Length; rowIndex++)
            WriteRow(snapshot, schema, rowIndex, rows[rowIndex]);
        snapshot.CompleteWrite(rows.Length);
    }

    private static void WriteRow(
        ProcessSnapshotBuffer snapshot,
        ProcessDataSchema schema,
        int rowIndex,
        ProcessRow row)
    {
        ProcessInstanceKey instanceKey = new(row.ProcessID, row.CreationTime);
        ProcessStaticData staticData = new()
        {
            InstanceKey = instanceKey,
            IsCreationTimeKnown = true,
            ParentProcessID = row.ParentProcessID,
            Image = new ProcessImageIdentity(
                key: row.Name,
                row.Name,
                row.ExecutablePath,
                description: string.Empty,
                iconSource: default),
            UserName = "user",
            UserSID = UserSID,
            SessionID = 1,
            NumericValues = new long[schema.StaticNumericCount],
            TextValues = new string?[schema.StaticTextCount]
        };
        long[] dynamicNumericValues = new long[schema.DynamicNumericCount];
        dynamicNumericValues[schema.GetDynamicNumericSlot(ProcessTableColumnKind.PrivateMemory)] = row.PrivateBytes;
        dynamicNumericValues[schema.GetDynamicNumericSlot(ProcessTableColumnKind.BasePriority)] = row.BasePriority;
        dynamicNumericValues[schema.GetDynamicNumericSlot(ProcessTableColumnKind.Status)] = (long)row.Status;
        ProcessGroupingFacts groupingFacts = new(
            instanceKey,
            IsCreationTimeKnown: true,
            row.ParentProcessID,
            row.Name,
            row.ExecutablePath,
            UserSID,
            SessionID: 1,
            PackageFullName: string.Empty,
            ApplicationUserModelID: null,
            IsApplicationUserModelIDAmbiguous: false,
            row.WindowState,
            IsCritical: false,
            IsProtected: false);
        snapshot.SetRow(
            rowIndex,
            staticData,
            dynamicNumericValues,
            new string?[schema.DynamicTextCount],
            groupingFacts);
    }

    private static List<(string Name, int ProcessID)> GetVisibleRows(ProcessTableCanvas canvas)
    {
        int[] visibleRowIndexes = GetPrivateField<int[]>(canvas, "_visibleRowIndexes");
        int visibleRowCount = GetPrivateField<int>(canvas, "_visibleRowCount");
        ProcessSnapshotBuffer snapshot = GetPrivateField<ProcessSnapshotBuffer>(canvas, "_snapshot");
        List<(string Name, int ProcessID)> rows = new(visibleRowCount);
        for (int visibleIndex = 0; visibleIndex < visibleRowCount; visibleIndex++)
        {
            ProcessStaticData row = Assert.IsType<ProcessStaticData>(
                snapshot.StaticRows[visibleRowIndexes[visibleIndex]]);
            rows.Add((row.Image.Name, row.ProcessID));
        }

        return rows;
    }

    private static long GetVisiblePrivateBytes(ProcessTableCanvas canvas, int visibleIndex)
    {
        int[] visibleRowIndexes = GetPrivateField<int[]>(canvas, "_visibleRowIndexes");
        ProcessSnapshotBuffer snapshot = GetPrivateField<ProcessSnapshotBuffer>(canvas, "_snapshot");
        return snapshot.GetDynamicNumeric(
            visibleRowIndexes[visibleIndex],
            ProcessTableColumnKind.PrivateMemory);
    }

    private static string GetVisibleCellText(
        ProcessTableCanvas canvas,
        int visibleIndex,
        ProcessTableColumnKind column)
    {
        int[] visibleRowIndexes = GetPrivateField<int[]>(canvas, "_visibleRowIndexes");
        return Assert.IsType<string>(InvokePrivate(
            canvas,
            methodName: "GetCellDisplayValue",
            visibleRowIndexes[visibleIndex],
            column));
    }

    /// <summary>Clicks a row, which toggles its tree the way a user click on any of its columns does.</summary>
    private static void ClickTreeRow(
        ProcessTableCanvas canvas,
        int visibleIndex,
        KeyModifiers modifiers = KeyModifiers.None) =>
        Assert.True(Assert.IsType<bool>(InvokePrivate(
            canvas,
            methodName: "TryHandleTreeRowClick",
            visibleIndex,
            modifiers)));

    /// <summary>
    /// Replays the live path of RefreshFrom: anchors the selected row, copies the new rows in and rebuilds, then
    /// reports whether the canvas asked the page to scroll after the row.
    /// </summary>
    private static bool LiveRefreshRaisesViewportAdjustment(
        ProcessTableCanvas canvas,
        long version,
        params ProcessRow[] rows)
    {
        ProcessViewportAnchor anchor = Assert.IsType<ProcessViewportAnchor>(
            InvokePrivate(canvas, methodName: "CaptureViewportAnchor"));
        ProcessSnapshotBuffer sourceSnapshot = GetPrivateField<ProcessSnapshotBuffer>(canvas, "_sourceSnapshot");
        WriteRows(sourceSnapshot, Assert.IsType<ProcessDataSchema>(sourceSnapshot.Schema), rows);
        bool raised = false;
        Action<ProcessViewportAnchorAdjustment> onAdjustment = _ => raised = true;
        canvas.ViewportAnchorAdjustmentRequested += onAdjustment;
        try
        {
            InvokePrivate(canvas, methodName: "RebuildFromCopiedSnapshot", rows.Length, version, anchor, false);
        }
        finally
        {
            canvas.ViewportAnchorAdjustmentRequested -= onAdjustment;
        }

        return raised;
    }

    private static T GetPrivateField<T>(ProcessTableCanvas canvas, string fieldName)
    {
        FieldInfo field = typeof(ProcessTableCanvas).GetField(
                              fieldName,
                              BindingFlags.Instance | BindingFlags.NonPublic)
                          ?? throw new InvalidOperationException(
                              $"Private field '{typeof(ProcessTableCanvas).FullName}.{fieldName}' was not found.");
        return Assert.IsType<T>(field.GetValue(canvas));
    }

    private static object? InvokePrivate(ProcessTableCanvas canvas, string methodName, params object[] arguments)
    {
        MethodInfo method = typeof(ProcessTableCanvas).GetMethod(
                                methodName,
                                BindingFlags.Instance | BindingFlags.NonPublic)
                            ?? throw new InvalidOperationException(
                                $"Private method '{typeof(ProcessTableCanvas).FullName}.{methodName}' was not found.");
        return method.Invoke(canvas, arguments);
    }

    private readonly record struct ProcessRow(
        int ProcessID,
        long CreationTime,
        int ParentProcessID,
        string Name,
        string ExecutablePath,
        ProcessIndependentWindowState WindowState,
        long PrivateBytes,
        long BasePriority,
        ProcessStatus Status = ProcessStatus.None);
}
