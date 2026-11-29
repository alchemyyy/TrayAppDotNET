using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using TaskManagerTrayAppDotNET.Services;
using TrayAppDotNETCommon.UI.ControlMapping;
using TrayAppDotNETCommon.Visuals;
using TaskManagerGlyphCatalog = TaskManagerTrayAppDotNET.Visuals.GlyphCatalog;

namespace TaskManagerTrayAppDotNET.UI.ProcessesPage;

internal enum ProcessCopyPreviewMode : byte
{
    None,
    Cell,
    Row
}

internal readonly record struct ProcessRowContextMenuRequest(
    ProcessEndTaskRequest EndTaskRequest,
    PixelPoint ScreenPosition,
    string CellCopyText,
    string RowCopyText)
{
    public ProcessTerminationTarget Target => EndTaskRequest.Processes[0].Target;

    public bool IsMultiple => EndTaskRequest.Count > 1;
}

/// <summary>
/// Composites bounded viewport rows from shared visible-column text layouts, and live numbers from glyph runs composed
/// out of a per-font cache of shaped characters.
/// </summary>
internal sealed class ProcessTableCanvas : TaskManagerGridControl
{
    [Flags]
    private enum RenderLayerMask : byte
    {
        None = 0,
        StaticRows = 1 << 0,
        DynamicRows = 1 << 1,
        Icons = 1 << 2,
        CopyPreview = 1 << 3,
        Chrome = 1 << 4,
        Header = 1 << 5,
        HeaderInteraction = 1 << 6,
        Selection = 1 << 7,
        Rows = StaticRows | DynamicRows,
        All = StaticRows | DynamicRows | Icons | CopyPreview | Chrome | Header | HeaderInteraction | Selection
    }

    private enum RenderLayerKind : byte
    {
        Selection,
        StaticRows,
        DynamicRows,
        Icons,
        CopyPreview,
        Chrome,
        Header,
        HeaderInteraction
    }

    private const int DynamicRefreshBatchSize = 16;
    private const int CellTextBufferLength = 64;
    private const int MaximumTextLayoutCharacters = 2_048;
    private const string RowTextMeasurementText = "Ag";
    private const string TextEllipsis = "\u2026";
    private const string ZeroText = "0";
    private const string ZeroMemoryText = "0 K";
    private const string ZeroCPUTimeText = "0:00:00";
    private const string UnavailableText = ProcessTableValuePresentation.UnavailableText;
    private const double BytesPerMebibyte = 1_048_576;
    private const double BytesPerMegabit = 1_000_000.0 / 8;

    // Pointer travel before a header press becomes a column drag; gesture behavior, so not an AXAML resource
    private const double HeaderDragThreshold = 4;

    private const int TreeLayoutValueMask = 0x1FF;
    private const int SemanticSectionLayoutFlag = 1 << 9;
    private const int SemanticSectionHeaderLayoutFlag = 1 << 10;
    private const int ProcessGroupingLayoutFlag = 1 << 11;
    private const int StackedHeaderLineCount = 2;

    private static readonly Typeface DefaultTableTypeface = new(TADNFontResolver.SegoeUIFamilyName);
    private static readonly CultureInfo TableCulture = CultureInfo.CurrentCulture;

    private readonly ProcessIconService _processIconService;
    private ProcessDataSchema _schema;
    private readonly TaskManagerWindowResources _resources;
    private readonly bool _isLightTheme;
    private readonly TaskManagerGridFontWeight _baseTableFontWeight;
    private readonly int[] _availableTableFontWeights;
    private readonly double _rowTextHeightScale;
    private Typeface _tableTypeface;
    private readonly Typeface _liveTotalTypeface;
    private readonly ProcessLiveTotalAppearance _liveTotalAppearance;
    private int _tableFontWeight;
    private readonly ProcessTableRenderLayer _selectionLayer;
    private readonly ProcessTableRenderLayer _staticRowsLayer;
    private readonly ProcessTableRenderLayer _dynamicRowsLayer;
    private readonly ProcessTableRenderLayer _iconsLayer;
    private readonly ProcessTableRenderLayer _copyPreviewLayer;
    private readonly ProcessTableRenderLayer _chromeLayer;
    private readonly ProcessTableRenderLayer _headerLayer;
    private readonly ProcessTableRenderLayer _headerInteractionLayer;
    private readonly ProcessHeaderHoverVisual _headerHoverLayer;
    private readonly Control[] _renderLayers;
    private ProcessTableMetrics _metrics;
    private ProcessTableVisualMetrics _visualMetrics;
#if DEBUG
    private ProcessTableAXAMLColumnWidths _axamlColumnWidths;
#endif
    private bool _hasDynamicColumns;
    private readonly bool _enableLiveColumnResizing;
    private readonly ProcessTreeDefaultState _processTreeDefaultState;
    private readonly bool _expandSemanticSectionsByDefault;
    private readonly bool _useRootProcessForSemanticGroups;
    private readonly bool _useRootProcessForSemanticSubgroups;
    private readonly bool _groupWindowsProcesses;
    private readonly ProcessSnapshotBuffer _sourceSnapshot = new();
    private readonly ProcessSnapshotBuffer _snapshot = new();
    private readonly Dictionary<ProcessInstanceKey, ProcessRowRenderCache> _renderCaches = new(256);
    private readonly Dictionary<ProcessSharedCellKey, SharedCellLayout> _sharedCellLayouts = new();
    private readonly List<SharedCellLayout> _sharedCellBuffer = new(8);
    private readonly List<CellTextLayout> _cellTextLayoutBuffer = new(8);
    private readonly Dictionary<ProcessInstanceKey, SyntheticStaticRow> _syntheticStaticRows = [];
    private readonly List<ProcessInstanceKey> _staleSyntheticStaticRowKeys = [];
    private long[] _syntheticDynamicNumericValues = [];
    private string?[] _syntheticDynamicTextValues = [];
    private int _syntheticStaticRowGeneration;
    private ProcessGroupingFacts[] _semanticGroupingFacts = [];
    private char[] _cellTextBuffer = new char[CellTextBufferLength];
    private ProcessTableGlyphText? _glyphText;
    private readonly List<ProcessInstanceKey> _staleProcessKeys = new(256);
    private readonly HashSet<ProcessInstanceKey> _collapsedProcesses = [];
    // A search starts fully expanded so every match shows, then tracks the trees collapsed while it is active
    private readonly HashSet<ProcessInstanceKey> _searchCollapsedProcesses = [];
    private readonly HashSet<ProcessInstanceKey> _initializedTreeExpansionStates = [];
    private readonly Dictionary<int, int> _rowIndexByProcessID = new(1_024);
    private readonly Dictionary<ProcessInstanceKey, int> _sourceRowIndexByInstance = new(1_024);
    private readonly Dictionary<ProcessInstanceKey, int> _rowIndexByInstance = new(1_024);
    private readonly Dictionary<SemanticProcessGroupKey, ProcessInstanceKey> _syntheticKeyByGroup = [];
    private readonly Dictionary<ProcessInstanceKey, ProcessInstanceKey[]> _membersBySyntheticKey = [];
    private readonly Dictionary<ProcessInstanceKey, ProcessInstanceKey[]> _groupMembersByRootKey = [];
    private readonly Dictionary<ProcessInstanceKey, ProcessInstanceKey> _rootLineKeyByProcess = [];
    private readonly HashSet<ProcessInstanceKey> _liveRootLineProcesses = [];
    private readonly List<ProcessInstanceKey> _staleRootLineProcesses = [];
    private readonly Dictionary<ProcessInstanceKey, int> _memberIndexByInstance = [];
    private readonly Dictionary<ProcessInstanceKey, ProcessInstanceKey?> _semanticParentByInstance = [];
    private readonly Dictionary<ProcessInstanceKey, SemanticProcessGroupClassification>
        _semanticClassificationByInstance = [];
    private readonly HashSet<ProcessInstanceKey> _warmProcessKeySet = [];
    private readonly HashSet<SemanticProcessGroupKey> _liveSemanticGroupKeys = [];
    private readonly List<SemanticProcessGroupKey> _staleSemanticGroupKeys = [];
    private readonly ProcessRowIndexComparer _rowComparer;
    private TextLayout _ascendingCaretText;
    private TextLayout _descendingCaretText;
    private TextLayout? _rootLineGlyphText;
    private double _rootLineGlyphFontSize;
#if DEBUG
    private Color _backgroundColor;
    private IBrush _backgroundBrush;
    private StatusGlyphBrushes _statusGlyphBrushes;
#else
    private readonly IBrush _backgroundBrush;
    private readonly StatusGlyphBrushes _statusGlyphBrushes;
#endif
    private readonly IBrush _foregroundBrush;
    private readonly IBrush _secondaryForegroundBrush;
    private readonly IBrush _selectionBackgroundBrush;
    private readonly IBrush _accentBrush;
    private readonly IBrush _borderBrush;
    private Pen _gridPen;
    private Pen _columnInteractionPen;
    private Pen _textUnderlinePen;
    private Pen _treeExpanderPen;
    private Thickness _selectionBorderThickness;
    private double _sortCaretRightMargin;
    private readonly long _totalPhysicalMemoryBytes;
    private readonly Action _refreshWarmDynamicDrawings;
    private readonly SearchValueResolver<int> _resolveSearchValue;
    private ProcessTableColumn[]? _liveResizeColumns;
    private TextUnderlineSegment[] _textUnderlineSegments;
    private List<ProcessColumnSetting> _columnSettings;
    private ProcessColumnSetting[] _settingsByColumn;
    private readonly string?[] _liveTotalTextsByColumn =
        new string?[ProcessTableColumnCatalog.Definitions.Length];
    private ProcessTableColumn[] _columns;
    private HeaderTextLayouts[] _headerTexts = [];
    private int[] _visibleRowIndexes = [];
    private int[] _treeOrderBuffer = [];
    private int[] _treeParentIndexes = [];
    private int[] _treeChildCounts = [];
    private int[] _treeChildStarts = [];
    private int[] _treeChildWriteOffsets = [];
    private int[] _treeChildren = [];
    private int[] _treeStackRows = [];
    private byte[] _treeStackDepths = [];
    private bool[] _treeStackHidden = [];
    private byte[] _treeVisited = [];
    private bool[] _filterIncludedRows = [];
    private byte[] _rowDepths = [];
    private bool[] _rowHasChildren = [];
    private SemanticProcessSectionRowKind[] _semanticSectionRowKinds = [];
    private byte[] _semanticRowClassifications = [];
    private bool[] _semanticGroupRootLines = [];
    private readonly int[] _semanticSectionSpacerRowIndexes = new int[SemanticProcessSections.Count];
    private readonly int[] _semanticSectionHeaderRowIndexes = new int[SemanticProcessSections.Count];
    private readonly int[] _semanticSectionEntryCounts = new int[SemanticProcessSections.Count];
    private readonly int[] _semanticSectionVisibleStarts = new int[SemanticProcessSections.Count];
    private int[] _warmProcessIDs = [];
    private int _rowCount;
    private int _visibleRowCount;
    private int _cacheGeneration;
    private int _gridMetricsGeneration = 1;
    private int _retainedFirstVisibleIndex = -1;
    private int _retainedLastVisibleIndexExclusive = -1;
    private int _warmRefreshCursor;
    private int _warmRefreshEnd;
    private long _snapshotVersion = -1;
    private string _filterText = string.Empty;
    private SearchQuery _filterQuery;
    private string? _publishedFilterError;
    private ProcessTableColumnKind _sortColumn = ProcessTableColumnKind.Name;
    private readonly HashSet<ProcessInstanceKey> _selectedProcesses = [];
    private ProcessInstanceKey? _selectedProcess;
    private ProcessInstanceKey? _selectionAnchorProcess;
    private IPointer? _capturedHeaderPointer;
    private HeaderInteractionMode _headerInteraction;
    private Point _headerPressPosition;
    private int _interactionColumnIndex = -1;
    private int _reorderInsertionIndex = -1;
    private int _hoveredHeaderColumnIndex = -1;
    private string? _statusToolTipText;
    private int _textUnderlineSegmentCount;
    private double _resizeInitialWidth;
    private double _resizePreviewWidth;
    private double _headerDragX;
    private double _headerPointerOffsetX;
    private ContextCopyRow[] _contextCopyRows = [];
    private ProcessTableColumnKind? _contextCopyColumn;
    private ProcessCopyPreviewMode _copyPreviewMode;
    private bool _sortDescending;
    private bool _isLiveColumnResizeActive;
    private bool _hasVisibleLiveTotals;
    private bool _dynamicRefreshScheduled;
    private bool _usesSemanticSections;
    private bool _hasSemanticGroupRootLines;
    private ProcessGroupingStyle _processGroupingStyle;
#if DEBUG
    private double _axamlFontSize;
    private double _axamlRowSpacing;
#endif
    private PendingColumnLayout? _pendingColumnLayout;
    private ProcessViewportAnchor? _pendingViewportAnchor;
    private ProcessRowHoverGeometry _publishedRowHoverGeometry;
    private bool _hasPublishedRowHoverGeometry;
    private bool _externalSubscriptionsAttached;
    private ProcessSnapshotService? _snapshotService;
    private bool _samplingActive;
    private SemanticProcessTreeState _semanticTreeState = new();
    private int _nextSyntheticProcessID = SemanticProcessSections.FirstGroupSyntheticProcessID;

    public ProcessTableCanvas(
        ProcessIconService processIconService,
        ProcessDataSchema schema,
        IReadOnlyList<ProcessColumnSetting> columnSettings,
        bool enableLiveColumnResizing,
        ProcessTreeDefaultState processTreeDefaultState,
        bool expandSemanticSectionsByDefault,
        bool useRootProcessForSemanticGroups,
        bool useRootProcessForSemanticSubgroups,
        bool groupWindowsProcesses,
        double gridFontSize,
        TaskManagerGridFontWeight gridFontWeight,
        double gridRowSpacing,
        ProcessLiveTotalAppearance liveTotalAppearance,
        SettingsPalette palette,
        TaskManagerWindowResources resources,
        bool isLightTheme)
    {
        ArgumentNullException.ThrowIfNull(processIconService);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(columnSettings);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(resources);

        Array.Fill(_semanticSectionVisibleStarts, value: -1);
        _processIconService = processIconService;
        _schema = schema;
        _resources = resources;
        _isLightTheme = isLightTheme;
        _baseTableFontWeight = gridFontWeight;
        _availableTableFontWeights = TaskManagerGridLayout.ResolveAvailableFontWeights(
            DefaultTableTypeface.FontFamily);
        _tableFontWeight = CalculateTableFontWeight(gridFontSize);
        _tableTypeface = CreateTableTypeface(_tableFontWeight);
        _liveTotalAppearance = NormalizeLiveTotalAppearance(liveTotalAppearance);
        _liveTotalTypeface = CreateTableTypeface((int)_liveTotalAppearance.FontWeight);
        _columnSettings = ProcessColumnSettings.Normalize(columnSettings);
        _settingsByColumn = CreateColumnSettingsIndex(_columnSettings);
        _hasVisibleLiveTotals = ProcessColumnSettings.HasVisibleLiveTotals(_columnSettings);
        Typeface referenceTypeface = CreateTableTypeface((int)gridFontWeight);
        _rowTextHeightScale = MeasureRowTextHeightScale(referenceTypeface);
        double gridRowHeight = CalculateRowHeight(gridFontSize, gridRowSpacing);
        _metrics = CreateTableMetrics(
            resources,
            ResolveHeaderHeight(),
            gridFontSize,
            gridRowHeight,
            _rowTextHeightScale);
        _visualMetrics = CreateVisualMetrics(resources);
#if DEBUG
        _axamlColumnWidths = CreateAXAMLColumnWidths(resources);
        _axamlFontSize = resources.AxamlProcessTable.FontSize;
        _axamlRowSpacing = resources.AxamlProcessTable.RowSpacing;
#endif
        _filterQuery = ProcessSearchColumns.Parse(filterText: null, _columnSettings);
        _resolveSearchValue = (rowIndex, column) => GetSearchColumnValue(rowIndex, (ProcessTableColumnKind)column);
        _columns = CreateColumns(_columnSettings);
        _hasDynamicColumns = ContainsLifetime(_columns, ProcessTableColumnLifetime.Dynamic);
        _enableLiveColumnResizing = enableLiveColumnResizing;
        _processTreeDefaultState = Enum.IsDefined(processTreeDefaultState)
            ? processTreeDefaultState
            : ProcessTreeDefaultState.Collapsed;
        _expandSemanticSectionsByDefault = expandSemanticSectionsByDefault;
        _useRootProcessForSemanticGroups = useRootProcessForSemanticGroups;
        _useRootProcessForSemanticSubgroups = useRootProcessForSemanticSubgroups;
        _groupWindowsProcesses = groupWindowsProcesses;
        _liveResizeColumns = enableLiveColumnResizing
            ? new ProcessTableColumn[_columns.Length]
            : null;
        _textUnderlineSegments = new TextUnderlineSegment[_columns.Length];
        _rowComparer = new ProcessRowIndexComparer(_snapshot, _schema);
        _sortCaretRightMargin = _visualMetrics.SortCaretRightMargin;
        _totalPhysicalMemoryBytes = NativeProcessInfo.ReadTotalPhysicalMemoryBytes();
        _refreshWarmDynamicDrawings = RefreshWarmDynamicDrawings;

        Color backgroundColor = resources.GridBackgroundColor(_isLightTheme);
#if DEBUG
        _backgroundColor = backgroundColor;
#endif
        _backgroundBrush = TrayAppDotNETSettingsUI.Brush(backgroundColor);
        _statusGlyphBrushes = new StatusGlyphBrushes(CreateStatusGlyphColors(resources, _isLightTheme));
        _foregroundBrush = TrayAppDotNETSettingsUI.Brush(palette.Foreground);
        _secondaryForegroundBrush = TrayAppDotNETSettingsUI.Brush(palette.SecondaryForeground);
        _selectionBackgroundBrush = TrayAppDotNETSettingsUI.Brush(palette.SearchListItemSelected);
        _accentBrush = TrayAppDotNETSettingsUI.Brush(palette.Accent);
        _borderBrush = TrayAppDotNETSettingsUI.Brush(palette.Border);
        _gridPen = new Pen(_borderBrush, _visualMetrics.GridLineThickness);
        _columnInteractionPen = new Pen(
            _accentBrush,
            _visualMetrics.ColumnInteractionLineThickness);
        _textUnderlinePen = new Pen(
            _foregroundBrush,
            _visualMetrics.TextUnderlineThickness);
        _treeExpanderPen = new Pen(
            _secondaryForegroundBrush,
            _visualMetrics.TreeExpanderLineThickness);
        _selectionBorderThickness = resources.AxamlProcessTable.SelectionBorderThickness;

        (_ascendingCaretText, _descendingCaretText) = CreateSortCaretTexts(
            _visualMetrics.SortCaretFontSize,
            _secondaryForegroundBrush);
        _headerTexts = CreateHeaderTexts(_columns);

        _selectionLayer = new ProcessTableRenderLayer(this, RenderLayerKind.Selection);
        _staticRowsLayer = new ProcessTableRenderLayer(this, RenderLayerKind.StaticRows);
        _dynamicRowsLayer = new ProcessTableRenderLayer(this, RenderLayerKind.DynamicRows);
        _iconsLayer = new ProcessTableRenderLayer(this, RenderLayerKind.Icons);
        _copyPreviewLayer = new ProcessTableRenderLayer(this, RenderLayerKind.CopyPreview);
        _chromeLayer = new ProcessTableRenderLayer(this, RenderLayerKind.Chrome);
        _headerLayer = new ProcessTableRenderLayer(this, RenderLayerKind.Header);
        _headerInteractionLayer = new ProcessTableRenderLayer(this, RenderLayerKind.HeaderInteraction);
        _headerHoverLayer = new ProcessHeaderHoverVisual(palette.Hover);
        _renderLayers =
        [
            _selectionLayer,
            _staticRowsLayer,
            _dynamicRowsLayer,
            _iconsLayer,
            _copyPreviewLayer,
            _chromeLayer,
            _headerHoverLayer,
            _headerLayer,
            _headerInteractionLayer
        ];

        ClipToBounds = true;
        Focusable = true;
        this.MapTo(ControlMap.Main.ProcessesPage.TableViewport.Table.ID);
        this.MapCommand(ControlMap.Main.ProcessesPage.TableViewport.Table.EndTask, RequestSelectedEndTask);
        this.MapCommand(ControlMap.Main.ProcessesPage.TableViewport.Table.CancelColumnDrag, CancelColumnDrag);
    }

    /// <summary>Attaches external notifications after the owning page is fully constructed.</summary>
    internal void AttachExternalSubscriptions()
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        if (_externalSubscriptionsAttached) return;

        _processIconService.IconsChanged += OnIconsChanged;
#if DEBUG
        GlyphCatalogHotReload.ResourcesReloaded += OnGlyphResourcesReloaded;
#endif
        _externalSubscriptionsAttached = true;
    }

    public event Action<ProcessTerminationTarget?>? SelectedProcessChanged;
    public event Action<ProcessRowHoverGeometry>? RowHoverGeometryChanged;
    public event Action<ProcessViewportAnchorAdjustment>? ViewportAnchorAdjustmentRequested;
    public event Action<ProcessTableColumnKind>? ColumnPropertiesRequested;
    public event Action<List<ProcessColumnSetting>>? ColumnLayoutChanged;
    public event Action<ProcessEndTaskRequest>? EndTaskRequested;
    public event Action<ProcessRowContextMenuRequest>? RowContextMenuRequested;
    public event Action? HeaderHeightChanged;

    /// <summary>Raised with the search's error message when it changes; <see langword="null"/> once valid.</summary>
    public event Action<string?>? FilterErrorChanged;

    private ProcessTableColumn[] DisplayColumns =>
        _isLiveColumnResizeActive ? _liveResizeColumns! : _columns;

    /// <summary>Gets whether live totals take their own header line above the column names.</summary>
    private bool StacksLiveTotals => _liveTotalAppearance.ShowAboveColumnNames && _hasVisibleLiveTotals;

    /// <summary>Gets the collapsed trees the view honors: the search's own set while a search is active.</summary>
    private HashSet<ProcessInstanceKey> ActiveCollapsedProcesses =>
        _filterQuery.IsEmpty ? _collapsedProcesses : _searchCollapsedProcesses;

    /// <summary>Returns the fixed retained visual stack rendered beneath the input canvas.</summary>
    public IReadOnlyList<Control> RenderLayers => _renderLayers;

    /// <summary>Returns the column header height, doubled while live totals are stacked above the names.</summary>
    public double HeaderHeight => _metrics.HeaderHeight;

    /// <summary>Returns the effective row height derived from rendered text and spacing.</summary>
    public double RowHeight => _metrics.RowHeight;

#if DEBUG
    /// <summary>Returns the currently rendered font size rather than the persisted startup value.</summary>
    public double GridFontSize => _metrics.FontSize;

    /// <summary>Returns the currently rendered gap between adjacent row text.</summary>
    public double GridRowSpacing => _metrics.RowHeight - _metrics.RowTextHeight;
