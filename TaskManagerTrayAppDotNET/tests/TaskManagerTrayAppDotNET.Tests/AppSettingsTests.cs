using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.UI.ProcessesPage;
using TrayAppDotNETCommon.Models;
using TrayAppDotNETCommon.Serialization;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

public sealed class AppSettingsTests
{
    [Fact]
    public void RenderingBackendDefaultsToGPUPreferred()
    {
        AppSettings settings = new();

        Assert.Equal(TrayAppDotNETRenderingBackend.GPUPreferred, settings.RenderingBackend);
    }

    [Fact]
    public void TrayGraphDefaultsToAverageCPUMarquee()
    {
        AppSettings settings = new();

        Assert.Equal(TrayGraphStyle.Marquee, settings.TrayGraphStyle);
        Assert.Equal(TrayGraphDataSource.CPUAverage, settings.TrayGraphDataSource);
        Assert.False(settings.ShowTrayCPUHighestCoreTrace);
    }

    [Fact]
    public void ProcessGroupingDefaultsToEnabledSemanticStyleAndRoundTripsParentStyle()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.Equal(ProcessGroupingStyle.Semantic, settings.ProcessGroupingStyle);
        Assert.True(settings.GroupProcesses);
        Assert.Equal(ProcessTreeDefaultState.Collapsed, settings.ProcessTreeDefaultState);
        Assert.True(settings.ExpandSemanticSectionsByDefault);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.ProcessGroupingStyle = ProcessGroupingStyle.ParentProcess;
            settings.GroupProcesses = false;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(ProcessGroupingStyle.ParentProcess, loaded.ProcessGroupingStyle);
            Assert.False(loaded.GroupProcesses);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void SavedSemanticGroupingSurvivesALoadAndLegacyFilesKeepParentGrouping()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            TrayXmlSerializer.WriteFile(path, new AppSettings { Autosave = false });
            Assert.Equal(ProcessGroupingStyle.Semantic, AppSettings.LoadOrDefault(path).ProcessGroupingStyle);

