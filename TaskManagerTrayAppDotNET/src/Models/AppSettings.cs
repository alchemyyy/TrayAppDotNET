using System.Xml.Serialization;

namespace TaskManagerTrayAppDotNET.Models;

public enum TrayGraphStyle
{
    Current,
    Marquee
}

/// <summary>
/// The single tray graph choice of settings files written before each Performance device card chose whether its graph
/// shows in the tray icon; read only to migrate it.
/// </summary>
public enum LegacyTrayGraphDataSource
{
    CPUAverage,
    CPUHighestCore,
    Memory
}

public enum CPUPerformanceGraphView
{
    LogicalProcessors,
    OverallUtilization,
    DetailedView
}

public enum TaskManagerGridFontWeight
{
    Thin = 100,
    ExtraLight = 200,
    Light = 300,
    SemiLight = 350,
    Normal = 400,
    Medium = 500,
    SemiBold = 600,
    Bold = 700,
    ExtraBold = 800,
    Black = 900
}

[XmlRoot("AppSettings")]
public sealed class AppSettings : AppSettingsCommon<HotkeyBinding, HotkeyAction>
{
    public const double GridFontSizeDefault = 12;
    public const double GridFontSizeMinimum = 8.0;
    public const double GridFontSizeMaximum = 32.0;
    public const double GridRowSpacingDefault = 3.5;
    public const double GridRowSpacingMinimum = 0;
    public const double GridRowSpacingMaximum = 32;
    public const int GridRowHeightDefault = 19;
    public const int GridRowHeightMinimum = 14;
    public const int GridRowHeightMaximum = 64;

    private const double LegacyGridRowTextHeightMultiplier = 1.35;

    private bool _gridRowSpacingWasDeserialized;
    private bool _processGroupingStyleWasDeserialized;

    public AppSettings()
    {
        SuppressChangeNotification = true;
        UseWindows11SettingsNavigation = true;
        SuppressChangeNotification = false;
    }

    public bool EnableLiveDetailsColumnResizing
    {
        get;
        set => SetField(ref field, value);
    } = true;

    public bool CollapseSidebarWhenNarrow
    {
        get;
        set => SetField(ref field, value);
    } = true;

    public bool LeftAlignProcessSearchBar
    {
        get;
        set => SetField(ref field, value);
    }

    /// <summary>
    /// Custom sidebar width of the main window, or zero for its default. Separate from the settings window's
    /// <see cref="AppSettingsCommon.SettingsSidebarWidth"/>, and saved without rebuilding the main window.
    /// </summary>
    public double MainWindowSidebarWidth
    {
        get => _mainWindowSidebarWidth;
        set
        {
            if (_mainWindowSidebarWidth.Equals(value)) return;
            UpdateWithoutShellRefresh(() => _mainWindowSidebarWidth = value);
        }
    }

    private double _mainWindowSidebarWidth;

    /// <summary>The main window's sidebar width as the settings shell's resize handle reads and writes it.</summary>
    internal ISettingsSidebarWidthSettings MainWindowSidebar => new MainWindowSidebarWidthSettings(this);

    private sealed class MainWindowSidebarWidthSettings(AppSettings settings) : ISettingsSidebarWidthSettings
    {
        public double SettingsSidebarWidth
        {
            get => settings.MainWindowSidebarWidth;
            set => settings.MainWindowSidebarWidth = value;
        }
    }

    public bool GroupProcesses
    {
        get;
        set => SetField(ref field, value);
    } = true;

    public ProcessGroupingStyle ProcessGroupingStyle
    {
        get;
        set
        {
            _processGroupingStyleWasDeserialized = true;
            SetField(ref field, NormalizeProcessGroupingStyle(value));
        }
    } = ProcessGroupingStyle.Semantic;

    public ProcessTreeDefaultState ProcessTreeDefaultState
    {
        get;
        set => SetField(ref field, NormalizeProcessTreeDefaultState(value));
    } = ProcessTreeDefaultState.Collapsed;

