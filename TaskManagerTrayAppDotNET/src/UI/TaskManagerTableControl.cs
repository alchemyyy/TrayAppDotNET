using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using TaskManagerTrayAppDotNET.Services;
using TrayAppDotNETCommon.UI.ControlMapping;

namespace TaskManagerTrayAppDotNET.UI;

/// <summary>Paints structured rows for the non-Processes Task Manager table pages.</summary>
internal sealed class TaskManagerTableControl : TaskManagerGridControl
{
    private const int MaximumTextLayoutCharacters = 2_048;
    private const string TextEllipsis = "\u2026";
    private const string MeasurementText = "Ag";

    private readonly TaskManagerTableSchema _schema;
    private readonly ProcessIconService _processIconService;
    private readonly TaskManagerWindowResources _resources;
    private readonly TaskManagerGridFontWeight _baseFontWeight;
    private readonly FontFamily _fontFamily;
    private readonly int[] _availableFontWeights;
    private readonly double _rowTextHeightScale;
    private readonly IBrush _backgroundBrush;
    private readonly IBrush _foregroundBrush;
    private readonly IBrush _secondaryForegroundBrush;
    private readonly IBrush _headerHoverBrush;
    private readonly IBrush _rowHoverBrush;
    private readonly IBrush _selectionBrush;
    private readonly List<TaskManagerTableRow> _sourceRows = [];
    private readonly HashSet<string> _collapsedGroupKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _groupKeysWithChildren = new(StringComparer.Ordinal);
    private readonly HashSet<string> _existingGroupKeys = new(StringComparer.Ordinal);
    private readonly Predicate<string> _isRemovedGroupKey;
    private readonly TaskManagerTableProjectionBuffer _projectionBuffer = new();
    private readonly string[] _columnTitles;
    private readonly double[] _columnWidths;
    private readonly double[] _columnLefts;
    private readonly List<TaskManagerTableRow> _visibleRows = [];
    // Text layouts survive frames that draw the same text with the same style and width
    private readonly Dictionary<CellTextLayoutKey, CachedTextLayout>[] _cellTextLayouts;
    private readonly TextLayout?[] _headerTextLayouts;
    private readonly string?[] _headerTextLayoutTitles;
    private readonly double[] _headerTextLayoutWidths;
    private long _renderFrame;
    private Typeface _tableTypeface;
    private Typeface _groupTypeface;
    private readonly Pen _gridPen;
    private readonly Pen _selectionPen;
    private readonly Pen _expanderPen;
    private IPointer? _capturedResizePointer;
    private string _filterText = string.Empty;
    private SearchQuery _filterQuery;
    private string? _publishedFilterError;
    private string? _selectedRowKey;
    private int _sortColumnIndex;
    private int _hoveredRowIndex = -1;
    private int _hoveredHeaderColumnIndex = -1;
    private int _resizingColumnIndex = -1;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private double _fontSize;
    private double _rowHeight;
    private readonly double _headerHeight;
    private readonly double _headerFontSize;
    private readonly double _cellPadding;
    private readonly double _iconSize;
    private readonly double _iconGap;
    private readonly double _treeIndentWidth;
    private bool _sortDescending;
    private bool _externalSubscriptionsAttached;
    // A restored selection waits for its row, since a rebuilt page can restore before its rows arrive
    private string? _pendingRestoredSelectedRowKey;

    public TaskManagerTableControl(
        TaskManagerTableSchema schema,
        ProcessIconService processIconService,
        AppSettings settings,
        SettingsPalette palette,
        TaskManagerWindowResources resources,
        bool isLightTheme)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(processIconService);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(resources);

        _schema = schema;
        _filterQuery = SearchQuery.Parse(filterText: null, schema.SearchCatalog);
        _processIconService = processIconService;
        _resources = resources;
        _baseFontWeight = settings.GridFontWeight;
        _fontFamily = new FontFamily(resources.AxamlTaskManagerTable.FontFamily);
        _availableFontWeights = TaskManagerGridLayout.ResolveAvailableFontWeights(_fontFamily);
        _fontSize = settings.GridFontSize;
        _rowHeight = settings.GridRowHeight;
        _tableTypeface = CreateTypeface(CalculateFontWeight(_fontSize));
        _groupTypeface = CreateTypeface(Math.Max(
            resources.AxamlTaskManagerTable.GroupFontWeightMinimum,
            CalculateFontWeight(_fontSize)));
        _rowTextHeightScale = MeasureRowTextHeightScale(CreateTypeface((int)settings.GridFontWeight));
        _columnTitles = new string[schema.Columns.Length];
        _columnWidths = new double[schema.Columns.Length];
        _columnLefts = new double[schema.Columns.Length];
        _cellTextLayouts = new Dictionary<CellTextLayoutKey, CachedTextLayout>[schema.Columns.Length];
        _headerTextLayouts = new TextLayout?[schema.Columns.Length];
        _headerTextLayoutTitles = new string?[schema.Columns.Length];
        _headerTextLayoutWidths = new double[schema.Columns.Length];
        for (int columnIndex = 0; columnIndex < schema.Columns.Length; columnIndex++)
        {
            TaskManagerTableColumn column = schema.Columns[columnIndex];
            _columnTitles[columnIndex] = column.Title;
            _columnWidths[columnIndex] = column.Width;
            _cellTextLayouts[columnIndex] = [];
        }

        RecalculateColumnLefts();
        _isRemovedGroupKey = IsRemovedGroupKey;