#endif

    /// <summary>Applies font size and the requested gap between rendered text lines.</summary>
    public void SetGridTypography(double fontSize, double rowSpacing)
    {
        ProcessViewportAnchor? viewportAnchor = CaptureViewportAnchor();
        SetGridMetrics(fontSize, CalculateRowHeight(fontSize, rowSpacing));
        RestoreViewportAnchor(viewportAnchor);
    }

    protected override int TaskManagerGridRowCount => _visibleRowCount;
    protected override double TaskManagerGridHeaderHeight => _metrics.HeaderHeight;
    protected override double TaskManagerGridRowHeight => _metrics.RowHeight;
    protected override double TaskManagerGridFontSize => _metrics.FontSize;
    protected override double TaskManagerGridDefaultViewportHeight => _visualMetrics.DefaultViewportHeight;
    protected override bool CanResetTaskManagerGridZoom => _headerInteraction == HeaderInteractionMode.None;

    /// <summary>Returns the structural state consumed by the render-thread row-hover sampler.</summary>
    public ProcessRowHoverGeometry RowHoverGeometry => CreateRowHoverGeometry();

    public int? SelectedProcessID => _selectedProcess is { } process
                                     && _sourceRowIndexByInstance.ContainsKey(process)
        ? process.ProcessID
        : null;

    public int SelectedProcessCount => CountSelectedProcessInstances();

    public ProcessTerminationTarget? SelectedTerminationTarget => _selectedProcess is { } process
        && _sourceRowIndexByInstance.ContainsKey(process)
        ? new ProcessTerminationTarget(process.ProcessID, process.CreationTimeTicks)
        : null;

    public ProcessEndTaskRequest? SelectedEndTaskRequest
    {
        get
        {
            ProcessEndTaskItem[] selectedProcesses = CreateSelectedEndTaskItems();
            return selectedProcesses.Length == 0
                ? null
                : new ProcessEndTaskRequest(selectedProcesses);
        }
    }

    public ProcessTerminationTarget[] SelectedTerminationTargets => CreateSelectedTerminationTargets();

    /// <summary>Returns whether a snapshot has populated the rows, which a canvas built while hidden lacks.</summary>
    internal bool HasRows => _rowCount > 0;

    internal ProcessTableColumnKind SortColumn => _sortColumn;

    internal bool SortDescending => _sortDescending;

    /// <summary>Clears every selected process and its keyboard-driven action target.</summary>
    internal void ClearSelection() => ApplyPointerSelection(
        visibleIndex: -1,
        KeyModifiers.None);

    /// <summary>Restores a sort order captured from the canvas a shell rebuild replaced.</summary>
    internal void RestoreSort(ProcessTableColumnKind column, bool descending)
    {
        if (IsTaskManagerGridDisposed || FindColumn(_columns, column) < 0) return;
        if (column == _sortColumn && descending == _sortDescending) return;

        ApplySort(column, descending, viewportAnchor: null);
    }

    /// <summary>Restores identity-checked selections after a shared shell rebuild.</summary>
    internal void RestoreSelectedProcesses(
        IReadOnlyList<ProcessTerminationTarget> targets,
        ProcessTerminationTarget? activeTarget)
    {
        if (IsTaskManagerGridDisposed) return;
        ArgumentNullException.ThrowIfNull(targets);

        HashSet<ProcessInstanceKey> availableProcesses = new(_rowCount);
        for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
        {
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row != null) availableProcesses.Add(row.InstanceKey);
        }

        _selectedProcesses.Clear();
        for (int targetIndex = 0; targetIndex < targets.Count; targetIndex++)
        {
            ProcessTerminationTarget target = targets[targetIndex];
            ProcessInstanceKey candidate = new(target.ProcessID, target.CreationTimeFileTime);
            if (availableProcesses.Contains(candidate)) _selectedProcesses.Add(candidate);
        }

        ProcessInstanceKey? activeProcess = activeTarget is { } selectedTarget
            ? new ProcessInstanceKey(selectedTarget.ProcessID, selectedTarget.CreationTimeFileTime)
            : null;
        _selectedProcess = activeProcess.HasValue && _selectedProcesses.Contains(activeProcess.Value)
            ? activeProcess
            : FindFirstSelectedProcess();
        _selectionAnchorProcess = _selectedProcess;
        NotifySelectionChanged();
        UpdateSelectionOverlay();
        InvalidateLayers(RenderLayerMask.All);
    }

    /// <summary>Copies the newest compact snapshot and updates only changed retained row roots.</summary>
    public void RefreshFrom(ProcessSnapshotService snapshotService)
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        ArgumentNullException.ThrowIfNull(snapshotService);

        _snapshotService ??= snapshotService;
        // An anchor captured here tracks live data; a pending one belongs to a user-initiated projection change
        bool isLiveAnchor = _visibleRowCount > 0;
        ProcessViewportAnchor? viewportAnchor = isLiveAnchor
            ? CaptureViewportAnchor()
            : _pendingViewportAnchor;
        if (_pendingColumnLayout is { } pendingColumnLayout)
        {
            if (!snapshotService.TryCopyLatest(
                    _sourceSnapshot,
                    pendingColumnLayout.Schema.VisibleMask,
                    out int pendingCount,
                    out long pendingVersion))
                return;

            CommitPendingColumnLayout(
                pendingColumnLayout,
                pendingCount,
                pendingVersion,
                viewportAnchor);
            return;
        }

        if (!snapshotService.TryCopyLatest(
                _sourceSnapshot,
                _schema.VisibleMask,
                out int count,
                out long version))
            return;
        if (version == _snapshotVersion) return;

        RebuildFromCopiedSnapshot(count, version, viewportAnchor, followSectionChange: !isLiveAnchor);
    }

    private void RebuildFromCopiedSnapshot(
        int count,
        long version,
        ProcessViewportAnchor? viewportAnchor,
        bool followSectionChange)
    {
        _snapshotVersion = version;
        BuildPresentationSnapshot(count);
        EnsureRowCapacity(_rowCount);
        BuildLogicalParentIndexes();
        SynchronizeRenderCacheMembership();
        RebuildVisibleRows();
        EnsureSelectedProcessesStillExist();
        RefreshLiveTotalHeaders();
        InvalidateMeasure();
        RestoreViewportAnchor(viewportAnchor, followSectionChange);
        _pendingViewportAnchor = null;
        PublishWarmProcesses();
        UpdateRetainedDrawings();
        UpdateSelectionOverlay();
        RebuildCopyPreview();
        InvalidateLayers(RenderLayerMask.All);
    }

    private void BuildPresentationSnapshot(int sourceCount)
    {
        if (sourceCount != _sourceSnapshot.Count)
            throw new InvalidOperationException("The copied process count does not match its snapshot.");

        RebuildSourceRowIndex();
        ResetSemanticSectionPresentation();
        if (_processGroupingStyle != ProcessGroupingStyle.Semantic)
        {
            _snapshot.CopyFrom(_sourceSnapshot);
            _rowCount = sourceCount;
            _membersBySyntheticKey.Clear();
            _groupMembersByRootKey.Clear();
            _semanticParentByInstance.Clear();
            _semanticClassificationByInstance.Clear();
            _syntheticStaticRows.Clear();
            return;
        }

        if (_semanticGroupingFacts.Length < sourceCount)
            _semanticGroupingFacts = new ProcessGroupingFacts[_sourceSnapshot.StaticRows.Length];
        for (int rowIndex = 0; rowIndex < sourceCount; rowIndex++)
        {
            ProcessStaticData row = _sourceSnapshot.StaticRows[rowIndex]
                                    ?? throw new InvalidOperationException(
                                        "A source process row is missing static data.");
            ProcessGroupingFacts facts = _sourceSnapshot.GroupingFacts[rowIndex];
            _semanticGroupingFacts[rowIndex] = facts.InstanceKey == row.InstanceKey
                ? facts
                : CreateFallbackGroupingFacts(row);
        }

        // The builder copies the facts it keeps, so the buffer is reused
        SemanticProcessForest forest = SemanticProcessTreeBuilder.Build(
            new ArraySegment<ProcessGroupingFacts>(_semanticGroupingFacts, offset: 0, sourceCount),
            _semanticTreeState);
        _semanticTreeState = forest.RetainedState;

        // A multi-process group adds one synthetic row, or with subgroups up to one Root line per member with
        // children, and at most all but one member can have children
        bool includesSubgroups = _useRootProcessForSemanticGroups && _useRootProcessForSemanticSubgroups;
        int syntheticCount = 0;
        for (int groupIndex = 0; groupIndex < forest.Groups.Length; groupIndex++)
        {
            SemanticProcessGroup group = forest.Groups[groupIndex];
            if (group.Nodes.Length > 1) syntheticCount += includesSubgroups ? group.Nodes.Length - 1 : 1;
            _semanticSectionEntryCounts[(int)GetSectionClassification(group)]++;
        }

        int sectionRowCount = 0;
        for (int sectionIndex = 0; sectionIndex < SemanticProcessSections.Count; sectionIndex++)
        {
            SemanticProcessGroupClassification classification =
                SemanticProcessSections.GetClassification(sectionIndex);
            if (_semanticSectionEntryCounts[(int)classification] > 0)
                sectionRowCount += SemanticProcessSections.RowsPerSection;
        }

        ProcessDataSchema schema = _sourceSnapshot.Schema
                                   ?? throw new InvalidOperationException(
                                       "The source process snapshot has no schema.");
        _snapshot.BeginWrite(
            schema,
            checked(sourceCount + syntheticCount + sectionRowCount));
        EnsureSyntheticDynamicValueCapacity(schema);
        _syntheticStaticRowGeneration = unchecked(_syntheticStaticRowGeneration + 1);
        Array.Copy(_sourceSnapshot.StaticRows, _snapshot.StaticRows, sourceCount);
        Array.Copy(_sourceSnapshot.GroupingFacts, _snapshot.GroupingFacts, sourceCount);
        Array.Copy(
            _sourceSnapshot.DynamicNumericValues,
            _snapshot.DynamicNumericValues,
            checked(sourceCount * schema.DynamicNumericCount));
        Array.Copy(
            _sourceSnapshot.DynamicTextValues,
            _snapshot.DynamicTextValues,
            checked(sourceCount * schema.DynamicTextCount));

        _membersBySyntheticKey.Clear();
        _groupMembersByRootKey.Clear();
        _semanticParentByInstance.Clear();
        _semanticClassificationByInstance.Clear();
        _liveSemanticGroupKeys.Clear();
        _liveRootLineProcesses.Clear();
        int presentationRowIndex = sourceCount;
        for (int groupIndex = 0; groupIndex < forest.Groups.Length; groupIndex++)
        {
            SemanticProcessGroup group = forest.Groups[groupIndex];
            if (group.Nodes.Length == 1)
            {
                AddSemanticGroupNodes(group, groupHeadingInstanceKey: null);
                continue;
            }

            if (_useRootProcessForSemanticGroups)
            {
                ProcessInstanceKey rootInstanceKey = SemanticProcessGroupRoots.ResolveRootInstanceKey(forest, group);
                AddSemanticGroupNodes(group, rootInstanceKey);
                AppendSemanticRootLines(group, rootInstanceKey, schema, ref presentationRowIndex);
                continue;
            }

            ProcessInstanceKey groupInstanceKey = GetOrCreateSyntheticInstanceKey(group.Key);
            _liveSemanticGroupKeys.Add(group.Key);
            int[] memberRowIndexes = new int[group.Nodes.Length];
            ProcessInstanceKey[] memberInstanceKeys = new ProcessInstanceKey[group.Nodes.Length];
            int memberWriteIndex = 0;
            AddSemanticGroupMember(
                group.RepresentativeInstanceKey,
                memberRowIndexes,
                memberInstanceKeys,
                ref memberWriteIndex);
            for (int memberIndex = 0; memberIndex < group.Nodes.Length; memberIndex++)
            {
                ProcessInstanceKey memberInstanceKey = group.Nodes[memberIndex].Facts.InstanceKey;
                if (memberInstanceKey == group.RepresentativeInstanceKey) continue;
                AddSemanticGroupMember(
                    memberInstanceKey,
                    memberRowIndexes,
                    memberInstanceKeys,
                    ref memberWriteIndex);
            }

            int representativeRowIndex = memberRowIndexes[0];
            _snapshot.SetRow(
                presentationRowIndex,
                GetSyntheticStaticData(group, groupInstanceKey, representativeRowIndex, schema),
                AggregateGroupDynamicNumericValues(memberRowIndexes, representativeRowIndex, schema),
                CopySourceDynamicTextValues(representativeRowIndex, schema));
            _membersBySyntheticKey.Add(groupInstanceKey, memberInstanceKeys);
            _semanticParentByInstance.Add(groupInstanceKey, value: null);
            _semanticClassificationByInstance.Add(groupInstanceKey, GetSectionClassification(group));
            presentationRowIndex++;
            AddSemanticGroupNodes(group, groupInstanceKey);
        }

        AppendSemanticSectionRows(schema, ref presentationRowIndex);

        _snapshot.CompleteWrite(presentationRowIndex);
        _rowCount = presentationRowIndex;
        PruneSyntheticGroupKeys();
        PruneSyntheticStaticRows();
    }

    private void ResetSemanticSectionPresentation()
    {
        Array.Fill(_semanticSectionSpacerRowIndexes, value: -1);
        Array.Fill(_semanticSectionHeaderRowIndexes, value: -1);
        Array.Clear(_semanticSectionEntryCounts);
    }

    /// <summary>
    /// Returns the section that lists a group. With Windows grouping off, a Windows group joins Background
    /// processes; it has no app window, or the builder would have filed it under Apps.
    /// </summary>
    private SemanticProcessGroupClassification GetSectionClassification(SemanticProcessGroup group) =>
        !_groupWindowsProcesses && group.Classification == SemanticProcessGroupClassification.Windows
            ? SemanticProcessGroupClassification.Background
            : group.Classification;

    private void AppendSemanticSectionRows(
        ProcessDataSchema schema,
        ref int presentationRowIndex)
    {
        for (int sectionIndex = 0; sectionIndex < SemanticProcessSections.Count; sectionIndex++)
        {
            SemanticProcessGroupClassification classification =
                SemanticProcessSections.GetClassification(sectionIndex);
            int classificationIndex = (int)classification;
            int entryCount = _semanticSectionEntryCounts[classificationIndex];
            if (entryCount == 0) continue;

            _semanticSectionSpacerRowIndexes[classificationIndex] = presentationRowIndex;
            AppendSemanticSectionRow(
                schema,
                classification,
                SemanticProcessSectionRowKind.Spacer,
                entryCount,
                ref presentationRowIndex);

            _semanticSectionHeaderRowIndexes[classificationIndex] = presentationRowIndex;
            AppendSemanticSectionRow(
                schema,
                classification,
                SemanticProcessSectionRowKind.Header,
                entryCount,
                ref presentationRowIndex);
        }
    }

    private void AppendSemanticSectionRow(
        ProcessDataSchema schema,
        SemanticProcessGroupClassification classification,
        SemanticProcessSectionRowKind rowKind,
        int entryCount,
        ref int presentationRowIndex)
    {
        ProcessInstanceKey instanceKey = SemanticProcessSections.GetInstanceKey(
            classification,
            rowKind);
        // Only the header shows the count; the title text is fixed while the app runs
        int titleCount = rowKind == SemanticProcessSectionRowKind.Header ? entryCount : -1;
        if (!TryReuseSyntheticStaticRow(instanceKey, source: null, titleCount, schema, out ProcessStaticData? staticData))
        {
            string title = rowKind == SemanticProcessSectionRowKind.Header
                ? SemanticProcessSections.GetTitle(classification, entryCount)
                : string.Empty;
            ProcessImageIdentity image = new(
                key: $"semantic-section:{instanceKey.ProcessID.ToString(TableCulture)}",
                title,
                imagePath: string.Empty,
                description: string.Empty,
                iconSource: default);
            staticData = new ProcessStaticData
            {
                InstanceKey = instanceKey,
                IsCreationTimeKnown = true,
                Image = image,
                UserName = string.Empty,
                NumericValues = new long[schema.StaticNumericCount],
                TextValues = new string?[schema.StaticTextCount]
            };
            StoreSyntheticStaticRow(instanceKey, staticData, source: null, titleCount, schema);
        }

        Array.Clear(_syntheticDynamicNumericValues, index: 0, schema.DynamicNumericCount);
        Array.Clear(_syntheticDynamicTextValues, index: 0, schema.DynamicTextCount);
        _snapshot.SetRow(
            presentationRowIndex,
            staticData,
            _syntheticDynamicNumericValues,
            _syntheticDynamicTextValues);
        presentationRowIndex++;
    }

    private void AddSemanticGroupMember(
        ProcessInstanceKey memberInstanceKey,
        int[] memberRowIndexes,
        ProcessInstanceKey[] memberInstanceKeys,
        ref int memberWriteIndex)
    {
        if (!_sourceRowIndexByInstance.TryGetValue(
                memberInstanceKey,
                out int memberRowIndex))
        {
            throw new InvalidOperationException(
                "A semantic process group references a missing source row.");
        }

        memberRowIndexes[memberWriteIndex] = memberRowIndex;
        memberInstanceKeys[memberWriteIndex] = memberInstanceKey;
        memberWriteIndex++;
    }

    private void AddSemanticGroupNodes(
        SemanticProcessGroup group,
        ProcessInstanceKey? groupHeadingInstanceKey)
    {
        for (int memberIndex = 0; memberIndex < group.Nodes.Length; memberIndex++)
        {
            SemanticProcessNode node = group.Nodes[memberIndex];
            _semanticParentByInstance[node.Facts.InstanceKey] =
                SemanticProcessGroupRoots.ResolveParentInstanceKey(node, groupHeadingInstanceKey);
            _semanticClassificationByInstance[node.Facts.InstanceKey] = GetSectionClassification(group);
        }
    }

    /// <summary>
    /// Gives the group root, and with subgroups on every member that has children, its subtree totals above a
    /// Root line that keeps its own usage. Runs after the members' parents are resolved.
    /// </summary>
    private void AppendSemanticRootLines(
        SemanticProcessGroup group,
        ProcessInstanceKey rootInstanceKey,
        ProcessDataSchema schema,
        ref int presentationRowIndex)
    {
        SemanticProcessNode[] nodes = group.Nodes;
        _memberIndexByInstance.Clear();
        for (int memberIndex = 0; memberIndex < nodes.Length; memberIndex++)
            _memberIndexByInstance[nodes[memberIndex].Facts.InstanceKey] = memberIndex;

        // The group root sums every member, as the synthetic group row did
        int rootMemberIndex = _memberIndexByInstance[rootInstanceKey];
        int[] groupMemberIndexes = new int[nodes.Length];
        groupMemberIndexes[0] = rootMemberIndex;
        int groupWriteIndex = 1;
        for (int memberIndex = 0; memberIndex < nodes.Length; memberIndex++)
        {
            if (memberIndex == rootMemberIndex) continue;
            groupMemberIndexes[groupWriteIndex] = memberIndex;
            groupWriteIndex++;
        }

        AppendSemanticRootLine(group, groupMemberIndexes, schema, ref presentationRowIndex);
        if (!_useRootProcessForSemanticSubgroups) return;

        int[] parentMemberIndexes = new int[nodes.Length];
        for (int memberIndex = 0; memberIndex < nodes.Length; memberIndex++)
        {
            parentMemberIndexes[memberIndex] =
                _semanticParentByInstance[nodes[memberIndex].Facts.InstanceKey] is { } parentInstanceKey
                && _memberIndexByInstance.TryGetValue(parentInstanceKey, out int parentMemberIndex)
                    ? parentMemberIndex
                    : -1;
        }

        int[][] descendantMemberIndexes = SemanticProcessGroupRoots.CollectDescendants(parentMemberIndexes);
        for (int memberIndex = 0; memberIndex < nodes.Length; memberIndex++)
        {
            int[] descendants = descendantMemberIndexes[memberIndex];
            if (memberIndex == rootMemberIndex || descendants.Length == 0) continue;

            int[] subtreeMemberIndexes = new int[descendants.Length + 1];
            subtreeMemberIndexes[0] = memberIndex;
            descendants.CopyTo(subtreeMemberIndexes, index: 1);
            AppendSemanticRootLine(group, subtreeMemberIndexes, schema, ref presentationRowIndex);
        }
    }

    /// <summary>
    /// Puts a subtree's totals on its lead process row, whose Root line keeps the lead's own usage. The lead's row
    /// acts on the whole subtree and its Root line on the lead alone.
    /// </summary>
    private void AppendSemanticRootLine(
        SemanticProcessGroup group,
        int[] subtreeMemberIndexes,
        ProcessDataSchema schema,
        ref int presentationRowIndex)
    {
        int[] subtreeRowIndexes = new int[subtreeMemberIndexes.Length];
        ProcessInstanceKey[] subtreeInstanceKeys = new ProcessInstanceKey[subtreeMemberIndexes.Length];
        int subtreeWriteIndex = 0;
        for (int subtreeIndex = 0; subtreeIndex < subtreeMemberIndexes.Length; subtreeIndex++)
        {
            AddSemanticGroupMember(
                group.Nodes[subtreeMemberIndexes[subtreeIndex]].Facts.InstanceKey,
                subtreeRowIndexes,
                subtreeInstanceKeys,
                ref subtreeWriteIndex);
        }

        ProcessInstanceKey leadInstanceKey = subtreeInstanceKeys[0];
        int leadRowIndex = subtreeRowIndexes[0];
        ProcessInstanceKey rootLineInstanceKey = GetOrCreateRootLineInstanceKey(leadInstanceKey);
        Array.Copy(
            AggregateGroupDynamicNumericValues(subtreeRowIndexes, leadRowIndex, schema),
            sourceIndex: 0,
            _snapshot.DynamicNumericValues,
            checked(leadRowIndex * schema.DynamicNumericCount),
            schema.DynamicNumericCount);
        _snapshot.SetRow(
            presentationRowIndex,
            GetRootLineStaticData(rootLineInstanceKey, leadRowIndex, schema),
            CopySourceDynamicNumericValues(leadRowIndex, schema),
            CopySourceDynamicTextValues(leadRowIndex, schema));
        _membersBySyntheticKey.Add(rootLineInstanceKey, [leadInstanceKey]);
        _groupMembersByRootKey.Add(leadInstanceKey, subtreeInstanceKeys);
        _semanticParentByInstance.Add(rootLineInstanceKey, leadInstanceKey);
        _semanticClassificationByInstance.Add(rootLineInstanceKey, GetSectionClassification(group));
        presentationRowIndex++;
    }

    private void RebuildSourceRowIndex()
    {
        _sourceRowIndexByInstance.Clear();
        for (int rowIndex = 0; rowIndex < _sourceSnapshot.Count; rowIndex++)
        {
            ProcessStaticData? row = _sourceSnapshot.StaticRows[rowIndex];
            if (row != null) _sourceRowIndexByInstance[row.InstanceKey] = rowIndex;
        }
    }

    private static ProcessGroupingFacts CreateFallbackGroupingFacts(ProcessStaticData row)
    {
        string executablePath = row.ExecutablePath.Length > 0 ? row.ExecutablePath : row.Image.ImagePath;
        string executableName = executablePath.Length > 0
            ? Path.GetFileName(executablePath)
            : row.Image.Name;
        return new ProcessGroupingFacts(
            row.InstanceKey,
            row.IsCreationTimeKnown,
            row.ParentProcessID,
            executableName,
            executablePath.Length > 0 ? executablePath : null,
            row.UserSID,
            row.SessionID,
            row.PackageFullName,
            row.ProcessApplicationUserModelID,
            IsApplicationUserModelIDAmbiguous: false,
            ProcessIndependentWindowState.Unknown,
            row.IsCritical,
            row.IsProtected);
    }

    private ProcessInstanceKey GetOrCreateSyntheticInstanceKey(SemanticProcessGroupKey groupKey)
    {
        if (_syntheticKeyByGroup.TryGetValue(groupKey, out ProcessInstanceKey instanceKey))
            return instanceKey;

        instanceKey = AllocateSyntheticInstanceKey();
        _syntheticKeyByGroup.Add(groupKey, instanceKey);
        return instanceKey;
    }

    /// <summary>Returns the stable key of the Root line that shows one process's own usage.</summary>
    private ProcessInstanceKey GetOrCreateRootLineInstanceKey(ProcessInstanceKey processInstanceKey)
    {
        _liveRootLineProcesses.Add(processInstanceKey);
        if (_rootLineKeyByProcess.TryGetValue(processInstanceKey, out ProcessInstanceKey instanceKey))
            return instanceKey;

        instanceKey = AllocateSyntheticInstanceKey();
        _rootLineKeyByProcess.Add(processInstanceKey, instanceKey);
        return instanceKey;
    }

    private ProcessInstanceKey AllocateSyntheticInstanceKey()
    {
        if (_nextSyntheticProcessID == int.MinValue)
            throw new InvalidOperationException("Semantic process group identity space is exhausted.");

        ProcessInstanceKey instanceKey = new(_nextSyntheticProcessID, CreationTimeTicks: 0);
        _nextSyntheticProcessID--;
        return instanceKey;
    }

    private ProcessStaticData GetSyntheticStaticData(
        SemanticProcessGroup group,
        ProcessInstanceKey instanceKey,
        int representativeRowIndex,
        ProcessDataSchema schema)
    {
        ProcessStaticData representative = _sourceSnapshot.StaticRows[representativeRowIndex]
                                           ?? throw new InvalidOperationException(
                                               "A semantic group representative row is missing.");
        int memberCount = group.Nodes.Length;
        if (TryReuseSyntheticStaticRow(instanceKey, representative, memberCount, schema, out ProcessStaticData? reused))
            return reused;

        string representativeDescription = representative.Image.Description;
        string displayName = representativeDescription.Length > 0
                             && !string.Equals(
                                 representativeDescription,
                                 UnavailableText,
                                 StringComparison.OrdinalIgnoreCase)
            ? representativeDescription
            : representative.Image.Name;
        string aggregateName = $"{displayName} ({memberCount.ToString(TableCulture)})";
        ProcessImageIdentity aggregateImage = new(
            key: $"semantic-group:{instanceKey.ProcessID.ToString(TableCulture)}",
            aggregateName,
            representative.Image.ImagePath,
            displayName,
            representative.Image.IconSource);

        long[] numericValues = new long[schema.StaticNumericCount];
        int sessionSlot = schema.GetStaticNumericSlot(ProcessTableColumnKind.SessionID);
        if (sessionSlot >= 0) numericValues[sessionSlot] = representative.NumericValues[sessionSlot];

        string?[] textValues = new string?[schema.StaticTextCount];
        int packageSlot = schema.GetStaticTextSlot(ProcessTableColumnKind.PackageName);
        if (packageSlot >= 0) textValues[packageSlot] = representative.TextValues[packageSlot];

        ProcessStaticData staticData = new()
        {
            InstanceKey = instanceKey,
            IsCreationTimeKnown = true,
            ParentProcessID = -1,
            Image = aggregateImage,
            UserName = representative.UserName,
            UserSID = representative.UserSID,
            SessionID = representative.SessionID,
            PackageFullName = representative.PackageFullName,
            ProcessApplicationUserModelID = representative.ProcessApplicationUserModelID,
            NumericValues = numericValues,
            TextValues = textValues
        };
        StoreSyntheticStaticRow(instanceKey, staticData, representative, memberCount, schema);
        return staticData;
    }

    /// <summary>Presents the root process's own usage as the Root line beneath its group totals.</summary>
    private ProcessStaticData GetRootLineStaticData(
        ProcessInstanceKey instanceKey,
        int rootRowIndex,
        ProcessDataSchema schema)
    {
        ProcessStaticData root = _sourceSnapshot.StaticRows[rootRowIndex]
                                 ?? throw new InvalidOperationException(
                                     "A semantic group root row is missing.");
        if (TryReuseSyntheticStaticRow(instanceKey, root, count: 0, schema, out ProcessStaticData? reused))
            return reused;

        ProcessImageIdentity rootLineImage = new(
            key: $"semantic-root:{instanceKey.ProcessID.ToString(TableCulture)}",
            SemanticProcessGroupRoots.RootLineName,
            root.Image.ImagePath,
            root.Image.Description,
            root.Image.IconSource);
        ProcessStaticData staticData = new()
        {
            InstanceKey = instanceKey,
            IsCreationTimeKnown = true,
            ParentProcessID = -1,
            Image = rootLineImage,
            UserName = root.UserName,
            UserSID = root.UserSID,
            SessionID = root.SessionID,
            PackageFullName = root.PackageFullName,
            ProcessApplicationUserModelID = root.ProcessApplicationUserModelID,
            ExecutablePath = root.ExecutablePath,
            IsCritical = root.IsCritical,
            IsProtected = root.IsProtected,
            NumericValues = root.NumericValues,
            TextValues = root.TextValues
        };
        StoreSyntheticStaticRow(instanceKey, staticData, root, count: 0, schema);
        return staticData;
    }

    /// <summary>
    /// Returns the static data a synthetic row last used when it was built from the same source, count and schema.
    /// A synthetic row keeps its retained drawings only while its static data object stays the same.
    /// </summary>
    private bool TryReuseSyntheticStaticRow(
        ProcessInstanceKey instanceKey,
        object? source,
        int count,
        ProcessDataSchema schema,
        [NotNullWhen(true)] out ProcessStaticData? staticData)
    {
        if (_syntheticStaticRows.TryGetValue(instanceKey, out SyntheticStaticRow? row)
            && ReferenceEquals(row.Source, source)
            && row.Count == count
            && ReferenceEquals(row.Schema, schema))
        {
            row.LastSeenGeneration = _syntheticStaticRowGeneration;
            staticData = row.StaticData;
            return true;
        }

        staticData = null;
        return false;
    }

    private void StoreSyntheticStaticRow(
        ProcessInstanceKey instanceKey,
        ProcessStaticData staticData,
        object? source,
        int count,
        ProcessDataSchema schema) =>
        _syntheticStaticRows[instanceKey] = new SyntheticStaticRow(staticData, source, count, schema)
        {
            LastSeenGeneration = _syntheticStaticRowGeneration
        };

    private void PruneSyntheticStaticRows()
    {
        _staleSyntheticStaticRowKeys.Clear();
        foreach (KeyValuePair<ProcessInstanceKey, SyntheticStaticRow> pair in _syntheticStaticRows)
        {
            if (pair.Value.LastSeenGeneration != _syntheticStaticRowGeneration)
                _staleSyntheticStaticRowKeys.Add(pair.Key);
        }

        for (int staleIndex = 0; staleIndex < _staleSyntheticStaticRowKeys.Count; staleIndex++)
            _syntheticStaticRows.Remove(_staleSyntheticStaticRowKeys[staleIndex]);
    }

    /// <summary>Sizes the reused synthetic-row value arrays, which <see cref="ProcessSnapshotBuffer.SetRow"/> copies.</summary>
    private void EnsureSyntheticDynamicValueCapacity(ProcessDataSchema schema)
    {
        if (_syntheticDynamicNumericValues.Length < schema.DynamicNumericCount)
            _syntheticDynamicNumericValues = new long[schema.DynamicNumericCount];
        if (_syntheticDynamicTextValues.Length < schema.DynamicTextCount)
            _syntheticDynamicTextValues = new string?[schema.DynamicTextCount];
    }

    /// <summary>
    /// Aggregates a group's members into the reused synthetic-row values; a column that cannot be summed shows the
    /// lead process's value.
    /// </summary>
    private long[] AggregateGroupDynamicNumericValues(
        int[] memberRowIndexes,
        int leadRowIndex,
        ProcessDataSchema schema)
    {
        long[] values = _syntheticDynamicNumericValues;
        for (int definitionIndex = 0;
             definitionIndex < ProcessTableColumnCatalog.Definitions.Length;
             definitionIndex++)
        {
            ProcessTableColumnKind column = (ProcessTableColumnKind)definitionIndex;
            int slot = schema.GetDynamicNumericSlot(column);
            if (slot < 0) continue;

            // Totals on a process row carry no status; its Root line keeps the process's own
            if (column == ProcessTableColumnKind.Status && _useRootProcessForSemanticGroups)
            {
                values[slot] = (long)ProcessStatus.None;
                continue;
            }

            values[slot] = SemanticProcessAggregation.AggregateDynamicNumeric(
                _sourceSnapshot,
                memberRowIndexes,
                column,
                leadRowIndex);
        }

        return values;
    }

    private long[] CopySourceDynamicNumericValues(
        int rowIndex,
        ProcessDataSchema schema)
    {
        long[] values = _syntheticDynamicNumericValues;
        if (schema.DynamicNumericCount == 0) return values;

        Array.Copy(
            _sourceSnapshot.DynamicNumericValues,
            checked(rowIndex * schema.DynamicNumericCount),
            values,
            destinationIndex: 0,
            schema.DynamicNumericCount);
        return values;
    }

    private string?[] CopySourceDynamicTextValues(
        int rowIndex,
        ProcessDataSchema schema)
    {
        string?[] values = _syntheticDynamicTextValues;
        if (schema.DynamicTextCount == 0) return values;

        Array.Copy(
            _sourceSnapshot.DynamicTextValues,
            checked(rowIndex * schema.DynamicTextCount),
            values,
            destinationIndex: 0,
            schema.DynamicTextCount);
        return values;
    }

    private void PruneSyntheticGroupKeys()
    {
        _staleSemanticGroupKeys.Clear();
        foreach (KeyValuePair<SemanticProcessGroupKey, ProcessInstanceKey> pair in _syntheticKeyByGroup)
        {
            if (!_liveSemanticGroupKeys.Contains(pair.Key))
                _staleSemanticGroupKeys.Add(pair.Key);
        }

        for (int staleIndex = 0; staleIndex < _staleSemanticGroupKeys.Count; staleIndex++)
        {
            SemanticProcessGroupKey groupKey = _staleSemanticGroupKeys[staleIndex];
            if (!_syntheticKeyByGroup.Remove(groupKey, out ProcessInstanceKey instanceKey)) continue;
            _collapsedProcesses.Remove(instanceKey);
            _searchCollapsedProcesses.Remove(instanceKey);
            _initializedTreeExpansionStates.Remove(instanceKey);
        }

        // Root lines have no children, so a stale one leaves no expansion state behind
        _staleRootLineProcesses.Clear();
        foreach (ProcessInstanceKey processInstanceKey in _rootLineKeyByProcess.Keys)
        {
            if (!_liveRootLineProcesses.Contains(processInstanceKey))
                _staleRootLineProcesses.Add(processInstanceKey);
        }

        for (int staleIndex = 0; staleIndex < _staleRootLineProcesses.Count; staleIndex++)
            _rootLineKeyByProcess.Remove(_staleRootLineProcesses[staleIndex]);
    }

    private void BuildLogicalParentIndexes()
    {
        Array.Fill(_treeParentIndexes, value: -1, startIndex: 0, _rowCount);
        Array.Clear(_semanticSectionRowKinds, index: 0, _rowCount);
        Array.Clear(_semanticRowClassifications, index: 0, _rowCount);
        Array.Clear(_semanticGroupRootLines, index: 0, _rowCount);
        _hasSemanticGroupRootLines = false;
        _rowIndexByInstance.Clear();
        for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
        {
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row != null) _rowIndexByInstance[row.InstanceKey] = rowIndex;
        }

        switch (_processGroupingStyle)
        {
            case ProcessGroupingStyle.None:
                return;
            case ProcessGroupingStyle.ParentProcess:
                BuildParentProcessIndexes();
                return;
            case ProcessGroupingStyle.Semantic:
                foreach (KeyValuePair<ProcessInstanceKey, ProcessInstanceKey?> pair in
                         _semanticParentByInstance)
                {
                    if (!pair.Value.HasValue
                        || !_rowIndexByInstance.TryGetValue(pair.Key, out int childRowIndex)
                        || !_rowIndexByInstance.TryGetValue(pair.Value.Value, out int parentRowIndex))
                        continue;
                    _treeParentIndexes[childRowIndex] = parentRowIndex;
                }

                BuildSemanticPresentationIndexes();

                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(_processGroupingStyle));
        }
    }

    private void BuildSemanticPresentationIndexes()
    {
        foreach (KeyValuePair<ProcessInstanceKey, SemanticProcessGroupClassification> pair in
                 _semanticClassificationByInstance)
        {
            if (!_rowIndexByInstance.TryGetValue(pair.Key, out int rowIndex)) continue;
            _semanticRowClassifications[rowIndex] = checked((byte)((int)pair.Value + 1));
        }

        for (int sectionIndex = 0; sectionIndex < SemanticProcessSections.Count; sectionIndex++)
        {
            SemanticProcessGroupClassification classification =
                SemanticProcessSections.GetClassification(sectionIndex);
            int classificationIndex = (int)classification;
            int spacerRowIndex = _semanticSectionSpacerRowIndexes[classificationIndex];
            int headerRowIndex = _semanticSectionHeaderRowIndexes[classificationIndex];
            if (spacerRowIndex >= 0)
            {
                _semanticSectionRowKinds[spacerRowIndex] =
                    SemanticProcessSectionRowKind.Spacer;
            }

            if (headerRowIndex >= 0)
            {
                _semanticSectionRowKinds[headerRowIndex] =
                    SemanticProcessSectionRowKind.Header;
            }
        }

        if (!_useRootProcessForSemanticGroups) return;

        // Every synthetic group row is a Root line once root processes head their groups
        foreach (ProcessInstanceKey rootLineInstanceKey in _membersBySyntheticKey.Keys)
        {
            if (!_rowIndexByInstance.TryGetValue(rootLineInstanceKey, out int rootLineRowIndex)) continue;
            _semanticGroupRootLines[rootLineRowIndex] = true;
            _hasSemanticGroupRootLines = true;
        }
    }

    private void BuildParentProcessIndexes()
    {
        _rowIndexByProcessID.Clear();
        for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
        {
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row != null && row.ProcessID >= 0)
                _rowIndexByProcessID[row.ProcessID] = rowIndex;
        }

        for (int childRowIndex = 0; childRowIndex < _rowCount; childRowIndex++)
        {
            ProcessStaticData? child = _snapshot.StaticRows[childRowIndex];
            if (child == null
                || !child.IsCreationTimeKnown
                || child.ParentProcessID < 0
                || child.ParentProcessID == child.ProcessID
                || !_rowIndexByProcessID.TryGetValue(
                    child.ParentProcessID,
                    out int parentRowIndex))
                continue;

            ProcessStaticData? parent = _snapshot.StaticRows[parentRowIndex];
            if (parent == null
                || !parent.IsCreationTimeKnown
                || parent.InstanceKey.CreationTimeTicks >= child.InstanceKey.CreationTimeTicks)
                continue;
            _treeParentIndexes[childRowIndex] = parentRowIndex;
        }
    }

    /// <summary>Publishes this table's schema and viewport sampling policy.</summary>
    public void ActivateSampling(ProcessSnapshotService snapshotService)
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        ArgumentNullException.ThrowIfNull(snapshotService);
        if (_snapshotService != null && !ReferenceEquals(_snapshotService, snapshotService))
            throw new InvalidOperationException("The process table cannot change snapshot services.");

        _snapshotService = snapshotService;
        _samplingActive = true;
        snapshotService.SetSemanticGroupingEnabled(
            _processGroupingStyle == ProcessGroupingStyle.Semantic);
        ProcessDataSchema schema = _pendingColumnLayout?.Schema ?? _schema;
        snapshotService.SetActiveSchema(schema);
        PublishWarmProcesses();
        snapshotService.RequestRefresh();
    }

    /// <summary>Stops this table from changing the shared process sampling policy.</summary>
    public void DeactivateSampling()
    {
        _samplingActive = false;
        _snapshotService?.SetSemanticGroupingEnabled(isEnabled: false);
    }

    public void SetFilter(string? filterText)
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        string nextFilter = filterText?.Trim() ?? string.Empty;
        if (string.Equals(_filterText, nextFilter, StringComparison.Ordinal)) return;

        ProcessViewportAnchor? viewportAnchor = CaptureViewportAnchor();
        _filterText = nextFilter;
        // Each new search reveals all of its matches; clearing the search restores the pre-search tree state
        _searchCollapsedProcesses.Clear();
        if (_pendingColumnLayout is { } pendingColumnLayout)
        {
            SearchQuery pendingFilterQuery = ProcessSearchColumns.Parse(
                nextFilter,
                pendingColumnLayout.Settings);
            ProcessDataSchema pendingSchema = ProcessDataSchema.Create(
                pendingColumnLayout.Settings,
                pendingFilterQuery.RequiredColumnMask);
            PendingColumnLayout nextPendingColumnLayout = pendingColumnLayout with
            {
                FilterQuery = pendingFilterQuery, Schema = pendingSchema
            };
            _pendingColumnLayout = nextPendingColumnLayout;
            ApplySamplingSchemaIfActive(pendingSchema);
            if (pendingSchema.VisibleMask == _schema.VisibleMask)
            {
                CommitPendingColumnLayout(
                    nextPendingColumnLayout,
                    _sourceSnapshot.Count,
                    _snapshotVersion,
                    viewportAnchor);
            }

            return;
        }

        _filterQuery = ProcessSearchColumns.Parse(nextFilter, _columnSettings);
        PublishFilterError();
        ProcessDataSchema nextSchema = ProcessDataSchema.Create(
            _columnSettings,
            _filterQuery.RequiredColumnMask);
        if (ApplySearchSchema(nextSchema, viewportAnchor)) return;

        RebuildVisibleRows();
        InvalidateMeasure();
        RestoreViewportAnchor(viewportAnchor);
        PublishWarmProcesses();
        UpdateRetainedDrawings();
        UpdateSelectionOverlay();
        RebuildCopyPreview();
        InvalidateLayers(RenderLayerMask.All);
    }

    private bool ApplySearchSchema(
        ProcessDataSchema schema,
        ProcessViewportAnchor? viewportAnchor)
    {
        if (_schema.VisibleMask == schema.VisibleMask) return false;

        _pendingViewportAnchor = viewportAnchor;
        ClearSnapshotPresentationState();
        _schema = schema;
        _rowComparer.SetSchema(schema);
        _sourceSnapshot.Reset();
        _snapshot.Reset();
        _snapshotVersion = -1;
        ClearLiveTotalHeaders();

        ApplySamplingSchemaIfActive(schema);
        PublishWarmProcesses();
        UpdateSelectionOverlay();
        RebuildCopyPreview();
        InvalidateMeasure();
        PublishRowHoverGeometry();
        InvalidateLayers(RenderLayerMask.All);
        return true;
    }

    private void ClearSnapshotPresentationState()
    {
        foreach (ProcessRowRenderCache cache in _renderCaches.Values)
            ReleaseRenderCache(cache);
        _renderCaches.Clear();
        foreach (SharedCellLayout sharedCell in _sharedCellLayouts.Values)
            sharedCell.Dispose();
        _sharedCellLayouts.Clear();
        _syntheticStaticRows.Clear();

        _rowCount = 0;
        _visibleRowCount = 0;
        _cacheGeneration = 0;
        _retainedFirstVisibleIndex = -1;
        _retainedLastVisibleIndexExclusive = -1;
        _warmRefreshCursor = 0;
        _warmRefreshEnd = 0;
        _rowIndexByProcessID.Clear();
        _sourceRowIndexByInstance.Clear();
        _rowIndexByInstance.Clear();
        _membersBySyntheticKey.Clear();
        _groupMembersByRootKey.Clear();
        _semanticParentByInstance.Clear();
        _semanticClassificationByInstance.Clear();
        ResetSemanticSectionPresentation();
        Array.Fill(_semanticSectionVisibleStarts, value: -1);
        _usesSemanticSections = false;
        _hasSemanticGroupRootLines = false;
        _contextCopyRows = [];
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        ProcessTableColumn[] columns = DisplayColumns;
        double contentWidth = columns.Length == 0 ? 0 : columns[^1].Right;
        double width = double.IsFinite(availableSize.Width)
            ? Math.Max(contentWidth, availableSize.Width)
            : contentWidth;
        return new Size(
            width,
            TaskManagerGridLayout.GetContentHeight(
                _visibleRowCount,
                _metrics.HeaderHeight,
                _metrics.RowHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size arrangedSize = base.ArrangeOverride(finalSize);
        EnsureRetainedDrawingsForViewport();
        PublishRowHoverGeometry();
        return arrangedSize;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (IsTaskManagerGridDisposed || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        // Keep every row and column position in Avalonia's render-data hit-test surface
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
    }

    private void RenderLayer(DrawingContext context, RenderLayerKind layerKind)
    {
        if (IsTaskManagerGridDisposed || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        switch (layerKind)
        {
            case RenderLayerKind.Selection:
                DrawSelections(context);
                return;
            case RenderLayerKind.StaticRows:
                DrawRetainedRows(context, ProcessTableColumnLifetime.Static);
                return;
            case RenderLayerKind.DynamicRows:
                DrawRetainedRows(context, ProcessTableColumnLifetime.Dynamic);
                return;
            case RenderLayerKind.Icons:
                DrawProcessIcons(context);
                return;
            case RenderLayerKind.CopyPreview:
                DrawCopyPreviewUnderline(context);
                return;
            case RenderLayerKind.Chrome:
            {
                Rect viewport = ResolveViewport();
                double headerTop = ResolveStickyHeaderTop(viewport);
                DrawColumnGrid(context, viewport);
                DrawHeaderBackground(context, headerTop);
                return;
            }
            case RenderLayerKind.Header:
                DrawHeaderContent(context, ResolveStickyHeaderTop(ResolveViewport()));
                return;
            case RenderLayerKind.HeaderInteraction:
            {
                Rect viewport = ResolveViewport();
                DrawHeaderInteraction(context, viewport, ResolveStickyHeaderTop(viewport));
                return;
            }
        }
    }

    private void InvalidateLayers(RenderLayerMask layers)
    {
        if ((layers & RenderLayerMask.Selection) != 0) _selectionLayer.InvalidateVisual();
        if ((layers & RenderLayerMask.StaticRows) != 0) _staticRowsLayer.InvalidateVisual();
        if ((layers & RenderLayerMask.DynamicRows) != 0) _dynamicRowsLayer.InvalidateVisual();
        if ((layers & RenderLayerMask.Icons) != 0) _iconsLayer.InvalidateVisual();
        if ((layers & RenderLayerMask.CopyPreview) != 0) _copyPreviewLayer.InvalidateVisual();
        if ((layers & RenderLayerMask.Chrome) != 0) _chromeLayer.InvalidateVisual();
        if ((layers & RenderLayerMask.Header) != 0) _headerLayer.InvalidateVisual();
        if ((layers & RenderLayerMask.HeaderInteraction) != 0)
            _headerInteractionLayer.InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs eventArgs)
    {
        base.OnPointerPressed(eventArgs);
        SetStatusToolTipText(null);
        if (eventArgs.Handled) return;
        if (_headerInteraction != HeaderInteractionMode.None) return;

        PointerPoint pointerPoint = eventArgs.GetCurrentPoint(this);
        Point position = eventArgs.GetPosition(this);
        bool isHeader = IsHeaderPosition(position.Y);
        if (pointerPoint.Properties.IsRightButtonPressed && isHeader)
        {
            int columnIndex = ProcessTableLayout.HitTestColumn(position.X, DisplayColumns);
            if (columnIndex >= 0)
            {
                ColumnPropertiesRequested?.Invoke(DisplayColumns[columnIndex].Kind);
                eventArgs.Handled = true;
            }

            return;
        }

        if (pointerPoint.Properties.IsRightButtonPressed)
        {
            int contextVisibleIndex = TaskManagerGridLayout.HitTestRow(
                position.Y,
                _visibleRowCount,
                _metrics.HeaderHeight,
                _metrics.RowHeight);
            if (contextVisibleIndex >= 0)
            {
                int contextRowIndex = _visibleRowIndexes[contextVisibleIndex];
                if (IsSemanticSectionRow(contextRowIndex))
                {
                    Focus();
                    eventArgs.Handled = true;
                    return;
                }

                ProcessStaticData? contextRow = _snapshot.StaticRows[contextRowIndex];
                if (contextRow != null)
                {
                    if (_selectedProcesses.Contains(contextRow.InstanceKey))
                        SetActiveSelectedProcess(contextRow.InstanceKey);
                    else
                        ApplyPointerSelection(contextVisibleIndex, KeyModifiers.None);
                }
            }
            else
                ApplyPointerSelection(contextVisibleIndex, KeyModifiers.None);
            Focus();
            if (contextVisibleIndex >= 0 && _selectedProcesses.Count > 0)
            {
                int contextColumnIndex = ProcessTableLayout.HitTestColumn(position.X, DisplayColumns);
                ProcessRowContextMenuRequest request = CreateRowContextMenuRequest(
                    this.PointToScreen(position),
                    contextColumnIndex);
                RowContextMenuRequested?.Invoke(request);
            }

            eventArgs.Handled = contextVisibleIndex >= 0;
            return;
        }

        if (!pointerPoint.Properties.IsLeftButtonPressed) return;
        if (isHeader)
        {
            int dividerColumnIndex = ProcessTableLayout.HitTestColumnDivider(
                position.X,
                _columns,
                _visualMetrics.ColumnResizeHitRadius);
            if (dividerColumnIndex >= 0)
            {
                BeginHeaderInteraction(
                    eventArgs.Pointer,
                    HeaderInteractionMode.Resizing,
                    dividerColumnIndex,
                    position);
                Cursor = TrayAppDotNETCursors.SizeWestEast;
                eventArgs.Handled = true;
                return;
            }

            int columnIndex = ProcessTableLayout.HitTestColumn(position.X, _columns);
            if (columnIndex >= 0)
            {
                BeginHeaderInteraction(
                    eventArgs.Pointer,
                    HeaderInteractionMode.PendingReorder,
                    columnIndex,
                    position);
                eventArgs.Handled = true;
            }

            return;
        }

        int visibleIndex = TaskManagerGridLayout.HitTestRow(
            position.Y,
            _visibleRowCount,
            _metrics.HeaderHeight,
            _metrics.RowHeight);
        if (pointerPoint.Properties.IsLeftButtonPressed
            && TryHandleTreeRowClick(visibleIndex, eventArgs.KeyModifiers))
        {
            eventArgs.Handled = true;
            return;
        }

        ApplyPointerSelection(visibleIndex, eventArgs.KeyModifiers);
        Focus();
        eventArgs.Handled = visibleIndex >= 0;
    }

    protected override void OnPointerMoved(PointerEventArgs eventArgs)
    {
        base.OnPointerMoved(eventArgs);
        Point position = eventArgs.GetLatestPosition(this);
        if (_headerInteraction != HeaderInteractionMode.None
            && ReferenceEquals(_capturedHeaderPointer, eventArgs.Pointer))
        {
            MoveHeaderInteraction(position);
            eventArgs.Handled = true;
            return;
        }

        UpdateHeaderCursor(position);
        UpdateHoveredHeader(position);
        SetStatusToolTipText(ResolveStatusToolTipText(position));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs eventArgs)
    {
        base.OnPointerReleased(eventArgs);
        if (_headerInteraction == HeaderInteractionMode.None
            || !ReferenceEquals(_capturedHeaderPointer, eventArgs.Pointer))
            return;

        Point position = eventArgs.GetPosition(this);
        HeaderInteractionMode completedInteraction = _headerInteraction;
        int columnIndex = _interactionColumnIndex;
        int insertionIndex = _reorderInsertionIndex;
        double width = _resizePreviewWidth;
        bool sortColumn = completedInteraction == HeaderInteractionMode.PendingReorder
                          && IsHeaderPosition(position.Y)
                          && ProcessTableLayout.HitTestColumn(position.X, _columns) == columnIndex;
        ResetHeaderInteraction();

        switch (completedInteraction)
        {
            case HeaderInteractionMode.PendingReorder when sortColumn:
                SortFromHeader(position.X);
                break;
            case HeaderInteractionMode.Resizing:
                CommitColumnResize(columnIndex, width);
                break;
            case HeaderInteractionMode.Reordering:
                CommitColumnReorder(columnIndex, insertionIndex);
                break;
        }

        UpdateHeaderCursor(position);
        UpdateHoveredHeader(position);
        eventArgs.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs eventArgs)
    {
        base.OnPointerCaptureLost(eventArgs);
        if (!ReferenceEquals(_capturedHeaderPointer, eventArgs.Pointer)) return;

        _capturedHeaderPointer = null;
        ClearHeaderInteractionState();
        Cursor = TrayAppDotNETCursors.Arrow;
    }

    /// <summary>Switches between flat, parent-process, and semantic application layouts.</summary>
    public void SetProcessGroupingStyle(ProcessGroupingStyle groupingStyle)
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        if (!Enum.IsDefined(groupingStyle)) groupingStyle = ProcessGroupingStyle.None;
        if (_processGroupingStyle == groupingStyle) return;

        ProcessViewportAnchor? viewportAnchor = CaptureViewportAnchor();
        _processGroupingStyle = groupingStyle;
        if (_samplingActive && _snapshotService != null)
        {
            _snapshotService.SetSemanticGroupingEnabled(
                groupingStyle == ProcessGroupingStyle.Semantic);
            _snapshotService.RequestRefresh();
        }

        if (_sourceSnapshot.Schema != null)
        {
            BuildPresentationSnapshot(_sourceSnapshot.Count);
            EnsureRowCapacity(_rowCount);
            BuildLogicalParentIndexes();
            SynchronizeRenderCacheMembership();
            EnsureSelectedProcessesStillExist();
            RefreshLiveTotalHeaders();
        }
        RebuildVisibleRows();
        InvalidateMeasure();
        RestoreViewportAnchor(viewportAnchor);
        PublishWarmProcesses();
        UpdateRetainedDrawings();
        UpdateSelectionOverlay();
        RebuildCopyPreview();
        InvalidateLayers(RenderLayerMask.All);
    }

    /// <summary>Shows the copy target preview requested by the active row context menu.</summary>
    public void SetContextCopyPreview(ProcessCopyPreviewMode previewMode)
    {
        if (IsTaskManagerGridDisposed || _copyPreviewMode == previewMode) return;

        _copyPreviewMode = previewMode;
        RebuildCopyPreview();
        InvalidateLayers(RenderLayerMask.CopyPreview);
    }

    protected override void ApplyTaskManagerGridMetrics(double fontSize, double rowHeight)
    {
        int nextTableFontWeight = CalculateTableFontWeight(fontSize);
        bool tableTypefaceChanged = nextTableFontWeight != _tableFontWeight;
        AdvanceGridMetricsGeneration();
        _metrics = CreateTableMetrics(
            _resources,
            _metrics.HeaderHeight,
            fontSize,
            rowHeight,
            _rowTextHeightScale);
        if (!tableTypefaceChanged) return;

        _tableFontWeight = nextTableFontWeight;
        _tableTypeface = CreateTableTypeface(nextTableFontWeight);
        ReplaceHeaderTexts(_columns);
    }

    protected override void OnTaskManagerGridMetricsChanged()
    {
        UpdateSelectionOverlay();
        PublishRowHoverGeometry();
        RebuildCopyPreview();
        InvalidateMeasure();
        InvalidateLayers(RenderLayerMask.All);
    }

    private void AdvanceGridMetricsGeneration()
    {
        int nextGeneration = unchecked(_gridMetricsGeneration + 1);
        if (nextGeneration != 0)
        {
            _gridMetricsGeneration = nextGeneration;
            return;
        }

        foreach (ProcessRowRenderCache cache in _renderCaches.Values)
            ReleaseRenderCache(cache);
        _sharedCellLayouts.Clear();
        _gridMetricsGeneration = 1;
    }

    /// <summary>Applies one column's display properties without changing the visible schema.</summary>
    public void ApplyColumnProperties(ProcessColumnSetting replacement)
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        ArgumentNullException.ThrowIfNull(replacement);
        ApplyColumnLayout(ProcessColumnSettings.WithProperties(_columnSettings, replacement));
    }

    /// <summary>Stages column visibility and order, then swaps after compatible data is ready.</summary>
    public void ApplyColumnSettings(IReadOnlyList<ProcessColumnSetting> settings)
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        ArgumentNullException.ThrowIfNull(settings);
        ApplyColumnLayout(ProcessColumnSettings.CloneList(settings));
    }

    /// <summary>Returns an independent copy of one current column setting.</summary>
    public ProcessColumnSetting GetColumnSetting(ProcessTableColumnKind column)
    {
        for (int settingIndex = 0; settingIndex < _columnSettings.Count; settingIndex++)
        {
            ProcessColumnSetting setting = _columnSettings[settingIndex];
            if (setting.Column == column) return ProcessColumnSettings.Clone(setting);
        }

        throw new ArgumentOutOfRangeException(nameof(column));
    }

    protected override void OnPointerExited(PointerEventArgs eventArgs)
    {
        base.OnPointerExited(eventArgs);
        SetHoveredHeaderColumnIndex(-1);
        SetStatusToolTipText(null);
        if (_headerInteraction == HeaderInteractionMode.None)
            Cursor = TrayAppDotNETCursors.Arrow;
    }

    /// <summary>Requests End task for the selection, which stays selected while the shell confirms.</summary>
    private void RequestSelectedEndTask()
    {
        if (SelectedEndTaskRequest is not { } request) return;

        EndTaskRequested?.Invoke(request);
    }

    /// <summary>Abandons an active column resize or reorder drag.</summary>
    private void CancelColumnDrag()
    {
        if (_headerInteraction == HeaderInteractionMode.None) return;

        ResetHeaderInteraction();
    }

    protected override void OnTaskManagerGridViewportChanged()
    {
        // Scrolling moves another row under a stationary pointer
        SetStatusToolTipText(null);
        PublishRowHoverGeometry();
        PublishWarmProcesses();
        EnsureRetainedDrawingsForViewport();
        UpdateHeaderHoverVisual();
        InvalidateLayers(RenderLayerMask.All);
    }

    private bool IsHeaderPosition(double positionY)
    {
        double stickyHeaderTop = ResolveStickyHeaderTop(ResolveViewport());
        return positionY >= stickyHeaderTop
               && positionY < stickyHeaderTop + _metrics.HeaderHeight;
    }

    private void BeginHeaderInteraction(
        IPointer pointer,
        HeaderInteractionMode interaction,
        int columnIndex,
        Point position)
    {
        _capturedHeaderPointer = pointer;
        _headerInteraction = interaction;
        _interactionColumnIndex = columnIndex;
        _headerPressPosition = position;
        _headerDragX = position.X;
        _headerPointerOffsetX = position.X - _columns[columnIndex].Left;
        SetStatusToolTipText(null);
        _resizeInitialWidth = _columns[columnIndex].Width;
        _resizePreviewWidth = _resizeInitialWidth;
        _reorderInsertionIndex = columnIndex;
        PublishRowHoverGeometry();
        Focus();

        try
        {
            pointer.Capture(this);
        }
        catch (Exception exception)
        {
            _capturedHeaderPointer = null;
            ClearHeaderInteractionState();
            Cursor = TrayAppDotNETCursors.Arrow;
            TADNLog.Log($"ProcessTableCanvas header pointer capture failed: {exception.Message}");
        }
    }

    private void MoveHeaderInteraction(Point position)
    {
        switch (_headerInteraction)
        {
            case HeaderInteractionMode.PendingReorder:
            {
                double horizontalDistance = Math.Abs(position.X - _headerPressPosition.X);
                double verticalDistance = Math.Abs(position.Y - _headerPressPosition.Y);
                if (horizontalDistance < HeaderDragThreshold
                    && verticalDistance < HeaderDragThreshold)
                    return;

                _headerInteraction = HeaderInteractionMode.Reordering;
                Cursor = TrayAppDotNETCursors.SizeAll;
                goto case HeaderInteractionMode.Reordering;
            }
            case HeaderInteractionMode.Resizing:
            {
                double nextWidth = Math.Max(
                    ProcessColumnSettings.MinimumWidth,
                    _resizeInitialWidth + position.X - _headerPressPosition.X);
                if (Math.Abs(nextWidth - _resizePreviewWidth) < 0.01) return;

                _resizePreviewWidth = nextWidth;
                if (_enableLiveColumnResizing && _liveResizeColumns != null)
                {
                    ProcessTableLayout.WriteResizedColumns(
                        _columns,
                        _interactionColumnIndex,
                        nextWidth,
                        _liveResizeColumns);
                    _isLiveColumnResizeActive = true;
                    InvalidateMeasure();
                    UpdateHeaderHoverVisual();
                    InvalidateLayers(
                        RenderLayerMask.Rows
                        | RenderLayerMask.Icons
                        | RenderLayerMask.Chrome
                        | RenderLayerMask.Header
                        | RenderLayerMask.HeaderInteraction);
                    return;
                }

                InvalidateLayers(RenderLayerMask.HeaderInteraction);
                return;
            }
            case HeaderInteractionMode.Reordering:
            {
                int nextInsertionIndex = ProcessTableLayout.GetReorderInsertionIndex(
                    position.X,
                    _columns,
                    _interactionColumnIndex);
                bool changed = nextInsertionIndex != _reorderInsertionIndex
                               || Math.Abs(position.X - _headerDragX) >= 0.01;
                _reorderInsertionIndex = nextInsertionIndex;
                _headerDragX = position.X;
                if (changed) InvalidateLayers(RenderLayerMask.HeaderInteraction);
                return;
            }
        }
    }

    private void UpdateHeaderCursor(Point position)
    {
        Cursor = IsHeaderPosition(position.Y)
                 && ProcessTableLayout.HitTestColumnDivider(
                     position.X,
                     _columns,
                     _visualMetrics.ColumnResizeHitRadius) >= 0
            ? TrayAppDotNETCursors.SizeWestEast
            : TrayAppDotNETCursors.Arrow;
    }

    private void UpdateHoveredHeader(Point position)
    {
        int columnIndex = IsHeaderPosition(position.Y)
            ? ProcessTableLayout.HitTestColumn(position.X, DisplayColumns)
            : -1;
        SetHoveredHeaderColumnIndex(columnIndex);
    }

    private void SetHoveredHeaderColumnIndex(int columnIndex)
    {
        if (_hoveredHeaderColumnIndex == columnIndex) return;
        _hoveredHeaderColumnIndex = columnIndex;
        UpdateHeaderHoverVisual();
    }

    /// <summary>Names the status glyph under the pointer, because glyph mode draws no status text.</summary>
    private string? ResolveStatusToolTipText(Point position)
    {
        if (!IsStatusGlyphMode() || IsHeaderPosition(position.Y)) return null;

        ProcessTableColumn[] columns = DisplayColumns;
        int columnIndex = ProcessTableLayout.HitTestColumn(position.X, columns);
        if (columnIndex < 0 || columns[columnIndex].Kind != ProcessTableColumnKind.Status) return null;

        int visibleIndex = TaskManagerGridLayout.HitTestRow(
            position.Y,
            _visibleRowCount,
            _metrics.HeaderHeight,
            _metrics.RowHeight);
        if (visibleIndex < 0) return null;

        string display = GetCellDisplayValue(_visibleRowIndexes[visibleIndex], ProcessTableColumnKind.Status);
        return display.Length == 0 ? null : display;
    }

    private void SetStatusToolTipText(string? toolTipText)
    {
        if (string.Equals(_statusToolTipText, toolTipText, StringComparison.Ordinal)) return;

        _statusToolTipText = toolTipText;
        TrayAppDotNETToolTip.SetPointerTip(this, toolTipText);
    }

    private void UpdateHeaderHoverVisual()
    {
        ProcessTableColumn[] columns = DisplayColumns;
        if ((uint)_hoveredHeaderColumnIndex >= (uint)columns.Length)
        {
            _headerHoverLayer.SetHighlightBounds(null);
            return;
        }

        ProcessTableColumn column = columns[_hoveredHeaderColumnIndex];
        double headerTop = ResolveStickyHeaderTop(ResolveViewport());
        _headerHoverLayer.SetHighlightBounds(
            new Rect(column.Left, headerTop, column.Width, _metrics.HeaderHeight));
    }

    private void ResetHeaderInteraction()
    {
        IPointer? pointer = _capturedHeaderPointer;
        _capturedHeaderPointer = null;
        ClearHeaderInteractionState();
        Cursor = TrayAppDotNETCursors.Arrow;
        if (pointer != null)
        {
            try
            {
                pointer.Capture(null);
            }
            catch (Exception exception)
            {
                TADNLog.Log($"ProcessTableCanvas header pointer release failed: {exception.Message}");
            }
        }
    }

    private void ClearHeaderInteractionState()
    {
        bool wasLiveColumnResizeActive = _isLiveColumnResizeActive;
        if (wasLiveColumnResizeActive)
        {
            _isLiveColumnResizeActive = false;
            InvalidateMeasure();
        }

        _headerInteraction = HeaderInteractionMode.None;
        _interactionColumnIndex = -1;
        _reorderInsertionIndex = -1;
        _resizeInitialWidth = 0;
        _resizePreviewWidth = 0;
        PublishRowHoverGeometry();
        UpdateHeaderHoverVisual();
        InvalidateLayers(wasLiveColumnResizeActive
            ? RenderLayerMask.Rows
              | RenderLayerMask.Icons
              | RenderLayerMask.Chrome
              | RenderLayerMask.Header
              | RenderLayerMask.HeaderInteraction
            : RenderLayerMask.HeaderInteraction);
    }

    private void OnIconsChanged()
    {
        if (!IsTaskManagerGridDisposed) InvalidateLayers(RenderLayerMask.Icons);
    }

#if DEBUG
    private void OnGlyphResourcesReloaded()
    {
        if (IsTaskManagerGridDisposed) return;

        RecreateSortCaretTexts();
        ReplaceHeaderTexts(_columns);

        // The Root line chevron is recreated from the replaced catalog on its next draw
        _rootLineGlyphText?.Dispose();
        _rootLineGlyphText = null;

        // Retained Status cells hold glyph text layouts from the replaced catalog
        RebuildRetainedRowDrawings();
        RebuildCopyPreview();
        InvalidateLayers(
            RenderLayerMask.Header
            | RenderLayerMask.Rows
            | RenderLayerMask.Icons
            | RenderLayerMask.CopyPreview);
    }

    /// <summary>Applies the current ProcessTable AXAML values without replacing runtime table state.</summary>
    internal List<ProcessColumnSetting>? ApplyAXAMLResources()
    {
        if (IsTaskManagerGridDisposed) return null;

        ProcessViewportAnchor? viewportAnchor = CaptureViewportAnchor();
        double nextAXAMLFontSize = _resources.AxamlProcessTable.FontSize;
        double nextAXAMLRowSpacing = _resources.AxamlProcessTable.RowSpacing;
        double nextFontSize = Math.Abs(nextAXAMLFontSize - _axamlFontSize) >= 0.01
            ? nextAXAMLFontSize
            : _metrics.FontSize;
        double currentRowSpacing = _metrics.RowHeight - _metrics.RowTextHeight;
        double nextRowSpacing = Math.Abs(nextAXAMLRowSpacing - _axamlRowSpacing) >= 0.01
            ? nextAXAMLRowSpacing
            : currentRowSpacing;
        double nextRowHeight = CalculateRowHeight(nextFontSize, nextRowSpacing);
        ProcessTableMetrics nextMetrics = CreateTableMetrics(
            _resources,
            ResolveHeaderHeight(),
            nextFontSize,
            nextRowHeight,
            _rowTextHeightScale);
        ProcessTableVisualMetrics nextVisualMetrics = CreateVisualMetrics(_resources);
        ProcessTableAXAMLColumnWidths nextColumnWidths = CreateAXAMLColumnWidths(_resources);
        Thickness nextSelectionBorderThickness =
            _resources.AxamlProcessTable.SelectionBorderThickness;
        Color nextBackgroundColor = _resources.GridBackgroundColor(_isLightTheme);
        StatusGlyphColors nextStatusGlyphColors = CreateStatusGlyphColors(_resources, _isLightTheme);
        bool backgroundColorChanged = nextBackgroundColor != _backgroundColor;
        bool statusGlyphColorsChanged = nextStatusGlyphColors != _statusGlyphBrushes.Colors;
        bool selectionBorderChanged = nextSelectionBorderThickness != _selectionBorderThickness;
        bool headerHeightChanged = nextMetrics.HeaderHeight != _metrics.HeaderHeight;
        int nextTableFontWeight = CalculateTableFontWeight(nextFontSize);
        bool rebuildTableTypeface = _tableFontWeight != nextTableFontWeight;
        _axamlFontSize = nextAXAMLFontSize;
        _axamlRowSpacing = nextAXAMLRowSpacing;
        if (nextMetrics == _metrics
            && nextVisualMetrics == _visualMetrics
            && nextColumnWidths == _axamlColumnWidths
            && !backgroundColorChanged
            && !statusGlyphColorsChanged
            && !selectionBorderChanged
            && !rebuildTableTypeface)
            return null;

        bool rebuildRetainedRows = statusGlyphColorsChanged
                                   || rebuildTableTypeface
                                   || RetainedRowGeometryChanged(
                                       _metrics,
                                       nextMetrics,
                                       _visualMetrics,
                                       nextVisualMetrics);
        bool rebuildCaretText = _visualMetrics.SortCaretFontSize
                                != nextVisualMetrics.SortCaretFontSize;
        bool rebuildHeaderText = _metrics.HeaderFontSize != nextMetrics.HeaderFontSize
                                 || _metrics.CellPadding != nextMetrics.CellPadding
                                 || _visualMetrics.SortCaretRightMargin
                                 != nextVisualMetrics.SortCaretRightMargin
                                 || rebuildCaretText
                                 || rebuildTableTypeface;
        bool gridMetricsChanged = _metrics.FontSize != nextMetrics.FontSize
                                  || _metrics.RowHeight != nextMetrics.RowHeight;

        _metrics = nextMetrics;
        _visualMetrics = nextVisualMetrics;
        _backgroundColor = nextBackgroundColor;
        _backgroundBrush = TrayAppDotNETSettingsUI.Brush(nextBackgroundColor);
        if (statusGlyphColorsChanged) _statusGlyphBrushes = new StatusGlyphBrushes(nextStatusGlyphColors);
        _selectionBorderThickness = nextSelectionBorderThickness;
        _sortCaretRightMargin = nextVisualMetrics.SortCaretRightMargin;
        if (rebuildTableTypeface)
        {
            _tableFontWeight = nextTableFontWeight;
            _tableTypeface = CreateTableTypeface(nextTableFontWeight);
        }

        RecreatePens();
        if (rebuildCaretText) RecreateSortCaretTexts();
        List<ProcessColumnSetting>? hotReloadedColumnSettings = ApplyHotReloadedColumnWidths(
            _axamlColumnWidths,
            nextColumnWidths);
        bool rebuiltForColumnWidths = hotReloadedColumnSettings != null;
        _axamlColumnWidths = nextColumnWidths;
        if (rebuildHeaderText && !rebuiltForColumnWidths)
            ReplaceHeaderTexts(_columns);

        if (rebuildRetainedRows && !rebuiltForColumnWidths)
            RebuildRetainedRowDrawings();
        if (gridMetricsChanged)
            NotifyTaskManagerGridMetricsChanged(_metrics.FontSize, _metrics.RowHeight);
        UpdateSelectionOverlay();
        PublishRowHoverGeometry();
        RebuildCopyPreview();
        PublishWarmProcesses();
        InvalidateMeasure();
        RestoreViewportAnchor(viewportAnchor);
        UpdateHeaderHoverVisual();
        InvalidateLayers(RenderLayerMask.All);
        if (headerHeightChanged) HeaderHeightChanged?.Invoke();
        return hotReloadedColumnSettings;
    }
#endif

#if DEBUG
    private void RecreatePens()
    {
        _gridPen = new Pen(_borderBrush, _visualMetrics.GridLineThickness);
        _columnInteractionPen = new Pen(
            _accentBrush,
            _visualMetrics.ColumnInteractionLineThickness);
        _textUnderlinePen = new Pen(
            _foregroundBrush,
            _visualMetrics.TextUnderlineThickness);
        _treeExpanderPen = new Pen(
            _secondaryForegroundBrush,
            _visualMetrics.TreeExpanderLineThickness);
    }
#endif

    private void RebuildRetainedRowDrawings()
    {
        foreach (ProcessRowRenderCache cache in _renderCaches.Values)
            ReleaseRenderCache(cache);
        _sharedCellLayouts.Clear();
        UpdateRetainedDrawings();
    }

#if DEBUG
    private List<ProcessColumnSetting>? ApplyHotReloadedColumnWidths(
        ProcessTableAXAMLColumnWidths currentWidths,
        ProcessTableAXAMLColumnWidths nextWidths)
    {
        if (!ProcessTableAXAMLHotReload.TryApplyColumnWidths(
                _columnSettings,
                currentWidths,
                nextWidths,
                out List<ProcessColumnSetting> nextSettings))
            return null;

        ProcessTableColumn[] columns = CreateColumns(nextSettings);
        if (columns.Length != _columns.Length) return null;
        _columnSettings = nextSettings;
        _settingsByColumn = CreateColumnSettingsIndex(nextSettings);
        ApplyDisplayColumnLayout(columns, viewportAnchor: null);

        List<ProcessColumnSetting> authoritativeSettings = nextSettings;
        if (_pendingColumnLayout is { } pendingColumnLayout
            && ProcessTableAXAMLHotReload.TryApplyColumnWidths(
                pendingColumnLayout.Settings,
                currentWidths,
                nextWidths,
                out List<ProcessColumnSetting> nextPendingSettings))
        {
            ProcessTableColumn[] nextPendingColumns = CreateColumns(nextPendingSettings);
            SearchQuery nextPendingFilterQuery = ProcessSearchColumns.Parse(
                _filterText,
                nextPendingSettings);
            _pendingColumnLayout = pendingColumnLayout with
            {
                Settings = nextPendingSettings, Columns = nextPendingColumns, FilterQuery = nextPendingFilterQuery
            };
            authoritativeSettings = nextPendingSettings;
        }

        return ProcessColumnSettings.CloneList(authoritativeSettings);
    }
#endif

    private static string LocalizeUnavailableText(string value) =>
        string.Equals(value, NativeProcessInfo.Unavailable, StringComparison.Ordinal)
            ? UnavailableText
            : value;

#if DEBUG
    private static bool RetainedRowGeometryChanged(
        ProcessTableMetrics currentMetrics,
        ProcessTableMetrics nextMetrics,
        ProcessTableVisualMetrics currentVisualMetrics,
        ProcessTableVisualMetrics nextVisualMetrics) =>
        currentMetrics.RowHeight != nextMetrics.RowHeight
        || currentMetrics.CellPadding != nextMetrics.CellPadding
        || currentMetrics.FontSize != nextMetrics.FontSize
        || currentMetrics.ProcessIconSize != nextMetrics.ProcessIconSize
        || currentMetrics.ProcessIconGap != nextMetrics.ProcessIconGap
        || currentMetrics.StatusGlyphSize != nextMetrics.StatusGlyphSize
        || currentVisualMetrics.TreeIndentWidth != nextVisualMetrics.TreeIndentWidth
        || currentVisualMetrics.SemanticSectionChildIndent
        != nextVisualMetrics.SemanticSectionChildIndent
        || currentVisualMetrics.SemanticSectionHeaderSizeOffset
        != nextVisualMetrics.SemanticSectionHeaderSizeOffset
        || currentVisualMetrics.SemanticSectionHeaderUpwardShift
        != nextVisualMetrics.SemanticSectionHeaderUpwardShift
        || currentVisualMetrics.SemanticSectionHeaderTextGap
        != nextVisualMetrics.SemanticSectionHeaderTextGap
        || currentVisualMetrics.TreeExpanderWidth != nextVisualMetrics.TreeExpanderWidth;
#endif

    private Rect ResolveViewport() => ResolveTaskManagerGridViewport();

    private double ResolveStickyHeaderTop(Rect viewport) =>
        Math.Clamp(viewport.Y, min: 0, Math.Max(val1: 0, Bounds.Height - _metrics.HeaderHeight));

    private void DrawRetainedRows(DrawingContext context, ProcessTableColumnLifetime lifetime)
    {
        Rect viewport = ResolveViewport();
        TaskManagerGridLayout.GetVisibleRowRange(
            viewport,
            _visibleRowCount,
            _metrics.HeaderHeight,
            _metrics.RowHeight,
            out int firstRow,
            out int lastRowExclusive);
        for (int visibleIndex = firstRow; visibleIndex < lastRowExclusive; visibleIndex++)
            DrawRetainedRow(context, visibleIndex, lifetime);
    }

    private void DrawRetainedRow(
        DrawingContext context,
        int visibleIndex,
        ProcessTableColumnLifetime lifetime)
    {
        int rowIndex = _visibleRowIndexes[visibleIndex];
        ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
        if (row == null || !_renderCaches.TryGetValue(row.InstanceKey, out ProcessRowRenderCache? cache))
            return;

        double top = _metrics.HeaderHeight + visibleIndex * _metrics.RowHeight;
        using (context.PushTransform(Matrix.CreateTranslation(xPosition: 0, top)))
        {
            if (_isLiveColumnResizeActive && _liveResizeColumns != null)
                DrawLiveResizedRow(context, cache, rowIndex, _liveResizeColumns, lifetime);
            else
                DrawRetainedRowDrawing(context, cache, lifetime);
        }
    }

    private void DrawProcessIcons(DrawingContext context)
    {
        Rect viewport = ResolveViewport();
        TaskManagerGridLayout.GetVisibleRowRange(
            viewport,
            _visibleRowCount,
            _metrics.HeaderHeight,
            _metrics.RowHeight,
            out int firstRow,
            out int lastRowExclusive);
        for (int visibleIndex = firstRow; visibleIndex < lastRowExclusive; visibleIndex++)
        {
            int rowIndex = _visibleRowIndexes[visibleIndex];
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row == null) continue;

            double top = _metrics.HeaderHeight + visibleIndex * _metrics.RowHeight;
            DrawProcessIcon(context, viewport, rowIndex, row, top);
        }
    }

    private void DrawSelections(DrawingContext context)
    {
        if (_selectedProcesses.Count == 0) return;

        Rect viewport = ResolveViewport();
        TaskManagerGridLayout.GetVisibleRowRange(
            viewport,
            _visibleRowCount,
            _metrics.HeaderHeight,
            _metrics.RowHeight,
            out int firstRow,
            out int lastRowExclusive);
        for (int visibleIndex = firstRow; visibleIndex < lastRowExclusive; visibleIndex++)
        {
            ProcessStaticData? row = _snapshot.StaticRows[_visibleRowIndexes[visibleIndex]];
            if (row == null || !_selectedProcesses.Contains(row.InstanceKey)) continue;

            double top = _metrics.HeaderHeight + visibleIndex * _metrics.RowHeight;
            Rect bounds = new(x: 0, top, Bounds.Width, _metrics.RowHeight);
            context.FillRectangle(_selectionBackgroundBrush, bounds);
            DrawSelectionBorder(context, bounds);
        }
    }

    private void DrawSelectionBorder(DrawingContext context, Rect bounds)
    {
        if (_selectionBorderThickness.Left > 0)
        {
            context.FillRectangle(
                _accentBrush,
                new Rect(bounds.Left, bounds.Top, _selectionBorderThickness.Left, bounds.Height));
        }

        if (_selectionBorderThickness.Top > 0)
        {
            context.FillRectangle(
                _accentBrush,
                new Rect(bounds.Left, bounds.Top, bounds.Width, _selectionBorderThickness.Top));
        }

        if (_selectionBorderThickness.Right > 0)
        {
            context.FillRectangle(
                _accentBrush,
                new Rect(
                    bounds.Right - _selectionBorderThickness.Right,
                    bounds.Top,
                    _selectionBorderThickness.Right,
                    bounds.Height));
        }

        if (_selectionBorderThickness.Bottom > 0)
        {
            context.FillRectangle(
                _accentBrush,
                new Rect(
                    bounds.Left,
                    bounds.Bottom - _selectionBorderThickness.Bottom,
                    bounds.Width,
                    _selectionBorderThickness.Bottom));
        }
    }

    private void DrawCopyPreviewUnderline(DrawingContext context)
    {
        for (int segmentIndex = 0; segmentIndex < _textUnderlineSegmentCount; segmentIndex++)
        {
            TextUnderlineSegment segment = _textUnderlineSegments[segmentIndex];
            context.DrawLine(
                _textUnderlinePen,
                new Point(segment.Left, segment.Y),
                new Point(segment.Right, segment.Y));
        }
    }

    private ProcessRowContextMenuRequest CreateRowContextMenuRequest(
        PixelPoint screenPosition,
        int columnIndex)
    {
        ProcessTableColumn[] columns = DisplayColumns;
        _contextCopyColumn = (uint)columnIndex < (uint)columns.Length
            ? columns[columnIndex].Kind
            : null;
        _copyPreviewMode = ProcessCopyPreviewMode.None;
        _textUnderlineSegmentCount = 0;
        int[] selectedRowIndexes = CreateSelectedRowIndexes();
        ProcessEndTaskItem[] selectedProcesses = CreateSelectedEndTaskItems();
        ContextCopyRow[] contextCopyRows = new ContextCopyRow[selectedRowIndexes.Length];
        StringBuilder cellCopyText = new();
        StringBuilder rowCopyText = new();
        for (int selectedIndex = 0; selectedIndex < selectedRowIndexes.Length; selectedIndex++)
        {
            int rowIndex = selectedRowIndexes[selectedIndex];
            ProcessStaticData row = _snapshot.StaticRows[rowIndex]
                                    ?? throw new InvalidOperationException(
                                        "A published process row is missing static data.");
            EnsureDynamicDrawingCurrent(rowIndex, row);

            string?[] valuesByColumn = new string?[ProcessTableColumnCatalog.Definitions.Length];
            for (int visibleColumnIndex = 0; visibleColumnIndex < columns.Length; visibleColumnIndex++)
            {
                ProcessTableColumnKind kind = columns[visibleColumnIndex].Kind;
                valuesByColumn[(int)kind] = GetCellDisplayValue(rowIndex, kind);
            }

            contextCopyRows[selectedIndex] = new ContextCopyRow(row.InstanceKey, valuesByColumn);
            if (selectedIndex > 0)
            {
                cellCopyText.AppendLine();
                rowCopyText.AppendLine();
            }

            if (_contextCopyColumn.HasValue)
                cellCopyText.Append(valuesByColumn[(int)_contextCopyColumn.Value] ?? string.Empty);
            AppendRowCopyText(rowCopyText, valuesByColumn, columns);
        }

        _contextCopyRows = contextCopyRows;
        InvalidateLayers(
            RenderLayerMask.DynamicRows
            | RenderLayerMask.CopyPreview);
        return new ProcessRowContextMenuRequest(
            new ProcessEndTaskRequest(selectedProcesses),
            screenPosition,
            cellCopyText.ToString(),
            rowCopyText.ToString());
    }

    private static ProcessEndTaskItem CreateEndTaskItem(ProcessStaticData row) =>
        new(
            new ProcessTerminationTarget(row.ProcessID, row.InstanceKey.CreationTimeTicks),
            row.Image.Name);

    private ProcessEndTaskItem[] CreateSelectedEndTaskItems()
    {
        int[] selectedRowIndexes = CreateSelectedRowIndexes();
        List<ProcessEndTaskItem> selectedProcesses = [];
        HashSet<ProcessInstanceKey> addedProcesses = [];
        for (int selectedIndex = 0; selectedIndex < selectedRowIndexes.Length; selectedIndex++)
        {
            ProcessStaticData row = _snapshot.StaticRows[selectedRowIndexes[selectedIndex]]
                                    ?? throw new InvalidOperationException(
                                        "A published process row is missing static data.");
            if (GetRowMembers(row.InstanceKey) is { } memberInstanceKeys)
            {
                for (int memberIndex = 0; memberIndex < memberInstanceKeys.Length; memberIndex++)
                    AddEndTaskItem(memberInstanceKeys[memberIndex], addedProcesses, selectedProcesses);
                continue;
            }

            AddEndTaskItem(row.InstanceKey, addedProcesses, selectedProcesses);
        }

        return [.. selectedProcesses];
    }

    /// <summary>Returns the processes a row acts on when they differ from the row's own process.</summary>
    private ProcessInstanceKey[]? GetRowMembers(ProcessInstanceKey rowInstanceKey) =>
        _membersBySyntheticKey.TryGetValue(rowInstanceKey, out ProcessInstanceKey[]? memberInstanceKeys)
            ? memberInstanceKeys
            : _groupMembersByRootKey.GetValueOrDefault(rowInstanceKey);

    private void AddEndTaskItem(
        ProcessInstanceKey instanceKey,
        HashSet<ProcessInstanceKey> addedProcesses,
        List<ProcessEndTaskItem> selectedProcesses)
    {
        if (!addedProcesses.Add(instanceKey)
            || !_sourceRowIndexByInstance.TryGetValue(instanceKey, out int sourceRowIndex))
            return;
        ProcessStaticData? sourceRow = _sourceSnapshot.StaticRows[sourceRowIndex];
        if (sourceRow != null) selectedProcesses.Add(CreateEndTaskItem(sourceRow));
    }

    private int CountSelectedProcessInstances()
    {
        if (_selectedProcesses.Count == 0) return 0;

        HashSet<ProcessInstanceKey> selectedProcessInstances = [];
        foreach (ProcessInstanceKey selectedRowKey in _selectedProcesses)
        {
            if (GetRowMembers(selectedRowKey) is { } memberInstanceKeys)
            {
                for (int memberIndex = 0; memberIndex < memberInstanceKeys.Length; memberIndex++)
                    selectedProcessInstances.Add(memberInstanceKeys[memberIndex]);
                continue;
            }

            if (_sourceRowIndexByInstance.ContainsKey(selectedRowKey))
                selectedProcessInstances.Add(selectedRowKey);
        }

        return selectedProcessInstances.Count;
    }

    private int[] CreateSelectedRowIndexes()
    {
        if (_selectedProcesses.Count == 0) return [];

        int[] selectedRowIndexes = new int[_selectedProcesses.Count];
        HashSet<ProcessInstanceKey> addedProcesses = new(_selectedProcesses.Count);
        int selectedCount = 0;
        for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
        {
            int rowIndex = _visibleRowIndexes[visibleIndex];
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row == null || !_selectedProcesses.Contains(row.InstanceKey)) continue;

            selectedRowIndexes[selectedCount] = rowIndex;
            selectedCount++;
            addedProcesses.Add(row.InstanceKey);
        }

        if (selectedCount < selectedRowIndexes.Length)
        {
            for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
            {
                ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
                if (row == null
                    || !_selectedProcesses.Contains(row.InstanceKey)
                    || !addedProcesses.Add(row.InstanceKey))
                    continue;

                selectedRowIndexes[selectedCount] = rowIndex;
                selectedCount++;
            }
        }

        if (selectedCount != selectedRowIndexes.Length)
            Array.Resize(ref selectedRowIndexes, selectedCount);
        return selectedRowIndexes;
    }

    private ProcessTerminationTarget[] CreateSelectedTerminationTargets()
    {
        ProcessEndTaskItem[] selectedProcesses = CreateSelectedEndTaskItems();
        ProcessTerminationTarget[] targets = new ProcessTerminationTarget[selectedProcesses.Length];
        for (int processIndex = 0; processIndex < selectedProcesses.Length; processIndex++)
            targets[processIndex] = selectedProcesses[processIndex].Target;
        return targets;
    }

    private static void AppendRowCopyText(
        StringBuilder copyText,
        string?[] valuesByColumn,
        ProcessTableColumn[] columns)
    {
        for (int columnIndex = 0; columnIndex < columns.Length; columnIndex++)
        {
            if (columnIndex > 0) copyText.Append(',');
            string display = valuesByColumn[(int)columns[columnIndex].Kind] ?? string.Empty;
            AppendCSVField(copyText, display);
        }
    }

    private void RebuildCopyPreview()
    {
        _textUnderlineSegmentCount = 0;
        if (_copyPreviewMode == ProcessCopyPreviewMode.None || _contextCopyRows.Length == 0) return;

        ProcessTableColumn[] columns = DisplayColumns;
        EnsureTextUnderlineSegmentCapacity(checked(_contextCopyRows.Length * columns.Length));
        for (int copyRowIndex = 0; copyRowIndex < _contextCopyRows.Length; copyRowIndex++)
        {
            ContextCopyRow copyRow = _contextCopyRows[copyRowIndex];
            int visibleIndex = FindVisibleProcess(copyRow.Process);
            if (visibleIndex < 0) continue;

            int rowIndex = _visibleRowIndexes[visibleIndex];
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row == null) continue;
            double rowTop = _metrics.HeaderHeight + visibleIndex * _metrics.RowHeight;
            int treeLayoutKey = GetTreeLayoutKey(rowIndex);
            if (_copyPreviewMode == ProcessCopyPreviewMode.Row)
            {
                for (int columnIndex = 0; columnIndex < columns.Length; columnIndex++)
                {
                    string display = copyRow.ValuesByColumn[(int)columns[columnIndex].Kind]
                                     ?? string.Empty;
                    AddTextUnderlineSegment(columns[columnIndex], display, treeLayoutKey, rowTop);
                }

                continue;
            }

            if (!_contextCopyColumn.HasValue) continue;
            int previewColumnIndex = FindColumn(columns, _contextCopyColumn.Value);
            if (previewColumnIndex < 0) continue;
            ProcessTableColumn column = columns[previewColumnIndex];
            string cellDisplay = copyRow.ValuesByColumn[(int)column.Kind] ?? string.Empty;
            AddTextUnderlineSegment(column, cellDisplay, treeLayoutKey, rowTop);
        }
    }

    private void EnsureDynamicDrawingCurrent(int rowIndex, ProcessStaticData row)
    {
        if (!_hasDynamicColumns
            || !_renderCaches.TryGetValue(row.InstanceKey, out ProcessRowRenderCache? cache))
            return;

        cache.PendingDynamicFingerprint = CalculateDynamicFingerprint(rowIndex);
        if (cache.DynamicDrawing != null
            && cache.DynamicMetricsGeneration == _gridMetricsGeneration
            && cache.DynamicFingerprint == cache.PendingDynamicFingerprint)
            return;

        RebuildDynamicDrawing(cache, rowIndex);
    }

    private int FindVisibleProcess(ProcessInstanceKey process)
    {
        for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
        {
            ProcessStaticData? row = _snapshot.StaticRows[_visibleRowIndexes[visibleIndex]];
            if (row?.InstanceKey == process) return visibleIndex;
        }

        return -1;
    }

    private ProcessViewportAnchor? CaptureViewportAnchor()
    {
        if (IsTaskManagerGridDisposed
            || _visibleRowCount <= 0
            || _selectedProcess is not { } selectedProcess)
            return null;

        ProcessRowHoverGeometry geometry = CreateRowHoverGeometry();
        int visibleIndex = FindVisibleProcess(selectedProcess);
        if (!geometry.IsRowVisible(visibleIndex)) return null;

        return new ProcessViewportAnchor(
            selectedProcess,
            _metrics.HeaderHeight + visibleIndex * _metrics.RowHeight,
            TaskManagerGridLayout.GetContentHeight(
                _visibleRowCount,
                _metrics.HeaderHeight,
                _metrics.RowHeight),
            _semanticRowClassifications[_visibleRowIndexes[visibleIndex]]);
    }

    private void RestoreViewportAnchor(ProcessViewportAnchor? viewportAnchor) =>
        RestoreViewportAnchor(viewportAnchor, followSectionChange: true);

    /// <summary>
    /// Scrolls the anchored row back to its captured position. Live refreshes pass
    /// <paramref name="followSectionChange"/> false, so a process moving to another semantic section, such as an
    /// app whose window End task just closed, does not drag the view along.
    /// </summary>
    private void RestoreViewportAnchor(ProcessViewportAnchor? viewportAnchor, bool followSectionChange)
    {
        if (IsTaskManagerGridDisposed || viewportAnchor is not { } anchor) return;

        int visibleIndex = FindVisibleProcess(anchor.Process);
        if (visibleIndex < 0) return;

        double nextRowTop = _metrics.HeaderHeight + visibleIndex * _metrics.RowHeight;
        double nextContentHeight = TaskManagerGridLayout.GetContentHeight(
            _visibleRowCount,
            _metrics.HeaderHeight,
            _metrics.RowHeight);
        ProcessViewportAnchorAdjustment? adjustment = anchor.ResolveAdjustment(
            nextRowTop,
            nextContentHeight,
            _semanticRowClassifications[_visibleRowIndexes[visibleIndex]],
            followSectionChange);
        if (adjustment is not { } requestedAdjustment) return;

        if (requestedAdjustment.ContentHeightChanged) InvalidateMeasure();
        ViewportAnchorAdjustmentRequested?.Invoke(requestedAdjustment);
    }

    private void AddTextUnderlineSegment(
        ProcessTableColumn column,
        string display,
        int treeLayoutKey,
        double rowTop)
    {
        if (display.Length == 0 || _textUnderlineSegmentCount >= _textUnderlineSegments.Length) return;

        using CellTextLayout layout = CreateCellLayout(column, display, treeLayoutKey);
        double width = Math.Min(layout.Text.Width, layout.AvailableWidth);
        if (width <= 0) return;

        double underlineY = Math.Min(
            _metrics.RowHeight - _visualMetrics.TextUnderlineThickness,
            layout.Top + layout.Text.Baseline + _visualMetrics.TextUnderlineThickness);
        _textUnderlineSegments[_textUnderlineSegmentCount] = new TextUnderlineSegment(
            layout.Left,
            layout.Left + width,
            rowTop + underlineY);
        _textUnderlineSegmentCount++;
    }

    private void EnsureTextUnderlineSegmentCapacity(int count)
    {
        if (_textUnderlineSegments.Length >= count) return;

        int capacity = Math.Max(val1: 1, Math.Max(_columns.Length, _textUnderlineSegments.Length));
        while (capacity < count)
            capacity = checked(capacity * 2);
        Array.Resize(ref _textUnderlineSegments, capacity);
    }

    private static void AppendCSVField(StringBuilder destination, string value)
    {
        bool requiresQuotes = false;
        for (int characterIndex = 0; characterIndex < value.Length; characterIndex++)
        {
            char character = value[characterIndex];
            if (character is not (',' or '"' or '\r' or '\n')) continue;
            requiresQuotes = true;
            break;
        }

        if (!requiresQuotes)
        {
            destination.Append(value);
            return;
        }

        destination.Append('"');
        for (int characterIndex = 0; characterIndex < value.Length; characterIndex++)
        {
            char character = value[characterIndex];
            if (character == '"') destination.Append('"');
            destination.Append(character);
        }

        destination.Append('"');
    }

    /// <summary>Relayouts the resized cell and translates trailing retained cells without rebuilding the row DAG.</summary>
    private void DrawLiveResizedRow(
        DrawingContext context,
        ProcessRowRenderCache cache,
        int rowIndex,
        ProcessTableColumn[] liveColumns,
        ProcessTableColumnLifetime lifetime)
    {
        int resizedColumnIndex = _interactionColumnIndex;
        if ((uint)resizedColumnIndex >= (uint)_columns.Length)
        {
            DrawRetainedRowDrawing(context, cache, lifetime);
            return;
        }

        ProcessTableColumn committedColumn = _columns[resizedColumnIndex];
        ProcessTableColumn liveColumn = liveColumns[resizedColumnIndex];
        double offset = liveColumn.Width - committedColumn.Width;
        DrawRetainedRowSegment(
            context,
            cache,
            new Rect(x: 0, y: 0, committedColumn.Left, _metrics.RowHeight),
            translationX: 0,
            lifetime);

        ProcessTableColumnDefinition definition = ProcessTableColumnCatalog.Get(liveColumn.Kind);
        if (definition.Lifetime == lifetime)
        {
            string display = GetCellDisplayValue(rowIndex, liveColumn.Kind);
            if (display.Length > 0)
            {
                using CellTextLayout layout = CreateCellLayout(
                    liveColumn,
                    display,
                    GetTreeLayoutKey(rowIndex));
                using (context.PushClip(new Rect(
                           liveColumn.Left,
                           y: 0,
                           liveColumn.Width,
                           _metrics.RowHeight)))
                    layout.Draw(context);
            }
        }

        DrawRetainedRowSegment(
            context,
            cache,
            new Rect(
                liveColumn.Right,
                y: 0,
                Math.Max(val1: 0, Bounds.Width - liveColumn.Right),
                _metrics.RowHeight),
            offset,
            lifetime);
    }

    private void DrawRetainedRowSegment(
        DrawingContext context,
        ProcessRowRenderCache cache,
        Rect clip,
        double translationX,
        ProcessTableColumnLifetime lifetime)
    {
        if (clip.Width <= 0 || clip.Height <= 0) return;

        using (context.PushClip(clip))
        {
            if (Math.Abs(translationX) < 0.01)
            {
                DrawRetainedRowDrawing(context, cache, lifetime);
                return;
            }

            using (context.PushTransform(Matrix.CreateTranslation(translationX, yPosition: 0)))
                DrawRetainedRowDrawing(context, cache, lifetime);
        }
    }

    private void DrawRetainedRowDrawing(
        DrawingContext context,
        ProcessRowRenderCache cache,
        ProcessTableColumnLifetime lifetime)
    {
        RetainedRowDrawing? rowDrawing;
        int metricsGeneration;
        switch (lifetime)
        {
            case ProcessTableColumnLifetime.Static:
                rowDrawing = cache.StaticDrawing;
                metricsGeneration = cache.StaticMetricsGeneration;
                break;
            case ProcessTableColumnLifetime.Dynamic:
                rowDrawing = cache.DynamicDrawing;
                metricsGeneration = cache.DynamicMetricsGeneration;
                break;
            default:
                return;
        }

        if (rowDrawing == null) return;
        if (metricsGeneration == _gridMetricsGeneration)
        {
            rowDrawing.Draw(context);
            return;
        }

        // Keep the previous generation readable while the throttled visible-row rebuild catches up
        Rect rowClip = new(x: 0, y: 0, Bounds.Width, _metrics.RowHeight);
        double verticalOffset = (_metrics.RowHeight - rowDrawing.RowHeight) / 2;
        using (context.PushClip(rowClip))
        using (context.PushTransform(Matrix.CreateTranslation(xPosition: 0, verticalOffset)))
            rowDrawing.Draw(context);
    }

    private void DrawProcessIcon(
        DrawingContext context,
        Rect viewport,
        int rowIndex,
        ProcessStaticData row,
        double top)
    {
        ProcessTableColumn[] columns = DisplayColumns;
        int nameColumnIndex = FindColumn(columns, ProcessTableColumnKind.Name);
        if (nameColumnIndex < 0) return;

        ProcessTableColumn nameColumn = columns[nameColumnIndex];
        if (nameColumn.Right <= viewport.Left || nameColumn.Left >= viewport.Right) return;

        int treeLayoutKey = GetTreeLayoutKey(rowIndex);
        double hierarchyInset = GetHierarchyInset(treeLayoutKey);
        if (IsSemanticSectionRow(rowIndex))
        {
            if (IsSemanticSectionHeaderLayout(treeLayoutKey)
                && HasTreeExpanderSlot(treeLayoutKey))
            {
                DrawTreeExpander(
                    context,
                    nameColumn,
                    row,
                    top,
                    hierarchyInset,
                    isSemanticSectionHeader: true);
            }
            return;
        }

        double iconTop = top + (_metrics.RowHeight - _metrics.ProcessIconSize) / 2;
        double expanderInset = ReservesTreeExpanderSlot(treeLayoutKey)
            ? _visualMetrics.TreeExpanderWidth
            : 0;
        Rect iconBounds = new(
            nameColumn.Left + _metrics.CellPadding + hierarchyInset + expanderInset,
            iconTop,
            _metrics.ProcessIconSize,
            _metrics.ProcessIconSize);
        if (IsSemanticGroupRootLine(rowIndex))
            DrawRootLineGlyph(context, iconBounds);
        else if (_processIconService.GetOrQueue(row.Image.IconSource) is { } icon)
            context.DrawImage(icon, iconBounds);
        else
        {
            context.FillRectangle(
                _accentBrush,
                iconBounds,
                (float)_visualMetrics.ProcessIconCornerRadius);
        }

        if (HasTreeExpanderSlot(treeLayoutKey))
        {
            DrawTreeExpander(
                context,
                nameColumn,
                row,
                top,
                hierarchyInset,
                isSemanticSectionHeader: false);
        }
    }

    /// <summary>Draws the Root line's chevron centered in place of a process icon.</summary>
    private void DrawRootLineGlyph(DrawingContext context, Rect iconBounds)
    {
        // Like the tree expanders it is not zoomed; it is laid out at its width and stretched to its height
        double fontSize = _visualMetrics.RootLineGlyphWidth;
        if (_rootLineGlyphText == null || _rootLineGlyphFontSize != fontSize)
        {
            TextLayout replacement = CreateGlyphText(
                TaskManagerGlyphCatalog.ROOT_LINE,
                fontSize,
                _secondaryForegroundBrush);
            _rootLineGlyphText?.Dispose();
            _rootLineGlyphText = replacement;
            _rootLineGlyphFontSize = fontSize;
        }

        // The icon font's line box is its em square, whose center is within 0.016 em of the chevron's ink center
        // NOTE: TextLayout ink metrics are rounded to whole pixels, so centering on them drifts by up to half a pixel
        TextLayout glyphText = _rootLineGlyphText;
        Point center = iconBounds.Center;
        Matrix verticalStretch = Matrix.CreateTranslation(-center.X, -center.Y)
                                 * Matrix.CreateScale(xScale: 1, _visualMetrics.RootLineGlyphHeight / fontSize)
                                 * Matrix.CreateTranslation(center.X, center.Y);
        using (context.PushTransform(verticalStretch))
        {
            glyphText.Draw(
                context,
                new Point(center.X - glyphText.Width / 2, center.Y - glyphText.Height / 2));
        }
    }

    private void DrawTreeExpander(
        DrawingContext context,
        ProcessTableColumn nameColumn,
        ProcessStaticData row,
        double top,
        double hierarchyInset,
        bool isSemanticSectionHeader)
    {
        double caretSizeOffset = isSemanticSectionHeader
            ? _visualMetrics.SemanticSectionCaretSizeOffset / 2
            : 0;
        double chevronHalfWidth = _visualMetrics.TreeExpanderChevronHalfWidth
                                  + caretSizeOffset;
        double chevronHalfHeight = _visualMetrics.TreeExpanderChevronHalfHeight
                                   + caretSizeOffset;
        double centerX = nameColumn.Left
                         + _metrics.CellPadding
                         + hierarchyInset
                         + _visualMetrics.TreeExpanderWidth / 2;
        double centerY = top + _metrics.RowHeight / 2;
        if (isSemanticSectionHeader)
            centerY -= _visualMetrics.SemanticSectionCaretUpwardShift;
        if (ActiveCollapsedProcesses.Contains(row.InstanceKey))
        {
            context.DrawLine(
                _treeExpanderPen,
                new Point(
                    centerX - chevronHalfWidth,
                    centerY - chevronHalfHeight),
                new Point(centerX + chevronHalfWidth, centerY));
            context.DrawLine(
                _treeExpanderPen,
                new Point(centerX + chevronHalfWidth, centerY),
                new Point(
                    centerX - chevronHalfWidth,
                    centerY + chevronHalfHeight));
            return;
        }

        context.DrawLine(
            _treeExpanderPen,
            new Point(
                centerX - chevronHalfHeight,
                centerY - chevronHalfWidth),
            new Point(centerX, centerY + chevronHalfWidth));
        context.DrawLine(
            _treeExpanderPen,
            new Point(centerX, centerY + chevronHalfWidth),
            new Point(
                centerX + chevronHalfHeight,
                centerY - chevronHalfWidth));
    }

    private void DrawColumnGrid(DrawingContext context, Rect viewport)
    {
        ProcessTableColumn[] columns = DisplayColumns;
        for (int columnIndex = 1; columnIndex < columns.Length; columnIndex++)
        {
            double left = columns[columnIndex].Left;
            if (left < viewport.Left || left > viewport.Right) continue;
            context.DrawLine(_gridPen, new Point(left, viewport.Y), new Point(left, viewport.Bottom));
        }
    }

    private void DrawHeaderBackground(DrawingContext context, double top)
    {
        Rect headerBounds = new(x: 0, top, Bounds.Width, _metrics.HeaderHeight);
        context.FillRectangle(_backgroundBrush, headerBounds);
    }

    private void DrawHeaderContent(DrawingContext context, double top)
    {
        ProcessTableColumn[] columns = DisplayColumns;
        Rect viewport = ResolveViewport();
        // Column names occupy the lower line while live totals are stacked above them
        double titleLineHeight = StacksLiveTotals
            ? _metrics.HeaderHeight / StackedHeaderLineCount
            : _metrics.HeaderHeight;
        double titleLineTop = top + _metrics.HeaderHeight - titleLineHeight;
        for (int columnIndex = 0; columnIndex < columns.Length; columnIndex++)
        {
            ProcessTableColumn column = columns[columnIndex];
            if (column.Right <= viewport.Left || column.Left >= viewport.Right) continue;

            double textLeft = column.Left + _metrics.CellPadding;
            bool isSortedColumn = column.Kind == _sortColumn;
            bool useDescendingCaret = isSortedColumn
                                      && _sortDescending
                                      != ProcessTableColumnCatalog.SortsDescendingByDefault(column.Kind);
            TextLayout? caret = isSortedColumn
                ? useDescendingCaret ? _descendingCaretText : _ascendingCaretText
                : null;
            double caretX = caret == null
                ? column.Right
                : column.Right - _sortCaretRightMargin - caret.Width;
            double headerTextRight = caret == null
                ? column.Right - _metrics.CellPadding
                : caretX - _metrics.CellPadding;
            double headerTextWidth = Math.Max(val1: 0, headerTextRight - textLeft);
            if (headerTextWidth > 0 && _metrics.HeaderHeight > 0)
            {
                bool needsLiveResizeLayout = column.Alignment == ProcessTableColumnAlignment.Right
                                             && Math.Abs(column.Width - _columns[columnIndex].Width) >= 0.01;
                using HeaderContentLayout? liveResizeText = needsLiveResizeLayout
                    ? CreateHeaderText(column, headerTextWidth)
                    : null;
                HeaderContentLayout headerText = liveResizeText
                                                 ?? _headerTexts[columnIndex].Get(
                                                     isSortedColumn,
                                                     useDescendingCaret);
                Rect headerClip = new(
                    textLeft,
                    top,
                    headerTextWidth,
                    _metrics.HeaderHeight);
                using (context.PushClip(headerClip))
                    headerText.Draw(context, textLeft, top, _metrics.HeaderHeight);
            }

            if (caret != null)
            {
                double caretTop = titleLineTop + Math.Max(val1: 0, (titleLineHeight - caret.Height) / 2);
                caret.Draw(context, new Point(caretX, caretTop));
            }

            if (columnIndex == 0) continue;
            context.DrawLine(
                _gridPen,
                new Point(column.Left, top),
                new Point(column.Left, top + _metrics.HeaderHeight));
        }
    }

    private void DrawHeaderInteraction(DrawingContext context, Rect viewport, double headerTop)
    {
        if (_headerInteraction == HeaderInteractionMode.Resizing && _enableLiveColumnResizing) return;

        ProcessTableColumn[] columns = DisplayColumns;
        if ((uint)_interactionColumnIndex >= (uint)columns.Length) return;

        switch (_headerInteraction)
        {
            case HeaderInteractionMode.Resizing:
            {
                double dividerX = columns[_interactionColumnIndex].Left + _resizePreviewWidth;
                if (dividerX >= viewport.Left && dividerX <= viewport.Right)
                {
                    context.DrawLine(
                        _columnInteractionPen,
                        new Point(dividerX, headerTop),
                        new Point(dividerX, viewport.Bottom));
                }

                return;
            }
            case HeaderInteractionMode.Reordering:
            {
                if (_reorderInsertionIndex != _interactionColumnIndex)
                {
                    double insertionX = ProcessTableLayout.GetReorderInsertionX(
                        columns,
                        _interactionColumnIndex,
                        _reorderInsertionIndex);
                    if (double.IsFinite(insertionX)
                        && insertionX >= viewport.Left
                        && insertionX <= viewport.Right)
                    {
                        context.DrawLine(
                            _columnInteractionPen,
                            new Point(insertionX, headerTop),
                            new Point(insertionX, viewport.Bottom));
                    }
                }

                DrawDraggedHeader(context, viewport, headerTop);
                return;
            }
        }
    }

    private void DrawDraggedHeader(DrawingContext context, Rect viewport, double headerTop)
    {
        ProcessTableColumn column = DisplayColumns[_interactionColumnIndex];
        double minimumLeft = viewport.Left;
        double maximumLeft = Math.Max(minimumLeft, viewport.Right - column.Width);
        double left = Math.Clamp(_headerDragX - _headerPointerOffsetX, minimumLeft, maximumLeft);
        Rect bounds = new(left, headerTop, column.Width, _metrics.HeaderHeight);
        context.FillRectangle(_backgroundBrush, bounds);
        context.DrawRectangle(brush: null, _columnInteractionPen, bounds);

        HeaderContentLayout headerText = _headerTexts[_interactionColumnIndex].Normal;
        double textLeft = left + _metrics.CellPadding;
        double textWidth = Math.Max(val1: 0, column.Width - _metrics.CellPadding * 2);
        if (textWidth <= 0 || _metrics.HeaderHeight <= 0) return;
        Rect textClip = new(
            textLeft,
            headerTop,
            textWidth,
            _metrics.HeaderHeight);
        using (context.PushClip(textClip))
            headerText.Draw(context, textLeft, headerTop, _metrics.HeaderHeight);
    }

    private void UpdateRetainedDrawings()
    {
        if (IsTaskManagerGridZoomActive)
        {
            QueueTaskManagerGridZoomWork();
            return;
        }

        TaskManagerGridLayout.GetRetainedRowRange(
            ResolveViewport(),
            _visibleRowCount,
            _metrics.HeaderHeight,
            _metrics.RowHeight,
            out int firstVisibleIndex,
            out int lastVisibleIndexExclusive);
        UpdateRetainedDrawings(firstVisibleIndex, lastVisibleIndexExclusive);
    }

    private void EnsureRetainedDrawingsForViewport()
    {
        if (IsTaskManagerGridDisposed) return;
        if (IsTaskManagerGridZoomActive)
        {
            QueueTaskManagerGridZoomWork();
            return;
        }

        TaskManagerGridLayout.GetRetainedRowRange(
            ResolveViewport(),
            _visibleRowCount,
            _metrics.HeaderHeight,
            _metrics.RowHeight,
            out int firstVisibleIndex,
            out int lastVisibleIndexExclusive);
        if (firstVisibleIndex == _retainedFirstVisibleIndex
            && lastVisibleIndexExclusive == _retainedLastVisibleIndexExclusive)
        {
            ScheduleWarmDynamicRefresh();
            return;
        }

        UpdateRetainedDrawings(firstVisibleIndex, lastVisibleIndexExclusive);
    }

    private void UpdateRetainedDrawings(
        int firstVisibleIndex,
        int lastVisibleIndexExclusive)
    {
        CommitRetainedDrawingRange(firstVisibleIndex, lastVisibleIndexExclusive);

        for (int visibleIndex = firstVisibleIndex;
             visibleIndex < lastVisibleIndexExclusive;
             visibleIndex++)
        {
            EnsureRowDrawingsCurrent(
                visibleIndex,
                rebuildChangedDynamicDrawingImmediately: false);
        }

        ScheduleWarmDynamicRefresh();
    }

    private void CommitRetainedDrawingRange(
        int firstVisibleIndex,
        int lastVisibleIndexExclusive)
    {
        foreach (ProcessRowRenderCache cache in _renderCaches.Values)
            cache.IsDrawingRetained = false;

        for (int visibleIndex = firstVisibleIndex;
             visibleIndex < lastVisibleIndexExclusive;
             visibleIndex++)
        {
            int rowIndex = _visibleRowIndexes[visibleIndex];
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row == null || !_renderCaches.TryGetValue(row.InstanceKey, out ProcessRowRenderCache? cache))
                continue;

            cache.IsDrawingRetained = true;
        }

        foreach (ProcessRowRenderCache cache in _renderCaches.Values)
        {
            if (!cache.IsDrawingRetained
                && (cache.StaticDrawing != null || cache.DynamicDrawing != null))
                ReleaseRenderCache(cache);
        }

        _retainedFirstVisibleIndex = firstVisibleIndex;
        _retainedLastVisibleIndexExclusive = lastVisibleIndexExclusive;
    }

    protected override void CommitTaskManagerGridRetainedRange(int firstRow, int lastRowExclusive) =>
        CommitRetainedDrawingRange(firstRow, lastRowExclusive);

    protected override bool RebuildTaskManagerGridZoomRow(int rowIndex) =>
        EnsureRowDrawingsCurrent(
            rowIndex,
            rebuildChangedDynamicDrawingImmediately: true);

    protected override void InvalidateTaskManagerGridRows() =>
        InvalidateLayers(RenderLayerMask.Rows);

    protected override void OnTaskManagerGridZoomCompleted() =>
        ScheduleWarmDynamicRefresh();

    private bool EnsureRowDrawingsCurrent(
        int visibleIndex,
        bool rebuildChangedDynamicDrawingImmediately)
    {
        if ((uint)visibleIndex >= (uint)_visibleRowCount) return false;

        int rowIndex = _visibleRowIndexes[visibleIndex];
        ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
        if (row == null || !_renderCaches.TryGetValue(row.InstanceKey, out ProcessRowRenderCache? cache))
            return false;

        bool rebuiltDrawing = false;
        int treeLayoutKey = GetTreeLayoutKey(rowIndex);
        if (cache.StaticDrawing == null
            || cache.StaticMetricsGeneration != _gridMetricsGeneration
            || cache.StaticTreeLayoutKey != treeLayoutKey)
        {
            ProcessRowDrawing replacementDrawing = BuildStaticRowDrawing(rowIndex);
            ProcessRowDrawing? previousDrawing = cache.StaticDrawing;
            cache.StaticDrawing = replacementDrawing;
            cache.StaticMetricsGeneration = _gridMetricsGeneration;
            cache.StaticTreeLayoutKey = treeLayoutKey;
            ReleaseRowDrawing(previousDrawing);
            rebuiltDrawing = true;
        }

        if (!_hasDynamicColumns) return rebuiltDrawing;

        cache.PendingDynamicFingerprint = CalculateDynamicFingerprint(rowIndex);
        if (cache.DynamicDrawing == null
            || cache.DynamicMetricsGeneration != _gridMetricsGeneration
            || (rebuildChangedDynamicDrawingImmediately
                && cache.DynamicFingerprint != cache.PendingDynamicFingerprint))
        {
            RebuildDynamicDrawing(cache, rowIndex);
            rebuiltDrawing = true;
        }

        return rebuiltDrawing;
    }

    private ProcessRowDrawing BuildStaticRowDrawing(int rowIndex)
    {
        _sharedCellBuffer.Clear();
        _cellTextLayoutBuffer.Clear();
        int treeLayoutKey = GetTreeLayoutKey(rowIndex);
        try
        {
            for (int columnIndex = 0; columnIndex < _columns.Length; columnIndex++)
            {
                ProcessTableColumn column = _columns[columnIndex];
                ProcessTableColumnDefinition definition = ProcessTableColumnCatalog.Get(column.Kind);
                if (definition.Lifetime != ProcessTableColumnLifetime.Static) continue;

                string display = GetCellDisplayValue(rowIndex, column.Kind);
                if (display.Length == 0) continue;

                if (ShouldShareCell(column.Kind, display))
                {
                    int cellTreeLayoutKey = column.Kind == ProcessTableColumnKind.Name ? treeLayoutKey : 0;
                    ProcessSharedCellKey key = new(
                        _gridMetricsGeneration,
                        column.Kind,
                        display,
                        cellTreeLayoutKey);
                    SharedCellLayout sharedCell = AcquireSharedCellLayout(column, key);
                    try
                    {
                        _sharedCellBuffer.Add(sharedCell);
                    }
                    catch
                    {
                        ReleaseSharedCellLayout(sharedCell);
                        throw;
                    }

                    continue;
                }

                CellTextLayout cellTextLayout = CreateCellLayout(column, display, treeLayoutKey);
                try
                {
                    _cellTextLayoutBuffer.Add(cellTextLayout);
                }
                catch
                {
                    cellTextLayout.Dispose();
                    throw;
                }
            }

            SharedCellLayout[] sharedCells = _sharedCellBuffer.Count == 0
                ? []
                : _sharedCellBuffer.ToArray();
            CellTextLayout[] cellTextLayouts = _cellTextLayoutBuffer.Count == 0
                ? []
                : _cellTextLayoutBuffer.ToArray();
            return new ProcessRowDrawing(sharedCells, cellTextLayouts, _metrics.RowHeight);
        }
        catch
        {
            for (int cellIndex = 0; cellIndex < _sharedCellBuffer.Count; cellIndex++)
                ReleaseSharedCellLayout(_sharedCellBuffer[cellIndex]);
            for (int layoutIndex = 0; layoutIndex < _cellTextLayoutBuffer.Count; layoutIndex++)
                _cellTextLayoutBuffer[layoutIndex].Dispose();
            throw;
        }
        finally
        {
            _sharedCellBuffer.Clear();
            _cellTextLayoutBuffer.Clear();
        }
    }

    private SharedCellLayout AcquireSharedCellLayout(ProcessTableColumn column, ProcessSharedCellKey key)
    {
        if (_sharedCellLayouts.TryGetValue(key, out SharedCellLayout? existing))
        {
            existing.ReferenceCount++;
            return existing;
        }

        CellTextLayout cellTextLayout = CreateCellLayout(column, key.Value, key.TreeLayoutKey);
        SharedCellLayout sharedCell = new(key, cellTextLayout);
        try
        {
            _sharedCellLayouts.Add(key, sharedCell);
        }
        catch
        {
            sharedCell.Dispose();
            throw;
        }

        return sharedCell;
    }

    private void ReleaseSharedCellLayouts(SharedCellLayout[] sharedCells)
    {
        for (int cellIndex = 0; cellIndex < sharedCells.Length; cellIndex++)
            ReleaseSharedCellLayout(sharedCells[cellIndex]);
    }

    private void ReleaseRowDrawing(ProcessRowDrawing? rowDrawing)
    {
        if (rowDrawing == null) return;

        ReleaseSharedCellLayouts(rowDrawing.SharedCells);
        DisposeCellTextLayouts(rowDrawing.CellTextLayouts);
    }

    private void ReleaseSharedCellLayout(SharedCellLayout sharedCell)
    {
        sharedCell.ReferenceCount--;
        if (sharedCell.ReferenceCount > 0) return;

        _sharedCellLayouts.Remove(sharedCell.Key);
        sharedCell.Dispose();
    }

    /// <summary>Lays out one cell as text, or as a glyph when the Status column is in glyph mode.</summary>
    private CellTextLayout CreateCellLayout(
        ProcessTableColumn column,
        string display,
        int treeLayoutKey) =>
        column.Kind == ProcessTableColumnKind.Status
        && IsStatusGlyphMode()
        && ProcessStatusFunctions.TryGetStatus(display, out ProcessStatus status)
            ? CreateStatusGlyphLayout(column, status)
            : CreateCellTextLayout(column, display, treeLayoutKey);

    private bool IsStatusGlyphMode() =>
        _settingsByColumn[(int)ProcessTableColumnKind.Status].StatusDisplayMode == ProcessStatusDisplayMode.Glyph;

    private CellTextLayout CreateStatusGlyphLayout(ProcessTableColumn column, ProcessStatus status)
    {
        (Glyph glyph, IBrush brush) = status switch
        {
            ProcessStatus.Suspended => (TaskManagerGlyphCatalog.STATUS_SUSPENDED, _statusGlyphBrushes.Suspended),
            ProcessStatus.EfficiencyMode => (TaskManagerGlyphCatalog.STATUS_EFFICIENCY_MODE,
                _statusGlyphBrushes.EfficiencyMode),
            ProcessStatus.NotResponding => (TaskManagerGlyphCatalog.STATUS_NOT_RESPONDING,
                _statusGlyphBrushes.NotResponding),
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };
        TextLayout text = CreateGlyphText(glyph, _metrics.StatusGlyphSize, brush);
        double availableWidth = Math.Max(val1: 0, column.Width - _metrics.CellPadding * 2);
        double textTop = Math.Max(val1: 0, (_metrics.RowHeight - text.Height) / 2);

        // Right alignment matches Task Manager and keeps the left padding when the glyph does not fit
        double textX = _settingsByColumn[(int)ProcessTableColumnKind.Status].CenterStatusGlyphs
            ? column.Left + (column.Width - text.Width) / 2
            : Math.Max(
                column.Left + _metrics.CellPadding,
                column.Right - _metrics.CellPadding - text.Width);
        return new CellTextLayout(text, textX, textTop, availableWidth);
    }

    private CellTextLayout CreateCellTextLayout(
        ProcessTableColumn column,
        string display,
        int treeLayoutKey)
    {
        bool isSemanticSectionHeader = IsSemanticSectionHeaderLayout(treeLayoutKey);
        double leftInset = _metrics.CellPadding;
        if (column.Kind == ProcessTableColumnKind.Name)
        {
            double leadingContentWidth = isSemanticSectionHeader
                ? _visualMetrics.SemanticSectionHeaderTextGap
                : _metrics.ProcessIconSize + _metrics.ProcessIconGap;
            leftInset += GetHierarchyInset(treeLayoutKey)
                         + (ReservesTreeExpanderSlot(treeLayoutKey)
                              ? _visualMetrics.TreeExpanderWidth
                              : 0)
                         + leadingContentWidth;
        }
        double availableWidth = Math.Max(val1: 0, column.Width - leftInset - _metrics.CellPadding);
        double fontSize = isSemanticSectionHeader
            ? _metrics.FontSize + _visualMetrics.SemanticSectionHeaderSizeOffset
            : _metrics.FontSize;
        TextLayout text = CreateBoundedText(display, availableWidth, fontSize);
        double textHeight = isSemanticSectionHeader ? text.Height : _metrics.RowTextHeight;
        double textTop = Math.Max(val1: 0, (_metrics.RowHeight - textHeight) / 2);
        if (isSemanticSectionHeader)
            textTop -= _visualMetrics.SemanticSectionHeaderUpwardShift;
        double textX = column.Alignment == ProcessTableColumnAlignment.Right
            ? column.Right - _metrics.CellPadding - text.Width
            : column.Left + leftInset;
        return new CellTextLayout(text, textX, textTop, availableWidth);
    }

    /// <summary>
    /// Brings a row's live cells up to date. The row keeps its drawing while the grid metrics and columns stay the
    /// same, and only a cell whose text changed is laid out again.
    /// </summary>
    private void RebuildDynamicDrawing(ProcessRowRenderCache cache, int rowIndex)
    {
        ProcessDynamicRowDrawing? drawing = cache.DynamicDrawing;
        if (drawing != null
            && cache.DynamicMetricsGeneration == _gridMetricsGeneration
            && ReferenceEquals(drawing.Columns, _columns))
        {
            UpdateDynamicCells(drawing, rowIndex);
        }
        else
        {
            ProcessDynamicRowDrawing replacementDrawing = new(_columns, _metrics.RowHeight);
            try
            {
                UpdateDynamicCells(replacementDrawing, rowIndex);
            }
            catch
            {
                ReleaseDynamicRowDrawing(replacementDrawing);
                throw;
            }

            cache.DynamicDrawing = replacementDrawing;
            ReleaseDynamicRowDrawing(drawing);
        }

        cache.DynamicMetricsGeneration = _gridMetricsGeneration;
        cache.DynamicFingerprint = cache.PendingDynamicFingerprint;
    }

    private void UpdateDynamicCells(ProcessDynamicRowDrawing drawing, int rowIndex)
    {
        // A section row shows only its name, which is static
        bool isSemanticSectionRow = IsSemanticSectionRow(rowIndex);
        int treeLayoutKey = GetTreeLayoutKey(rowIndex);
        for (int columnIndex = 0; columnIndex < _columns.Length; columnIndex++)
        {
            ProcessTableColumn column = _columns[columnIndex];
            if (ProcessTableColumnCatalog.Get(column.Kind).Lifetime != ProcessTableColumnLifetime.Dynamic) continue;

            string? text = string.Empty;
            ReadOnlySpan<char> display = isSemanticSectionRow
                ? ReadOnlySpan<char>.Empty
                : FormatDynamicDisplayValue(rowIndex, column.Kind, out text);
            DynamicCellDrawing cell = drawing.Cells[columnIndex] ??= new DynamicCellDrawing();
            if (cell.Shows(display)) continue;

            UpdateDynamicCell(cell, column, display, text, treeLayoutKey);
        }
    }

    /// <summary>
    /// Lays out one live cell's new text. A number is drawn from the per-font glyph cache; a fixed or sampled text,
    /// or a number the cache refuses, is laid out as text the way static cells are.
    /// </summary>
    private void UpdateDynamicCell(
        DynamicCellDrawing cell,
        ProcessTableColumn column,
        ReadOnlySpan<char> display,
        string? text,
        int treeLayoutKey)
    {
        if (display.IsEmpty)
        {
            ReleaseDynamicCellLayouts(cell);
            cell.SetText(display);
            return;
        }

        if (text == null)
        {
            ProcessTableGlyphText glyphText = GetGlyphText();
            ProcessTableGlyphCell glyphs = cell.Glyphs ??= new ProcessTableGlyphCell();
            double availableWidth = Math.Max(val1: 0, column.Width - _metrics.CellPadding * 2);
            if (glyphText.TryLayout(display, availableWidth, glyphs, out double width))
            {
                double textLeft = column.Alignment == ProcessTableColumnAlignment.Right
                    ? column.Right - _metrics.CellPadding - width
                    : column.Left + _metrics.CellPadding;
                double textTop = Math.Max(val1: 0, (_metrics.RowHeight - _metrics.RowTextHeight) / 2);
                glyphs.Show(
                    glyphText.GlyphTypeface,
                    glyphText.FontSize,
                    new Point(textLeft, textTop + glyphText.Baseline));
                ReleaseDynamicCellLayouts(cell);
                cell.GlyphBrush = _foregroundBrush;
                cell.SetText(display);
                return;
            }
        }

        string value = text ?? display.ToString();
        SharedCellLayout? sharedLayout = null;
        CellTextLayout? layout = null;
        if (ShouldShareCell(column.Kind, value))
        {
            sharedLayout = AcquireSharedCellLayout(
                column,
                new ProcessSharedCellKey(_gridMetricsGeneration, column.Kind, value, TreeLayoutKey: 0));
        }
        else
        {
            layout = CreateCellLayout(column, value, treeLayoutKey);
        }

        ReleaseDynamicCellLayouts(cell);
        cell.SharedLayout = sharedLayout;
        cell.Layout = layout;
        cell.SetText(display);
    }

    private void ReleaseDynamicCellLayouts(DynamicCellDrawing cell)
    {
        cell.GlyphBrush = null;
        if (cell.SharedLayout is { } sharedLayout)
        {
            cell.SharedLayout = null;
            ReleaseSharedCellLayout(sharedLayout);
        }

        if (cell.Layout is { } layout)
        {
            cell.Layout = null;
            layout.Dispose();
        }
    }

    private void ReleaseDynamicRowDrawing(ProcessDynamicRowDrawing? drawing)
    {
        if (drawing == null) return;

        for (int cellIndex = 0; cellIndex < drawing.Cells.Length; cellIndex++)
        {
            if (drawing.Cells[cellIndex] is not { } cell) continue;

            ReleaseDynamicCellLayouts(cell);
            cell.Glyphs?.Dispose();
        }
    }

    private ProcessTableGlyphText GetGlyphText()
    {
        if (_glyphText is { } glyphText
            && glyphText.Typeface.Equals(_tableTypeface)
            && glyphText.FontSize.Equals(_metrics.FontSize))
            return glyphText;

        return _glyphText = new ProcessTableGlyphText(_tableTypeface, _metrics.FontSize);
    }

    private int CalculateDynamicFingerprint(int rowIndex)
    {
        HashCode hash = new();
        for (int columnIndex = 0; columnIndex < _columns.Length; columnIndex++)
        {
            ProcessTableColumnKind kind = _columns[columnIndex].Kind;
            if (ProcessTableColumnCatalog.Get(kind).Lifetime != ProcessTableColumnLifetime.Dynamic) continue;

            if (ProcessDataSchema.StoresText(kind))
            {
                hash.Add(_snapshot.GetDynamicText(rowIndex, kind));
                continue;
            }

            long value = _snapshot.GetDynamicNumeric(rowIndex, kind);
            ProcessColumnSetting setting = _settingsByColumn[(int)kind];
            switch (kind)
            {
                case ProcessTableColumnKind.CPU:
                case ProcessTableColumnKind.CPUSingle:
                case ProcessTableColumnKind.GPU:
                case ProcessTableColumnKind.NPU:
                case ProcessTableColumnKind.CPUUtility:
                    hash.Add(QuantizePercent(
                        BitConverter.Int64BitsToDouble(value),
                        setting.ShowDecimalUsage));
                    break;
                case ProcessTableColumnKind.Disk:
                case ProcessTableColumnKind.DiskRead:
                case ProcessTableColumnKind.DiskWrite:
                    hash.Add(QuantizeTransferRate(
                        BitConverter.Int64BitsToDouble(value),
                        BytesPerMebibyte));
                    break;
                case ProcessTableColumnKind.Network:
                    hash.Add(QuantizeTransferRate(
                        BitConverter.Int64BitsToDouble(value),
                        BytesPerMegabit));
                    break;
                case ProcessTableColumnKind.CPUTime:
                    hash.Add(value / TimeSpan.TicksPerSecond);
                    break;
                case ProcessTableColumnKind.Lifetime:
                    hash.Add(value < 0 ? ProcessLifetime.UnavailableTicks : value / TimeSpan.TicksPerSecond);
                    break;
                case ProcessTableColumnKind.WorkingSet:
                case ProcessTableColumnKind.PeakWorkingSet:
                case ProcessTableColumnKind.ActivePrivateWorkingSet:
                case ProcessTableColumnKind.PrivateMemory:
                case ProcessTableColumnKind.SharedWorkingSet:
                case ProcessTableColumnKind.CommitSize:
                case ProcessTableColumnKind.PagedPool:
                case ProcessTableColumnKind.NonPagedPool:
                case ProcessTableColumnKind.DedicatedGPUMemory:
                case ProcessTableColumnKind.SharedGPUMemory:
                case ProcessTableColumnKind.DedicatedNPUMemory:
                case ProcessTableColumnKind.SharedNPUMemory:
                    hash.Add(QuantizeMemory(value, setting.MemoryUnit, isDelta: false));
                    break;
                case ProcessTableColumnKind.WorkingSetDelta:
                    hash.Add(QuantizeMemory(value, setting.MemoryUnit, isDelta: true));
                    break;
                default:
                    hash.Add(value);
                    break;
            }
        }

        return hash.ToHashCode();
    }

    private string GetCellDisplayValue(int rowIndex, ProcessTableColumnKind kind)
    {
        if (IsSemanticSectionRow(rowIndex) && kind != ProcessTableColumnKind.Name)
            return string.Empty;

        return ProcessTableColumnCatalog.Get(kind).Lifetime == ProcessTableColumnLifetime.Static
            ? GetStaticDisplayValue(rowIndex, kind)
            : GetDynamicDisplayValue(rowIndex, kind);
    }

    private SearchColumnValue GetSearchColumnValue(
        int rowIndex,
        ProcessTableColumnKind kind)
    {
        string displayText = GetCellDisplayValue(rowIndex, kind);
        if (ProcessTableColumnCatalog.Get(kind).Lifetime == ProcessTableColumnLifetime.Static)
        {
            ProcessStaticData row = _snapshot.StaticRows[rowIndex]
                                    ?? throw new InvalidOperationException(
                                        "A published process row is missing static data.");
            return kind switch
            {
                ProcessTableColumnKind.ProcessID when
                    _membersBySyntheticKey.ContainsKey(row.InstanceKey) =>
                    SearchColumnValue.TextOnly(displayText),
                ProcessTableColumnKind.ProcessID => SearchColumnValue.Numeric(displayText, row.ProcessID),
                ProcessTableColumnKind.SessionID => CreateSignedSearchValue(
                    displayText,
                    row.NumericValues[_schema.GetStaticNumericSlot(kind)],
                    allowsNegative: false),
                _ => SearchColumnValue.TextOnly(displayText)
            };
        }

        if (ProcessDataSchema.StoresText(kind))
            return SearchColumnValue.TextOnly(displayText);

        long numericValue = _snapshot.GetDynamicNumeric(rowIndex, kind);
        return kind switch
        {
            ProcessTableColumnKind.Status
                or ProcessTableColumnKind.UACVirtualization
                or ProcessTableColumnKind.IOPriority
                or ProcessTableColumnKind.PowerThrottling
                or ProcessTableColumnKind.DPIAwareness => SearchColumnValue.TextOnly(displayText),
            ProcessTableColumnKind.CPU
                or ProcessTableColumnKind.CPUSingle
                or ProcessTableColumnKind.GPU
                or ProcessTableColumnKind.NPU
                or ProcessTableColumnKind.CPUUtility => CreatePercentageSearchValue(displayText, numericValue),
            ProcessTableColumnKind.Disk
                or ProcessTableColumnKind.DiskRead
                or ProcessTableColumnKind.DiskWrite => CreateTransferRateSearchValue(
                    displayText,
                    numericValue,
                    convertToBits: false),
            ProcessTableColumnKind.Network => CreateTransferRateSearchValue(
                displayText,
                numericValue,
                convertToBits: true),
            ProcessTableColumnKind.CPUTime
                or ProcessTableColumnKind.Lifetime
                or ProcessTableColumnKind.JobObjectID => CreateSignedSearchValue(
                    displayText,
                    numericValue,
                    allowsNegative: false),
            ProcessTableColumnKind.Cycle
                or ProcessTableColumnKind.PageFaults
                or ProcessTableColumnKind.Handles
                or ProcessTableColumnKind.Threads
                or ProcessTableColumnKind.UserObjects
                or ProcessTableColumnKind.GDIObjects
                or ProcessTableColumnKind.IOReads
                or ProcessTableColumnKind.IOWrites
                or ProcessTableColumnKind.IOOther
                or ProcessTableColumnKind.IOReadBytes
                or ProcessTableColumnKind.IOWriteBytes
                or ProcessTableColumnKind.IOOtherBytes => SearchColumnValue.Numeric(
                    displayText,
                    unchecked((ulong)numericValue)),
            ProcessTableColumnKind.WorkingSetDelta
                or ProcessTableColumnKind.PageFaultDelta
                or ProcessTableColumnKind.BasePriority => CreateSignedSearchValue(
                    displayText,
                    numericValue,
                    allowsNegative: true),
            _ => CreateSignedSearchValue(displayText, numericValue, allowsNegative: false)
        };
    }

    private static SearchColumnValue CreatePercentageSearchValue(string displayText, long value)
    {
        double percentage = BitConverter.Int64BitsToDouble(value);
        return double.IsFinite(percentage) && percentage >= 0
            ? SearchColumnValue.Numeric(displayText, percentage)
            : SearchColumnValue.TextOnly(displayText);
    }

    private static SearchColumnValue CreateTransferRateSearchValue(
        string displayText,
        long value,
        bool convertToBits)
    {
        double bytesPerSecond = BitConverter.Int64BitsToDouble(value);
        if (!double.IsFinite(bytesPerSecond) || bytesPerSecond < 0)
            return SearchColumnValue.TextOnly(displayText);

        double numericValue = convertToBits ? bytesPerSecond * 8 : bytesPerSecond;
        return SearchColumnValue.Numeric(displayText, numericValue);
    }

    private static SearchColumnValue CreateSignedSearchValue(
        string displayText,
        long value,
        bool allowsNegative) =>
        allowsNegative || value >= 0
            ? SearchColumnValue.Numeric(displayText, value)
            : SearchColumnValue.TextOnly(displayText);

    private string GetStaticDisplayValue(int rowIndex, ProcessTableColumnKind kind)
    {
        ProcessStaticData row = _snapshot.StaticRows[rowIndex]
                                ?? throw new InvalidOperationException(
                                    "A published process row is missing static data.");
        if (kind == ProcessTableColumnKind.ProcessID)
        {
            return _membersBySyntheticKey.ContainsKey(row.InstanceKey)
                ? string.Empty
                : row.ProcessID.ToString(TableCulture);
        }

        string? identityText = GetIdentityText(row, kind);
        if (kind == ProcessTableColumnKind.UserName
            && identityText != null
            && !_settingsByColumn[(int)kind].ShowUserNamePrefix)
        {
            int separatorIndex = identityText.LastIndexOf('\\');
            if (separatorIndex >= 0 && separatorIndex < identityText.Length - 1)
                identityText = identityText[(separatorIndex + 1)..];
        }

        if (identityText != null) return LocalizeUnavailableText(identityText);

        if (ProcessDataSchema.StoresText(kind))
        {
            int slot = _schema.GetStaticTextSlot(kind);
            return slot < 0
                ? string.Empty
                : LocalizeUnavailableText(row.TextValues[slot] ?? string.Empty);
        }

        int numericSlot = _schema.GetStaticNumericSlot(kind);
        if (numericSlot < 0) return string.Empty;
        long value = row.NumericValues[numericSlot];
        return kind switch
        {
            ProcessTableColumnKind.ProcessID => value.ToString(TableCulture),
            ProcessTableColumnKind.SessionID => value < 0 ? UnavailableText : value.ToString(TableCulture),
            _ => FormatDisplayCode(value)
        };
    }

    private static string? GetIdentityText(ProcessStaticData row, ProcessTableColumnKind kind) => kind switch
    {
        ProcessTableColumnKind.Name => row.Image.Name,
        ProcessTableColumnKind.UserName => row.UserName,
        ProcessTableColumnKind.ImagePath => row.Image.ImagePath,
        ProcessTableColumnKind.Description => row.Image.Description,
        _ => null
    };

    private string GetDynamicDisplayValue(int rowIndex, ProcessTableColumnKind kind)
    {
        ReadOnlySpan<char> display = FormatDynamicDisplayValue(rowIndex, kind, out string? text);
        return text ?? display.ToString();
    }

    /// <summary>
    /// Returns a live cell's display text without allocating. A number is formatted into a reused buffer that the
    /// next call overwrites; a fixed or sampled text comes back as <paramref name="text"/>, and the returned
    /// characters are that string's.
    /// </summary>
    private ReadOnlySpan<char> FormatDynamicDisplayValue(
        int rowIndex,
        ProcessTableColumnKind kind,
        out string? text)
    {
        if (ProcessDataSchema.StoresText(kind))
        {
            text = LocalizeUnavailableText(_snapshot.GetDynamicText(rowIndex, kind));
            return text;
        }

        return FormatNumericDisplayValue(kind, _snapshot.GetDynamicNumeric(rowIndex, kind), out text);
    }

    private ReadOnlySpan<char> FormatNumericDisplayValue(
        ProcessTableColumnKind kind,
        long value,
        out string? text)
    {
        ProcessColumnSetting setting = _settingsByColumn[(int)kind];
        int charsWritten;
        while (!TryFormatNumericDisplayValue(kind, value, setting, _cellTextBuffer, out charsWritten, out text))
            _cellTextBuffer = new char[_cellTextBuffer.Length * 2];

        return text != null ? text.AsSpan() : _cellTextBuffer.AsSpan(start: 0, charsWritten);
    }

    /// <summary>
    /// Formats a live numeric value the way its cell shows it. A value shown as fixed text sets
    /// <paramref name="text"/> and writes nothing; false means only that <paramref name="destination"/> is too short.
    /// </summary>
    private bool TryFormatNumericDisplayValue(
        ProcessTableColumnKind kind,
        long value,
        ProcessColumnSetting setting,
        Span<char> destination,
        out int charsWritten,
        out string? text)
    {
        text = null;
        charsWritten = 0;
        switch (kind)
        {
            case ProcessTableColumnKind.Status:
                text = ProcessStatusFunctions.GetText(ProcessStatusFunctions.FromStoredValue(value));
                return true;
            case ProcessTableColumnKind.JobObjectID when value <= 0:
                text = value < 0 ? UnavailableText : string.Empty;
                return true;
            case ProcessTableColumnKind.JobObjectID:
            case ProcessTableColumnKind.BasePriority:
                return value.TryFormat(destination, out charsWritten, format: default, TableCulture);
            case ProcessTableColumnKind.CPU:
            case ProcessTableColumnKind.CPUSingle:
            case ProcessTableColumnKind.GPU:
            case ProcessTableColumnKind.NPU:
            case ProcessTableColumnKind.CPUUtility:
                return TryFormatPercent(
                    destination,
                    BitConverter.Int64BitsToDouble(value),
                    setting,
                    out charsWritten,
                    out text);
            case ProcessTableColumnKind.CPUTime:
                return TryFormatCPUTime(destination, value, out charsWritten);
            case ProcessTableColumnKind.Lifetime when value < 0:
                text = UnavailableText;
                return true;
            case ProcessTableColumnKind.Lifetime:
                return ProcessLifetime.TryFormat(value, destination, out charsWritten);
            case ProcessTableColumnKind.Cycle:
            case ProcessTableColumnKind.IOReads:
            case ProcessTableColumnKind.IOWrites:
            case ProcessTableColumnKind.IOOther:
            case ProcessTableColumnKind.IOReadBytes:
            case ProcessTableColumnKind.IOWriteBytes:
            case ProcessTableColumnKind.IOOtherBytes:
                return unchecked((ulong)value).TryFormat(destination, out charsWritten, format: "N0", TableCulture);
            case ProcessTableColumnKind.WorkingSet:
            case ProcessTableColumnKind.PeakWorkingSet:
            case ProcessTableColumnKind.ActivePrivateWorkingSet:
            case ProcessTableColumnKind.PrivateMemory:
            case ProcessTableColumnKind.SharedWorkingSet:
            case ProcessTableColumnKind.CommitSize:
            case ProcessTableColumnKind.PagedPool:
            case ProcessTableColumnKind.NonPagedPool:
            case ProcessTableColumnKind.DedicatedGPUMemory:
            case ProcessTableColumnKind.SharedGPUMemory:
            case ProcessTableColumnKind.DedicatedNPUMemory:
            case ProcessTableColumnKind.SharedNPUMemory:
                return TryFormatMemory(destination, value, setting, isDelta: false, out charsWritten, out text);
            case ProcessTableColumnKind.WorkingSetDelta:
                return TryFormatMemory(destination, value, setting, isDelta: true, out charsWritten, out text);
            case ProcessTableColumnKind.Disk:
            case ProcessTableColumnKind.DiskRead:
            case ProcessTableColumnKind.DiskWrite:
                return TryFormatTransferRate(
                    destination,
                    BitConverter.Int64BitsToDouble(value),
                    BytesPerMebibyte,
                    suffix: "MB/s",
                    out charsWritten,
                    out text);
            case ProcessTableColumnKind.Network:
                return TryFormatTransferRate(
                    destination,
                    BitConverter.Int64BitsToDouble(value),
                    BytesPerMegabit,
                    suffix: "Mbps",
                    out charsWritten,
                    out text);
            case ProcessTableColumnKind.PageFaults:
            case ProcessTableColumnKind.PageFaultDelta:
            case ProcessTableColumnKind.Handles:
            case ProcessTableColumnKind.Threads:
            case ProcessTableColumnKind.UserObjects:
            case ProcessTableColumnKind.GDIObjects:
                return value.TryFormat(destination, out charsWritten, format: "N0", TableCulture);
            case ProcessTableColumnKind.UACVirtualization:
            case ProcessTableColumnKind.IOPriority:
            case ProcessTableColumnKind.PowerThrottling:
            case ProcessTableColumnKind.DPIAwareness:
                text = FormatDisplayCode(value);
                return true;
            default:
                text = string.Empty;
                return true;
        }
    }

    private void RefreshLiveTotalHeaders()
    {
        ulong changedColumns = UpdateLiveTotalTexts();
        if (changedColumns == 0 || _headerTexts.Length != _columns.Length) return;

        for (int columnIndex = 0; columnIndex < _columns.Length; columnIndex++)
        {
            ProcessTableColumn column = _columns[columnIndex];
            if (!ProcessTableColumnCatalog.Contains(changedColumns, column.Kind)) continue;

            HeaderTextLayouts replacement = CreateHeaderTextLayouts(column);
            HeaderTextLayouts previous = _headerTexts[columnIndex];
            _headerTexts[columnIndex] = replacement;
            previous.Dispose();
        }
    }

    private ulong UpdateLiveTotalTexts()
    {
        ulong changedColumns = 0;
        for (int definitionIndex = 0;
             definitionIndex < ProcessTableColumnCatalog.Definitions.Length;
             definitionIndex++)
        {
            ProcessTableColumnKind column = (ProcessTableColumnKind)definitionIndex;
            ProcessColumnSetting setting = _settingsByColumn[definitionIndex];
            ReadOnlySpan<char> nextText = ReadOnlySpan<char>.Empty;
            string? nextFixedText = string.Empty;
            if (_hasVisibleLiveTotals
                && setting.Visible
                && setting.ShowLiveTotal
                && ProcessColumnSettings.SupportsLiveTotal(column))
            {
                ProcessLiveTotalValue total = ProcessLiveTotalFunctions.Calculate(
                    _sourceSnapshot,
                    _sourceSnapshot.Count,
                    column);
                nextText = FormatLiveTotal(column, total, out nextFixedText);
            }

            string previousText = _liveTotalTextsByColumn[definitionIndex] ?? string.Empty;
            if (nextText.SequenceEqual(previousText)) continue;

            _liveTotalTextsByColumn[definitionIndex] = nextFixedText ?? nextText.ToString();
            changedColumns |= ProcessTableColumnCatalog.GetMask(column);
        }

        return changedColumns;
    }

    private void ClearLiveTotalHeaders()
    {
        bool changed = false;
        for (int columnIndex = 0; columnIndex < _liveTotalTextsByColumn.Length; columnIndex++)
        {
            if (string.IsNullOrEmpty(_liveTotalTextsByColumn[columnIndex])) continue;
            _liveTotalTextsByColumn[columnIndex] = string.Empty;
            changed = true;
        }

        if (changed && _headerTexts.Length == _columns.Length)
            ReplaceHeaderTexts(_columns);
    }

    private ReadOnlySpan<char> FormatLiveTotal(
        ProcessTableColumnKind column,
        ProcessLiveTotalValue total,
        out string? text)
    {
        if (total.HasValue) return FormatNumericDisplayValue(column, total.EncodedValue, out text);

        text = UnavailableText;
        return text;
    }

    private static string FormatDisplayCode(long value)
    {
        ProcessDisplayCode code = (ProcessDisplayCode)value;
        return code == ProcessDisplayCode.Unavailable
            ? UnavailableText
            : ProcessDisplayCodeText.Get(code);
    }

    private static bool TryFormatPercent(
        Span<char> destination,
        double value,
        ProcessColumnSetting setting,
        out int charsWritten,
        out string? text)
    {
        text = null;
        charsWritten = 0;
        long quantized = QuantizePercent(value, setting.ShowDecimalUsage);
        if (quantized < 0)
        {
            text = UnavailableText;
            return true;
        }

        if (setting.ShowDecimalUsage)
        {
            return setting.ShowPercentSuffix
                ? destination.TryWrite(TableCulture, $"{quantized / 10.0:0.0}%", out charsWritten)
                : destination.TryWrite(TableCulture, $"{quantized / 10.0:0.0}", out charsWritten);
        }

        return setting.ShowPercentSuffix
            ? destination.TryWrite(TableCulture, $"{quantized:0}%", out charsWritten)
            : quantized.TryFormat(destination, out charsWritten, format: "0", TableCulture);
    }

    private static bool TryFormatCPUTime(Span<char> destination, long ticks, out int charsWritten)
    {
        long totalSeconds = Math.Max(val1: 0, ticks / TimeSpan.TicksPerSecond);
        long hours = totalSeconds / 3_600;
        long minutes = totalSeconds / 60 % 60;
        long seconds = totalSeconds % 60;
        return destination.TryWrite(TableCulture, $"{hours}:{minutes:00}:{seconds:00}", out charsWritten);
    }

    private bool TryFormatMemory(
        Span<char> destination,
        long bytes,
        ProcessColumnSetting setting,
        bool isDelta,
        out int charsWritten,
        out string? text)
    {
        text = null;
        charsWritten = 0;
        if (!isDelta && bytes < 0)
        {
            text = UnavailableText;
            return true;
        }

        long quantized = QuantizeMemory(bytes, setting.MemoryUnit, isDelta);
        if (quantized == -1 && setting.MemoryUnit == ProcessMemoryUnit.PercentageOfSystem
                            && _totalPhysicalMemoryBytes <= 0)
        {
            text = UnavailableText;
            return true;
        }

        string suffix = setting.MemorySuffix;
        if (setting.MemoryUnit == ProcessMemoryUnit.Kilobytes)
        {
            return suffix.Length == 0
                ? quantized.TryFormat(destination, out charsWritten, format: "N0", TableCulture)
                : destination.TryWrite(TableCulture, $"{quantized:N0} {suffix}", out charsWritten);
        }

        double display = quantized / 10.0;
        if (suffix.Length == 0) return display.TryFormat(destination, out charsWritten, format: "N1", TableCulture);

        return setting.MemoryUnit == ProcessMemoryUnit.PercentageOfSystem
            ? destination.TryWrite(TableCulture, $"{display:N1}{suffix}", out charsWritten)
            : destination.TryWrite(TableCulture, $"{display:N1} {suffix}", out charsWritten);
    }

    private static bool TryFormatTransferRate(
        Span<char> destination,
        double bytesPerSecond,
        double bytesPerDisplayUnit,
        string suffix,
        out int charsWritten,
        out string? text)
    {
        text = null;
        charsWritten = 0;
        long quantized = QuantizeTransferRate(bytesPerSecond, bytesPerDisplayUnit);
        if (quantized < 0)
        {
            text = UnavailableText;
            return true;
        }

        return quantized == 0
            ? destination.TryWrite(TableCulture, $"{ZeroText} {suffix}", out charsWritten)
            : destination.TryWrite(TableCulture, $"{quantized / 10.0:N1} {suffix}", out charsWritten);
    }

    private static long QuantizePercent(double value, bool showDecimalUsage)
    {
        if (!double.IsFinite(value) || value < 0) return -1;
        double scale = showDecimalUsage ? 10 : 1;
        return (long)Math.Round(Math.Max(val1: 0, value) * scale, MidpointRounding.AwayFromZero);
    }

    private static long QuantizeTransferRate(double bytesPerSecond, double bytesPerDisplayUnit)
    {
        if (!double.IsFinite(bytesPerSecond) || bytesPerSecond < 0) return -1;
        if (bytesPerSecond == 0) return 0;

        double scaledTenths = bytesPerSecond / bytesPerDisplayUnit * 10;
        if (scaledTenths >= long.MaxValue) return long.MaxValue;
        long quantized = (long)Math.Round(scaledTenths, MidpointRounding.AwayFromZero);
        return Math.Max(val1: 1, quantized);
    }

    private long QuantizeMemory(long bytes, ProcessMemoryUnit unit, bool isDelta)
    {
        if (!isDelta && bytes < 0) return -1;
        return unit switch
        {
            ProcessMemoryUnit.Kilobytes => isDelta ? ToSignedKibibytes(bytes) : ToKibibytes(bytes),
            ProcessMemoryUnit.Megabytes => QuantizeMemoryFraction(bytes, 1024.0 * 1024.0),
            ProcessMemoryUnit.Gigabytes => QuantizeMemoryFraction(bytes, 1024.0 * 1024.0 * 1024.0),
            ProcessMemoryUnit.PercentageOfSystem when _totalPhysicalMemoryBytes > 0 =>
                QuantizeMemoryFraction(bytes * 100.0, _totalPhysicalMemoryBytes),
            _ => -1
        };
    }

    private static long QuantizeMemoryFraction(double numerator, double divisor) =>
        (long)Math.Round(numerator / divisor * 10, MidpointRounding.AwayFromZero);

    private static long ToKibibytes(long bytes)
    {
        if (bytes < 0) return -1;
        long quotient = bytes / 1024;
        return bytes % 1024 == 0 ? quotient : quotient + 1;
    }

    private static long ToSignedKibibytes(long bytes)
    {
        long quotient = bytes / 1024;
        long remainder = bytes % 1024;
        return remainder switch
        {
            > 0 => quotient + 1,
            < 0 => quotient - 1,
            _ => quotient
        };
    }

    private void ScheduleWarmDynamicRefresh()
    {
        if (IsTaskManagerGridDisposed || IsTaskManagerGridZoomActive || !_hasDynamicColumns) return;

        GetWarmVisibleRowRange(out _warmRefreshCursor, out _warmRefreshEnd);
        if (_warmRefreshCursor >= _warmRefreshEnd || _dynamicRefreshScheduled) return;

        _dynamicRefreshScheduled = true;
        Dispatcher.UIThread.Post(_refreshWarmDynamicDrawings, DispatcherPriority.Background);
    }

    private void RefreshWarmDynamicDrawings()
    {
        _dynamicRefreshScheduled = false;
        if (IsTaskManagerGridDisposed) return;

        bool changed = false;
        int processed = 0;
        long startTimestamp = Stopwatch.GetTimestamp();
        while (_warmRefreshCursor < _warmRefreshEnd && processed < DynamicRefreshBatchSize)
        {
            int rowIndex = _visibleRowIndexes[_warmRefreshCursor];
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row != null
                && _renderCaches.TryGetValue(row.InstanceKey, out ProcessRowRenderCache? cache)
                && (cache.DynamicDrawing == null
                    || cache.DynamicMetricsGeneration != _gridMetricsGeneration
                    || cache.DynamicFingerprint != cache.PendingDynamicFingerprint))
            {
                RebuildDynamicDrawing(cache, rowIndex);
                changed = true;
            }

            _warmRefreshCursor++;
            processed++;
            if (Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds
                >= TimeConstants.DynamicRefreshBudgetMilliseconds)
                break;
        }

        if (changed) InvalidateLayers(RenderLayerMask.DynamicRows);
        if (_warmRefreshCursor < _warmRefreshEnd)
        {
            _dynamicRefreshScheduled = true;
            Dispatcher.UIThread.Post(_refreshWarmDynamicDrawings, DispatcherPriority.Background);
        }
    }

    private void GetWarmVisibleRowRange(out int firstRow, out int lastRowExclusive)
    {
        Rect viewport = ResolveViewport();
        TaskManagerGridLayout.GetVisibleRowRange(
            viewport,
            _visibleRowCount,
            _metrics.HeaderHeight,
            _metrics.RowHeight,
            out int visibleFirst,
            out int visibleLastExclusive);
        firstRow = visibleFirst;
        lastRowExclusive = visibleLastExclusive;
    }

    private void PublishWarmProcesses()
    {
        if (!_samplingActive || _snapshotService == null) return;

        bool sampleEveryProcess = ProcessTableColumnCatalog.Get(_sortColumn).Lifetime
                                  == ProcessTableColumnLifetime.Dynamic
                                  || ProcessSearchColumns.RequiresAllProcessSamples(_filterQuery)
                                  || _hasVisibleLiveTotals;
        if (sampleEveryProcess)
        {
            _snapshotService.SetWarmProcesses(_schema.VisibleMask, _warmProcessIDs, count: 0, sampleEveryProcess: true);
            return;
        }

        GetWarmVisibleRowRange(out int firstRow, out int lastRowExclusive);
        EnsureWarmCapacity(_sourceSnapshot.Count);
        _warmProcessKeySet.Clear();
        int warmProcessCount = 0;
        for (int visibleIndex = firstRow; visibleIndex < lastRowExclusive; visibleIndex++)
        {
            int rowIndex = _visibleRowIndexes[visibleIndex];
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row == null) continue;

            // A root process row showing group totals needs every member sampled, even while collapsed
            if (GetRowMembers(row.InstanceKey) is { } memberInstanceKeys)
            {
                for (int memberIndex = 0; memberIndex < memberInstanceKeys.Length; memberIndex++)
                {
                    ProcessInstanceKey memberInstanceKey = memberInstanceKeys[memberIndex];
                    if (!_warmProcessKeySet.Add(memberInstanceKey)) continue;
                    _warmProcessIDs[warmProcessCount] = memberInstanceKey.ProcessID;
                    warmProcessCount++;
                }

                continue;
            }

            if (!_sourceRowIndexByInstance.ContainsKey(row.InstanceKey)
                || !_warmProcessKeySet.Add(row.InstanceKey))
                continue;
            _warmProcessIDs[warmProcessCount] = row.ProcessID;
            warmProcessCount++;
        }

        _snapshotService.SetWarmProcesses(
            _schema.VisibleMask,
            _warmProcessIDs,
            warmProcessCount,
            sampleEveryProcess: false);
    }

    private void CommitColumnResize(int columnIndex, double width)
    {
        if ((uint)columnIndex >= (uint)_columns.Length || !double.IsFinite(width)) return;
        if (Math.Abs(_columns[columnIndex].Width - width) < 0.01) return;

        List<ProcessColumnSetting> nextSettings = ProcessColumnSettings.WithWidth(
            _columnSettings,
            _columns[columnIndex].Kind,
            width);
        ApplyColumnLayout(nextSettings);
    }

    private void CommitColumnReorder(int columnIndex, int insertionIndex)
    {
        if ((uint)columnIndex >= (uint)_columns.Length
            || (uint)insertionIndex >= (uint)_columns.Length
            || columnIndex == insertionIndex)
            return;

        List<ProcessColumnSetting> nextSettings = ProcessColumnSettings.MoveVisible(
            _columnSettings,
            _columns[columnIndex].Kind,
            insertionIndex);
        ApplyColumnLayout(nextSettings);
    }

    private void ApplyColumnLayout(List<ProcessColumnSetting> settings)
    {
        ProcessViewportAnchor? viewportAnchor = CaptureViewportAnchor();
        List<ProcessColumnSetting> normalized = ProcessColumnSettings.Normalize(settings);
        ProcessTableColumn[] columns = CreateColumns(normalized);
        SearchQuery filterQuery = ProcessSearchColumns.Parse(_filterText, normalized);
        ProcessDataSchema schema = ProcessDataSchema.Create(
            normalized,
            filterQuery.RequiredColumnMask);
        if (schema.VisibleMask != _schema.VisibleMask && _samplingActive && _snapshotService != null)
        {
            _pendingColumnLayout = new PendingColumnLayout(
                normalized,
                columns,
                filterQuery,
                schema);
            ApplySamplingSchemaIfActive(schema);
            ColumnLayoutChanged?.Invoke(normalized);
            return;
        }

        _pendingColumnLayout = null;
        ApplySamplingSchemaIfActive(schema);
        PrepareColumnLayout(columns);
        _columnSettings = normalized;
        _settingsByColumn = CreateColumnSettingsIndex(normalized);
        _hasVisibleLiveTotals = ProcessColumnSettings.HasVisibleLiveTotals(normalized);
        bool headerHeightChanged = UpdateHeaderHeight();
        _filterQuery = filterQuery;
        if (_schema.VisibleMask != schema.VisibleMask)
            ApplySearchSchema(schema, viewportAnchor);
        else
        {
            _schema = schema;
            _rowComparer.SetSchema(schema);
        }

        ApplyDisplayColumnLayout(columns, viewportAnchor);
        ColumnLayoutChanged?.Invoke(normalized);
        if (headerHeightChanged) HeaderHeightChanged?.Invoke();
    }

    private void CommitPendingColumnLayout(
        PendingColumnLayout pendingColumnLayout,
        int count,
        long version,
        ProcessViewportAnchor? viewportAnchor)
    {
        _pendingColumnLayout = null;
        SetStatusToolTipText(null);
        PrepareColumnLayout(pendingColumnLayout.Columns);
        ClearSnapshotPresentationState();
        _schema = pendingColumnLayout.Schema;
        _rowComparer.SetSchema(pendingColumnLayout.Schema);
        _columnSettings = pendingColumnLayout.Settings;
        _settingsByColumn = CreateColumnSettingsIndex(pendingColumnLayout.Settings);
        _hasVisibleLiveTotals =
            ProcessColumnSettings.HasVisibleLiveTotals(pendingColumnLayout.Settings);
        bool headerHeightChanged = UpdateHeaderHeight();
        _filterQuery = pendingColumnLayout.FilterQuery;
        _columns = pendingColumnLayout.Columns;
        UpdateLiveTotalTexts();
        ReplaceHeaderTexts(pendingColumnLayout.Columns);
        UpdateHeaderHoverVisual();
        RebuildFromCopiedSnapshot(count, version, viewportAnchor, followSectionChange: true);
        if (headerHeightChanged) HeaderHeightChanged?.Invoke();
    }

    /// <summary>Applies the header height the live-total layout needs and reports whether it changed.</summary>
    private bool UpdateHeaderHeight()
    {
        double headerHeight = ResolveHeaderHeight();
        if (headerHeight == _metrics.HeaderHeight) return false;

        _metrics = _metrics with { HeaderHeight = headerHeight };
        PublishRowHoverGeometry();
        return true;
    }

    /// <summary>Doubles the AXAML header height while live totals take their own line above the names.</summary>
    private double ResolveHeaderHeight() =>
        _resources.AxamlProcessTable.HeaderHeight * (StacksLiveTotals ? StackedHeaderLineCount : 1);

    private void PrepareColumnLayout(ProcessTableColumn[] columns)
    {
        ResetHeaderInteraction();
        _hasDynamicColumns = ContainsLifetime(columns, ProcessTableColumnLifetime.Dynamic);
        if (_enableLiveColumnResizing
            && (_liveResizeColumns == null || _liveResizeColumns.Length != columns.Length))
            _liveResizeColumns = new ProcessTableColumn[columns.Length];
        if (_textUnderlineSegments.Length != columns.Length)
            _textUnderlineSegments = new TextUnderlineSegment[columns.Length];

        _textUnderlineSegmentCount = 0;
        _contextCopyRows = [];
        _hoveredHeaderColumnIndex = -1;
        if (FindColumn(columns, _sortColumn) >= 0) return;

        _sortColumn = columns[0].Kind;
        _sortDescending = ProcessTableColumnCatalog.SortsDescendingByDefault(_sortColumn);
    }

    private void ApplyDisplayColumnLayout(
        ProcessTableColumn[] columns,
        ProcessViewportAnchor? viewportAnchor)
    {
        SetStatusToolTipText(null);
        _columns = columns;
        UpdateLiveTotalTexts();
        ReplaceHeaderTexts(columns);
        RebuildVisibleRows();
        InvalidateMeasure();
        RestoreViewportAnchor(viewportAnchor);

        foreach (ProcessRowRenderCache cache in _renderCaches.Values)
            ReleaseRenderCache(cache);
        _sharedCellLayouts.Clear();
        UpdateRetainedDrawings();
        PublishWarmProcesses();
        UpdateSelectionOverlay();
        RebuildCopyPreview();
        UpdateHeaderHoverVisual();
        InvalidateLayers(RenderLayerMask.All);
    }

    private void ApplySamplingSchemaIfActive(ProcessDataSchema schema)
    {
        if (_samplingActive) _snapshotService?.SetActiveSchema(schema);
    }

    private void SortFromHeader(double x)
    {
        int columnIndex = ProcessTableLayout.HitTestColumn(x, _columns);
        if (columnIndex < 0) return;

        ProcessViewportAnchor? viewportAnchor = CaptureViewportAnchor();
        ProcessTableColumnKind nextColumn = _columns[columnIndex].Kind;
        bool nextDescending = nextColumn == _sortColumn
            ? !_sortDescending
            : ProcessTableColumnCatalog.SortsDescendingByDefault(nextColumn);
        ApplySort(nextColumn, nextDescending, viewportAnchor);
    }

    private void ApplySort(
        ProcessTableColumnKind column,
        bool descending,
        ProcessViewportAnchor? viewportAnchor)
    {
        _sortColumn = column;
        _sortDescending = descending;
        RebuildVisibleRows();
        RestoreViewportAnchor(viewportAnchor);
        PublishWarmProcesses();
        UpdateRetainedDrawings();
        UpdateSelectionOverlay();
        RebuildCopyPreview();
        InvalidateLayers(
            RenderLayerMask.Rows
            | RenderLayerMask.Icons
            | RenderLayerMask.CopyPreview
            | RenderLayerMask.Header);
    }

    private void ApplyPointerSelection(int visibleIndex, KeyModifiers modifiers)
    {
        if ((uint)visibleIndex < (uint)_visibleRowCount
            && IsSemanticSectionRow(_visibleRowIndexes[visibleIndex]))
            return;

        ProcessInstanceKey[] visibleProcesses = CreateVisibleProcessKeys(
            visibleIndex,
            out int selectableVisibleIndex);
        ProcessSelectionResult result = ProcessSelectionFunctions.ApplyPointerSelection(
            _selectedProcesses,
            visibleProcesses,
            selectableVisibleIndex,
            _selectedProcess,
            _selectionAnchorProcess,
            isControlPressed: (modifiers & KeyModifiers.Control) != 0,
            isShiftPressed: (modifiers & KeyModifiers.Shift) != 0);
        if (!result.Changed) return;

        _selectedProcess = result.ActiveProcess;
        _selectionAnchorProcess = result.AnchorProcess;
        NotifySelectionChanged();
        UpdateSelectionOverlay();
    }

    private void SetActiveSelectedProcess(ProcessInstanceKey process)
    {
        if (!_selectedProcesses.Contains(process) || _selectedProcess == process) return;

        _selectedProcess = process;
        NotifySelectionChanged();
    }

    private ProcessInstanceKey[] CreateVisibleProcessKeys(
        int requestedVisibleIndex,
        out int selectableVisibleIndex)
    {
        ProcessInstanceKey[] visibleProcesses = new ProcessInstanceKey[_visibleRowCount];
        selectableVisibleIndex = -1;
        int writeIndex = 0;
        for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
        {
            int rowIndex = _visibleRowIndexes[visibleIndex];
            if (IsSemanticSectionRow(rowIndex)) continue;

            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row == null)
                throw new InvalidOperationException("A published process row is missing static data.");
            if (visibleIndex == requestedVisibleIndex) selectableVisibleIndex = writeIndex;
            visibleProcesses[writeIndex] = row.InstanceKey;
            writeIndex++;
        }

        if (writeIndex != visibleProcesses.Length)
            Array.Resize(ref visibleProcesses, writeIndex);
        return visibleProcesses;
    }

    private ProcessInstanceKey? FindFirstSelectedProcess()
    {
        for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
        {
            ProcessStaticData? row = _snapshot.StaticRows[_visibleRowIndexes[visibleIndex]];
            if (row != null && _selectedProcesses.Contains(row.InstanceKey)) return row.InstanceKey;
        }

        foreach (ProcessInstanceKey process in _selectedProcesses)
            return process;
        return null;
    }

    private void NotifySelectionChanged()
    {
        SelectedProcessChanged?.Invoke(SelectedTerminationTarget);
        InvalidateLayers(RenderLayerMask.Selection);
    }

    /// <summary>Lists selected processes whose rows are currently visible, in display order.</summary>
    private ProcessInstanceKey[] CaptureVisibleSelectedProcesses()
    {
        if (_selectedProcesses.Count == 0) return [];

        List<ProcessInstanceKey> visibleSelection = new(_selectedProcesses.Count);
        for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
        {
            ProcessStaticData? row = _snapshot.StaticRows[_visibleRowIndexes[visibleIndex]];
            if (row != null && _selectedProcesses.Contains(row.InstanceKey))
                visibleSelection.Add(row.InstanceKey);
        }

        return [.. visibleSelection];
    }

    /// <summary>Deselects rows a collapse just hid, so End task never targets processes the user cannot see.</summary>
    private void DeselectProcessesHiddenByTreeToggle(ProcessInstanceKey[] visibleSelectionBeforeToggle)
    {
        if (visibleSelectionBeforeToggle.Length == 0) return;

        ProcessInstanceKey[] visibleProcesses = CreateVisibleProcessKeys(requestedVisibleIndex: -1, out _);
        ProcessSelectionResult result = ProcessSelectionFunctions.DeselectHiddenProcesses(
            _selectedProcesses,
            visibleSelectionBeforeToggle,
            visibleProcesses,
            _selectedProcess,
            _selectionAnchorProcess);
        if (!result.Changed) return;

        _selectedProcess = result.ActiveProcess;
        _selectionAnchorProcess = result.AnchorProcess;
        NotifySelectionChanged();
    }

    /// <summary>Toggles an expandable row's tree from a click on any of its columns.</summary>
    private bool TryHandleTreeRowClick(int visibleIndex, KeyModifiers modifiers)
    {
        if (_processGroupingStyle == ProcessGroupingStyle.None
            || visibleIndex < 0
            || visibleIndex >= _visibleRowCount)
            return false;

        int rowIndex = _visibleRowIndexes[visibleIndex];
        if (_semanticSectionRowKinds[rowIndex] == SemanticProcessSectionRowKind.Spacer)
        {
            int headerVisibleIndex = visibleIndex + 1;
            if (headerVisibleIndex >= _visibleRowCount) return false;

            int headerRowIndex = _visibleRowIndexes[headerVisibleIndex];
            if (_semanticSectionRowKinds[headerRowIndex]
                != SemanticProcessSectionRowKind.Header)
                return false;
            rowIndex = headerRowIndex;
        }

        if (!_rowHasChildren[rowIndex]) return false;
        if (!ProcessSelectionFunctions.ShouldToggleTreeOnRowClick(
                IsSemanticSectionRow(rowIndex),
                isShiftPressed: (modifiers & KeyModifiers.Shift) != 0))
            return false;

        ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
        if (row == null) return false;

        ApplyPointerSelection(visibleIndex, KeyModifiers.None);
        Focus();
        ProcessViewportAnchor? viewportAnchor = CaptureViewportAnchor();
        ProcessInstanceKey[] visibleSelectionBeforeToggle = CaptureVisibleSelectedProcesses();
        HashSet<ProcessInstanceKey> collapsedProcesses = ActiveCollapsedProcesses;
        bool isCollapsed = collapsedProcesses.Contains(row.InstanceKey);
        if (!isCollapsed)
            CollapseTreeDeep(rowIndex, collapsedProcesses);
        else if ((modifiers & KeyModifiers.Control) != 0)
            ExpandTreeDeep(rowIndex, collapsedProcesses);
        else
            collapsedProcesses.Remove(row.InstanceKey);
        RebuildVisibleRows();
        DeselectProcessesHiddenByTreeToggle(visibleSelectionBeforeToggle);
        InvalidateMeasure();
        RestoreViewportAnchor(viewportAnchor);
        PublishWarmProcesses();
        UpdateRetainedDrawings();
        UpdateSelectionOverlay();
        RebuildCopyPreview();
        InvalidateLayers(RenderLayerMask.All);
        return true;
    }

    private void CollapseTreeDeep(int rootRowIndex, HashSet<ProcessInstanceKey> collapsedProcesses)
    {
        if (TryGetSemanticSectionClassification(
                rootRowIndex,
                out SemanticProcessGroupClassification sectionClassification))
        {
            ProcessStaticData? sectionHeader = _snapshot.StaticRows[rootRowIndex];
            if (sectionHeader != null)
                collapsedProcesses.Add(sectionHeader.InstanceKey);

            for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
            {
                if (!_rowHasChildren[rowIndex]
                    || !IsSemanticClassification(rowIndex, sectionClassification))
                    continue;

                ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
                if (row != null) collapsedProcesses.Add(row.InstanceKey);
            }

            return;
        }

        ReadOnlySpan<int> parentRowIndexes = _treeParentIndexes.AsSpan(start: 0, _rowCount);
        for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
        {
            if (!_rowHasChildren[rowIndex]
                || !ProcessTreeExpansionFunctions.IsDescendantOrSelf(
                    parentRowIndexes,
                    rowIndex,
                    rootRowIndex))
                continue;

            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row != null) collapsedProcesses.Add(row.InstanceKey);
        }
    }

    private void ExpandTreeDeep(int rootRowIndex, HashSet<ProcessInstanceKey> collapsedProcesses)
    {
        if (TryGetSemanticSectionClassification(
                rootRowIndex,
                out SemanticProcessGroupClassification sectionClassification))
        {
            ProcessStaticData? sectionHeader = _snapshot.StaticRows[rootRowIndex];
            if (sectionHeader != null)
                collapsedProcesses.Remove(sectionHeader.InstanceKey);

            for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
            {
                if (!IsSemanticClassification(rowIndex, sectionClassification)) continue;
                ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
                if (row != null) collapsedProcesses.Remove(row.InstanceKey);
            }

            return;
        }

        ReadOnlySpan<int> parentRowIndexes = _treeParentIndexes.AsSpan(start: 0, _rowCount);
        for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
        {
            if (!ProcessTreeExpansionFunctions.IsDescendantOrSelf(
                    parentRowIndexes,
                    rowIndex,
                    rootRowIndex))
                continue;

            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row != null) collapsedProcesses.Remove(row.InstanceKey);
        }
    }

    private bool TryGetSemanticSectionClassification(
        int rowIndex,
        out SemanticProcessGroupClassification classification)
    {
        for (int sectionIndex = 0; sectionIndex < SemanticProcessSections.Count; sectionIndex++)
        {
            SemanticProcessGroupClassification candidate =
                SemanticProcessSections.GetClassification(sectionIndex);
            if (_semanticSectionHeaderRowIndexes[(int)candidate] != rowIndex) continue;

            classification = candidate;
            return true;
        }

        classification = default;
        return false;
    }

    private ProcessRowHoverGeometry CreateRowHoverGeometry()
    {
        Rect viewport = ResolveViewport();
        return new ProcessRowHoverGeometry(
            viewport,
            _visibleRowCount,
            _metrics.HeaderHeight,
            _metrics.RowHeight,
            ResolveStickyHeaderTop(viewport),
            _headerInteraction == HeaderInteractionMode.None && !IsTaskManagerGridDisposed,
            _semanticSectionVisibleStarts[0],
            _semanticSectionVisibleStarts[1],
            _semanticSectionVisibleStarts[2]);
    }

    private void PublishRowHoverGeometry()
    {
        if (IsTaskManagerGridDisposed) return;

        ProcessRowHoverGeometry geometry = CreateRowHoverGeometry();
        if (_hasPublishedRowHoverGeometry && geometry == _publishedRowHoverGeometry) return;

        _hasPublishedRowHoverGeometry = true;
        _publishedRowHoverGeometry = geometry;
        RowHoverGeometryChanged?.Invoke(geometry);
    }

    private void UpdateSelectionOverlay() => InvalidateLayers(RenderLayerMask.Selection);

    private void RebuildVisibleRows()
    {
        Array.Fill(_semanticSectionVisibleStarts, value: -1);
        _usesSemanticSections = SemanticProcessSections.IsEnabled(_processGroupingStyle);
        Array.Clear(_filterIncludedRows, index: 0, _rowCount);
        for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
        {
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row == null
                || IsSemanticSectionRow(rowIndex)
                || !MatchesFilter(rowIndex))
                continue;
            _filterIncludedRows[rowIndex] = true;

            if (_processGroupingStyle == ProcessGroupingStyle.None) continue;
            int ancestorRowIndex = _treeParentIndexes[rowIndex];
            int remainingEdges = _rowCount;
            while (ancestorRowIndex >= 0 && remainingEdges > 0)
            {
                _filterIncludedRows[ancestorRowIndex] = true;
                ancestorRowIndex = _treeParentIndexes[ancestorRowIndex];
                remainingEdges--;
            }
        }

        // A Root line stays with its root process row whenever that row survives the search
        if (_hasSemanticGroupRootLines && !_filterQuery.IsEmpty)
        {
            for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
            {
                if (!_semanticGroupRootLines[rowIndex]) continue;

                int rootRowIndex = _treeParentIndexes[rowIndex];
                if (rootRowIndex >= 0 && _filterIncludedRows[rootRowIndex])
                    _filterIncludedRows[rowIndex] = true;
            }
        }

        int writeIndex = 0;
        for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
        {
            if (!_filterIncludedRows[rowIndex]) continue;
            _visibleRowIndexes[writeIndex] = rowIndex;
            writeIndex++;
        }
        _visibleRowCount = writeIndex;
        SortVisibleRows();
        if (_usesSemanticSections && _visibleRowCount > 0)
            BuildSemanticSectionedVisibleRows();
        else if (_processGroupingStyle != ProcessGroupingStyle.None && _visibleRowCount > 1)
            BuildGroupedVisibleRows();
        else
            ClearTreeLayout();
        PublishRowHoverGeometry();
        // A regex can time out while matching, which invalidates a query that parsed
        PublishFilterError();
    }

    private void PublishFilterError()
    {
        string? errorMessage = _filterQuery.ErrorMessage;
        if (string.Equals(errorMessage, _publishedFilterError, StringComparison.Ordinal)) return;

        _publishedFilterError = errorMessage;
        FilterErrorChanged?.Invoke(errorMessage);
    }

    private bool MatchesFilter(int rowIndex)
    {
        if (_filterQuery.IsEmpty) return true;
        return _filterQuery.Matches(rowIndex, _resolveSearchValue);
    }

    private void SortVisibleRows()
    {
        _rowComparer.Column = _sortColumn;
        _rowComparer.IsDescending = _sortDescending;
        _rowComparer.ShowUserNamePrefix = _settingsByColumn[(int)ProcessTableColumnKind.UserName]
            .ShowUserNamePrefix;
        Array.Sort(_visibleRowIndexes, index: 0, _visibleRowCount, _rowComparer);
    }

    /// <summary>Builds a sorted parent/child traversal using reusable contiguous buffers.</summary>
    private void BuildGroupedVisibleRows()
    {
        BuildTreeChildIndexes();

        int outputCount = 0;
        for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
        {
            int rowIndex = _visibleRowIndexes[visibleIndex];
            if (_treeParentIndexes[rowIndex] >= 0 || _treeVisited[rowIndex] != 0) continue;
            outputCount = AppendTree(rowIndex, outputCount, initialDepth: 0);
        }

        // PID reuse or malformed native data can form a cycle; retain those rows as an extra root tree
        for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
        {
            int rowIndex = _visibleRowIndexes[visibleIndex];
            if (_treeVisited[rowIndex] != 0) continue;
            outputCount = AppendTree(rowIndex, outputCount, initialDepth: 0);
        }

        Array.Copy(_treeOrderBuffer, _visibleRowIndexes, outputCount);
        _visibleRowCount = outputCount;
    }

    private void BuildTreeChildIndexes()
    {
        Array.Clear(_treeChildCounts, index: 0, _rowCount);
        Array.Clear(_rowDepths, index: 0, _rowCount);
        Array.Clear(_rowHasChildren, index: 0, _rowCount);
        Array.Clear(_treeVisited, index: 0, _rowCount);

        for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
        {
            int rowIndex = _visibleRowIndexes[visibleIndex];
            int parentRowIndex = _treeParentIndexes[rowIndex];
            if (parentRowIndex < 0 || !_filterIncludedRows[parentRowIndex]) continue;
            _treeChildCounts[parentRowIndex]++;
            _rowHasChildren[parentRowIndex] = true;
        }

        int childOffset = 0;
        for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
        {
            _treeChildStarts[rowIndex] = childOffset;
            _treeChildWriteOffsets[rowIndex] = childOffset;
            childOffset += _treeChildCounts[rowIndex];
        }

        // A Root line leads its root process row's children under every sort
        if (_hasSemanticGroupRootLines)
        {
            for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
            {
                int rowIndex = _visibleRowIndexes[visibleIndex];
                int parentRowIndex = _treeParentIndexes[rowIndex];
                if (parentRowIndex < 0 || !_semanticGroupRootLines[rowIndex]) continue;
                _treeChildren[_treeChildWriteOffsets[parentRowIndex]++] = rowIndex;
            }
        }

        // Iterating the already-sorted candidates preserves the selected sort within each sibling set
        for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
        {
            int rowIndex = _visibleRowIndexes[visibleIndex];
            int parentRowIndex = _treeParentIndexes[rowIndex];
            if (parentRowIndex < 0 || _semanticGroupRootLines[rowIndex]) continue;
            _treeChildren[_treeChildWriteOffsets[parentRowIndex]++] = rowIndex;
        }

        for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
        {
            int rowIndex = _visibleRowIndexes[visibleIndex];
            if (_rowHasChildren[rowIndex])
                InitializeTreeExpansionState(rowIndex, isSemanticSection: false);
        }
    }

    /// <summary>Adds fixed two-row category blocks around sorted semantic trees.</summary>
    private void BuildSemanticSectionedVisibleRows()
    {
        BuildTreeChildIndexes();
        int outputCount = 0;
        for (int sectionIndex = 0; sectionIndex < SemanticProcessSections.Count; sectionIndex++)
        {
            SemanticProcessGroupClassification classification =
                SemanticProcessSections.GetClassification(sectionIndex);
            bool hasIncludedRows = false;
            for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
            {
                int rowIndex = _visibleRowIndexes[visibleIndex];
                if (IsSemanticClassification(rowIndex, classification))
                {
                    hasIncludedRows = true;
                    break;
                }
            }

            if (!hasIncludedRows) continue;

            int classificationIndex = (int)classification;
            int spacerRowIndex = _semanticSectionSpacerRowIndexes[classificationIndex];
            int headerRowIndex = _semanticSectionHeaderRowIndexes[classificationIndex];
            if (spacerRowIndex < 0 || headerRowIndex < 0)
                throw new InvalidOperationException("A semantic process section is missing its row pair.");

            _semanticSectionVisibleStarts[sectionIndex] = outputCount;
            _treeOrderBuffer[outputCount] = spacerRowIndex;
            outputCount++;
            _treeOrderBuffer[outputCount] = headerRowIndex;
            outputCount++;
            _rowHasChildren[headerRowIndex] = true;
            InitializeTreeExpansionState(headerRowIndex, isSemanticSection: true);

            ProcessStaticData header = _snapshot.StaticRows[headerRowIndex]
                                       ?? throw new InvalidOperationException(
                                           "A semantic process section header is missing static data.");
            if (ActiveCollapsedProcesses.Contains(header.InstanceKey)) continue;

            for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
            {
                int rowIndex = _visibleRowIndexes[visibleIndex];
                if (!IsSemanticClassification(rowIndex, classification)
                    || _treeParentIndexes[rowIndex] >= 0
                    || _treeVisited[rowIndex] != 0)
                    continue;
                outputCount = AppendTree(rowIndex, outputCount, initialDepth: 1);
            }

            // Preserve malformed cyclic rows inside their classified section
            for (int visibleIndex = 0; visibleIndex < _visibleRowCount; visibleIndex++)
            {
                int rowIndex = _visibleRowIndexes[visibleIndex];
                if (!IsSemanticClassification(rowIndex, classification)
                    || _treeVisited[rowIndex] != 0)
                    continue;
                outputCount = AppendTree(rowIndex, outputCount, initialDepth: 1);
            }
        }

        Array.Copy(_treeOrderBuffer, _visibleRowIndexes, outputCount);
        _visibleRowCount = outputCount;
    }

    private bool IsSemanticClassification(
        int rowIndex,
        SemanticProcessGroupClassification classification) =>
        _semanticRowClassifications[rowIndex] == checked((byte)((int)classification + 1));

    private bool IsSemanticSectionRow(int rowIndex) =>
        (uint)rowIndex < (uint)_semanticSectionRowKinds.Length
        && _semanticSectionRowKinds[rowIndex] != SemanticProcessSectionRowKind.None;

    private bool IsSemanticGroupRootLine(int rowIndex) =>
        (uint)rowIndex < (uint)_semanticGroupRootLines.Length
        && _semanticGroupRootLines[rowIndex];

    private void InitializeTreeExpansionState(int rowIndex, bool isSemanticSection)
    {
        ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
        if (row == null || !_initializedTreeExpansionStates.Add(row.InstanceKey)) return;

        if (ProcessTreeExpansionPolicy.StartsCollapsed(
                _processTreeDefaultState,
                isSemanticSection,
                _expandSemanticSectionsByDefault))
            _collapsedProcesses.Add(row.InstanceKey);
        else
            _collapsedProcesses.Remove(row.InstanceKey);
    }

    private int AppendTree(int rootRowIndex, int outputCount, byte initialDepth)
    {
        HashSet<ProcessInstanceKey> collapsedProcesses = ActiveCollapsedProcesses;
        int stackCount = 1;
        _treeStackRows[0] = rootRowIndex;
        _treeStackDepths[0] = initialDepth;
        _treeStackHidden[0] = false;
        while (stackCount > 0)
        {
            stackCount--;
            int rowIndex = _treeStackRows[stackCount];
            byte depth = _treeStackDepths[stackCount];
            bool hidden = _treeStackHidden[stackCount];
            if (_treeVisited[rowIndex] != 0) continue;

            _treeVisited[rowIndex] = 1;
            _rowDepths[rowIndex] = depth;
            if (!hidden)
            {
                _treeOrderBuffer[outputCount] = rowIndex;
                outputCount++;
            }

            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row == null) continue;

            int childStart = _treeChildStarts[rowIndex];
            int childCount = _treeChildCounts[rowIndex];
            byte childDepth = depth == byte.MaxValue ? byte.MaxValue : (byte)(depth + 1);
            bool hideChildren = hidden || collapsedProcesses.Contains(row.InstanceKey);
            for (int childOffset = childCount - 1; childOffset >= 0; childOffset--)
            {
                _treeStackRows[stackCount] = _treeChildren[childStart + childOffset];
                _treeStackDepths[stackCount] = childDepth;
                _treeStackHidden[stackCount] = hideChildren;
                stackCount++;
            }
        }

        return outputCount;
    }

    private void ClearTreeLayout()
    {
        Array.Clear(_rowDepths, index: 0, _rowCount);
        Array.Clear(_rowHasChildren, index: 0, _rowCount);
    }

    private void SynchronizeRenderCacheMembership()
    {
        int generation = unchecked(_cacheGeneration + 1);
        if (generation == 0)
        {
            foreach (ProcessRowRenderCache cache in _renderCaches.Values)
                ReleaseRenderCache(cache);
            _renderCaches.Clear();
            generation = 1;
        }

        _cacheGeneration = generation;
        for (int rowIndex = 0; rowIndex < _rowCount; rowIndex++)
        {
            ProcessStaticData? row = _snapshot.StaticRows[rowIndex];
            if (row == null) continue;
            if (_renderCaches.TryGetValue(row.InstanceKey, out ProcessRowRenderCache? cache))
            {
                if (!ReferenceEquals(cache.StaticData, row))
                {
                    ReleaseRenderCache(cache);
                    cache.StaticData = row;
                }
                cache.LastSeenGeneration = generation;
                continue;
            }

            _renderCaches.Add(
                row.InstanceKey,
                new ProcessRowRenderCache
                {
                    LastSeenGeneration = generation,
                    StaticData = row
                });
        }

        _staleProcessKeys.Clear();
        foreach (KeyValuePair<ProcessInstanceKey, ProcessRowRenderCache> pair in _renderCaches)
        {
            if (pair.Value.LastSeenGeneration != generation)
                _staleProcessKeys.Add(pair.Key);
        }

        for (int staleIndex = 0; staleIndex < _staleProcessKeys.Count; staleIndex++)
        {
            ProcessInstanceKey key = _staleProcessKeys[staleIndex];
            if (!_renderCaches.Remove(key, out ProcessRowRenderCache? cache)) continue;
            _collapsedProcesses.Remove(key);
            _searchCollapsedProcesses.Remove(key);
            _initializedTreeExpansionStates.Remove(key);
            ReleaseRenderCache(cache);
        }
    }

    private void ReleaseRenderCache(ProcessRowRenderCache cache)
    {
        ProcessRowDrawing? staticDrawing = cache.StaticDrawing;
        ProcessDynamicRowDrawing? dynamicDrawing = cache.DynamicDrawing;
        cache.StaticDrawing = null;
        cache.DynamicDrawing = null;
        cache.StaticMetricsGeneration = 0;
        cache.DynamicMetricsGeneration = 0;
        ReleaseRowDrawing(staticDrawing);
        ReleaseDynamicRowDrawing(dynamicDrawing);
    }

    private void EnsureSelectedProcessesStillExist()
    {
        if (_selectedProcesses.Count == 0) return;

        _staleProcessKeys.Clear();
        foreach (ProcessInstanceKey process in _selectedProcesses)
        {
            if (!_renderCaches.ContainsKey(process)) _staleProcessKeys.Add(process);
        }

        if (_staleProcessKeys.Count == 0) return;
        for (int staleIndex = 0; staleIndex < _staleProcessKeys.Count; staleIndex++)
            _selectedProcesses.Remove(_staleProcessKeys[staleIndex]);

        if (_selectedProcess.HasValue && !_selectedProcesses.Contains(_selectedProcess.Value))
            _selectedProcess = FindFirstSelectedProcess();
        if (_selectionAnchorProcess.HasValue
            && !_renderCaches.ContainsKey(_selectionAnchorProcess.Value))
            _selectionAnchorProcess = _selectedProcess;
        if (_selectedProcesses.Count == 0)
        {
            _selectedProcess = null;
            _selectionAnchorProcess = null;
        }

        NotifySelectionChanged();
    }

    private void EnsureRowCapacity(int count)
    {
        if (_visibleRowIndexes.Length >= count
            && _treeOrderBuffer.Length >= count
            && _treeParentIndexes.Length >= count
            && _filterIncludedRows.Length >= count)
            return;

        int capacity = Math.Max(val1: 256, _visibleRowIndexes.Length);
        while (capacity < count)
            capacity = checked(capacity * 2);
        Array.Resize(ref _visibleRowIndexes, capacity);
        Array.Resize(ref _treeOrderBuffer, capacity);
        Array.Resize(ref _treeParentIndexes, capacity);
        Array.Resize(ref _treeChildCounts, capacity);
        Array.Resize(ref _treeChildStarts, capacity);
        Array.Resize(ref _treeChildWriteOffsets, capacity);
        Array.Resize(ref _treeChildren, capacity);
        Array.Resize(ref _treeStackRows, capacity);
        Array.Resize(ref _treeStackDepths, capacity);
        Array.Resize(ref _treeStackHidden, capacity);
        Array.Resize(ref _treeVisited, capacity);
        Array.Resize(ref _filterIncludedRows, capacity);
        Array.Resize(ref _rowDepths, capacity);
        Array.Resize(ref _rowHasChildren, capacity);
        Array.Resize(ref _semanticSectionRowKinds, capacity);
        Array.Resize(ref _semanticRowClassifications, capacity);
        Array.Resize(ref _semanticGroupRootLines, capacity);
    }

    private void EnsureWarmCapacity(int count)
    {
        if (_warmProcessIDs.Length >= count) return;

        int capacity = Math.Max(val1: 256, _warmProcessIDs.Length);
        while (capacity < count)
            capacity = checked(capacity * 2);
        Array.Resize(ref _warmProcessIDs, capacity);
    }

    private static int FindColumn(ProcessTableColumn[] columns, ProcessTableColumnKind kind)
    {
        for (int columnIndex = 0; columnIndex < columns.Length; columnIndex++)
        {
            if (columns[columnIndex].Kind == kind)
                return columnIndex;
        }

        return -1;
    }

    private int GetTreeLayoutKey(int rowIndex)
    {
        if (_processGroupingStyle == ProcessGroupingStyle.None
            || (uint)rowIndex >= (uint)_rowDepths.Length)
            return 0;

        int treeLayoutKey = _rowDepths[rowIndex] * 2 + (_rowHasChildren[rowIndex] ? 1 : 0);
        treeLayoutKey |= ProcessGroupingLayoutFlag;
        if (!_usesSemanticSections) return treeLayoutKey;

        treeLayoutKey |= SemanticSectionLayoutFlag;
        if (_semanticSectionRowKinds[rowIndex] == SemanticProcessSectionRowKind.Header)
            treeLayoutKey |= SemanticSectionHeaderLayoutFlag;
        return treeLayoutKey;
    }

    private double GetHierarchyInset(int treeLayoutKey)
    {
        int depth = (treeLayoutKey & TreeLayoutValueMask) >> 1;
        if ((treeLayoutKey & SemanticSectionLayoutFlag) == 0 || depth == 0)
            return depth * _visualMetrics.TreeIndentWidth;

        return _visualMetrics.SemanticSectionChildIndent
               + (depth - 1) * _visualMetrics.TreeIndentWidth;
    }

    private static bool HasTreeExpanderSlot(int treeLayoutKey) => (treeLayoutKey & 1) != 0;

    private static bool ReservesTreeExpanderSlot(int treeLayoutKey) =>
        (treeLayoutKey & ProcessGroupingLayoutFlag) != 0;

    private static bool IsSemanticSectionHeaderLayout(int treeLayoutKey) =>
        (treeLayoutKey & SemanticSectionHeaderLayoutFlag) != 0;

    private double CalculateRowHeight(double fontSize, double rowSpacing) =>
        TaskManagerGridLayout.CalculateRowHeight(
            TaskManagerGridLayout.CalculateRowTextHeight(fontSize, _rowTextHeightScale),
            rowSpacing);

    private static ProcessTableMetrics CreateTableMetrics(
        TaskManagerWindowResources resources,
        double headerHeight,
        double fontSize,
        double rowHeight,
        double rowTextHeightScale)
    {
        double rowTextHeight = TaskManagerGridLayout.CalculateRowTextHeight(
            fontSize,
            rowTextHeightScale);
        double effectiveRowHeight = Math.Max(rowHeight, rowTextHeight);
        double baseRowHeight = TaskManagerGridLayout.CalculateRowHeight(
            TaskManagerGridLayout.CalculateRowTextHeight(
                resources.AxamlProcessTable.FontSize,
                rowTextHeightScale),
            resources.AxamlProcessTable.RowSpacing);
        double processIconSize = ProcessTableLayout.ScaleProcessIconSize(
            resources.AxamlProcessTable.ProcessIconSize,
            resources.AxamlProcessTable.FontSize,
            baseRowHeight,
            fontSize,
            effectiveRowHeight);
        double statusGlyphSize = ProcessTableLayout.ScaleProcessIconSize(
            resources.AxamlProcessTable.StatusGlyphSize,
            resources.AxamlProcessTable.FontSize,
            baseRowHeight,
            fontSize,
            effectiveRowHeight);
        return new ProcessTableMetrics(
            headerHeight,
            effectiveRowHeight,
            rowTextHeight,
            resources.AxamlProcessTable.CellPadding,
            fontSize,
            resources.AxamlProcessTable.HeaderFontSize,
            processIconSize,
            resources.AxamlProcessTable.ProcessIconGap,
            statusGlyphSize);
    }

    private int CalculateTableFontWeight(double fontSize) =>
        TaskManagerGridLayout.SnapZoomFontWeight(
            TaskManagerGridLayout.CalculateZoomFontWeight(
                _baseTableFontWeight,
                _resources.AxamlProcessTable.FontSize,
                fontSize,
                _resources.AxamlProcessTable.ZoomFontWeightMinimum,
                _resources.AxamlProcessTable.ZoomFontWeightMaximum,
                _resources.AxamlProcessTable.ZoomFontWeightPerDoubling),
            _baseTableFontWeight,
            _availableTableFontWeights);

    private static Typeface CreateTableTypeface(int fontWeight) =>
        new(
            DefaultTableTypeface.FontFamily,
            FontStyle.Normal,
            (FontWeight)fontWeight);

    /// <summary>Clamps a caller-built appearance to the ranges the settings model enforces.</summary>
    private static ProcessLiveTotalAppearance NormalizeLiveTotalAppearance(ProcessLiveTotalAppearance appearance) =>
        appearance with
        {
            FontSize = AppSettings.NormalizeLiveTotalFontSize(appearance.FontSize),
            FontWeight = AppSettings.NormalizeGridFontWeight(appearance.FontWeight),
            HorizontalScale = AppSettings.NormalizeLiveTotalHorizontalScale(appearance.HorizontalScale),
            TextGap = AppSettings.NormalizeLiveTotalTextGap(appearance.TextGap)
        };

    private static double MeasureRowTextHeightScale(Typeface typeface)
    {
        using TextLayout measurement = new(
            RowTextMeasurementText,
            typeface,
            AppSettings.GridFontSizeDefault,
            Brushes.White,
            textWrapping: TextWrapping.NoWrap,
            maxLines: 1);
        return measurement.Height / AppSettings.GridFontSizeDefault;
    }

    private static StatusGlyphColors CreateStatusGlyphColors(
        TaskManagerWindowResources resources,
        bool isLightTheme) =>
        isLightTheme
            ? new StatusGlyphColors(
                resources.AxamlProcessTable.LightStatusSuspendedGlyphColor,
                resources.AxamlProcessTable.LightStatusEfficiencyModeGlyphColor,
                resources.AxamlProcessTable.LightStatusNotRespondingGlyphColor)
            : new StatusGlyphColors(
                resources.AxamlProcessTable.DarkStatusSuspendedGlyphColor,
                resources.AxamlProcessTable.DarkStatusEfficiencyModeGlyphColor,
                resources.AxamlProcessTable.DarkStatusNotRespondingGlyphColor);

    private static ProcessTableVisualMetrics CreateVisualMetrics(
        TaskManagerWindowResources resources) =>
        new(
            resources.AxamlProcessTable.DefaultViewportHeight,
            resources.AxamlProcessTable.GridLineThickness,
            resources.AxamlProcessTable.ColumnResizeHitRadius,
            resources.AxamlProcessTable.ColumnInteractionLineThickness,
            resources.AxamlProcessTable.TextUnderlineThickness,
            resources.AxamlProcessTable.SortCaretFontSize,
            resources.AxamlProcessTable.SortCaretRightMargin,
            resources.AxamlProcessTable.ProcessIconCornerRadius,
            resources.AxamlProcessTable.TreeIndentWidth,
            resources.AxamlProcessTable.SemanticSectionChildIndent,
            Math.Max(
                val1: 0,
                resources.AxamlProcessTable.SemanticSectionHeaderSizeOffset),
            Math.Max(
                val1: 0,
                resources.AxamlProcessTable.SemanticSectionCaretSizeOffset),
            Math.Max(
                val1: 0,
                resources.AxamlProcessTable.SemanticSectionHeaderUpwardShift),
            Math.Max(
                val1: 0,
                resources.AxamlProcessTable.SemanticSectionCaretUpwardShift),
            resources.AxamlProcessTable.SemanticSectionHeaderTextGap,
            resources.AxamlProcessTable.TreeExpanderWidth,
            resources.AxamlProcessTable.TreeExpanderChevronHalfWidth,
            resources.AxamlProcessTable.TreeExpanderChevronHalfHeight,
            resources.AxamlProcessTable.TreeExpanderLineThickness,
            resources.AxamlProcessTable.RootLineGlyphWidth,
            resources.AxamlProcessTable.RootLineGlyphHeight);

