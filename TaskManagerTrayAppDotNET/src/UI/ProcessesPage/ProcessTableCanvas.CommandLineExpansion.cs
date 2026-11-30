using System.Diagnostics;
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
/// Double-clicking a Command line cell slides that row's command line leftwards over the row until it starts at
/// the second column's left edge. Scrolling keeps it; any focus loss, or a press anywhere but the table's
/// scrollbars, restores the row at once.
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
    private long _commandLineExpansionStartTimestamp;
    private bool _commandLineExpansionFrameRequested;
    private Action<TimeSpan>? _commandLineExpansionFrameCallback;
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
        if (_commandLineExpansionTopLevel is WindowBase window) window.Deactivated += OnTopLevelDeactivated;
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
        CollapseCommandLineExpansion();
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
        _commandLineExpansionStartTimestamp = Stopwatch.GetTimestamp();
        InvalidateLayers(RenderLayerMask.CommandLineExpansion);
        RequestCommandLineExpansionFrame();
    }

    private void CollapseCommandLineExpansion()
    {
        if (_expandedCommandLineProcess == null) return;

        _expandedCommandLineProcess = null;
        InvalidateLayers(RenderLayerMask.CommandLineExpansion);
    }

    private void OnTopLevelPointerPressed(object? sender, PointerPressedEventArgs eventArgs)
    {
        if (_expandedCommandLineProcess == null) return;
        if (eventArgs.Source is Visual source && IsTableScrollChrome(source)) return;

        // A double-click on another Command line cell expands that one after this restores the row
        CollapseCommandLineExpansion();
    }

    private void OnTopLevelDeactivated(object? sender, EventArgs eventArgs) => CollapseCommandLineExpansion();

    /// <summary>Returns whether a press lands on the table's scrollbars or corner rather than on the table itself.</summary>
    private bool IsTableScrollChrome(Visual source)
    {
        if (_commandLineExpansionScrollViewport is not { } scrollViewport
            || !scrollViewport.IsVisualAncestorOf(source))
            return false;

        Visual tableSurface = this.GetVisualParent() ?? this;
        return !ReferenceEquals(tableSurface, source) && !tableSurface.IsVisualAncestorOf(source);
    }

    private void RequestCommandLineExpansionFrame()
    {
        if (_commandLineExpansionFrameRequested || _commandLineExpansionTopLevel is not { } topLevel) return;

        _commandLineExpansionFrameRequested = true;
        topLevel.RequestAnimationFrame(_commandLineExpansionFrameCallback ??= OnCommandLineExpansionFrame);
    }

    private void OnCommandLineExpansionFrame(TimeSpan frameTime)
    {
        _commandLineExpansionFrameRequested = false;
        if (IsTaskManagerGridDisposed || _expandedCommandLineProcess == null) return;

        InvalidateLayers(RenderLayerMask.CommandLineExpansion);
        if (GetCommandLineExpansionProgress() < 1) RequestCommandLineExpansionFrame();
    }

    private double GetCommandLineExpansionProgress()
    {
        double durationMilliseconds = _visualMetrics.CommandLineExpansionMilliseconds;
        if (durationMilliseconds <= 0) return 1;

        double elapsedMilliseconds = Stopwatch.GetElapsedTime(_commandLineExpansionStartTimestamp).TotalMilliseconds;
        return Math.Clamp(elapsedMilliseconds / durationMilliseconds, min: 0, max: 1);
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
        double targetLeft = columns[CommandLineExpansionTargetColumnIndex].Left;
        double easedProgress = 1 - Math.Pow(1 - GetCommandLineExpansionProgress(), y: 3);
        double left = column.Left + (targetLeft - column.Left) * easedProgress;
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
        // Laid out once at the final width; the clip reveals it as the cell slides open
        TextLayout text = GetCommandLineExpansionText(
            GetCellDisplayValue(rowIndex, ProcessTableColumnKind.CommandLine),
            column.Right - targetLeft - _metrics.CellPadding * 2);
        double textTop = top + Math.Max(val1: 0, (_metrics.RowHeight - _metrics.RowTextHeight) / 2);
        using (context.PushClip(clip))
        {
            context.FillRectangle(_backgroundBrush, bounds);
            if (_selectedProcesses.Contains(instanceKey))
            {
                context.FillRectangle(_selectionBackgroundBrush, bounds);
                DrawCommandLineExpansionSelectionEdges(context, bounds);
            }

            using (PushFilterContextOpacity(context, rowIndex))
                text.Draw(context, new Point(bounds.Left + _metrics.CellPadding, textTop));
            context.DrawRectangle(brush: null, _gridPen, bounds.Deflate(_gridPen.Thickness / 2));
        }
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
            if (topLevel is WindowBase window) window.Deactivated -= OnTopLevelDeactivated;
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