        _sortColumnIndex = 0;
        _sortDescending = schema.Columns[0].SortDescendingByDefault;
        _backgroundBrush = TrayAppDotNETSettingsUI.Brush(resources.GridBackgroundColor(isLightTheme));
        _foregroundBrush = TrayAppDotNETSettingsUI.Brush(palette.Foreground);
        _secondaryForegroundBrush = TrayAppDotNETSettingsUI.Brush(palette.SecondaryForeground);
        _headerHoverBrush = TrayAppDotNETSettingsUI.Brush(palette.Hover);
        _rowHoverBrush = TrayAppDotNETSettingsUI.Brush(palette.Hover);
        _selectionBrush = TrayAppDotNETSettingsUI.Brush(palette.SearchListItemSelected);
        IBrush accentBrush = TrayAppDotNETSettingsUI.Brush(palette.Accent);
        IBrush borderBrush = TrayAppDotNETSettingsUI.Brush(palette.Border);
        _headerHeight = resources.AxamlProcessTable.HeaderHeight;
        _headerFontSize = resources.AxamlProcessTable.HeaderFontSize;
        _cellPadding = resources.AxamlProcessTable.CellPadding;
        _iconSize = resources.AxamlProcessTable.ProcessIconSize;
        _iconGap = resources.AxamlProcessTable.ProcessIconGap;
        _treeIndentWidth = resources.AxamlProcessTable.TreeIndentWidth;
        _gridPen = new Pen(borderBrush, resources.AxamlProcessTable.GridLineThickness);
        _selectionPen = new Pen(accentBrush, resources.AxamlProcessTable.SelectionBorderThickness.Left);
        _expanderPen = new Pen(_secondaryForegroundBrush, resources.AxamlProcessTable.TreeExpanderLineThickness);