#if DEBUG
    private static ProcessTableAXAMLColumnWidths CreateAXAMLColumnWidths(
        TaskManagerWindowResources resources) =>
        new(
            resources.AxamlProcessTable.NameColumnWidth,
            resources.AxamlProcessTable.PIDColumnWidth,
            resources.AxamlProcessTable.StatusColumnWidth,
            resources.AxamlProcessTable.UserNameColumnWidth,
            resources.AxamlProcessTable.CPUColumnWidth,
            resources.AxamlProcessTable.LifetimeColumnWidth,
            resources.AxamlProcessTable.PrivateMemoryColumnWidth,
            resources.AxamlProcessTable.WorkingSetColumnWidth,
            resources.AxamlProcessTable.CommandLineColumnWidth);
#endif

    private static ProcessTableColumn[] CreateColumns(List<ProcessColumnSetting> source)
    {
        List<ProcessTableColumn> columns = new(source.Count);
        double left = 0;
        for (int settingIndex = 0; settingIndex < source.Count; settingIndex++)
        {
            ProcessColumnSetting setting = source[settingIndex];
            if (!setting.Visible) continue;

            ProcessTableColumnDefinition definition = ProcessTableColumnCatalog.Get(setting.Column);
            columns.Add(new ProcessTableColumn(
                setting.Column,
                ProcessColumnSettings.ResolveTitle(setting),
                left,
                setting.Width,
                definition.Alignment));
            left += setting.Width;
        }

        return columns.ToArray();
    }

    private static ProcessColumnSetting[] CreateColumnSettingsIndex(
        List<ProcessColumnSetting> settings)
    {
        ProcessColumnSetting[] settingsByColumn =
            new ProcessColumnSetting[ProcessTableColumnCatalog.Definitions.Length];
        for (int settingIndex = 0; settingIndex < settings.Count; settingIndex++)
        {
            ProcessColumnSetting setting = settings[settingIndex];
            settingsByColumn[(int)setting.Column] = setting;
        }

        return settingsByColumn;
    }

    private HeaderTextLayouts[] CreateHeaderTexts(ProcessTableColumn[] columns)
    {
        List<HeaderTextLayouts> headerTexts = new(columns.Length);
        try
        {
            for (int columnIndex = 0; columnIndex < columns.Length; columnIndex++)
                headerTexts.Add(CreateHeaderTextLayouts(columns[columnIndex]));
            return headerTexts.ToArray();
        }
        catch
        {
            for (int headerIndex = 0; headerIndex < headerTexts.Count; headerIndex++)
                headerTexts[headerIndex].Dispose();
            throw;
        }
    }

    private HeaderTextLayouts CreateHeaderTextLayouts(ProcessTableColumn column)
    {
        double normalWidth = Math.Max(val1: 0, column.Width - _metrics.CellPadding * 2);
        double ascendingSortWidth = Math.Max(
            val1: 0,
            normalWidth - _sortCaretRightMargin - _ascendingCaretText.Width);
        double descendingSortWidth = Math.Max(
            val1: 0,
            normalWidth - _sortCaretRightMargin - _descendingCaretText.Width);
        List<HeaderContentLayout> layouts = new(3);
        try
        {
            layouts.Add(CreateHeaderText(column, normalWidth));
            layouts.Add(CreateHeaderText(column, ascendingSortWidth));
            layouts.Add(CreateHeaderText(column, descendingSortWidth));
            return new HeaderTextLayouts(layouts[0], layouts[1], layouts[2]);
        }
        catch
        {
            for (int layoutIndex = 0; layoutIndex < layouts.Count; layoutIndex++)
                layouts[layoutIndex].Dispose();
            throw;
        }
    }

    private void ReplaceHeaderTexts(ProcessTableColumn[] columns)
    {
        HeaderTextLayouts[] nextHeaderTexts = CreateHeaderTexts(columns);
        HeaderTextLayouts[] previousHeaderTexts = _headerTexts;
        _headerTexts = nextHeaderTexts;
        DisposeHeaderTexts(previousHeaderTexts);
    }