    public bool ExpandSemanticSectionsByDefault
    {
        get;
        set => SetField(ref field, value);
    } = true;

    /// <summary>Gets whether a semantic group is headed by its root process, which shows the group totals.</summary>
    public bool UseRootProcessForSemanticGroups
    {
        get;
        set => SetField(ref field, value);
    } = true;

    /// <summary>Gets whether every process with children in a semantic group also shows its subtree totals.</summary>
    public bool UseRootProcessForSemanticSubgroups
    {
        get;
        set => SetField(ref field, value);
    } = true;

    /// <summary>
    /// Gets whether Windows processes get their own semantic section. Off files them under Apps or Background
    /// processes like any other process.
    /// </summary>
    public bool GroupWindowsProcesses
    {
        get;
        set => SetField(ref field, value);
    }

    /// <summary>Gets whether the Processes column chooser lists only the visible columns.</summary>
    public bool HideUnusedProcessColumns
    {
        get;
        set => SetField(ref field, value);
    }

    /// <summary>Gets whether double-clicking a Processes Command line cell widens it over its row.</summary>
    public bool EnableCommandLineExpansion
    {
        get;
        set => SetField(ref field, value);
    } = true;

    /// <summary>Gets whether a click on a Command line cell leaves a grouped row's tree as it is.</summary>
    public bool CommandLineClickSkipsTreeToggle
    {
        get;
        set => SetField(ref field, value);
    } = true;

    /// <summary>
    /// Gets whether Set priority and Set affinity on a root-process group row also change every process in its tree.
    /// </summary>
    public bool ApplyProcessActionsToSubprocesses
    {
        get;
        set => SetField(ref field, value);
    }

    public bool SkipRestartExplorerConfirmation
    {
        get;
        set => SetField(ref field, value);
    }

    public bool OverrideWindowsTaskManagerHotkey
    {
        get;
        set => SetField(ref field, value);
    }

    /// <summary>Gets whether an already-elevated app performs admin actions in-process instead of through the broker.</summary>
    public bool BypassElevationBrokerWhenElevated
    {
        get;
        set => SetField(ref field, value);
    }

    /// <summary>Gets whether a sign-in startup launch keeps the window minimized; manual starts always show it.</summary>
    public bool StartMinimized
    {
        get;
        set => SetField(ref field, value);
    }

    public bool AlwaysOnTop
    {
        get;
        set => SetField(ref field, value);
    }

    public bool CloseToTray
    {
        get;
        set => SetField(ref field, value);
    } = true;

    public bool MinimizeToTray
    {
        get;
        set => SetField(ref field, value);
    }

    public TrayGraphStyle TrayGraphStyle
    {
        get;
        set => SetField(ref field, NormalizeTrayGraphStyle(value));
    } = TrayGraphStyle.Marquee;

    public bool ShowTrayCPUHighestCoreTrace
    {
        get;
        set => SetField(ref field, value);
    }

    /// <summary>
    /// The tray graph data source an older settings file holds, which <see cref="NormalizeLoadedSettings"/> turns into
    /// device card tray graphs. Empty once loaded, so it is never written.
    /// </summary>
    [XmlElement("TrayGraphDataSource")]
    public List<LegacyTrayGraphDataSource> LegacyTrayGraphDataSources { get; set; } = [];

    public double GridFontSize
    {
        get;
        set => SetField(ref field, NormalizeGridFontSize(value));
    } = GridFontSizeDefault;

    public TaskManagerGridFontWeight GridFontWeight
    {
        get;
        set => SetField(ref field, NormalizeGridFontWeight(value));
    } = TaskManagerGridFontWeight.Normal;

    /// <summary>Retains absolute row height for compatibility with older settings files.</summary>
    public int GridRowHeight
    {
        get;
        set => SetField(ref field, Math.Clamp(value, GridRowHeightMinimum, GridRowHeightMaximum));
    } = GridRowHeightDefault;