        ClipToBounds = true;
        Focusable = true;
        this.MapTo(ControlMap.TaskManagerTablePage.TableViewport.Table.ID);
        this.MapCommand(ControlMap.TaskManagerTablePage.TableViewport.Table.CollapseGroup, CollapseSelectedGroup);
        this.MapCommand(ControlMap.TaskManagerTablePage.TableViewport.Table.ExpandGroup, ExpandSelectedGroup);
        this.MapCommand(ControlMap.TaskManagerTablePage.TableViewport.Table.SelectPreviousRow, SelectPreviousRow);
        this.MapCommand(ControlMap.TaskManagerTablePage.TableViewport.Table.SelectNextRow, SelectNextRow);
        this.MapCommand(ControlMap.TaskManagerTablePage.TableViewport.Table.SelectFirstRow, SelectFirstRow);
        this.MapCommand(ControlMap.TaskManagerTablePage.TableViewport.Table.SelectLastRow, SelectLastRow);
        this.MapCommand(ControlMap.TaskManagerTablePage.TableViewport.Table.ActivateRow, ActivateSelectedRow);
    }

    public event Action<TaskManagerTableRow?>? SelectedRowChanged;
    public event Action<TaskManagerTableRow>? RowActivated;
    public event Action<int, bool>? SortChanged;

    /// <summary>Raised with the search's error message when it changes; <see langword="null"/> once valid.</summary>
    public event Action<string?>? FilterErrorChanged;

    public IReadOnlyList<TaskManagerTableRow> VisibleRows => _visibleRows;
    public TaskManagerTableRow? SelectedRow => FindRowByKey(_selectedRowKey);
    public double RowHeight => _rowHeight;
    public int SortColumnIndex => _sortColumnIndex;
    public bool SortDescending => _sortDescending;

    /// <summary>Attaches process-wide notifications after the owning page is fully constructed.</summary>
    internal void AttachExternalSubscriptions()
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        if (_externalSubscriptionsAttached) return;

        _processIconService.IconsChanged += OnIconsChanged;
        _externalSubscriptionsAttached = true;
    }

    /// <summary>Detaches process-wide notifications while the page is outside the visual tree.</summary>
    internal void DetachExternalSubscriptions()
    {
        if (!_externalSubscriptionsAttached) return;

        _externalSubscriptionsAttached = false;
        _processIconService.IconsChanged -= OnIconsChanged;
    }

    protected override int TaskManagerGridRowCount => _visibleRows.Count;
    protected override double TaskManagerGridHeaderHeight => _headerHeight;
    protected override double TaskManagerGridRowHeight => _rowHeight;
    protected override double TaskManagerGridFontSize => _fontSize;

    protected override double TaskManagerGridDefaultViewportHeight =>
        _resources.AxamlProcessTable.DefaultViewportHeight;

    protected override bool CanResetTaskManagerGridZoom => _resizingColumnIndex < 0;

    /// <summary>Replaces all rows while preserving compatible sort, expansion, and selection state.</summary>
    public void SetRows(IReadOnlyList<TaskManagerTableRow> rows)
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        ArgumentNullException.ThrowIfNull(rows);

        _sourceRows.Clear();
        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            _sourceRows.Add(rows[rowIndex]);
        RebuildGroupIndex();
        RebuildProjection(true);
        if (_pendingRestoredSelectedRowKey != null && SelectedRow != null)
        {
            _pendingRestoredSelectedRowKey = null;
            SelectedRowChanged?.Invoke(SelectedRow);
        }
    }

    /// <summary>Filters with a page search query while retaining matching parent groups.</summary>
    public void SetFilter(string? filterText)
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        string nextFilter = filterText?.Trim() ?? string.Empty;
        if (string.Equals(_filterText, nextFilter, StringComparison.Ordinal)) return;

        _filterText = nextFilter;
        _filterQuery = SearchQuery.Parse(nextFilter, _schema.SearchCatalog);
        RebuildProjection(false);
    }

    /// <summary>Updates live aggregate text in a column header without rebuilding rows.</summary>
    public void SetColumnTitle(int columnIndex, string title)
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        if ((uint)columnIndex >= (uint)_columnTitles.Length)
            throw new ArgumentOutOfRangeException(nameof(columnIndex));
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (string.Equals(_columnTitles[columnIndex], title, StringComparison.Ordinal)) return;

        _columnTitles[columnIndex] = title;
        InvalidateVisual();
    }

    /// <summary>Applies the shared grid font and visible row spacing settings.</summary>
    public void SetGridTypography(double fontSize, double rowSpacing)
    {
        double rowTextHeight = TaskManagerGridLayout.CalculateRowTextHeight(
            fontSize,
            _rowTextHeightScale);
        SetGridMetrics(
            fontSize,
            TaskManagerGridLayout.CalculateRowHeight(rowTextHeight, rowSpacing));
    }

    /// <summary>Selects a stable row key, or clears the selection when the key is absent.</summary>
    public void SelectRow(string? rowKey)
    {
        ObjectDisposedException.ThrowIf(IsTaskManagerGridDisposed, this);
        string? nextKey = FindSourceRowByKey(rowKey)?.Key;
        SetSelectedRowKey(nextKey);
    }

    /// <summary>Captures interactive table state before a shell rebuild replaces this control.</summary>
    internal TaskManagerTableViewState CaptureViewState()
    {
        string[] collapsedGroupKeys = new string[_collapsedGroupKeys.Count];
        _collapsedGroupKeys.CopyTo(collapsedGroupKeys);
        double[] columnWidths = (double[])_columnWidths.Clone();
        double[] baselineColumnWidths = new double[_schema.Columns.Length];
        for (int columnIndex = 0; columnIndex < _schema.Columns.Length; columnIndex++)
            baselineColumnWidths[columnIndex] = _schema.Columns[columnIndex].Width;

        return new TaskManagerTableViewState(
            _selectedRowKey,
            _sortColumnIndex,
            _sortDescending,
            collapsedGroupKeys,
            columnWidths,
            baselineColumnWidths);
    }

    /// <summary>Restores interactive state while letting changed AXAML column baselines win.</summary>
    internal void RestoreViewState(TaskManagerTableViewState state)
    {
        if ((uint)state.SortColumnIndex < (uint)_schema.Columns.Length)
        {
            _sortColumnIndex = state.SortColumnIndex;
            _sortDescending = state.SortDescending;
        }

        _collapsedGroupKeys.Clear();
        for (int groupIndex = 0; groupIndex < state.CollapsedGroupKeys.Length; groupIndex++)
            _collapsedGroupKeys.Add(state.CollapsedGroupKeys[groupIndex]);

        int widthCount = Math.Min(
            _columnWidths.Length,
            Math.Min(state.ColumnWidths.Length, state.BaselineColumnWidths.Length));
        for (int columnIndex = 0; columnIndex < widthCount; columnIndex++)
        {
            double previousWidth = state.ColumnWidths[columnIndex];
            double previousBaseline = state.BaselineColumnWidths[columnIndex];
            double nextBaseline = _schema.Columns[columnIndex].Width;
            if (Math.Abs(nextBaseline - previousBaseline) >= 0.01) continue;
            if (Math.Abs(previousWidth - previousBaseline) < 0.01) continue;

            _columnWidths[columnIndex] = Math.Max(
                _schema.MinimumColumnWidth,
                previousWidth);
        }

        RecalculateColumnLefts();

        _selectedRowKey = state.SelectedRowKey;
        _pendingRestoredSelectedRowKey = state.SelectedRowKey;
        RebuildProjection(false);
        if (SelectedRow != null)
        {
            _pendingRestoredSelectedRowKey = null;
            SelectedRowChanged?.Invoke(SelectedRow);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double contentWidth = GetContentWidth();
        double width = double.IsFinite(availableSize.Width)
            ? Math.Max(contentWidth, availableSize.Width)
            : contentWidth;
        return new Size(
            width,
            TaskManagerGridLayout.GetContentHeight(_visibleRows.Count, _headerHeight, _rowHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size arrangedSize = base.ArrangeOverride(finalSize);
        InvalidateVisual();
        return arrangedSize;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (IsTaskManagerGridDisposed || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        Rect viewport = ResolveTaskManagerGridViewport();
        double stickyHeaderTop = ResolveStickyHeaderTop(viewport);
        TaskManagerGridLayout.GetVisibleRowRange(
            viewport,
            _visibleRows.Count,
            _headerHeight,
            _rowHeight,
            out int firstRow,
            out int lastRowExclusive);
        _renderFrame++;
        for (int rowIndex = firstRow; rowIndex < lastRowExclusive; rowIndex++)
            DrawRow(context, rowIndex);
        DrawColumnGrid(context, viewport);
        DrawHeader(context, stickyHeaderTop);
        DisposeUnusedCellTextLayouts();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs eventArgs)
    {
        base.OnPointerPressed(eventArgs);
        if (eventArgs.Handled || IsTaskManagerGridDisposed) return;

        PointerPoint pointerPoint = eventArgs.GetCurrentPoint(this);
        Point position = eventArgs.GetPosition(this);
        Rect viewport = ResolveTaskManagerGridViewport();
        double headerTop = ResolveStickyHeaderTop(viewport);
        bool isHeader = position.Y >= headerTop && position.Y < headerTop + _headerHeight;
        if (pointerPoint.Properties.IsLeftButtonPressed && isHeader)
        {
            int dividerIndex = HitTestColumnDivider(position.X);
            if (dividerIndex >= 0)
            {
                _capturedResizePointer = eventArgs.Pointer;
                _resizingColumnIndex = dividerIndex;
                _resizeStartX = position.X;
                _resizeStartWidth = _columnWidths[dividerIndex];
                eventArgs.Pointer.Capture(this);
                Cursor = TrayAppDotNETCursors.SizeWestEast;
                eventArgs.Handled = true;
                return;
            }

            int columnIndex = HitTestColumn(position.X);
            if (columnIndex >= 0)
            {
                SortBy(columnIndex);
                Focus();
                eventArgs.Handled = true;
            }

            return;
        }

        if (pointerPoint.Properties is
            {
                IsLeftButtonPressed: false,
                IsRightButtonPressed: false
            })
            return;

        int rowIndex = HitTestVisibleRow(position, viewport, headerTop);
        if (rowIndex < 0) return;

        TaskManagerTableRow row = _visibleRows[rowIndex];
        bool toggledGroup = pointerPoint.Properties.IsLeftButtonPressed
                            && row.IsGroup
                            && position.X < _columnLefts[0] + _cellPadding + _treeIndentWidth;
        if (toggledGroup)
            ToggleGroup(row.Key);
        SetSelectedRowKey(row.Key);
        Focus();
        if (eventArgs.ClickCount == 2 && pointerPoint.Properties.IsLeftButtonPressed)
        {
            if (row.IsGroup && !toggledGroup)
                ToggleGroup(row.Key);
            else if (!row.IsGroup)
                RowActivated?.Invoke(row);
        }

        eventArgs.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs eventArgs)
    {
        base.OnPointerMoved(eventArgs);
        Point position = eventArgs.GetPosition(this);
        if (_resizingColumnIndex >= 0
            && ReferenceEquals(_capturedResizePointer, eventArgs.Pointer))
        {
            ResizeColumn(_resizingColumnIndex, _resizeStartWidth + position.X - _resizeStartX);
            eventArgs.Handled = true;
            return;
        }

        Rect viewport = ResolveTaskManagerGridViewport();
        double headerTop = ResolveStickyHeaderTop(viewport);
        bool isHeader = position.Y >= headerTop && position.Y < headerTop + _headerHeight;
        int nextHeaderColumn = isHeader ? HitTestColumn(position.X) : -1;
        int nextRow = isHeader ? -1 : HitTestVisibleRow(position, viewport, headerTop);
        bool visualChanged = nextHeaderColumn != _hoveredHeaderColumnIndex
                             || nextRow != _hoveredRowIndex;
        _hoveredHeaderColumnIndex = nextHeaderColumn;
        _hoveredRowIndex = nextRow;
        Cursor = isHeader && HitTestColumnDivider(position.X) >= 0
            ? TrayAppDotNETCursors.SizeWestEast
            : TrayAppDotNETCursors.Arrow;
        if (visualChanged) InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs eventArgs)
    {
        base.OnPointerReleased(eventArgs);
        if (_resizingColumnIndex < 0
            || !ReferenceEquals(_capturedResizePointer, eventArgs.Pointer))
            return;

        eventArgs.Pointer.Capture(null);
        _capturedResizePointer = null;
        _resizingColumnIndex = -1;
        Cursor = TrayAppDotNETCursors.Arrow;
        eventArgs.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs eventArgs)
    {
        base.OnPointerCaptureLost(eventArgs);
        _capturedResizePointer = null;
        _resizingColumnIndex = -1;
        Cursor = TrayAppDotNETCursors.Arrow;
    }

    protected override void OnPointerExited(PointerEventArgs eventArgs)
    {
        base.OnPointerExited(eventArgs);
        if (_resizingColumnIndex >= 0) return;

        _hoveredRowIndex = -1;
        _hoveredHeaderColumnIndex = -1;
        Cursor = TrayAppDotNETCursors.Arrow;
        InvalidateVisual();
    }

    /// <summary>Selects the previous visible row, or the first when none is selected.</summary>
    private void SelectPreviousRow()
    {
        if (_visibleRows.Count == 0) return;

        int selectedIndex = FindVisibleRowIndex(_selectedRowKey);
        SelectVisibleIndex(Math.Max(val1: 0, selectedIndex < 0 ? 0 : selectedIndex - 1));
    }

    /// <summary>Selects the next visible row, or the first when none is selected.</summary>
    private void SelectNextRow()
    {
        if (_visibleRows.Count == 0) return;

        int selectedIndex = FindVisibleRowIndex(_selectedRowKey);
        SelectVisibleIndex(Math.Min(_visibleRows.Count - 1, selectedIndex < 0 ? 0 : selectedIndex + 1));
    }

    private void SelectFirstRow()
    {
        if (_visibleRows.Count == 0) return;

        SelectVisibleIndex(0);
    }

    private void SelectLastRow()
    {
        if (_visibleRows.Count == 0) return;

        SelectVisibleIndex(_visibleRows.Count - 1);
    }

    private void CollapseSelectedGroup()
    {
        if (_visibleRows.Count == 0 || SelectedRow is not { IsGroup: true } group) return;

        _collapsedGroupKeys.Add(group.Key);
        RebuildProjection(false);
    }

    private void ExpandSelectedGroup()
    {
        if (_visibleRows.Count == 0 || SelectedRow is not { IsGroup: true } group) return;

        _collapsedGroupKeys.Remove(group.Key);
        RebuildProjection(false);
    }

    /// <summary>Toggles a selected group row; any other selected row raises RowActivated for the page.</summary>
    private void ActivateSelectedRow()
    {
        if (_visibleRows.Count == 0 || SelectedRow is not { } selectedRow) return;

        if (selectedRow.IsGroup)
            ToggleGroup(selectedRow.Key);
        else
            RowActivated?.Invoke(selectedRow);
    }

    protected override void ApplyTaskManagerGridMetrics(double fontSize, double rowHeight)
    {
        _fontSize = fontSize;
        _rowHeight = rowHeight;
        int fontWeight = CalculateFontWeight(fontSize);
        _tableTypeface = CreateTypeface(fontWeight);
        _groupTypeface = CreateTypeface(Math.Max(
            _resources.AxamlTaskManagerTable.GroupFontWeightMinimum,
            fontWeight));
        DisposeTextLayouts();
    }

    protected override void OnTaskManagerGridMetricsChanged()
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override bool RebuildTaskManagerGridZoomRow(int rowIndex) => false;

    protected override void CommitTaskManagerGridRetainedRange(int firstRow, int lastRowExclusive)
    {
    }

    protected override void InvalidateTaskManagerGridRows() => InvalidateVisual();

    protected override void OnTaskManagerGridViewportChanged() => InvalidateVisual();

    protected override void DisposeTaskManagerGridResources()
    {
        DetachExternalSubscriptions();
        _capturedResizePointer?.Capture(null);
        _capturedResizePointer = null;
        SelectedRowChanged = null;
        RowActivated = null;
        SortChanged = null;
        FilterErrorChanged = null;
        DisposeTextLayouts();
    }

    private void RebuildProjection(bool notifySelectionRemoval)
    {
        TaskManagerTableProjection.Build(
            _sourceRows,
            _schema.Columns.Length,
            _sortColumnIndex,
            _sortDescending,
            _collapsedGroupKeys,
            _filterQuery,
            _schema.ResolveSearchValue,
            _projectionBuffer,
            _visibleRows);

        // Publish after matching, since a regex can time out while it runs
        string? errorMessage = _filterQuery.ErrorMessage;
        if (!string.Equals(errorMessage, _publishedFilterError, StringComparison.Ordinal))
        {
            _publishedFilterError = errorMessage;
            FilterErrorChanged?.Invoke(errorMessage);
        }

        TaskManagerTableRow? selectedSourceRow = FindSourceRowByKey(_selectedRowKey);
        if (_selectedRowKey != null && selectedSourceRow == null)
        {
            if (string.Equals(
                    _selectedRowKey,
                    _pendingRestoredSelectedRowKey,
                    StringComparison.Ordinal))
            {
                _hoveredRowIndex = -1;
                InvalidateMeasure();
                InvalidateVisual();
                return;
            }

            _selectedRowKey = null;
            if (notifySelectionRemoval) SelectedRowChanged?.Invoke(null);
        }

        _hoveredRowIndex = -1;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void RebuildGroupIndex()
    {
        _groupKeysWithChildren.Clear();
        _existingGroupKeys.Clear();
        for (int rowIndex = 0; rowIndex < _sourceRows.Count; rowIndex++)
        {
            TaskManagerTableRow row = _sourceRows[rowIndex];
            if (row.IsGroup) _existingGroupKeys.Add(row.Key);
            if (row.ParentKey != null) _groupKeysWithChildren.Add(row.ParentKey);
        }

        _collapsedGroupKeys.RemoveWhere(_isRemovedGroupKey);
        _existingGroupKeys.Clear();
    }

    private bool IsRemovedGroupKey(string groupKey) => !_existingGroupKeys.Contains(groupKey);

    private void SortBy(int columnIndex)
    {
        if (_sortColumnIndex == columnIndex)
            _sortDescending = !_sortDescending;
        else
        {
            _sortColumnIndex = columnIndex;
            _sortDescending = _schema.Columns[columnIndex].SortDescendingByDefault;
        }

        RebuildProjection(false);
        SortChanged?.Invoke(_sortColumnIndex, _sortDescending);
    }

    private void ToggleGroup(string groupKey)
    {
        if (!_groupKeysWithChildren.Contains(groupKey)) return;

        if (!_collapsedGroupKeys.Add(groupKey)) _collapsedGroupKeys.Remove(groupKey);
        RebuildProjection(false);
    }

    private void SelectVisibleIndex(int rowIndex)
    {
        if ((uint)rowIndex >= (uint)_visibleRows.Count) return;
        SetSelectedRowKey(_visibleRows[rowIndex].Key);
    }

    private void SetSelectedRowKey(string? rowKey)
    {
        // A selection made now supersedes a restored one still waiting for its row
        _pendingRestoredSelectedRowKey = null;
        if (string.Equals(_selectedRowKey, rowKey, StringComparison.Ordinal)) return;

        _selectedRowKey = rowKey;
        SelectedRowChanged?.Invoke(FindRowByKey(rowKey));
        InvalidateVisual();
    }

    private TaskManagerTableRow? FindSourceRowByKey(string? rowKey)
    {
        if (rowKey == null) return null;
        for (int rowIndex = 0; rowIndex < _sourceRows.Count; rowIndex++)
        {
            TaskManagerTableRow row = _sourceRows[rowIndex];
            if (string.Equals(row.Key, rowKey, StringComparison.Ordinal)) return row;
        }

        return null;
    }

    private TaskManagerTableRow? FindRowByKey(string? rowKey) => FindSourceRowByKey(rowKey);

    private int FindVisibleRowIndex(string? rowKey)
    {
        if (rowKey == null) return -1;
        for (int rowIndex = 0; rowIndex < _visibleRows.Count; rowIndex++)
        {
            if (string.Equals(_visibleRows[rowIndex].Key, rowKey, StringComparison.Ordinal))
                return rowIndex;
        }

        return -1;
    }

    private void DrawRow(DrawingContext context, int rowIndex)
    {
        TaskManagerTableRow row = _visibleRows[rowIndex];
        double rowTop = _headerHeight + rowIndex * _rowHeight;
        Rect rowBounds = new(x: 0, rowTop, Bounds.Width, _rowHeight);
        if (rowIndex == _hoveredRowIndex) context.FillRectangle(_rowHoverBrush, rowBounds);
        if (string.Equals(row.Key, _selectedRowKey, StringComparison.Ordinal))
        {
            context.FillRectangle(_selectionBrush, rowBounds);
            context.DrawRectangle(brush: null, _selectionPen, rowBounds.Deflate(_selectionPen.Thickness / 2));
        }

        for (int columnIndex = 0; columnIndex < _schema.Columns.Length; columnIndex++)
            DrawCell(context, row, rowTop, columnIndex);
    }

    private void DrawCell(
        DrawingContext context,
        TaskManagerTableRow row,
        double rowTop,
        int columnIndex)
    {
        TaskManagerTableColumn column = _schema.Columns[columnIndex];
        double columnLeft = _columnLefts[columnIndex];
        double columnWidth = _columnWidths[columnIndex];
        double leftInset = _cellPadding;
        if (columnIndex == 0)
        {
            if (row.ParentKey != null) leftInset += _treeIndentWidth;
            if (row.IsGroup)
            {
                DrawGroupExpander(context, row, columnLeft, rowTop);
                leftInset += _treeIndentWidth;
            }

            if (row.IconSource.IsAvailable)
            {
                IImage? icon = _processIconService.GetOrQueue(row.IconSource);
                if (icon != null)
                {
                    double iconTop = rowTop + Math.Max(val1: 0, (_rowHeight - _iconSize) / 2);
                    context.DrawImage(
                        icon,
                        new Rect(columnLeft + leftInset, iconTop, _iconSize, _iconSize));
                }

                leftInset += _iconSize + _iconGap;
            }
        }

        double maximumWidth = Math.Max(val1: 0, columnWidth - leftInset - _cellPadding);
        TextLayout text = GetCellTextLayout(
            columnIndex,
            row.Cells[columnIndex].Text,
            row.IsGroup,
            row.IsEnabled,
            maximumWidth,
            column.Alignment);
        // TextLayout performs right alignment within maximumWidth, so both alignments
        // must start at the content area's left edge
        double textX = columnLeft + leftInset;
        double textY = rowTop + Math.Max(val1: 0, (_rowHeight - text.Height) / 2);
        Rect textClip = new(columnLeft, rowTop, columnWidth, _rowHeight);
        using (context.PushClip(textClip))
            text.Draw(context, new Point(textX, textY));
    }

    private void DrawGroupExpander(
        DrawingContext context,
        TaskManagerTableRow row,
        double columnLeft,
        double rowTop)
    {
        if (!_groupKeysWithChildren.Contains(row.Key)) return;

        double centerX = columnLeft + _cellPadding + _treeIndentWidth / 2;
        double centerY = rowTop + _rowHeight / 2;
        double halfWidth = _resources.AxamlProcessTable.TreeExpanderChevronHalfWidth;
        double halfHeight = _resources.AxamlProcessTable.TreeExpanderChevronHalfHeight;
        if (_collapsedGroupKeys.Contains(row.Key))
        {
            context.DrawLine(
                _expanderPen,
                new Point(centerX - halfWidth, centerY - halfHeight),
                new Point(centerX + halfWidth, centerY));
            context.DrawLine(
                _expanderPen,
                new Point(centerX + halfWidth, centerY),
                new Point(centerX - halfWidth, centerY + halfHeight));
            return;
        }

        context.DrawLine(
            _expanderPen,
            new Point(centerX - halfHeight, centerY - halfWidth),
            new Point(centerX, centerY + halfWidth));
        context.DrawLine(
            _expanderPen,
            new Point(centerX, centerY + halfWidth),
            new Point(centerX + halfHeight, centerY - halfWidth));
    }

    private void DrawColumnGrid(DrawingContext context, Rect viewport)
    {
        double gridTop = Math.Max(val1: 0, viewport.Y);
        double gridBottom = Math.Min(Bounds.Height, viewport.Bottom);
        for (int columnIndex = 0; columnIndex < _schema.Columns.Length; columnIndex++)
        {
            double right = _columnLefts[columnIndex] + _columnWidths[columnIndex];
            context.DrawLine(_gridPen, new Point(right, gridTop), new Point(right, gridBottom));
        }
    }

    private void DrawHeader(DrawingContext context, double headerTop)
    {
        Rect headerBounds = new(x: 0, headerTop, Bounds.Width, _headerHeight);
        context.FillRectangle(_backgroundBrush, headerBounds);
        if (_hoveredHeaderColumnIndex >= 0)
        {
            Rect hoverBounds = new(
                _columnLefts[_hoveredHeaderColumnIndex],
                headerTop,
                _columnWidths[_hoveredHeaderColumnIndex],
                _headerHeight);
            context.FillRectangle(_headerHoverBrush, hoverBounds);
        }

        for (int columnIndex = 0; columnIndex < _schema.Columns.Length; columnIndex++)
        {
            TaskManagerTableColumn column = _schema.Columns[columnIndex];
            double columnLeft = _columnLefts[columnIndex];
            double columnWidth = _columnWidths[columnIndex];
            double caretReserve = columnIndex == _sortColumnIndex
                ? _resources.AxamlProcessTable.SortCaretRightMargin * 2
                : 0;
            double maximumWidth = Math.Max(val1: 0, columnWidth - _cellPadding * 2 - caretReserve);
            TextLayout text = GetHeaderTextLayout(columnIndex, maximumWidth, column.Alignment);
            // TextLayout performs right alignment within maximumWidth
            double textX = columnLeft + _cellPadding;
            double textY = headerTop + Math.Max(val1: 0, (_headerHeight - text.Height) / 2);
            using (context.PushClip(new Rect(columnLeft, headerTop, columnWidth, _headerHeight)))
                text.Draw(context, new Point(textX, textY));

            if (columnIndex == _sortColumnIndex)
                DrawSortCaret(context, columnLeft + columnWidth, headerTop);
        }

        context.DrawLine(
            _gridPen,
            new Point(x: 0, headerTop + _headerHeight),
            new Point(Bounds.Width, headerTop + _headerHeight));
    }

    private void DrawSortCaret(DrawingContext context, double columnRight, double headerTop)
    {
        double centerX = columnRight - _resources.AxamlProcessTable.SortCaretRightMargin;
        double centerY = headerTop + _headerHeight / 2;
        double halfWidth = _resources.AxamlProcessTable.PaintedSortCaretHalfWidth;
        double halfHeight = _resources.AxamlProcessTable.PaintedSortCaretHalfHeight;
        double direction = _sortDescending ? -1 : 1;
        Point left = new(centerX - halfWidth, centerY + direction * halfHeight);
        Point middle = new(centerX, centerY - direction * halfHeight);
        Point right = new(centerX + halfWidth, centerY + direction * halfHeight);
        context.DrawLine(_expanderPen, left, middle);
        context.DrawLine(_expanderPen, middle, right);
    }

    private int HitTestVisibleRow(Point position, Rect viewport, double headerTop)
    {
        if (position.X < viewport.X
            || position.X >= viewport.Right
            || position.Y < viewport.Y
            || position.Y >= viewport.Bottom
            || (position.Y >= headerTop && position.Y < headerTop + _headerHeight))
            return -1;

        return TaskManagerGridLayout.HitTestRow(
            position.Y,
            _visibleRows.Count,
            _headerHeight,
            _rowHeight);
    }

    private int HitTestColumn(double x)
    {
        if (!double.IsFinite(x) || x < 0) return -1;

        for (int columnIndex = 0; columnIndex < _columnWidths.Length; columnIndex++)
        {
            double left = _columnLefts[columnIndex];
            if (x >= left && x < left + _columnWidths[columnIndex]) return columnIndex;
        }

        return -1;
    }

    private int HitTestColumnDivider(double x)
    {
        double hitRadius = _resources.AxamlProcessTable.ColumnResizeHitRadius;
        for (int columnIndex = 0; columnIndex < _columnWidths.Length; columnIndex++)
        {
            double right = _columnLefts[columnIndex] + _columnWidths[columnIndex];
            if (Math.Abs(x - right) <= hitRadius) return columnIndex;
        }

        return -1;
    }

    private void ResizeColumn(int columnIndex, double width)
    {
        double nextWidth = Math.Max(_schema.MinimumColumnWidth, width);
        if (Math.Abs(_columnWidths[columnIndex] - nextWidth) < 0.01) return;

        _columnWidths[columnIndex] = nextWidth;
        RecalculateColumnLefts();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void RecalculateColumnLefts()
    {
        double left = 0;
        for (int columnIndex = 0; columnIndex < _columnWidths.Length; columnIndex++)
        {
            _columnLefts[columnIndex] = left;
            left += _columnWidths[columnIndex];
        }
    }

    private double GetContentWidth() =>
        _columnWidths.Length == 0
            ? 0
            : _columnLefts[^1] + _columnWidths[^1];

    private double ResolveStickyHeaderTop(Rect viewport) =>
        Math.Clamp(viewport.Y, min: 0, Math.Max(val1: 0, Bounds.Height - _headerHeight));

    private void OnIconsChanged()
    {
        if (!IsTaskManagerGridDisposed) InvalidateVisual();
    }

    private int CalculateFontWeight(double fontSize) =>
        TaskManagerGridLayout.SnapZoomFontWeight(
            TaskManagerGridLayout.CalculateZoomFontWeight(
                _baseFontWeight,
                _resources.AxamlProcessTable.FontSize,
                fontSize,
                _resources.AxamlProcessTable.ZoomFontWeightMinimum,
                _resources.AxamlProcessTable.ZoomFontWeightMaximum,
                _resources.AxamlProcessTable.ZoomFontWeightPerDoubling),
            _baseFontWeight,
            _availableFontWeights);

    private Typeface CreateTypeface(int fontWeight) =>
        new(_fontFamily, FontStyle.Normal, (FontWeight)fontWeight);

    private static double MeasureRowTextHeightScale(Typeface typeface)
    {
        using TextLayout measurement = new(
            MeasurementText,
            typeface,
            AppSettings.GridFontSizeDefault,
            Brushes.White,
            textWrapping: TextWrapping.NoWrap,
            maxLines: 1);
        return measurement.Height / AppSettings.GridFontSizeDefault;
    }

    private TextLayout GetCellTextLayout(
        int columnIndex,
        string value,
        bool isGroup,
        bool isEnabled,
        double maximumWidth,
        TaskManagerTableAlignment alignment)
    {
        Dictionary<CellTextLayoutKey, CachedTextLayout> layouts = _cellTextLayouts[columnIndex];
        CellTextLayoutKey key = new(value, isGroup, isEnabled, maximumWidth);
        ref CachedTextLayout cached = ref CollectionsMarshal.GetValueRefOrNullRef(layouts, key);
        if (!Unsafe.IsNullRef(ref cached))
        {
            cached.LastUsedFrame = _renderFrame;
            return cached.Layout;
        }

        TextLayout layout = CreateTextLayout(
            value,
            isGroup ? _groupTypeface : _tableTypeface,
            _fontSize,
            isEnabled ? _foregroundBrush : _secondaryForegroundBrush,
            maximumWidth,
            alignment);
        layouts.Add(key, new CachedTextLayout(layout, _renderFrame));
        return layout;
    }

    private TextLayout GetHeaderTextLayout(
        int columnIndex,
        double maximumWidth,
        TaskManagerTableAlignment alignment)
    {
        string title = _columnTitles[columnIndex];
        TextLayout? layout = _headerTextLayouts[columnIndex];
        if (layout != null
            && ReferenceEquals(_headerTextLayoutTitles[columnIndex], title)
            && _headerTextLayoutWidths[columnIndex].Equals(maximumWidth))
            return layout;

        layout?.Dispose();
        layout = CreateTextLayout(
            title,
            _tableTypeface,
            _headerFontSize,
            _foregroundBrush,
            maximumWidth,
            alignment);
        _headerTextLayouts[columnIndex] = layout;
        _headerTextLayoutTitles[columnIndex] = title;
        _headerTextLayoutWidths[columnIndex] = maximumWidth;
        return layout;
    }

    /// <summary>Disposes the cell layouts that the latest frame did not draw.</summary>
    private void DisposeUnusedCellTextLayouts()
    {
        for (int columnIndex = 0; columnIndex < _cellTextLayouts.Length; columnIndex++)
        {
            Dictionary<CellTextLayoutKey, CachedTextLayout> layouts = _cellTextLayouts[columnIndex];
            foreach (KeyValuePair<CellTextLayoutKey, CachedTextLayout> entry in layouts)
            {
                if (entry.Value.LastUsedFrame == _renderFrame) continue;

                entry.Value.Layout.Dispose();
                layouts.Remove(entry.Key);
            }
        }
    }

    private void DisposeTextLayouts()
    {
        for (int columnIndex = 0; columnIndex < _cellTextLayouts.Length; columnIndex++)
        {
            Dictionary<CellTextLayoutKey, CachedTextLayout> layouts = _cellTextLayouts[columnIndex];
            foreach (CachedTextLayout cached in layouts.Values)
                cached.Layout.Dispose();
            layouts.Clear();

            _headerTextLayouts[columnIndex]?.Dispose();
            _headerTextLayouts[columnIndex] = null;
            _headerTextLayoutTitles[columnIndex] = null;
        }
    }

    private static TextLayout CreateTextLayout(
        string value,
        Typeface typeface,
        double fontSize,
        IBrush brush,
        double maximumWidth,
        TaskManagerTableAlignment alignment) =>
        new(
            LimitText(value),
            typeface,
            fontSize,
            brush,
            alignment == TaskManagerTableAlignment.Right
                ? TextAlignment.Right
                : TextAlignment.Left,
            TextWrapping.NoWrap,
            TextTrimming.CharacterEllipsis,
            maxWidth: Math.Max(val1: 0, maximumWidth),
            maxLines: 1);

    private static string LimitText(string value)
    {
        if (value.Length <= MaximumTextLayoutCharacters) return value;

        int prefixLength = MaximumTextLayoutCharacters - TextEllipsis.Length;
        return string.Concat(value.AsSpan(start: 0, prefixLength), TextEllipsis.AsSpan());
    }

    private readonly record struct CellTextLayoutKey(
        string Text,
        bool IsGroup,
        bool IsEnabled,
        double MaximumWidth);

    private struct CachedTextLayout(TextLayout layout, long lastUsedFrame)
    {
        public readonly TextLayout Layout = layout;
        public long LastUsedFrame = lastUsedFrame;
    }
}

/// <summary>Interactive generic-table state carried across a shell rebuild.</summary>
internal readonly record struct TaskManagerTableViewState(
    string? SelectedRowKey,
    int SortColumnIndex,
    bool SortDescending,
    string[] CollapsedGroupKeys,
    double[] ColumnWidths,
    double[] BaselineColumnWidths);