#if DEBUG
    private void RecreateSortCaretTexts()
    {
        (TextLayout nextAscendingCaretText, TextLayout nextDescendingCaretText) =
            CreateSortCaretTexts(
                _visualMetrics.SortCaretFontSize,
                _secondaryForegroundBrush);

        TextLayout previousAscendingCaretText = _ascendingCaretText;
        TextLayout previousDescendingCaretText = _descendingCaretText;
        _ascendingCaretText = nextAscendingCaretText;
        _descendingCaretText = nextDescendingCaretText;
        previousAscendingCaretText.Dispose();
        previousDescendingCaretText.Dispose();
    }
#endif

    private static bool ContainsLifetime(
        ProcessTableColumn[] columns,
        ProcessTableColumnLifetime lifetime)
    {
        for (int columnIndex = 0; columnIndex < columns.Length; columnIndex++)
        {
            if (ProcessTableColumnCatalog.Get(columns[columnIndex].Kind).Lifetime == lifetime)
                return true;
        }

        return false;
    }

    private static bool ShouldShareCell(ProcessTableColumnKind column, string value)
    {
        if (value is ZeroText
            or ZeroMemoryText
            or ZeroCPUTimeText
            or UnavailableText)
            return true;
        if (ProcessRowIndexComparer.IsDisplayCodeColumn(column)) return true;

        return column switch
        {
            ProcessTableColumnKind.Status
                or ProcessTableColumnKind.SessionID
                or ProcessTableColumnKind.BasePriority
                or ProcessTableColumnKind.Threads
                or ProcessTableColumnKind.UserObjects
                or ProcessTableColumnKind.GDIObjects
                or ProcessTableColumnKind.Name
                or ProcessTableColumnKind.UserName
                or ProcessTableColumnKind.JobObjectID
                or ProcessTableColumnKind.ImagePath
                or ProcessTableColumnKind.Description
                or ProcessTableColumnKind.PackageName
                or ProcessTableColumnKind.EnterpriseContext
                or ProcessTableColumnKind.GPUEngine
                or ProcessTableColumnKind.NPUEngine => true,
            _ => false
        };
    }

    private HeaderContentLayout CreateHeaderText(
        ProcessTableColumn column,
        double maximumWidth)
    {
        string liveTotal = _liveTotalTextsByColumn[(int)column.Kind] ?? string.Empty;
        if (StacksLiveTotals) return CreateStackedHeaderText(column, liveTotal, maximumWidth);
        if (liveTotal.Length == 0) return new HeaderContentLayout(CreateColumnTitleText(column, maximumWidth));

        double availableWidth = Math.Max(val1: 0, maximumWidth);
        double horizontalScale = _liveTotalAppearance.HorizontalScale;
        TextLayout? totalLayout = CreateLiveTotalText(liveTotal, double.PositiveInfinity);
        TextLayout? titleLayout = null;
        try
        {
            double totalVisualWidth = totalLayout.Width * horizontalScale;
            if (totalVisualWidth >= availableWidth)
            {
                totalLayout.Dispose();
                totalLayout = null;
                totalLayout = CreateLiveTotalText(liveTotal, availableWidth / horizontalScale);
                totalVisualWidth = Math.Min(availableWidth, totalLayout.Width * horizontalScale);
                double totalLeft = column.Alignment == ProcessTableColumnAlignment.Right
                    ? availableWidth - totalVisualWidth
                    : 0;
                return new HeaderContentLayout(
                    title: null,
                    totalLayout,
                    horizontalScale,
                    totalLeft,
                    titleLeft: 0);
            }

            double remainingWidth = availableWidth - totalVisualWidth;
            double textGap = remainingWidth > _liveTotalAppearance.TextGap
                ? _liveTotalAppearance.TextGap
                : 0;
            double titleAvailableWidth = Math.Max(val1: 0, remainingWidth - textGap);
            if (titleAvailableWidth <= 0)
            {
                double totalLeft = column.Alignment == ProcessTableColumnAlignment.Right
                    ? availableWidth - totalVisualWidth
                    : 0;
                return new HeaderContentLayout(
                    title: null,
                    totalLayout,
                    horizontalScale,
                    totalLeft,
                    titleLeft: 0);
            }

            titleLayout = CreateHeaderTitleText(
                column.Title,
                double.PositiveInfinity,
                TextAlignment.Left,
                trim: false);
            double titleWidth = Math.Min(titleLayout.Width, titleAvailableWidth);
            if (titleLayout.Width - titleWidth >= 0.01)
            {
                titleLayout.Dispose();
                titleLayout = null;
                titleLayout = CreateHeaderTitleText(
                    column.Title,
                    titleWidth,
                    TextAlignment.Left,
                    trim: true);
            }

            double contentWidth = totalVisualWidth + textGap + titleWidth;
            double contentLeft = column.Alignment == ProcessTableColumnAlignment.Right
                ? availableWidth - contentWidth
                : 0;
            return new HeaderContentLayout(
                titleLayout,
                totalLayout,
                horizontalScale,
                totalLeft: contentLeft,
                titleLeft: contentLeft + totalVisualWidth + textGap);
        }
        catch
        {
            titleLayout?.Dispose();
            totalLayout?.Dispose();
            throw;
        }
    }

    /// <summary>Places a column's live total on the upper header line and its name on the lower line.</summary>
    private HeaderContentLayout CreateStackedHeaderText(
        ProcessTableColumn column,
        string liveTotal,
        double maximumWidth)
    {
        TextLayout title = CreateColumnTitleText(column, maximumWidth);
        TextLayout? totalLayout = null;
        try
        {
            if (liveTotal.Length == 0)
                return HeaderContentLayout.CreateStacked(title, total: null, horizontalScale: 1, totalLeft: 0);

            double availableWidth = Math.Max(val1: 0, maximumWidth);
            double horizontalScale = _liveTotalAppearance.HorizontalScale;
            totalLayout = CreateLiveTotalText(liveTotal, double.PositiveInfinity);
            if (totalLayout.Width * horizontalScale >= availableWidth)
            {
                totalLayout.Dispose();
                totalLayout = null;
                totalLayout = CreateLiveTotalText(liveTotal, availableWidth / horizontalScale);
            }

            double totalVisualWidth = Math.Min(availableWidth, totalLayout.Width * horizontalScale);
            double totalLeft = column.Alignment == ProcessTableColumnAlignment.Right
                ? availableWidth - totalVisualWidth
                : 0;
            return HeaderContentLayout.CreateStacked(title, totalLayout, horizontalScale, totalLeft);
        }
        catch
        {
            title.Dispose();
            totalLayout?.Dispose();
            throw;
        }
    }

    /// <summary>Creates a column name aligned like its values; right-aligned names trim to the column.</summary>
    private TextLayout CreateColumnTitleText(ProcessTableColumn column, double maximumWidth)
    {
        bool rightAligned = column.Alignment == ProcessTableColumnAlignment.Right;
        return CreateHeaderTitleText(
            column.Title,
            rightAligned ? maximumWidth : double.PositiveInfinity,
            rightAligned ? TextAlignment.Right : TextAlignment.Left,
            trim: rightAligned);
    }

    private TextLayout CreateHeaderTitleText(
        string text,
        double maximumWidth,
        TextAlignment alignment,
        bool trim) =>
        new(
            LimitTextLayoutInput(text),
            _tableTypeface,
            _metrics.HeaderFontSize,
            _foregroundBrush,
            alignment,
            TextWrapping.NoWrap,
            trim ? TextTrimming.CharacterEllipsis : TextTrimming.None,
            maxWidth: double.IsPositiveInfinity(maximumWidth)
                ? maximumWidth
                : Math.Max(val1: 0, maximumWidth),
            maxLines: 1);

    private TextLayout CreateLiveTotalText(string text, double maximumWidth) =>
        new(
            LimitTextLayoutInput(text),
            _liveTotalTypeface,
            _liveTotalAppearance.FontSize,
            _foregroundBrush,
            TextAlignment.Left,
            TextWrapping.NoWrap,
            double.IsPositiveInfinity(maximumWidth)
                ? TextTrimming.None
                : TextTrimming.CharacterEllipsis,
            maxWidth: maximumWidth,
            maxLines: 1);

    private TextLayout CreateBoundedText(
        string value,
        double maximumWidth,
        double fontSize) =>
        new(
            LimitTextLayoutInput(value),
            _tableTypeface,
            fontSize,
            _foregroundBrush,
            textWrapping: TextWrapping.NoWrap,
            textTrimming: TextTrimming.CharacterEllipsis,
            maxWidth: Math.Max(val1: 0, maximumWidth),
            maxLines: 1);

    private static string LimitTextLayoutInput(string value)
    {
        if (value.Length <= MaximumTextLayoutCharacters) return value;

        int prefixLength = MaximumTextLayoutCharacters;
        if (char.IsHighSurrogate(value[prefixLength - 1])
            && char.IsLowSurrogate(value[prefixLength]))
            prefixLength--;

        return string.Concat(
            value.AsSpan(start: 0, prefixLength),
            TextEllipsis.AsSpan());
    }

    // AXAML hot-reload exception: Painted sort TextLayouts cannot apply optional Glyph scale or
    // translation metadata without replacing their drawing geometry and hit placement
    private static TextLayout CreateGlyphText(Glyph glyph, double fontSize, IBrush brush) =>
        new(
            glyph.Text,
            new Typeface(
                TADNFontResolver.ResolveFontFamily(glyph.Font),
                FontStyle.Normal,
                glyph.FontWeight ?? FontWeight.Normal),
            fontSize,
            brush,
            textWrapping: TextWrapping.NoWrap,
            maxLines: 1);

    private static (TextLayout ascending, TextLayout descending) CreateSortCaretTexts(
        double fontSize,
        IBrush brush)
    {
        TextLayout ascending = CreateGlyphText(TaskManagerGlyphCatalog.SORT_ASCENDING, fontSize, brush);
        try
        {
            TextLayout descending = CreateGlyphText(TaskManagerGlyphCatalog.SORT_DESCENDING, fontSize, brush);
            return (ascending, descending);
        }
        catch
        {
            ascending.Dispose();
            throw;
        }
    }

    private static void DisposeHeaderTexts(ReadOnlySpan<HeaderTextLayouts> headerTexts)
    {
        for (int headerIndex = 0; headerIndex < headerTexts.Length; headerIndex++)
            headerTexts[headerIndex].Dispose();
    }

    private static void DisposeCellTextLayouts(ReadOnlySpan<CellTextLayout> cellTextLayouts)
    {
        for (int layoutIndex = 0; layoutIndex < cellTextLayouts.Length; layoutIndex++)
            cellTextLayouts[layoutIndex].Dispose();
    }

    protected override void DisposeTaskManagerGridResources()
    {
        if (_capturedHeaderPointer != null) ResetHeaderInteraction();
        _processIconService.IconsChanged -= OnIconsChanged;
#if DEBUG
        GlyphCatalogHotReload.ResourcesReloaded -= OnGlyphResourcesReloaded;
#endif
        _externalSubscriptionsAttached = false;
        SelectedProcessChanged = null;
        RowHoverGeometryChanged = null;
        ViewportAnchorAdjustmentRequested = null;
        ColumnPropertiesRequested = null;
        ColumnLayoutChanged = null;
        EndTaskRequested = null;
        RowContextMenuRequested = null;
        HeaderHeightChanged = null;
        FilterErrorChanged = null;
        _pendingColumnLayout = null;
        _pendingViewportAnchor = null;
        foreach (ProcessRowRenderCache cache in _renderCaches.Values)
            ReleaseRenderCache(cache);
        _renderCaches.Clear();
        foreach (SharedCellLayout sharedCell in _sharedCellLayouts.Values)
            sharedCell.Dispose();
        _sharedCellLayouts.Clear();
        _syntheticStaticRows.Clear();
        _glyphText = null;
        _sharedCellBuffer.Clear();
        _cellTextLayoutBuffer.Clear();
        _staleProcessKeys.Clear();
        _collapsedProcesses.Clear();
        _searchCollapsedProcesses.Clear();
        _initializedTreeExpansionStates.Clear();
        _selectedProcesses.Clear();
        _rowIndexByProcessID.Clear();
        _sourceRowIndexByInstance.Clear();
        _rowIndexByInstance.Clear();
        _syntheticKeyByGroup.Clear();
        _membersBySyntheticKey.Clear();
        _groupMembersByRootKey.Clear();
        _rootLineKeyByProcess.Clear();
        _liveRootLineProcesses.Clear();
        _staleRootLineProcesses.Clear();
        _memberIndexByInstance.Clear();
        _semanticParentByInstance.Clear();
        _semanticClassificationByInstance.Clear();
        _warmProcessKeySet.Clear();
        _liveSemanticGroupKeys.Clear();
        _staleSemanticGroupKeys.Clear();
        _contextCopyRows = [];
        DisposeHeaderTexts(_headerTexts);
        _headerTexts = [];
        _ascendingCaretText.Dispose();
        _descendingCaretText.Dispose();
        _rootLineGlyphText?.Dispose();
        _rootLineGlyphText = null;
        _headerHoverLayer.Dispose();
        _sourceSnapshot.Reset();
        _snapshot.Reset();
    }

    private sealed record PendingColumnLayout(
        List<ProcessColumnSetting> Settings,
        ProcessTableColumn[] Columns,
        SearchQuery FilterQuery,
        ProcessDataSchema Schema);

    private sealed class ProcessTableRenderLayer : Control
    {
        private readonly ProcessTableCanvas _owner;
        private readonly RenderLayerKind _layerKind;

        public ProcessTableRenderLayer(ProcessTableCanvas owner, RenderLayerKind layerKind)
        {
            _owner = owner;
            _layerKind = layerKind;
            ClipToBounds = true;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            _owner.RenderLayer(context, _layerKind);
        }
    }

    private readonly record struct CellTextLayout(
        TextLayout Text,
        double Left,
        double Top,
        double AvailableWidth) : IDisposable
    {
        public void Draw(DrawingContext context) => Text.Draw(context, new Point(Left, Top));

        public void Dispose() => Text.Dispose();
    }

    private sealed class HeaderContentLayout : IDisposable
    {
        private readonly TextLayout? _title;
        private readonly TextLayout? _total;
        private readonly double _horizontalScale;
        private readonly double _totalLeft;
        private readonly double _titleLeft;
        private readonly double _baseline;
        private readonly double _height;
        private readonly bool _isStacked;
        private bool _disposed;

        public HeaderContentLayout(TextLayout title)
            : this(title, total: null, horizontalScale: 1, totalLeft: 0, titleLeft: 0)
        {
        }

        public HeaderContentLayout(
            TextLayout? title,
            TextLayout? total,
            double horizontalScale,
            double totalLeft,
            double titleLeft,
            bool isStacked = false)
        {
            if (title == null && total == null)
                throw new ArgumentException("A header content layout needs text.");

            _title = title;
            _total = total;
            _horizontalScale = horizontalScale;
            _totalLeft = totalLeft;
            _titleLeft = titleLeft;
            _isStacked = isStacked;

            double titleBaseline = title?.Baseline ?? 0;
            double totalBaseline = total?.Baseline ?? 0;
            _baseline = Math.Max(titleBaseline, totalBaseline);
            double titleBelowBaseline = title == null ? 0 : title.Height - titleBaseline;
            double totalBelowBaseline = total == null ? 0 : total.Height - totalBaseline;
            _height = _baseline + Math.Max(titleBelowBaseline, totalBelowBaseline);
        }

        /// <summary>Creates a two-line layout with the total above the column name.</summary>
        public static HeaderContentLayout CreateStacked(
            TextLayout title,
            TextLayout? total,
            double horizontalScale,
            double totalLeft) =>
            new(title, total, horizontalScale, totalLeft, titleLeft: 0, isStacked: true);

        public void Draw(DrawingContext context, double left, double top, double availableHeight)
        {
            if (_isStacked)
            {
                DrawStacked(context, left, top, availableHeight);
                return;
            }

            double contentTop = top + Math.Max(val1: 0, (availableHeight - _height) / 2);
            if (_total != null) DrawTotal(context, _total, left, contentTop + _baseline - _total.Baseline);

            if (_title != null)
            {
                double titleTop = contentTop + _baseline - _title.Baseline;
                _title.Draw(context, new Point(left + _titleLeft, titleTop));
            }
        }

        /// <summary>Centers the total in the upper header line and the name in the lower line.</summary>
        private void DrawStacked(DrawingContext context, double left, double top, double availableHeight)
        {
            double lineHeight = availableHeight / StackedHeaderLineCount;
            if (_total != null)
                DrawTotal(context, _total, left, top + Math.Max(val1: 0, (lineHeight - _total.Height) / 2));

            if (_title != null)
            {
                double titleTop = top + lineHeight + Math.Max(val1: 0, (lineHeight - _title.Height) / 2);
                _title.Draw(context, new Point(left + _titleLeft, titleTop));
            }
        }

        private void DrawTotal(DrawingContext context, TextLayout total, double left, double totalTop)
        {
            using (context.PushTransform(Matrix.CreateScale(_horizontalScale, 1)))
            {
                total.Draw(
                    context,
                    new Point((left + _totalLeft) / _horizontalScale, totalTop));
            }
        }

        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            _title?.Dispose();
            _total?.Dispose();
        }
    }

    private sealed class HeaderTextLayouts(
        HeaderContentLayout normal,
        HeaderContentLayout ascendingSort,
        HeaderContentLayout descendingSort) : IDisposable
    {
        private bool _disposed;

        public HeaderContentLayout Normal { get; } = normal;
        private HeaderContentLayout AscendingSort { get; } = ascendingSort;
        private HeaderContentLayout DescendingSort { get; } = descendingSort;

        public HeaderContentLayout Get(bool isSorted, bool useDescendingCaret)
        {
            if (!isSorted) return Normal;
            return useDescendingCaret ? DescendingSort : AscendingSort;
        }

        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            Normal.Dispose();
            AscendingSort.Dispose();
            DescendingSort.Dispose();
        }
    }

    private readonly record struct StatusGlyphColors(
        Color Suspended,
        Color EfficiencyMode,
        Color NotResponding);

    private sealed class StatusGlyphBrushes(StatusGlyphColors colors)
    {
        public StatusGlyphColors Colors { get; } = colors;
        public IBrush Suspended { get; } = TrayAppDotNETSettingsUI.Brush(colors.Suspended);
        public IBrush EfficiencyMode { get; } = TrayAppDotNETSettingsUI.Brush(colors.EfficiencyMode);
        public IBrush NotResponding { get; } = TrayAppDotNETSettingsUI.Brush(colors.NotResponding);
    }

    private readonly record struct ContextCopyRow(
        ProcessInstanceKey Process,
        string?[] ValuesByColumn);

    private readonly record struct TextUnderlineSegment(double Left, double Right, double Y);

    private readonly record struct ProcessTableVisualMetrics(
        double DefaultViewportHeight,
        double GridLineThickness,
        double ColumnResizeHitRadius,
        double ColumnInteractionLineThickness,
        double TextUnderlineThickness,
        double SortCaretFontSize,
        double SortCaretRightMargin,
        double ProcessIconCornerRadius,
        double TreeIndentWidth,
        double SemanticSectionChildIndent,
        double SemanticSectionHeaderSizeOffset,
        double SemanticSectionCaretSizeOffset,
        double SemanticSectionHeaderUpwardShift,
        double SemanticSectionCaretUpwardShift,
        double SemanticSectionHeaderTextGap,
        double TreeExpanderWidth,
        double TreeExpanderChevronHalfWidth,
        double TreeExpanderChevronHalfHeight,
        double TreeExpanderLineThickness,
        double RootLineGlyphWidth,
        double RootLineGlyphHeight);

    private enum HeaderInteractionMode : byte
    {
        None,
        PendingReorder,
        Resizing,
        Reordering
    }

    private readonly record struct ProcessSharedCellKey(
        int MetricsGeneration,
        ProcessTableColumnKind Column,
        string Value,
        int TreeLayoutKey);

    private sealed class ProcessRowRenderCache
    {
        public ProcessStaticData? StaticData;
        public int LastSeenGeneration;
        public int DynamicFingerprint;
        public int PendingDynamicFingerprint;
        public int StaticMetricsGeneration;
        public int DynamicMetricsGeneration;
        public int StaticTreeLayoutKey;
        public bool IsDrawingRetained;
        public ProcessRowDrawing? StaticDrawing;
        public ProcessDynamicRowDrawing? DynamicDrawing;
    }

    private abstract class RetainedRowDrawing(double rowHeight)
    {
        public double RowHeight { get; } = rowHeight;

        public abstract void Draw(DrawingContext context);
    }

    private sealed class ProcessRowDrawing(
        SharedCellLayout[] sharedCells,
        CellTextLayout[] cellTextLayouts,
        double rowHeight) : RetainedRowDrawing(rowHeight)
    {
        public SharedCellLayout[] SharedCells { get; } = sharedCells;
        public CellTextLayout[] CellTextLayouts { get; } = cellTextLayouts;

        public override void Draw(DrawingContext context)
        {
            // Draw into Avalonia's render context so it owns immutable glyph references
            // Intermediate DrawingGroups retain GlyphRun objects across TextLayout disposal
            for (int layoutIndex = 0; layoutIndex < CellTextLayouts.Length; layoutIndex++)
                CellTextLayouts[layoutIndex].Draw(context);
            for (int sharedCellIndex = 0; sharedCellIndex < SharedCells.Length; sharedCellIndex++)
                SharedCells[sharedCellIndex].Draw(context);
        }
    }

    /// <summary>A row's live cells, indexed like the columns it was built for and updated in place.</summary>
    private sealed class ProcessDynamicRowDrawing(ProcessTableColumn[] columns, double rowHeight)
        : RetainedRowDrawing(rowHeight)
    {
        public ProcessTableColumn[] Columns { get; } = columns;
        public DynamicCellDrawing?[] Cells { get; } = new DynamicCellDrawing?[columns.Length];

        public override void Draw(DrawingContext context)
        {
            for (int cellIndex = 0; cellIndex < Cells.Length; cellIndex++)
                Cells[cellIndex]?.Draw(context);
        }
    }

    /// <summary>One live cell: the characters it shows and the glyphs or text layout that draw them.</summary>
    private sealed class DynamicCellDrawing
    {
        private const int MinimumTextCapacity = 16;

        private char[] _text = [];
        private int _textLength = -1;

        public ProcessTableGlyphCell? Glyphs;

        // Set while the glyphs show the text
        public IBrush? GlyphBrush;
        public SharedCellLayout? SharedLayout;
        public CellTextLayout? Layout;

        public bool Shows(ReadOnlySpan<char> text) =>
            _textLength == text.Length && text.SequenceEqual(_text.AsSpan(start: 0, _textLength));

        public void SetText(ReadOnlySpan<char> text)
        {
            if (_text.Length < text.Length) _text = new char[Math.Max(text.Length, MinimumTextCapacity)];
            text.CopyTo(_text);
            _textLength = text.Length;
        }

        public void Draw(DrawingContext context)
        {
            if (GlyphBrush != null)
            {
                Glyphs?.Draw(context, GlyphBrush);
                return;
            }

            Layout?.Draw(context);
            SharedLayout?.Draw(context);
        }
    }

    /// <summary>A synthetic row's static data and the source, count and schema it was built from.</summary>
    private sealed class SyntheticStaticRow(
        ProcessStaticData staticData,
        object? source,
        int count,
        ProcessDataSchema schema)
    {
        public ProcessStaticData StaticData { get; } = staticData;
        public object? Source { get; } = source;
        public int Count { get; } = count;
        public ProcessDataSchema Schema { get; } = schema;
        public int LastSeenGeneration { get; set; }
    }

    private sealed class SharedCellLayout(
        ProcessSharedCellKey key,
        CellTextLayout cellTextLayout) : IDisposable
    {
        private bool _disposed;

        public ProcessSharedCellKey Key { get; } = key;
        public int ReferenceCount { get; set; } = 1;

        public void Draw(DrawingContext context) => cellTextLayout.Draw(context);

        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            cellTextLayout.Dispose();
        }
    }

    private sealed class ProcessRowIndexComparer(
        ProcessSnapshotBuffer snapshot,
        ProcessDataSchema schema) : IComparer<int>
    {
        private ProcessDataSchema _schema = schema;

        public ProcessTableColumnKind Column { get; set; }
        public bool IsDescending { get; set; }
        public bool ShowUserNamePrefix { get; set; }

        public void SetSchema(ProcessDataSchema nextSchema)
        {
            ArgumentNullException.ThrowIfNull(nextSchema);
            _schema = nextSchema;
        }

        public int Compare(int leftIndex, int rightIndex)
        {
            ProcessStaticData? left = snapshot.StaticRows[leftIndex];
            ProcessStaticData? right = snapshot.StaticRows[rightIndex];
            if (left == null || right == null) return left == null ? right == null ? 0 : 1 : -1;

            int comparison = CompareColumn(leftIndex, rightIndex, left, right, Column);
            if (comparison == 0)
                comparison = left.ProcessID.CompareTo(right.ProcessID);
            if (!IsDescending) return comparison;
            return comparison switch
            {
                > 0 => -1,
                < 0 => 1,
                _ => 0
            };
        }

        private int CompareColumn(
            int leftIndex,
            int rightIndex,
            ProcessStaticData left,
            ProcessStaticData right,
            ProcessTableColumnKind column)
        {
            ProcessTableColumnDefinition definition = ProcessTableColumnCatalog.Get(column);
            if (column == ProcessTableColumnKind.ProcessID)
                return left.ProcessID.CompareTo(right.ProcessID);
            if (column == ProcessTableColumnKind.UserName && !ShowUserNamePrefix)
            {
                ReadOnlySpan<char> leftUserName = GetUnqualifiedUserName(left.UserName);
                ReadOnlySpan<char> rightUserName = GetUnqualifiedUserName(right.UserName);
                return leftUserName.CompareTo(rightUserName, StringComparison.OrdinalIgnoreCase);
            }

            string? leftIdentityText = GetIdentityText(left, column);
            if (leftIdentityText != null)
            {
                string rightIdentityText = GetIdentityText(right, column) ?? string.Empty;
                return string.Compare(leftIdentityText, rightIdentityText, StringComparison.OrdinalIgnoreCase);
            }

            if (ProcessDataSchema.StoresText(column))
            {
                string leftText;
                string rightText;
                if (definition.Lifetime == ProcessTableColumnLifetime.Static)
                {
                    int slot = _schema.GetStaticTextSlot(column);
                    leftText = left.TextValues[slot] ?? string.Empty;
                    rightText = right.TextValues[slot] ?? string.Empty;
                }
                else
                {
                    leftText = snapshot.GetDynamicText(leftIndex, column);
                    rightText = snapshot.GetDynamicText(rightIndex, column);
                }

                return string.Compare(leftText, rightText, StringComparison.OrdinalIgnoreCase);
            }

            long leftValue;
            long rightValue;
            if (definition.Lifetime == ProcessTableColumnLifetime.Static)
            {
                int slot = _schema.GetStaticNumericSlot(column);
                leftValue = left.NumericValues[slot];
                rightValue = right.NumericValues[slot];
            }
            else
            {
                leftValue = snapshot.GetDynamicNumeric(leftIndex, column);
                rightValue = snapshot.GetDynamicNumeric(rightIndex, column);
            }

            if (column == ProcessTableColumnKind.Status)
            {
                int leftOrder = ProcessStatusFunctions.GetSortOrder(
                    ProcessStatusFunctions.FromStoredValue(leftValue));
                int rightOrder = ProcessStatusFunctions.GetSortOrder(
                    ProcessStatusFunctions.FromStoredValue(rightValue));
                return leftOrder.CompareTo(rightOrder);
            }

            if (IsDoubleColumn(column))
            {
                return ProcessTableValuePresentation.CompareNonnegativeDouble(
                    BitConverter.Int64BitsToDouble(leftValue),
                    BitConverter.Int64BitsToDouble(rightValue));
            }

            if (IsUnsignedColumn(column))
                return unchecked((ulong)leftValue).CompareTo(unchecked((ulong)rightValue));
            if (IsDisplayCodeColumn(column))
            {
                string leftText = ProcessDisplayCodeText.Get((ProcessDisplayCode)leftValue);
                string rightText = ProcessDisplayCodeText.Get((ProcessDisplayCode)rightValue);
                return string.Compare(leftText, rightText, StringComparison.OrdinalIgnoreCase);
            }

            return leftValue.CompareTo(rightValue);
        }

        private static ReadOnlySpan<char> GetUnqualifiedUserName(string userName)
        {
            int separatorIndex = userName.LastIndexOf('\\');
            return separatorIndex >= 0 && separatorIndex < userName.Length - 1
                ? userName.AsSpan(separatorIndex + 1)
                : userName.AsSpan();
        }

        public static bool IsDisplayCodeColumn(ProcessTableColumnKind column) => column switch
        {
            ProcessTableColumnKind.OperatingSystemContext
                or ProcessTableColumnKind.Platform
                or ProcessTableColumnKind.Elevated
                or ProcessTableColumnKind.UACVirtualization
                or ProcessTableColumnKind.DataExecutionPrevention
                or ProcessTableColumnKind.IOPriority
                or ProcessTableColumnKind.PowerThrottling
                or ProcessTableColumnKind.DPIAwareness
                or ProcessTableColumnKind.Architecture
                or ProcessTableColumnKind.HardwareStackProtection
                or ProcessTableColumnKind.ExtendedControlFlowGuard
                or ProcessTableColumnKind.Isolation => true,
            _ => false
        };

        private static bool IsDoubleColumn(ProcessTableColumnKind column) => column switch
        {
            ProcessTableColumnKind.CPU
                or ProcessTableColumnKind.CPUSingle
                or ProcessTableColumnKind.GPU
                or ProcessTableColumnKind.NPU
                or ProcessTableColumnKind.CPUUtility
                or ProcessTableColumnKind.Disk
                or ProcessTableColumnKind.DiskRead
                or ProcessTableColumnKind.DiskWrite
                or ProcessTableColumnKind.Network => true,
            _ => false
        };

        private static bool IsUnsignedColumn(ProcessTableColumnKind column) => column switch
        {
            ProcessTableColumnKind.Cycle
                or ProcessTableColumnKind.IOReads
                or ProcessTableColumnKind.IOWrites
                or ProcessTableColumnKind.IOOther
                or ProcessTableColumnKind.IOReadBytes
                or ProcessTableColumnKind.IOWriteBytes
                or ProcessTableColumnKind.IOOtherBytes => true,
            _ => false
        };
    }
}