    /// <summary>Gets the visible gap added to the measured process-row text height.</summary>
    public double GridRowSpacing
    {
        get;
        set
        {
            _gridRowSpacingWasDeserialized = true;
            SetField(ref field, NormalizeGridRowSpacing(value));
        }
    } = GridRowSpacingDefault;

    /// <summary>Gets the grid font size that a zoom reset returns to.</summary>
    public double GridFontSizeBaseline
    {
        get;
        set => SetField(ref field, NormalizeGridFontSize(value));
    } = GridFontSizeDefault;

    /// <summary>Gets the grid row spacing that a stretch reset returns to.</summary>
    public double GridRowSpacingBaseline
    {
        get;
        set => SetField(ref field, NormalizeGridRowSpacing(value));
    } = GridRowSpacingDefault;

    public int PerformanceHistoryLengthMinutes
    {
        get;
        set => SetField(
            ref field,
            PerformanceSamplingSettings.NormalizeHistoryLengthMinutes(value));
    } = PerformanceSamplingSettings.DefaultHistoryLengthMinutes;

    public int PerformanceSampleIntervalMilliseconds
    {
        get;
        set => SetField(
            ref field,
            PerformanceSamplingSettings.NormalizeSampleIntervalMilliseconds(value));
    } = PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds;

    /// <summary>
    /// Gets whether the Performance graphs' recent samples are saved at exit and restored at the next launch while
    /// they are still inside <see cref="PerformanceHistoryLengthMinutes"/>.
    /// </summary>
    public bool KeepPerformanceHistoryAcrossRestarts
    {
        get;
        set => SetField(ref field, value);
    } = true;

    public bool ShowPerformanceGraphUnderfill
    {
        get;
        set => SetField(ref field, value);
    } = true;

    /// <summary>
    /// Gets whether a Performance graph's hover line follows the pointer instead of locking to recorded samples. Its
    /// label reads the nearest recorded sample either way.
    /// </summary>
    public bool MovePerformanceGraphHoverFreely
    {
        get;
        set => SetField(ref field, value);
    } = true;

    public bool ShowCPUHighestCoreTrace
    {
        get;
        set => SetField(ref field, value);
    }

    public CPUPerformanceGraphView CPUPerformanceGraphView
    {
        get;
        set => SetField(ref field, NormalizeCPUPerformanceGraphView(value));
    } = CPUPerformanceGraphView.LogicalProcessors;

    public bool ShowMemoryModuleSerialNumbers
    {
        get;
        set => SetField(ref field, value);
    }

    /// <summary>Creation time, as a UTC FILETIME, of the newest memory error the user reset the count past.</summary>
    public long MemoryErrorsAcknowledgedFileTime
    {
        get;
        set => SetField(ref field, Math.Max(0, value));
    }

    /// <summary>System log record ID of the newest memory error the user reset the count past.</summary>
    public long MemoryErrorsAcknowledgedRecordID
    {
        get;
        set => SetField(ref field, Math.Max(0, value));
    }

    internal MemoryErrorAcknowledgement MemoryErrorAcknowledgement =>
        new(MemoryErrorsAcknowledgedFileTime, MemoryErrorsAcknowledgedRecordID);

    [XmlArray("ProcessHeaderButtonOrder")]
    [XmlArrayItem("Button")]
    public List<ProcessHeaderButtonKind> ProcessHeaderButtonOrder
    {
        get;
        set => SetField(ref field, ProcessHeaderButtonSettings.Normalize(value));
    } = ProcessHeaderButtonSettings.CreateDefault();

    [XmlArray("DetailsColumns")]
    [XmlArrayItem("Column")]
    public List<ProcessColumnSetting> DetailsColumns
    {
        get;
        set => SetField(ref field, ProcessColumnSettings.Normalize(value));
    } = ProcessColumnSettings.CreateDefault();