            File.WriteAllText(path, contents: "<AppSettings />");
            Assert.Equal(ProcessGroupingStyle.ParentProcess, AppSettings.LoadOrDefault(path).ProcessGroupingStyle);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ProcessTreeExpansionDefaultsRoundTripAndRejectInvalidState()
    {
        AppSettings settings = new() { Autosave = false };
        settings.ProcessTreeDefaultState = (ProcessTreeDefaultState)int.MaxValue;
        Assert.Equal(ProcessTreeDefaultState.Collapsed, settings.ProcessTreeDefaultState);

        string path = Path.Combine(
            Path.GetTempPath(),
            $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.ProcessTreeDefaultState = ProcessTreeDefaultState.Expanded;
            settings.ExpandSemanticSectionsByDefault = true;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(ProcessTreeDefaultState.Expanded, loaded.ProcessTreeDefaultState);
            Assert.True(loaded.ExpandSemanticSectionsByDefault);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void RootProcessSemanticGroupsDefaultOnAndRoundTrip()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.True(settings.UseRootProcessForSemanticGroups);
        Assert.True(settings.UseRootProcessForSemanticSubgroups);

        string path = Path.Combine(
            Path.GetTempPath(),
            $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.UseRootProcessForSemanticGroups = false;
            settings.UseRootProcessForSemanticSubgroups = false;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.False(loaded.UseRootProcessForSemanticGroups);
            Assert.False(loaded.UseRootProcessForSemanticSubgroups);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void WindowsProcessesGroupDefaultsOffAndRoundTrips()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.False(settings.GroupWindowsProcesses);

        string path = Path.Combine(
            Path.GetTempPath(),
            $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.GroupWindowsProcesses = true;
            TrayXmlSerializer.WriteFile(path, settings);

            Assert.True(AppSettings.LoadOrDefault(path).GroupWindowsProcesses);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void GridBaselinesDefaultToTheGridDefaultsClampAndRoundTrip()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.Equal(AppSettings.GridFontSizeDefault, settings.GridFontSizeBaseline);
        Assert.Equal(AppSettings.GridRowSpacingDefault, settings.GridRowSpacingBaseline);

        settings.GridFontSizeBaseline = double.NaN;
        settings.GridRowSpacingBaseline = AppSettings.GridRowSpacingMaximum + 1;
        Assert.Equal(AppSettings.GridFontSizeDefault, settings.GridFontSizeBaseline);
        Assert.Equal(AppSettings.GridRowSpacingMaximum, settings.GridRowSpacingBaseline);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.GridFontSizeBaseline = 14.5;
            settings.GridRowSpacingBaseline = 6;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(expected: 14.5, loaded.GridFontSizeBaseline);
            Assert.Equal(expected: 6, loaded.GridRowSpacingBaseline);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void GridBaselinesSetFromATablePersistWithoutAGlobalShellNotification()
    {
        AppSettings settings = new() { Autosave = false };
        int changedCount = 0;
        List<string?> changedProperties = [];
        settings.Changed += () => changedCount++;
        settings.PropertyChanged += (_, eventArgs) => changedProperties.Add(eventArgs.PropertyName);

        settings.UpdateGridFontSizeBaseline(fontSize: 13);
        settings.UpdateGridRowSpacingBaseline(rowSpacing: 5);

        Assert.Equal(expected: 0, changedCount);
        Assert.Equal(expected: 13, settings.GridFontSizeBaseline);
        Assert.Equal(expected: 5, settings.GridRowSpacingBaseline);
        Assert.Equal(
            [nameof(AppSettings.GridFontSizeBaseline), nameof(AppSettings.GridRowSpacingBaseline)],
            changedProperties);
    }

    [Fact]
    public void LiveTotalAppearanceDefaultsClampAndRoundTrip()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.Equal(AppSettings.LiveTotalFontSizeDefault, settings.LiveTotalFontSize);
        Assert.Equal(TaskManagerGridFontWeight.Normal, settings.LiveTotalFontWeight);
        Assert.Equal(AppSettings.LiveTotalHorizontalScaleDefault, settings.LiveTotalHorizontalScale);
        Assert.Equal(AppSettings.LiveTotalTextGapDefault, settings.LiveTotalTextGap);
        Assert.False(settings.ShowLiveTotalsAboveColumnNames);
        Assert.Equal(ProcessLiveTotalAppearance.Default, ProcessLiveTotalAppearance.FromSettings(settings));

        settings.LiveTotalFontSize = AppSettings.LiveTotalFontSizeMaximum + 10;
        settings.LiveTotalFontWeight = (TaskManagerGridFontWeight)1;
        settings.LiveTotalHorizontalScale = 0;
        settings.LiveTotalTextGap = double.PositiveInfinity;
        Assert.Equal(AppSettings.LiveTotalFontSizeMaximum, settings.LiveTotalFontSize);
        Assert.Equal(TaskManagerGridFontWeight.Normal, settings.LiveTotalFontWeight);
        Assert.Equal(AppSettings.LiveTotalHorizontalScaleMinimum, settings.LiveTotalHorizontalScale);
        Assert.Equal(AppSettings.LiveTotalTextGapDefault, settings.LiveTotalTextGap);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.LiveTotalFontSize = 11;
            settings.LiveTotalFontWeight = TaskManagerGridFontWeight.SemiBold;
            settings.LiveTotalHorizontalScale = 0.9;
            settings.LiveTotalTextGap = 6;
            settings.ShowLiveTotalsAboveColumnNames = true;
            TrayXmlSerializer.WriteFile(path, settings);

            ProcessLiveTotalAppearance loaded =
                ProcessLiveTotalAppearance.FromSettings(AppSettings.LoadOrDefault(path));

            Assert.Equal(
                new ProcessLiveTotalAppearance(
                    FontSize: 11,
                    TaskManagerGridFontWeight.SemiBold,
                    HorizontalScale: 0.9,
                    TextGap: 6,
                    ShowAboveColumnNames: true),
                loaded);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void HideUnusedProcessColumnsDefaultsOffAndPersistsWithoutAGlobalShellNotification()
    {
        AppSettings settings = new() { Autosave = false };
        int changedCount = 0;
        settings.Changed += () => changedCount++;
        Assert.False(settings.HideUnusedProcessColumns);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.UpdateHideUnusedProcessColumns(hideUnusedColumns: true);
            TrayXmlSerializer.WriteFile(path, settings);

            Assert.Equal(expected: 0, changedCount);
            Assert.True(AppSettings.LoadOrDefault(path).HideUnusedProcessColumns);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LegacyGroupProcessesSettingUsesParentProcessStyle()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(
                path,
                contents: "<AppSettings><GroupProcesses>true</GroupProcesses></AppSettings>");

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.True(loaded.GroupProcesses);
            Assert.Equal(ProcessGroupingStyle.ParentProcess, loaded.ProcessGroupingStyle);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void GroupingStyleAndHeaderToggleRoundTripIndependently()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(
                path,
                contents:
                "<AppSettings><ProcessGroupingStyle>Semantic</ProcessGroupingStyle>"
                + "<GroupProcesses>false</GroupProcesses></AppSettings>");

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(ProcessGroupingStyle.Semantic, loaded.ProcessGroupingStyle);
            Assert.False(loaded.GroupProcesses);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LiveGroupProcessesUpdateAvoidsGlobalShellNotification()
    {
        AppSettings settings = new() { Autosave = false };
        int changedCount = 0;
        settings.Changed += () => changedCount++;

        settings.UpdateGroupProcesses(groupProcesses: true);

        Assert.Equal(expected: 0, changedCount);
        Assert.True(settings.GroupProcesses);
    }

    [Fact]
    public void ProcessHeaderButtonsDefaultToCurrentLeftToRightOrder()
    {
        AppSettings settings = new();

        Assert.Equal(
            [
                ProcessHeaderButtonKind.RunNewTask,
                ProcessHeaderButtonKind.Columns,
                ProcessHeaderButtonKind.EndTask,
                ProcessHeaderButtonKind.RestartExplorer
            ],
            settings.ProcessHeaderButtonOrder);
    }

    [Fact]
    public void ProcessHeaderButtonNormalizationRemovesInvalidDuplicatesAndAppendsMissingButtons()
    {
        List<ProcessHeaderButtonKind> normalized = ProcessHeaderButtonSettings.Normalize(
        [
            ProcessHeaderButtonKind.EndTask,
            (ProcessHeaderButtonKind)int.MaxValue,
            ProcessHeaderButtonKind.EndTask
        ]);

        Assert.Equal(
            [
                ProcessHeaderButtonKind.EndTask,
                ProcessHeaderButtonKind.RunNewTask,
                ProcessHeaderButtonKind.Columns,
                ProcessHeaderButtonKind.RestartExplorer
            ],
            normalized);
    }

    [Fact]
    public void EquivalentProcessHeaderButtonOrderDoesNotRaiseChangeNotifications()
    {
        AppSettings settings = new() { Autosave = false };
        int propertyChangedCount = 0;
        int changedCount = 0;
        settings.PropertyChanged += (_, _) => propertyChangedCount++;
        settings.Changed += () => changedCount++;

        settings.UpdateProcessHeaderButtonOrder(ProcessHeaderButtonSettings.CreateDefault());

        Assert.Equal(expected: 0, propertyChangedCount);
        Assert.Equal(expected: 0, changedCount);
    }

    [Fact]
    public void UpdatedProcessHeaderButtonOrderSuppressesGlobalShellChangeNotification()
    {
        AppSettings settings = new() { Autosave = false };
        int propertyChangedCount = 0;
        int changedCount = 0;
        settings.PropertyChanged += (_, _) => propertyChangedCount++;
        settings.Changed += () => changedCount++;

        settings.UpdateProcessHeaderButtonOrder(
        [
            ProcessHeaderButtonKind.EndTask,
            ProcessHeaderButtonKind.Columns,
            ProcessHeaderButtonKind.RunNewTask,
            ProcessHeaderButtonKind.RestartExplorer
        ]);

        Assert.Equal(expected: 1, propertyChangedCount);
        Assert.Equal(expected: 0, changedCount);
        Assert.Equal(ProcessHeaderButtonKind.EndTask, settings.ProcessHeaderButtonOrder[0]);
    }

    [Fact]
    public void ProcessHeaderButtonOrderRoundTripsThroughSettingsXml()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            AppSettings settings = new()
            {
                Autosave = false,
                ProcessHeaderButtonOrder =
                [
                    ProcessHeaderButtonKind.EndTask,
                    ProcessHeaderButtonKind.Columns,
                    ProcessHeaderButtonKind.RunNewTask,
                    ProcessHeaderButtonKind.RestartExplorer
                ]
            };
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(settings.ProcessHeaderButtonOrder, loaded.ProcessHeaderButtonOrder);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LegacySettingsWithoutProcessHeaderButtonOrderUseDefaults()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(
                path,
                contents: """
                          <?xml version="1.0" encoding="utf-8"?>
                          <AppSettings>
                            <AlwaysOnTop>true</AlwaysOnTop>
                          </AppSettings>
                          """);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(ProcessHeaderButtonSettings.CreateDefault(), loaded.ProcessHeaderButtonOrder);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PerformanceDeviceOrderingDefaultsToPriorityWithoutAnExplicitOrder()
    {
        AppSettings settings = new();

        Assert.Equal(PerformanceDeviceOrdering.DefaultPriority, settings.PerformanceDevicePriority);
        Assert.Empty(settings.PerformanceDeviceOrder);
    }

    [Fact]
    public void PerformanceSamplingSettingsDefaultAndClampAtAssignment()
    {
        AppSettings settings = new() { Autosave = false };

        Assert.Equal(
            PerformanceSamplingSettings.DefaultHistoryLengthMinutes,
            settings.PerformanceHistoryLengthMinutes);
        Assert.Equal(
            PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds,
            settings.PerformanceSampleIntervalMilliseconds);

        settings.PerformanceHistoryLengthMinutes = int.MinValue;
        settings.PerformanceSampleIntervalMilliseconds = int.MaxValue;

        Assert.Equal(
            PerformanceSamplingSettings.MinimumHistoryLengthMinutes,
            settings.PerformanceHistoryLengthMinutes);
        Assert.Equal(
            PerformanceSamplingSettings.MaximumSampleIntervalMilliseconds,
            settings.PerformanceSampleIntervalMilliseconds);
    }

    [Fact]
    public void HardwareNameRuleEditsAreExplicitSavesEvenWithAutosaveOff()
    {
        using TempDirectory temp = new();
        // The settings store creates its folder on the first save
        string path = Path.Combine(temp.Combine("settings"), "settings.xml");
        AppSettings settings = AppSettings.LoadOrDefault(path);
        settings.Autosave = false;
        settings.Store!.Flush();

        settings.UpdatePerformanceHardwareNameReplacementRules(
        [
            new PerformanceHardwareNameReplacementRule
            {
                DeviceKind = PerformanceDeviceKind.Network, MatchPattern = "Adapter", Replacement = "NIC"
            }
        ]);
        settings.Store.Flush();

        AppSettings reloaded = TrayXmlSerializer.ReadFile<AppSettings>(path);
        Assert.Single(reloaded.PerformanceHardwareNameReplacementRules);
    }

    [Fact]
    public void ReadGPUPowerLimitSurvivesARestart()
    {
        using TempDirectory temp = new();
        string path = Path.Combine(temp.Combine("settings"), "settings.xml");
        AppSettings settings = AppSettings.LoadOrDefault(path);
        settings.UpdateGPUPowerLimit(@"PCI\VEN_10DE&DEV_2C02&SUBSYS_20961771&REV_A1\4&1", "98.03.3B.C0.AB", 360_000);
        settings.Store!.Flush();

        AppSettings restarted = AppSettings.LoadOrDefault(path);

        GPUPowerLimitRecord record = Assert.Single(restarted.GPUPowerLimits);
        Assert.Equal(expected: 360_000u, record.DefaultLimitMilliwatts);
        Assert.Equal(expected: "98.03.3B.C0.AB", record.VBIOSVersion);
        Assert.True(record.ShowWatts);
    }

    [Fact]
    public void ImplicitSavesWaitForAutosaveAndDetachedInstancesNeverWrite()
    {
        using TempDirectory temp = new();
        // The settings store creates its folder on the first save
        string path = Path.Combine(temp.Combine("settings"), "settings.xml");
        AppSettings settings = AppSettings.LoadOrDefault(path);
        settings.Autosave = false;
        settings.Store!.Flush();
        DateTime written = File.GetLastWriteTimeUtc(path);

        settings.GroupProcesses = !settings.GroupProcesses;
        settings.SaveOnExit();

        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Null(new AppSettings().Store);
    }

    [Fact]
    public void PerformanceSamplingChangesRaiseNormalSettingsNotifications()
    {
        AppSettings settings = new() { Autosave = false };
        List<string?> changedProperties = [];
        int changedCount = 0;
        settings.PropertyChanged += (_, eventArgs) =>
            changedProperties.Add(eventArgs.PropertyName);
        settings.Changed += () => changedCount++;

        settings.PerformanceHistoryLengthMinutes = 5;
        settings.PerformanceSampleIntervalMilliseconds = 2_000;

        Assert.Equal(
            [
                nameof(AppSettings.PerformanceHistoryLengthMinutes),
                nameof(AppSettings.PerformanceSampleIntervalMilliseconds)
            ],
            changedProperties);
        Assert.Equal(expected: 2, changedCount);
    }

    [Fact]
    public void PerformanceSamplingSettingsRoundTripThroughSettingsXml()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            AppSettings settings = new()
            {
                Autosave = false,
                PerformanceHistoryLengthMinutes = 15,
                PerformanceSampleIntervalMilliseconds = 2_500
            };
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(expected: 15, loaded.PerformanceHistoryLengthMinutes);
            Assert.Equal(expected: 2_500, loaded.PerformanceSampleIntervalMilliseconds);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void CPUHighestCoreTraceDefaultsDisabledAndRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.False(settings.ShowCPUHighestCoreTrace);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.ShowCPUHighestCoreTrace = true;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.True(loaded.ShowCPUHighestCoreTrace);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PerformanceHistoryKeptAcrossRestartsByDefaultAndRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.True(settings.KeepPerformanceHistoryAcrossRestarts);

        string path = Path.Combine(
            Path.GetTempPath(),
            $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.KeepPerformanceHistoryAcrossRestarts = false;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.False(loaded.KeepPerformanceHistoryAcrossRestarts);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PerformanceGraphUnderfillDefaultsEnabledAndRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.True(settings.ShowPerformanceGraphUnderfill);

        string path = Path.Combine(
            Path.GetTempPath(),
            $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.ShowPerformanceGraphUnderfill = false;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.False(loaded.ShowPerformanceGraphUnderfill);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PerformanceGraphHoverMovesFreelyByDefaultAndRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.True(settings.MovePerformanceGraphHoverFreely);

        string path = Path.Combine(
            Path.GetTempPath(),
            $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.MovePerformanceGraphHoverFreely = false;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.False(loaded.MovePerformanceGraphHoverFreely);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void CPUPerformanceGraphViewDefaultsToLogicalProcessorsAndRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.Equal(
            CPUPerformanceGraphView.LogicalProcessors,
            settings.CPUPerformanceGraphView);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.CPUPerformanceGraphView = CPUPerformanceGraphView.DetailedView;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(
                CPUPerformanceGraphView.DetailedView,
                loaded.CPUPerformanceGraphView);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LiveCPUPerformanceGraphViewUpdateAvoidsGlobalShellNotification()
    {
        AppSettings settings = new() { Autosave = false };
        int propertyChangedCount = 0;
        int changedCount = 0;
        settings.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName == nameof(AppSettings.CPUPerformanceGraphView))
                propertyChangedCount++;
        };
        settings.Changed += () => changedCount++;

        settings.UpdateCPUPerformanceGraphView(CPUPerformanceGraphView.DetailedView);

        Assert.Equal(expected: 1, propertyChangedCount);
        Assert.Equal(expected: 0, changedCount);
        Assert.Equal(
            CPUPerformanceGraphView.DetailedView,
            settings.CPUPerformanceGraphView);
    }

    [Fact]
    public void PerformanceSamplingSettingsNormalizeOutOfRangeXml()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(
                path,
                contents: """
                          <?xml version="1.0" encoding="utf-8"?>
                          <AppSettings>
                            <PerformanceHistoryLengthMinutes>-100</PerformanceHistoryLengthMinutes>
                            <PerformanceSampleIntervalMilliseconds>2147483647</PerformanceSampleIntervalMilliseconds>
                          </AppSettings>
                          """);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(
                PerformanceSamplingSettings.MinimumHistoryLengthMinutes,
                loaded.PerformanceHistoryLengthMinutes);
            Assert.Equal(
                PerformanceSamplingSettings.MaximumSampleIntervalMilliseconds,
                loaded.PerformanceSampleIntervalMilliseconds);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LegacySettingsWithoutPerformanceSamplingValuesUseDefaults()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(path, contents: "<AppSettings />");

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(
                PerformanceSamplingSettings.DefaultHistoryLengthMinutes,
                loaded.PerformanceHistoryLengthMinutes);
            Assert.Equal(
                PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds,
                loaded.PerformanceSampleIntervalMilliseconds);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PerformanceDeviceOrderingRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new()
        {
            Autosave = false,
            PerformanceDevicePriority =
            [
                PerformanceDeviceKind.Disk,
                PerformanceDeviceKind.Network,
                PerformanceDeviceKind.GPU,
                PerformanceDeviceKind.Memory,
                PerformanceDeviceKind.CPU
            ],
            PerformanceDeviceOrder = ["disk:1", "cpu", "gpu:0"]
        };

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(settings.PerformanceDevicePriority, loaded.PerformanceDevicePriority);
            Assert.Equal(settings.PerformanceDeviceOrder, loaded.PerformanceDeviceOrder);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PerformanceDeviceOrderingNormalizesCorruptSettingsXml()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(
                path,
                contents: """
                          <?xml version="1.0" encoding="utf-8"?>
                          <AppSettings>
                            <PerformanceDevicePriority>
                              <Kind>Disk</Kind>
                              <Kind>2147483647</Kind>
                              <Kind>Disk</Kind>
                              <Kind>CPU</Kind>
                            </PerformanceDevicePriority>
                            <PerformanceDeviceOrder>
                              <DeviceID> gpu:0 </DeviceID>
                              <DeviceID></DeviceID>
                              <DeviceID>gpu:0</DeviceID>
                              <DeviceID>disk:0</DeviceID>
                            </PerformanceDeviceOrder>
                          </AppSettings>
                          """);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(
                [
                    PerformanceDeviceKind.Disk,
                    PerformanceDeviceKind.CPU,
                    PerformanceDeviceKind.Memory,
                    PerformanceDeviceKind.GPU,
                    PerformanceDeviceKind.Network
                ],
                loaded.PerformanceDevicePriority);
            Assert.Equal(["gpu:0", "disk:0"], loaded.PerformanceDeviceOrder);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LegacyAndExplicitlyEmptyPriorityXmlUseTheCompleteDefault()
    {
        string legacyPath = Path.Combine(
            Path.GetTempPath(),
            $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        string emptyPath = Path.Combine(
            Path.GetTempPath(),
            $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(legacyPath, contents: "<AppSettings />");
            File.WriteAllText(
                emptyPath,
                contents: "<AppSettings><PerformanceDevicePriority /></AppSettings>");

            AppSettings legacy = AppSettings.LoadOrDefault(legacyPath);
            AppSettings explicitlyEmpty = AppSettings.LoadOrDefault(emptyPath);

            Assert.Equal(PerformanceDeviceOrdering.DefaultPriority, legacy.PerformanceDevicePriority);
            Assert.Equal(PerformanceDeviceOrdering.DefaultPriority, explicitlyEmpty.PerformanceDevicePriority);
        }
        finally
        {
            if (File.Exists(legacyPath)) File.Delete(legacyPath);
            if (File.Exists(emptyPath)) File.Delete(emptyPath);
        }
    }

    [Fact]
    public void AppliedPerformanceDeviceOrderDoesNotRaiseAGlobalSettingsRefresh()
    {
        AppSettings settings = new() { Autosave = false };
        int changedCount = 0;
        settings.Changed += () => changedCount++;

        settings.UpdatePerformanceDeviceOrder(["disk:0", "cpu", "memory"]);

        Assert.Equal(expected: 0, changedCount);
        Assert.Equal(["disk:0", "cpu", "memory"], settings.PerformanceDeviceOrder);
    }

    [Fact]
    public void PerformanceHardwareNameReplacementRulesRoundTripThroughSettingsXml()
    {
        AppSettings settings = new()
        {
            Autosave = false,
            PerformanceHardwareNameReplacementRules =
            [
                new PerformanceHardwareNameReplacementRule
                {
                    DeviceKind = PerformanceDeviceKind.Network,
                    MatchPattern = "^Intel\\(R\\) (.+)$",
                    Replacement = "$1"
                },
                new PerformanceHardwareNameReplacementRule
                {
                    DeviceKind = PerformanceDeviceKind.GPU,
                    MatchPattern = "^NVIDIA GeForce (.+)$",
                    Replacement = "GeForce $1"
                }
            ]
        };
        string path = Path.Combine(
            Path.GetTempPath(),
            $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Collection(
                loaded.PerformanceHardwareNameReplacementRules,
                rule =>
                {
                    Assert.Equal(PerformanceDeviceKind.Network, rule.DeviceKind);
                    Assert.Equal(expected: "^Intel\\(R\\) (.+)$", rule.MatchPattern);
                    Assert.Equal(expected: "$1", rule.Replacement);
                },
                rule =>
                {
                    Assert.Equal(PerformanceDeviceKind.GPU, rule.DeviceKind);
                    Assert.Equal(expected: "^NVIDIA GeForce (.+)$", rule.MatchPattern);
                    Assert.Equal(expected: "GeForce $1", rule.Replacement);
                });
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PerformanceDeviceCardCustomizationsRoundTripAndDropDefaults()
    {
        using TempDirectory temp = new();
        string path = Path.Combine(temp.Combine("settings"), "settings.xml");
        AppSettings settings = AppSettings.LoadOrDefault(path);
        settings.Autosave = false;
        settings.UpdatePerformanceDeviceCard(
            new PerformanceDeviceCardCustomization
            {
                DeviceID = "gpu:0",
                Title = "Main GPU",
                LineCount = 1,
                SecondLineFormat = "{power}",
                AccentColor = "#112233",
                DescriptionReplacements = [new PerformanceTextReplacementRule { MatchPattern = "^NVIDIA ", Replacement = "" }]
            },
            save: false);
        settings.UpdatePerformanceDeviceCard(
            new PerformanceDeviceCardCustomization { DeviceID = "cpu", Title = "Processor" },
            save: false);
        // A card reset to its defaults is removed rather than stored
        settings.UpdatePerformanceDeviceCard(new PerformanceDeviceCardCustomization { DeviceID = "cpu" }, save: true);
        settings.Store!.Flush();

        AppSettings restarted = AppSettings.LoadOrDefault(path);

        PerformanceDeviceCardCustomization card = Assert.Single(restarted.PerformanceDeviceCards);
        Assert.Equal(expected: "gpu:0", card.DeviceID);
        Assert.Equal(expected: "Main GPU", card.Title);
        Assert.Equal(expected: 1, card.LineCount);
        Assert.Equal(expected: string.Empty, card.FirstLineFormat);
        Assert.Equal(expected: "{power}", card.SecondLineFormat);
        Assert.Equal(expected: "#112233", card.AccentColor);
        PerformanceTextReplacementRule rule = Assert.Single(card.DescriptionReplacements);
        Assert.Equal(expected: "^NVIDIA ", rule.MatchPattern);
        Assert.Equal(expected: string.Empty, rule.Replacement);
    }

    [Fact]
    public void LiveHardwareNameRuleUpdatesAvoidAGlobalSettingsRefresh()
    {
        AppSettings settings = new() { Autosave = false };
        List<string?> changedProperties = [];
        int changedCount = 0;
        settings.PropertyChanged += (_, eventArgs) =>
            changedProperties.Add(eventArgs.PropertyName);
        settings.Changed += () => changedCount++;

        settings.UpdatePerformanceHardwareNameReplacementRules(
        [
            new PerformanceHardwareNameReplacementRule
            {
                DeviceKind = PerformanceDeviceKind.Network, MatchPattern = "Adapter", Replacement = "NIC"
            }
        ]);

        Assert.Equal(expected: 0, changedCount);
        Assert.Equal(
            [nameof(AppSettings.PerformanceHardwareNameReplacementRules)],
            changedProperties);
        PerformanceHardwareNameReplacementRule rule =
            Assert.Single(settings.PerformanceHardwareNameReplacementRules);
        Assert.Equal(PerformanceDeviceKind.Network, rule.DeviceKind);
        Assert.Equal(expected: "Adapter", rule.MatchPattern);
        Assert.Equal(expected: "NIC", rule.Replacement);
    }

    [Fact]
    public void TrayGraphSettingsNormalizeAndRoundTripThroughSettingsXml()
    {
        AppSettings settings = new()
        {
            Autosave = false,
            TrayGraphStyle = (TrayGraphStyle)int.MaxValue,
            TrayGraphDataSource = (TrayGraphDataSource)int.MaxValue
        };
        Assert.Equal(TrayGraphStyle.Marquee, settings.TrayGraphStyle);
        Assert.Equal(TrayGraphDataSource.CPUAverage, settings.TrayGraphDataSource);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.TrayGraphStyle = TrayGraphStyle.Current;
            settings.TrayGraphDataSource = TrayGraphDataSource.Memory;
            settings.ShowTrayCPUHighestCoreTrace = true;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(TrayGraphStyle.Current, loaded.TrayGraphStyle);
            Assert.Equal(TrayGraphDataSource.Memory, loaded.TrayGraphDataSource);
            Assert.True(loaded.ShowTrayCPUHighestCoreTrace);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void SubmenuDelayDefaultsToCustom150Milliseconds()
    {
        AppSettings settings = new();

        Assert.False(settings.UseSystemSubmenuShowDelay);
        Assert.Equal(expected: 150, settings.SubmenuShowDelayMs);
    }

    [Fact]
    public void SubmenuDelayRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.UseSystemSubmenuShowDelay = true;
            settings.SubmenuShowDelayMs = 275;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.True(loaded.UseSystemSubmenuShowDelay);
            Assert.Equal(expected: 275, loaded.SubmenuShowDelayMs);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void GridFontWeightDefaultsToNormalAndRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.Equal(TaskManagerGridFontWeight.Normal, settings.GridFontWeight);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.GridFontWeight = TaskManagerGridFontWeight.SemiBold;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(TaskManagerGridFontWeight.SemiBold, loaded.GridFontWeight);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void GridRowSpacingDefaultsAndRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.Equal(AppSettings.GridRowSpacingDefault, settings.GridRowSpacing);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.GridRowSpacing = 7.25;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(expected: 7.25, loaded.GridRowSpacing);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LegacyOverlappingGridRowHeightMigratesToZeroSpacing()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(
                path,
                contents: """
                          <?xml version="1.0" encoding="utf-8"?>
                          <AppSettings>
                            <GridFontSize>32</GridFontSize>
                            <GridRowHeight>14</GridRowHeight>
                          </AppSettings>
                          """);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(AppSettings.GridRowSpacingMinimum, loaded.GridRowSpacing);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void WindowManagementDefaultsPreserveExistingTrayBehaviorAndRoundTrip()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.False(settings.AlwaysOnTop);
        Assert.True(settings.CloseToTray);
        Assert.False(settings.MinimizeToTray);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.AlwaysOnTop = true;
            settings.CloseToTray = false;
            settings.MinimizeToTray = true;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.True(loaded.AlwaysOnTop);
            Assert.False(loaded.CloseToTray);
            Assert.True(loaded.MinimizeToTray);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void NarrowWindowSidebarCollapseDefaultsEnabledAndRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.True(settings.CollapseSidebarWhenNarrow);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.CollapseSidebarWhenNarrow = false;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.False(loaded.CollapseSidebarWhenNarrow);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ProcessSearchBarAlignmentDefaultsCenteredAndRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.False(settings.LeftAlignProcessSearchBar);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.LeftAlignProcessSearchBar = true;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.True(loaded.LeftAlignProcessSearchBar);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void EachSearchPageKeepsItsOwnSavedSearchesThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        settings.UpdateProcessSavedSearches([new SavedSearch { Name = "Browsers", Query = "chrome" }]);
        settings.UpdateAppHistorySavedSearches([new SavedSearch { Name = "Edge", Query = "msedge" }]);
        settings.UpdateStartupAppsSavedSearches([new SavedSearch { Name = "Teams", Query = "teams" }]);
        settings.UpdateUsersSavedSearches([new SavedSearch { Name = "Admin", Query = "administrator" }]);
        settings.UpdateServicesSavedSearches([new SavedSearch { Name = "Spooler", Query = "spool" }]);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal("chrome", Assert.Single(loaded.ProcessSavedSearches).Query);
            Assert.Equal("msedge", Assert.Single(loaded.AppHistorySavedSearches).Query);
            Assert.Equal("teams", Assert.Single(loaded.StartupAppsSavedSearches).Query);
            Assert.Equal("administrator", Assert.Single(loaded.UsersSavedSearches).Query);
            SavedSearch service = Assert.Single(loaded.ServicesSavedSearches);
            Assert.Equal("Spooler", service.Name);
            Assert.Equal("spool", service.Query);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ExplorerRestartConfirmationDefaultsEnabledAndSkipPreferenceRoundTrips()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.False(settings.SkipRestartExplorerConfirmation);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.SkipRestartExplorerConfirmation = true;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.True(loaded.SkipRestartExplorerConfirmation);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void WindowsTaskManagerHotkeyOverrideDefaultsDisabledAndRoundTrips()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.False(settings.OverrideWindowsTaskManagerHotkey);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.OverrideWindowsTaskManagerHotkey = true;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.True(loaded.OverrideWindowsTaskManagerHotkey);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void SettingsSidebarWidthDefaultsToSentinelAndRoundTripsThroughSettingsXml()
    {
        AppSettings settings = new() { Autosave = false };
        Assert.Equal(expected: 0, settings.SettingsSidebarWidth);

        string path = Path.Combine(Path.GetTempPath(), $"TaskManagerTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            settings.SettingsSidebarWidth = 337.5;
            TrayXmlSerializer.WriteFile(path, settings);

            AppSettings loaded = AppSettings.LoadOrDefault(path);

            Assert.Equal(expected: 337.5, loaded.SettingsSidebarWidth);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
