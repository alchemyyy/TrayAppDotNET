using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using TrayAppDotNETCommon.UI.Controls;

namespace TaskManagerTrayAppDotNET.UI.ProcessesPage;

/// <summary>
/// Double-clicking a Command line cell widens that row's command line leftwards over the row so it starts at the
/// second column's left edge. Scrolling keeps it; any focus loss, or a press anywhere but the table's scrollbars,
/// restores the row at once.
/// </summary>
internal sealed partial class ProcessTableCanvas
{
    // The column the expansion reaches is the second one, so the Command line column must lie beyond it
    private const int CommandLineExpansionTargetColumnIndex = 1;

    // Settings > Processes: whether a double-click expands a Command line cell, and whether a click on one skips
    // the tree toggle a click on a grouped row otherwise does
    private readonly bool _enableCommandLineExpansion;
    private readonly bool _commandLineClickSkipsTreeToggle;
    private ProcessInstanceKey? _expandedCommandLineProcess;
    // Set by a right-press on the expanded cell, whose row menu takes activation, then focus, from the window
    // without restoring the row; the window's next activation or the next press clears it
    private bool _keepsCommandLineExpansionForRowMenu;
    private TopLevel? _commandLineExpansionTopLevel;
    private SettingsScrollViewport? _commandLineExpansionScrollViewport;
    private TextLayout? _commandLineExpansionText;
    private string? _commandLineExpansionTextValue;
    private double _commandLineExpansionTextWidth;
    private int _commandLineExpansionTextGeneration;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs eventArgs)
    {
        base.OnAttachedToVisualTree(eventArgs);
        if (IsTaskManagerGridDisposed) return;

        DetachCommandLineExpansionInput();
        _commandLineExpansionScrollViewport = this.FindAncestorOfType<SettingsScrollViewport>();
        _commandLineExpansionTopLevel = TopLevel.GetTopLevel(this);
        if (_commandLineExpansionTopLevel == null) return;

        // Tunnel with handled events too, so a press any control consumes still restores the row
        _commandLineExpansionTopLevel.AddHandler(
            PointerPressedEvent,
            OnTopLevelPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        if (_commandLineExpansionTopLevel is WindowBase window)
        {
            window.Deactivated += OnTopLevelDeactivated;
            window.Activated += OnTopLevelActivated;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs eventArgs)
    {
        CollapseCommandLineExpansion();
        DetachCommandLineExpansionInput();
        base.OnDetachedFromVisualTree(eventArgs);
    }

    protected override void OnLostFocus(FocusChangedEventArgs eventArgs)
    {
        base.OnLostFocus(eventArgs);
        if (!_keepsCommandLineExpansionForRowMenu) CollapseCommandLineExpansion();
    }

    /// <summary>Resolves the process whose Command line cell a double-click at this row and x position expands.</summary>
    private bool TryGetCommandLineExpansionTarget(
        int visibleIndex,
        double positionX,
        out ProcessInstanceKey instanceKey)
    {
        instanceKey = default;
        if (!_enableCommandLineExpansion || (uint)visibleIndex >= (uint)_visibleRowCount) return false;

        ProcessTableColumn[] columns = DisplayColumns;
        int columnIndex = ProcessTableLayout.HitTestColumn(positionX, columns);
        if (columnIndex <= CommandLineExpansionTargetColumnIndex
            || columns[columnIndex].Kind != ProcessTableColumnKind.CommandLine)
            return false;

        int rowIndex = _visibleRowIndexes[visibleIndex];
        if (IsSemanticSectionRow(rowIndex)
            || _snapshot.StaticRows[rowIndex] is not { } row
            || GetCellDisplayValue(rowIndex, ProcessTableColumnKind.CommandLine).Length == 0)
            return false;

        instanceKey = row.InstanceKey;
        return true;
    }

    /// <summary>Returns whether a click lands on a process row's Command line cell, which then skips the tree toggle.</summary>
    private bool IsTreeToggleSkippedForCommandLineClick(int visibleIndex, double positionX)
    {
        if (!_commandLineClickSkipsTreeToggle || (uint)visibleIndex >= (uint)_visibleRowCount) return false;

        ProcessTableColumn[] columns = DisplayColumns;
        int columnIndex = ProcessTableLayout.HitTestColumn(positionX, columns);
        return columnIndex >= 0
               && columns[columnIndex].Kind == ProcessTableColumnKind.CommandLine
               && !IsSemanticSectionRow(_visibleRowIndexes[visibleIndex]);
    }

    private void ExpandCommandLine(ProcessInstanceKey instanceKey)
    {
        _expandedCommandLineProcess = instanceKey;
        InvalidateLayers(RenderLayerMask.CommandLineExpansion);
    }

    private void CollapseCommandLineExpansion()
    {
        if (_expandedCommandLineProcess == null) return;

        _expandedCommandLineProcess = null;
        InvalidateLayers(RenderLayerMask.CommandLineExpansion);
    }

    private void OnTopLevelPointerPressed(object? sender, PointerPressedEventArgs eventArgs)
    {
        _keepsCommandLineExpansionForRowMenu = false;
        if (_expandedCommandLineProcess == null) return;
        if (eventArgs.Source is Visual source && IsTableScrollChrome(source)) return;

        // A right-press on the expanded cell opens its row's menu and keeps the cell open
        if (eventArgs.GetCurrentPoint(this).Properties.IsRightButtonPressed
            && TryHitCommandLineExpansion(eventArgs.GetPosition(this), out _, out int rowIndex))
        {
            _keepsCommandLineExpansionForRowMenu = !IsSemanticGroupRootLine(rowIndex);
            return;
        }

        // A double-click on another Command line cell expands that one after this restores the row
        CollapseCommandLineExpansion();
    }

    private void OnTopLevelDeactivated(object? sender, EventArgs eventArgs)
    {
        if (!_keepsCommandLineExpansionForRowMenu) CollapseCommandLineExpansion();
    }

    // The row menu has closed and handed activation back
    private void OnTopLevelActivated(object? sender, EventArgs eventArgs) =>
        _keepsCommandLineExpansionForRowMenu = false;

    /// <summary>
    /// Returns whether a point lies on the expanded cell, with the Command line column it stands for and its row.
    /// </summary>
    private bool TryHitCommandLineExpansion(Point position, out int columnIndex, out int rowIndex)
    {
        columnIndex = -1;
        rowIndex = -1;
        if (_expandedCommandLineProcess is not { } instanceKey
            || IsHeaderPosition(position.Y)
            || !TryResolveCommandLineExpansion(instanceKey, out int visibleIndex, out int commandLineColumnIndex))
            return false;

        ProcessTableColumn[] columns = DisplayColumns;
        double top = RowsTop + visibleIndex * _metrics.RowHeight;
        if (position.Y < top
            || position.Y >= top + _metrics.RowHeight
            || position.X < columns[CommandLineExpansionTargetColumnIndex].Left
            || position.X >= columns[commandLineColumnIndex].Right)
            return false;

        columnIndex = commandLineColumnIndex;
        rowIndex = _visibleRowIndexes[visibleIndex];
        return true;
    }

    /// <summary>Returns whether a press lands on the table's scrollbars or corner rather than on the table itself.</summary>
    private bool IsTableScrollChrome(Visual source)
    {
        if (_commandLineExpansionScrollViewport is not { } scrollViewport
            || !scrollViewport.IsVisualAncestorOf(source))
            return false;

        Visual tableSurface = this.GetVisualParent() ?? this;
        return !ReferenceEquals(tableSurface, source) && !tableSurface.IsVisualAncestorOf(source);
    }

    /// <summary>Finds the expanded row's display position, or fails once its row or the column left the table.</summary>
    private bool TryResolveCommandLineExpansion(
        ProcessInstanceKey instanceKey,
        out int visibleIndex,
        out int columnIndex)
    {
        visibleIndex = -1;
        columnIndex = FindColumn(DisplayColumns, ProcessTableColumnKind.CommandLine);
        if (columnIndex <= CommandLineExpansionTargetColumnIndex
            || !_rowIndexByInstance.TryGetValue(instanceKey, out int rowIndex))
            return false;

        for (int candidateIndex = 0; candidateIndex < _visibleRowCount; candidateIndex++)
        {
            if (_visibleRowIndexes[candidateIndex] != rowIndex) continue;

            visibleIndex = candidateIndex;
            return true;
        }

        return false;
    }

    private void DrawCommandLineExpansion(DrawingContext context)
    {
        if (_expandedCommandLineProcess is not { } instanceKey) return;
        if (!TryResolveCommandLineExpansion(instanceKey, out int visibleIndex, out int columnIndex))
        {
            _expandedCommandLineProcess = null;
            return;
        }

        ProcessTableColumn[] columns = DisplayColumns;
        ProcessTableColumn column = columns[columnIndex];
        double left = columns[CommandLineExpansionTargetColumnIndex].Left;
        double top = RowsTop + visibleIndex * _metrics.RowHeight;
        Rect bounds = new(left, top, Math.Max(val1: 0, column.Right - left), _metrics.RowHeight);

        // Rows pass beneath the sticky header, so the expansion must too
        Rect viewport = ResolveViewport();
        double rowsVisibleTop = ResolveStickyHeaderTop(viewport) + _metrics.HeaderHeight;
        Rect visibleRows = new(
            viewport.Left,
            rowsVisibleTop,
            viewport.Width,
            Math.Max(val1: 0, viewport.Bottom - rowsVisibleTop));
        Rect clip = bounds.Intersect(visibleRows);
        if (clip.Width <= 0 || clip.Height <= 0) return;

        int rowIndex = _visibleRowIndexes[visibleIndex];
        TextLayout text = GetCommandLineExpansionText(
            GetCellDisplayValue(rowIndex, ProcessTableColumnKind.CommandLine),
            bounds.Width - _metrics.CellPadding * 2);
        double textTop = top + Math.Max(val1: 0, (_metrics.RowHeight - _metrics.RowTextHeight) / 2);
        using (context.PushClip(clip))
        {
            context.FillRectangle(_backgroundBrush, bounds);
            if (_selectedProcesses.Contains(instanceKey))
            {
                context.FillRectangle(_selectionBackgroundBrush, bounds);
                DrawCommandLineExpansionSelectionEdges(context, bounds);
            }

            Point textOrigin = new(bounds.Left + _metrics.CellPadding, textTop);
            using (PushFilterContextOpacity(context, rowIndex))
                text.Draw(context, textOrigin);
            // The expanded cell hides the Command line cell's own copy underline, so it draws its own
            if (IsCommandLineExpansionCopyPreviewed(instanceKey))
                DrawCommandLineExpansionCopyUnderline(context, text, textOrigin, bounds);
            context.DrawRectangle(brush: null, _gridPen, bounds.Deflate(_gridPen.Thickness / 2));
        }
    }

    /// <summary>Returns whether the row menu's Copy or Copy row preview covers the expanded row's command line.</summary>
    private bool IsCommandLineExpansionCopyPreviewed(ProcessInstanceKey instanceKey)
    {
        bool coversCommandLine = _copyPreviewMode == ProcessCopyPreviewMode.Row
                                 || (_copyPreviewMode == ProcessCopyPreviewMode.Cell
                                     && _contextCopyColumn == ProcessTableColumnKind.CommandLine);
        if (!coversCommandLine) return false;

        for (int copyRowIndex = 0; copyRowIndex < _contextCopyRows.Length; copyRowIndex++)
        {
            if (_contextCopyRows[copyRowIndex].Process == instanceKey) return true;
        }

        return false;
    }

    // Placed as AddTextUnderlineSegment places a cell's underline
    private void DrawCommandLineExpansionCopyUnderline(
        DrawingContext context,
        TextLayout text,
        Point textOrigin,
        Rect bounds)
    {
        double width = Math.Min(text.Width, Math.Max(val1: 0, bounds.Width - _metrics.CellPadding * 2));
        if (width <= 0) return;

        double underlineY = Math.Min(
            bounds.Bottom - _visualMetrics.TextUnderlineThickness,
            textOrigin.Y + text.Baseline + _visualMetrics.TextUnderlineThickness);
        context.DrawLine(
            _textUnderlinePen,
            new Point(textOrigin.X, underlineY),
            new Point(textOrigin.X + width, underlineY));
    }

    /// <summary>Continues the selected row's top and bottom selection border across the expansion.</summary>
    private void DrawCommandLineExpansionSelectionEdges(DrawingContext context, Rect bounds)
    {
        if (_selectionBorderThickness.Top > 0)
        {
            context.FillRectangle(
                _accentBrush,
                new Rect(bounds.Left, bounds.Top, bounds.Width, _selectionBorderThickness.Top));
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

    private TextLayout GetCommandLineExpansionText(string value, double maximumWidth)
    {
        if (_commandLineExpansionText != null
            && _commandLineExpansionTextGeneration == _gridMetricsGeneration
            && Math.Abs(_commandLineExpansionTextWidth - maximumWidth) < 0.01
            && string.Equals(_commandLineExpansionTextValue, value, StringComparison.Ordinal))
            return _commandLineExpansionText;

        _commandLineExpansionText?.Dispose();
        _commandLineExpansionText = CreateBoundedText(value, maximumWidth, _metrics.FontSize);
        _commandLineExpansionTextValue = value;
        _commandLineExpansionTextWidth = maximumWidth;
        _commandLineExpansionTextGeneration = _gridMetricsGeneration;
        return _commandLineExpansionText;
    }

    private void DetachCommandLineExpansionInput()
    {
        if (_commandLineExpansionTopLevel is { } topLevel)
        {
            topLevel.RemoveHandler(PointerPressedEvent, OnTopLevelPointerPressed);
            if (topLevel is WindowBase window)
            {
                window.Deactivated -= OnTopLevelDeactivated;
                window.Activated -= OnTopLevelActivated;
            }
        }

        _commandLineExpansionTopLevel = null;
        _commandLineExpansionScrollViewport = null;
    }

    private void DisposeCommandLineExpansion()
    {
        _expandedCommandLineProcess = null;
        DetachCommandLineExpansionInput();
        _commandLineExpansionText?.Dispose();
        _commandLineExpansionText = null;
        _commandLineExpansionTextValue = null;
    }
}