    [XmlArray("ProcessSavedSearches")]
    [XmlArrayItem("Search")]
    public List<SavedSearch> ProcessSavedSearches
    {
        get;
        set => SetField(ref field, SavedSearchCollection.Normalize(value));
    } = [];

    [XmlArray("AppHistorySavedSearches")]
    [XmlArrayItem("Search")]
    public List<SavedSearch> AppHistorySavedSearches
    {
        get;
        set => SetField(ref field, SavedSearchCollection.Normalize(value));
    } = [];

    [XmlArray("StartupAppsSavedSearches")]
    [XmlArrayItem("Search")]
    public List<SavedSearch> StartupAppsSavedSearches
    {
        get;
        set => SetField(ref field, SavedSearchCollection.Normalize(value));
    } = [];

    [XmlArray("UsersSavedSearches")]
    [XmlArrayItem("Search")]
    public List<SavedSearch> UsersSavedSearches
    {
        get;
        set => SetField(ref field, SavedSearchCollection.Normalize(value));
    } = [];

    [XmlArray("ServicesSavedSearches")]
    [XmlArrayItem("Search")]
    public List<SavedSearch> ServicesSavedSearches
    {
        get;
        set => SetField(ref field, SavedSearchCollection.Normalize(value));
    } = [];

    [XmlArray("PerformanceDevicePriority")]
    [XmlArrayItem("Kind")]
    public List<PerformanceDeviceKind> PerformanceDevicePriority
    {
        get;
        set => SetField(ref field, PerformanceDeviceOrdering.NormalizePriority(value));
    } = PerformanceDeviceOrdering.CreateDefaultPriority();

    [XmlArray("PerformanceDeviceOrder")]
    [XmlArrayItem("DeviceID")]
    public List<string> PerformanceDeviceOrder
    {
        get;
        set => SetField(ref field, PerformanceDeviceOrdering.NormalizeExplicitOrder(value));
    } = [];

    [XmlArray("PerformanceHardwareNameReplacementRules")]
    [XmlArrayItem("Rule")]
    public List<PerformanceHardwareNameReplacementRule> PerformanceHardwareNameReplacementRules
    {
        get;
        set => SetField(ref field, PerformanceHardwareNameReplacementRuleCollection.Normalize(value));
    } = [];

    [XmlArray("PerformanceDeviceCards")]
    [XmlArrayItem("Card")]
    public List<PerformanceDeviceCardCustomization> PerformanceDeviceCards
    {
        get;
        set => SetField(ref field, PerformanceDeviceCardCustomizationCollection.Normalize(value));
    } = [];

    [XmlArray("GPUPowerLimits")]
    [XmlArrayItem("GPU")]
    public List<GPUPowerLimitRecord> GPUPowerLimits
    {
        get;
        set => SetField(ref field, GPUPowerLimitCollection.Normalize(value));
    } = [];

    public override void OnTrayXmlDeserializing()
    {
        _gridRowSpacingWasDeserialized = false;
        _processGroupingStyleWasDeserialized = false;
        base.OnTrayXmlDeserializing();
    }

    public override void OnTrayXmlDeserialized()
    {
        if (!_gridRowSpacingWasDeserialized)
        {
            GridRowSpacing = GridRowHeight
                             - GridFontSize * LegacyGridRowTextHeightMultiplier;
        }

        // Settings written before grouping styles existed could only group by parent process
        if (!_processGroupingStyleWasDeserialized)
            ProcessGroupingStyle = ProcessGroupingStyle.ParentProcess;

        PerformanceHistoryLengthMinutes =
            PerformanceSamplingSettings.NormalizeHistoryLengthMinutes(
                PerformanceHistoryLengthMinutes);
        PerformanceSampleIntervalMilliseconds =
            PerformanceSamplingSettings.NormalizeSampleIntervalMilliseconds(
                PerformanceSampleIntervalMilliseconds);
        ProcessHeaderButtonOrder = ProcessHeaderButtonSettings.Normalize(ProcessHeaderButtonOrder);
        DetailsColumns = ProcessColumnSettings.Normalize(DetailsColumns);
        ProcessSavedSearches = SavedSearchCollection.Normalize(ProcessSavedSearches);
        AppHistorySavedSearches = SavedSearchCollection.Normalize(AppHistorySavedSearches);
        StartupAppsSavedSearches = SavedSearchCollection.Normalize(StartupAppsSavedSearches);
        UsersSavedSearches = SavedSearchCollection.Normalize(UsersSavedSearches);
        ServicesSavedSearches = SavedSearchCollection.Normalize(ServicesSavedSearches);
        PerformanceDevicePriority = PerformanceDeviceOrdering.NormalizePriority(PerformanceDevicePriority);
        PerformanceDeviceOrder = PerformanceDeviceOrdering.NormalizeExplicitOrder(PerformanceDeviceOrder);
        PerformanceHardwareNameReplacementRules =
            PerformanceHardwareNameReplacementRuleCollection.Normalize(
                PerformanceHardwareNameReplacementRules);
        PerformanceDeviceCards = PerformanceDeviceCardCustomizationCollection.Normalize(PerformanceDeviceCards);
        GPUPowerLimits = GPUPowerLimitCollection.Normalize(GPUPowerLimits);
        ProcessGroupingStyle = NormalizeProcessGroupingStyle(ProcessGroupingStyle);
        ProcessTreeDefaultState = NormalizeProcessTreeDefaultState(ProcessTreeDefaultState);
        base.OnTrayXmlDeserialized();
    }

    /// <summary>
    /// Turns the tray graph data source of an older settings file into device card tray graphs: Memory shows the
    /// memory graph instead of the CPU's, and the highest core keeps the CPU graph and turns on its highest core trace.
    /// </summary>
    protected override bool NormalizeLoadedSettings()
    {
        bool changed = base.NormalizeLoadedSettings();
        if (LegacyTrayGraphDataSources.Count == 0) return changed;

        switch (LegacyTrayGraphDataSources[^1])
        {
            case LegacyTrayGraphDataSource.Memory:
                SetShowsTrayGraph(CPUPerformanceSnapshot.StableDeviceID, PerformanceDeviceKind.CPU, isShown: false);
                SetShowsTrayGraph(MemoryPerformanceSnapshot.StableDeviceID, PerformanceDeviceKind.Memory, isShown: true);
                break;
            case LegacyTrayGraphDataSource.CPUHighestCore:
                ShowTrayCPUHighestCoreTrace = true;
                break;
        }

        LegacyTrayGraphDataSources = [];
        return true;
    }

    private void SetShowsTrayGraph(string deviceID, PerformanceDeviceKind kind, bool isShown)
    {
        PerformanceDeviceCardCustomization card =
            PerformanceDeviceCardCustomizationCollection.Find(PerformanceDeviceCards, deviceID)?.Clone()
            ?? new PerformanceDeviceCardCustomization { DeviceID = deviceID };
        card.SetShowsTrayGraph(kind, isShown);
        PerformanceDeviceCards = PerformanceDeviceCardCustomizationCollection.Replace(PerformanceDeviceCards, card);
    }

    /// <summary>Persists an already-applied header-button order without rebuilding the app shell.</summary>
    internal void UpdateProcessHeaderButtonOrder(IReadOnlyList<ProcessHeaderButtonKind> buttonOrder)
    {
        ArgumentNullException.ThrowIfNull(buttonOrder);
        List<ProcessHeaderButtonKind> normalized = ProcessHeaderButtonSettings.Normalize(buttonOrder);
        if (ProcessHeaderButtonOrder.SequenceEqual(normalized)) return;

        UpdateWithoutShellRefresh(() => ProcessHeaderButtonOrder = normalized);
    }

    /// <summary>Persists an already-applied width or order change without rebuilding the app shell.</summary>
    internal void UpdateDetailsColumnLayout(List<ProcessColumnSetting> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        UpdateWithoutShellRefresh(() => DetailsColumns = columns);
    }

#if DEBUG
    /// <summary>Updates live AXAML-backed widths in memory without persisting a development-time edit.</summary>
    internal void ApplyHotReloadedDetailsColumnLayout(List<ProcessColumnSetting> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);

        bool wasSuppressed = SuppressChangeNotification;
        SuppressChangeNotification = true;
        try
        {
            DetailsColumns = columns;
        }
        finally
        {
            SuppressChangeNotification = wasSuppressed;
        }
    }
#endif

    /// <summary>Persists the column chooser's unused-column filter without rebuilding the app shell.</summary>
    internal void UpdateHideUnusedProcessColumns(bool hideUnusedColumns)
    {
        if (HideUnusedProcessColumns == hideUnusedColumns) return;

        UpdateWithoutShellRefresh(() => HideUnusedProcessColumns = hideUnusedColumns);
    }

    /// <summary>Persists the group row's Apply to subprocesses choice without rebuilding the app shell.</summary>
    internal void UpdateApplyProcessActionsToSubprocesses(bool applyToSubprocesses)
    {
        if (ApplyProcessActionsToSubprocesses == applyToSubprocesses) return;

        UpdateWithoutShellRefresh(() => ApplyProcessActionsToSubprocesses = applyToSubprocesses);
    }

    /// <summary>Persists an already-applied Performance device reorder without rebuilding the app shell.</summary>
    internal void UpdatePerformanceDeviceOrder(List<string> deviceIDs)
    {
        ArgumentNullException.ThrowIfNull(deviceIDs);
        UpdateWithoutShellRefresh(() => PerformanceDeviceOrder = deviceIDs);
    }

    /// <summary>Persists a memory error count reset without rebuilding the app shell.</summary>
    internal void AcknowledgeMemoryErrors(MemoryErrorAcknowledgement acknowledgement)
    {
        if (acknowledgement == MemoryErrorAcknowledgement) return;

        UpdateWithoutShellRefresh(() =>
        {
            MemoryErrorsAcknowledgedFileTime = acknowledgement.TimeCreatedFileTime;
            MemoryErrorsAcknowledgedRecordID = acknowledgement.RecordID;
        });
    }

    /// <summary>Persists live Processes saved-search edits without rebuilding the application shell.</summary>
    internal void UpdateProcessSavedSearches(IReadOnlyList<SavedSearch> searches) =>
        UpdateSavedSearches(searches, ProcessSavedSearches, normalized => ProcessSavedSearches = normalized);

    /// <summary>Persists live App history saved-search edits without rebuilding the application shell.</summary>
    internal void UpdateAppHistorySavedSearches(IReadOnlyList<SavedSearch> searches) =>
        UpdateSavedSearches(searches, AppHistorySavedSearches, normalized => AppHistorySavedSearches = normalized);

    /// <summary>Persists live Startup apps saved-search edits without rebuilding the application shell.</summary>
    internal void UpdateStartupAppsSavedSearches(IReadOnlyList<SavedSearch> searches) =>
        UpdateSavedSearches(searches, StartupAppsSavedSearches, normalized => StartupAppsSavedSearches = normalized);

    /// <summary>Persists live Users saved-search edits without rebuilding the application shell.</summary>
    internal void UpdateUsersSavedSearches(IReadOnlyList<SavedSearch> searches) =>
        UpdateSavedSearches(searches, UsersSavedSearches, normalized => UsersSavedSearches = normalized);

    /// <summary>Persists live Services saved-search edits without rebuilding the application shell.</summary>
    internal void UpdateServicesSavedSearches(IReadOnlyList<SavedSearch> searches) =>
        UpdateSavedSearches(searches, ServicesSavedSearches, normalized => ServicesSavedSearches = normalized);

    private void UpdateSavedSearches(
        IReadOnlyList<SavedSearch> searches,
        IReadOnlyList<SavedSearch> current,
        Action<List<SavedSearch>> assign)
    {
        ArgumentNullException.ThrowIfNull(searches);
        List<SavedSearch> normalized = SavedSearchCollection.Normalize(searches);
        if (SavedSearchCollection.AreEquivalent(current, normalized)) return;

        UpdateWithoutShellRefresh(() => assign(normalized));
    }

    /// <summary>Persists the live CPU graph view without rebuilding the application shell.</summary>
    internal void UpdateCPUPerformanceGraphView(CPUPerformanceGraphView graphView)
    {
        CPUPerformanceGraphView normalized = NormalizeCPUPerformanceGraphView(graphView);
        if (CPUPerformanceGraphView == normalized) return;

        UpdateWithoutShellRefresh(() => CPUPerformanceGraphView = normalized);
    }

    /// <summary>
    /// Saves a power limit just read from a GPU's vendor library and turns watts on for it. Reading it was an explicit
    /// request, so it writes even with <see cref="AppSettingsCommon.Autosave"/> off.
    /// </summary>
    internal void UpdateGPUPowerLimit(string deviceInstanceID, string vbiosVersion, uint defaultLimitMilliwatts)
    {
        List<GPUPowerLimitRecord> records = [.. GPUPowerLimits];
        records.Add(new GPUPowerLimitRecord
        {
            DeviceInstanceID = deviceInstanceID,
            VBIOSVersion = vbiosVersion,
            DefaultLimitMilliwatts = defaultLimitMilliwatts,
            ShowWatts = true
        });
        UpdateWithoutShellRefresh(() => GPUPowerLimits = records);
        Save();
    }

    /// <summary>Switches a GPU with a saved power limit between watts and a percentage of that limit.</summary>
    internal void UpdateGPUShowPowerInWatts(string deviceInstanceID, bool showWatts)
    {
        GPUPowerLimitRecord? existing = GPUPowerLimitCollection.Find(GPUPowerLimits, deviceInstanceID);
        if (existing == null || existing.ShowWatts == showWatts) return;

        List<GPUPowerLimitRecord> records = [.. GPUPowerLimits];
        records.Add(new GPUPowerLimitRecord
        {
            DeviceInstanceID = existing.DeviceInstanceID,
            VBIOSVersion = existing.VBIOSVersion,
            DefaultLimitMilliwatts = existing.DefaultLimitMilliwatts,
            ShowWatts = showWatts
        });
        UpdateWithoutShellRefresh(() => GPUPowerLimits = records);
    }

    /// <summary>
    /// Persists Performance hardware-name rules edited in the settings window without rebuilding the app shell. An
    /// edit there is an explicit save, so it writes even with <see cref="AppSettingsCommon.Autosave"/> off.
    /// </summary>
    internal void UpdatePerformanceHardwareNameReplacementRules(
        List<PerformanceHardwareNameReplacementRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        UpdateWithoutShellRefresh(() => PerformanceHardwareNameReplacementRules = rules);
        Save();
    }

    /// <summary>
    /// Applies one Performance device card's customization, which the page shows at once, without rebuilding the app
    /// shell. <paramref name="save"/> writes the settings even with <see cref="AppSettingsCommon.Autosave"/> off, as an
    /// edit in the card's window is explicit; a color picker previews with it off and saves when it closes.
    /// </summary>
    internal void UpdatePerformanceDeviceCard(PerformanceDeviceCardCustomization card, bool save)
    {
        ArgumentNullException.ThrowIfNull(card);
        List<PerformanceDeviceCardCustomization> cards =
            PerformanceDeviceCardCustomizationCollection.Replace(PerformanceDeviceCards, card);
        UpdateWithoutShellRefresh(() => PerformanceDeviceCards = cards);
        if (save) Save();
    }

    /// <summary>Persists an already-applied grouping change without rebuilding the app shell.</summary>
    internal void UpdateGroupProcesses(bool groupProcesses) =>
        UpdateWithoutShellRefresh(() => GroupProcesses = groupProcesses);

    /// <summary>Persists already-applied grid typography without rebuilding the app shell.</summary>
    internal void UpdateGridMetrics(double fontSize, double rowHeight, double rowSpacing) =>
        UpdateWithoutShellRefresh(() =>
        {
            GridFontSize = fontSize;
            GridRowHeight = (int)Math.Round(rowHeight, MidpointRounding.AwayFromZero);
            GridRowSpacing = rowSpacing;
        });

    /// <summary>Persists a zoom baseline chosen from a grid without rebuilding the app shell.</summary>
    internal void UpdateGridFontSizeBaseline(double fontSize) =>
        UpdateWithoutShellRefresh(() => GridFontSizeBaseline = fontSize);

    /// <summary>Persists a stretch baseline chosen from a grid without rebuilding the app shell.</summary>
    internal void UpdateGridRowSpacingBaseline(double rowSpacing) =>
        UpdateWithoutShellRefresh(() => GridRowSpacingBaseline = rowSpacing);

    /// <summary>
    /// Applies a change the live UI already shows without the global notification that rebuilds the app shell.
    /// It then requests the implicit save that notification would have requested.
    /// </summary>
    private void UpdateWithoutShellRefresh(Action apply)
    {
        bool wasSuppressed = SuppressChangeNotification;
        SuppressChangeNotification = true;
        try
        {
            apply();
        }
        finally
        {
            SuppressChangeNotification = wasSuppressed;
        }

        if (!wasSuppressed) RequestSave();
    }

    public static string GetDefaultPath()
    {
        string appDirectory = GetDefaultDirectory();
        Directory.CreateDirectory(appDirectory);
        return Path.Combine(appDirectory, path2: "settings.xml");
    }

    public static string GetDefaultDirectory() => Program.AppLocalAppDataDirectory;

    public static AppSettings LoadOrDefault() => LoadOrDefault(GetDefaultPath());

    public static AppSettings LoadOrDefault(string path) => LoadOrCreate<AppSettings>(path);

    private static double NormalizeGridFontSize(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, GridFontSizeMinimum, GridFontSizeMaximum)
            : GridFontSizeDefault;

    private static double NormalizeGridRowSpacing(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, GridRowSpacingMinimum, GridRowSpacingMaximum)
            : GridRowSpacingDefault;

    internal static TaskManagerGridFontWeight NormalizeGridFontWeight(TaskManagerGridFontWeight value) =>
        Enum.IsDefined(value) ? value : TaskManagerGridFontWeight.Normal;

    private static TrayGraphStyle NormalizeTrayGraphStyle(TrayGraphStyle value) =>
        Enum.IsDefined(value) ? value : TrayGraphStyle.Marquee;

    private static CPUPerformanceGraphView NormalizeCPUPerformanceGraphView(
        CPUPerformanceGraphView value) =>
        Enum.IsDefined(value) ? value : CPUPerformanceGraphView.LogicalProcessors;

    private static ProcessGroupingStyle NormalizeProcessGroupingStyle(ProcessGroupingStyle value) =>
        value == ProcessGroupingStyle.Semantic
            ? ProcessGroupingStyle.Semantic
            : ProcessGroupingStyle.ParentProcess;

    private static ProcessTreeDefaultState NormalizeProcessTreeDefaultState(
        ProcessTreeDefaultState value) =>
        Enum.IsDefined(value) ? value : ProcessTreeDefaultState.Collapsed;
}
