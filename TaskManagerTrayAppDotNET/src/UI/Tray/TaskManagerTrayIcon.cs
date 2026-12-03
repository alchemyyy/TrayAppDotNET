using System.Diagnostics;
using SkiaSharp;
using TaskManagerTrayAppDotNET.Services;
using TaskManagerTrayAppDotNET.UI.Performance;

namespace TaskManagerTrayAppDotNET.UI.Tray;

/// <param name="Series">The graphs to draw, in device order.</param>
/// <param name="TimeFractions">
/// Each value's place in the graph window, 0 at its start and 1 at the newest sample; the sample kept from before the
/// window is negative. Every series holds one value per time fraction.
/// </param>
/// <param name="GapFraction">The largest time-fraction step still joined by a line; a longer one shows a gap.</param>
internal sealed record TaskManagerTrayIconRenderInput(
    TrayGraphStyle Style,
    TaskManagerTrayGraphSeries[] Series,
    double[] TimeFractions,
    double GapFraction);

/// <summary>One device's graph in the tray icon.</summary>
/// <param name="Color">The base color; the graph's line and the fill under it are drawn from it.</param>
/// <param name="Values">Percentages, one per time fraction; NaN where the device has no sample, which leaves a gap.</param>
/// <param name="SecondaryValues">A line without fill drawn behind the graph's own, the CPU's highest core.</param>
/// <param name="Edge">The icon edge the graph grows from, which is its zero.</param>
internal sealed record TaskManagerTrayGraphSeries(
    SKColor Color,
    double[] Values,
    double[]? SecondaryValues = null,
    PerformanceDeviceTrayGraphEdge Edge = PerformanceDeviceTrayGraphEdge.Bottom);

internal sealed class TaskManagerTrayIcon : ITrayIconRenderer<TaskManagerTrayIconRenderInput>
{
    /// <summary>The span the tray graph shows; samples older than this expire.</summary>
    public const int HistorySeconds = 15;

    /// <summary>Room for one sample a second across the window, the edge sample, and early refreshes.</summary>
    public const int HistoryCapacity = 32;

    public static readonly long HistoryWindowTicks = Stopwatch.Frequency * HistorySeconds;

    /// <summary>The CPU graph's color while its card keeps the default color.</summary>
    public static readonly SKColor DefaultCPUGraphColor = new(red: 87, green: 192, blue: 255);

    private static readonly long GapThresholdTicks = PerformanceSamplingSettings.CalculateGraphGapThresholdTicks(
        ProcessSnapshotService.RefreshIntervalMilliseconds);

    // AXAML hot-reload exception: Tray icon rendering runs on the background render queue and
    // cannot safely read mutable Avalonia resource dictionaries. Keep these values aligned with
    // the Performance graph resources in TaskManagerWindow.axaml
    private const float CornerRadiusScale = 0.1f;
    // Scales the complete icon inside the Windows-provided canvas while keeping it centered
    private const float RenderedIconScale = 0.88f;
    // Applies an additional horizontal-only scale after the complete icon scale
    private const float RenderedIconWidthScale = 0.96f;
    // Applies an optical vertical adjustment in output pixels
    // this seems to be what Windows does to the official Task Manager icon.
    // The reasoning for it is the more intense bottom border makes the icon overall bottom-heavy
    // So the icon appears to be lower than it actually is.
    // Setting this to fractional values can possibly ruin blending
    private const float RenderedIconVerticalOffset = -0.0f;
    private const int BorderSupersamplingScale = 4;
    private const float GraphLineThickness = 2f;
    private const byte GraphLineAlpha = 220;
    private const byte SecondaryGraphLineAlpha = 200;
    private const float GraphUnderfillOpacity = 1f;
    private const int GraphUnderfillDarkenAmount = 20;
    private const float GridLineThickness = 0.75f;
    private const float GridOpacity = 92.0f / byte.MaxValue;

    // Layer runs and draw orders up to this many entries live on the stack
    private const int MaximumStackLayerEntries = 1_024;

    private static readonly SKColor BackgroundColor = new(red: 28, green: 28, blue: 28, alpha: 255);

    private static readonly byte GraphUnderfillAlpha = (byte)Math.Round(
        GraphLineAlpha * GraphUnderfillOpacity,
        MidpointRounding.AwayFromZero);

    private static readonly SKColor GridColor = new(red: 177, green: 180, blue: 178,
        (byte)Math.Round(byte.MaxValue * GridOpacity));

    private static readonly SKColor TopAndLeftBorderColor = new(red: 100, green: 100, blue: 100);
    private static readonly SKColor RightAndBottomBorderColor = new(red: 185, green: 185, blue: 185);

    private static readonly SKColor[] TopRightCornerColors = [TopAndLeftBorderColor, RightAndBottomBorderColor];
    private static readonly SKColor[] BottomLeftCornerColors = [RightAndBottomBorderColor, TopAndLeftBorderColor];

    // Drawing only reads these paints, so every render shares them
    private static readonly SKPaint BackgroundPaint = new()
    {
        Color = BackgroundColor,
        IsAntialias = true,
        Style = SKPaintStyle.Fill
    };

    private static readonly SKPaint GridPaint = new()
    {
        Color = GridColor,
        IsAntialias = true,
        StrokeWidth = GridLineThickness,
        Style = SKPaintStyle.Stroke
    };

    private static readonly SKPaint TopAndLeftBorderPaint = new()
    {
        Color = TopAndLeftBorderColor,
        IsAntialias = true,
        Style = SKPaintStyle.Fill
    };

    private static readonly SKPaint RightAndBottomBorderPaint = new()
    {
        BlendMode = SKBlendMode.SrcATop,
        Color = RightAndBottomBorderColor,
        IsAntialias = true,
        Style = SKPaintStyle.Fill
    };

    // Every graph has its own color, so a render recolors these between draws; each render thread keeps its own
    [ThreadStatic] private static SKPaint? t_graphFillPaint;
    [ThreadStatic] private static SKPaint? t_graphLinePaint;

    // Layers that depend only on the icon size, built once per taskbar icon size; drawing only reads them
    private static readonly Lock SizeLayersGate = new();
    private static readonly Dictionary<int, SizeLayers> SizeLayersBySize = [];

    private readonly HistoryEntry[] _history = new HistoryEntry[HistoryCapacity];
    private int _historyStart;
    private int _historyCount;

    public TrayGraphStyle Style { get; set; }
    public bool ShowCPUHighestCoreTrace { get; set; }

    /// <summary>The devices whose graphs the icon draws, in device order.</summary>
    public IReadOnlyList<TaskManagerTrayGraphDevice> GraphDevices { get; set; } = [];

    /// <summary>
    /// The Performance sampling interval. A Performance sample older than its graphs' gap threshold leaves a gap in the
    /// tray graphs it feeds, as it does in the Performance graphs.
    /// </summary>
    public int PerformanceSampleIntervalMilliseconds { get; set; } =
        PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds;

    private static SKPaint GraphFillPaint => t_graphFillPaint ??= new SKPaint
    {
        IsAntialias = true,
        Style = SKPaintStyle.Fill
    };

    private static SKPaint GraphLinePaint => t_graphLinePaint ??= new SKPaint
    {
        IsAntialias = true,
        StrokeWidth = GraphLineThickness,
        StrokeCap = SKStrokeCap.Square,
        StrokeJoin = SKStrokeJoin.Round,
        Style = SKPaintStyle.Stroke
    };

    /// <summary>
    /// Adds one sample, holding with it the latest Performance snapshot for the devices the tray's own sample does not
    /// cover, and expires those older than <see cref="HistorySeconds"/>, keeping the newest one from before the window
    /// so the trace reaches the graph's left edge. A sample no newer than the latest is ignored.
    /// </summary>
    public void AddSample(long timestamp, SystemPerformanceSample sample, PerformanceSnapshot performance)
    {
        if (_historyCount > 0 && timestamp <= _history[PhysicalIndex(_historyCount - 1)].Timestamp) return;

        if (_historyCount == _history.Length)
        {
            _historyStart = (_historyStart + 1) % _history.Length;
            _historyCount--;
        }

        _history[PhysicalIndex(_historyCount)] = new HistoryEntry(timestamp, sample, performance);
        _historyCount++;

        long cutoffTimestamp = timestamp - HistoryWindowTicks;
        while (_historyCount > 1
               && _history[_historyStart].Timestamp < cutoffTimestamp
               && _history[PhysicalIndex(1)].Timestamp <= cutoffTimestamp)
        {
            _historyStart = (_historyStart + 1) % _history.Length;
            _historyCount--;
        }
    }

    /// <summary>
    /// Adds the previous session's tray samples, each holding the newest restored Performance snapshot captured at or
    /// before it, as a live sample holds the latest one.
    /// </summary>
    /// <param name="traySamples">Restored tray samples, oldest first.</param>
    /// <param name="snapshots">Restored Performance snapshots, oldest first.</param>
    public void RestoreSamples(
        IReadOnlyList<TimedSystemPerformanceSample> traySamples,
        IReadOnlyList<PerformanceSnapshot> snapshots)
    {
        int snapshotIndex = -1;
        for (int sampleIndex = 0; sampleIndex < traySamples.Count; sampleIndex++)
        {
            TimedSystemPerformanceSample traySample = traySamples[sampleIndex];
            while (snapshotIndex + 1 < snapshots.Count
                   && snapshots[snapshotIndex + 1].CapturedTimestamp <= traySample.Timestamp)
                snapshotIndex++;

            AddSample(
                traySample.Timestamp,
                traySample.Sample,
                snapshotIndex >= 0 ? snapshots[snapshotIndex] : PerformanceSnapshot.Empty);
        }
    }

    /// <summary>Returns the retained samples, oldest first.</summary>
    public TimedSystemPerformanceSample[] GetSamples()
    {
        TimedSystemPerformanceSample[] samples = new TimedSystemPerformanceSample[_historyCount];
        for (int sampleIndex = 0; sampleIndex < _historyCount; sampleIndex++)
        {
            HistoryEntry entry = _history[PhysicalIndex(sampleIndex)];
            samples[sampleIndex] = new TimedSystemPerformanceSample(entry.Timestamp, entry.Sample);
        }

        return samples;
    }

    /// <summary>Creates the render input of the current settings and history; every sample changes it.</summary>
    public TaskManagerTrayIconRenderInput CreateRenderInput() =>
        CreateRenderInput(Style, GraphDevices, ShowCPUHighestCoreTrace);

    /// <summary>Creates an immutable background-render input with one series per device.</summary>
    public TaskManagerTrayIconRenderInput CreateRenderInput(
        TrayGraphStyle style,
        IReadOnlyList<TaskManagerTrayGraphDevice> devices,
        bool showCPUHighestCoreTrace)
    {
        int valueCount = Math.Max(val1: 1, _historyCount);
        double[] timeFractions = new double[valueCount];
        timeFractions[^1] = 1;
        long windowStartTimestamp = _historyCount > 0
            ? _history[PhysicalIndex(_historyCount - 1)].Timestamp - HistoryWindowTicks
            : 0;
        for (int valueIndex = 0; valueIndex < _historyCount; valueIndex++)
        {
            timeFractions[valueIndex] =
                (_history[PhysicalIndex(valueIndex)].Timestamp - windowStartTimestamp) / (double)HistoryWindowTicks;
        }

        long performanceStaleTicks = PerformanceSamplingSettings.CalculateGraphGapThresholdTicks(
            PerformanceSampleIntervalMilliseconds);
        TaskManagerTrayGraphSeries[] series = new TaskManagerTrayGraphSeries[devices.Count];
        for (int deviceIndex = 0; deviceIndex < series.Length; deviceIndex++)
        {
            TaskManagerTrayGraphDevice device = devices[deviceIndex];
            double[] values = new double[valueCount];
            // Before the first sample the CPU and memory graphs lie flat at zero; the other devices have no value yet
            if (_historyCount == 0 && !IsInTraySample(device.Kind)) values[0] = double.NaN;
            double[]? secondaryValues = showCPUHighestCoreTrace
                                        && style == TrayGraphStyle.Marquee
                                        && device.Kind == PerformanceDeviceKind.CPU
                ? new double[valueCount]
                : null;
            for (int valueIndex = 0; valueIndex < _historyCount; valueIndex++)
            {
                HistoryEntry entry = _history[PhysicalIndex(valueIndex)];
                values[valueIndex] = SelectValue(entry, device, performanceStaleTicks);
                if (secondaryValues != null) secondaryValues[valueIndex] = entry.Sample.CPUHighestCorePercent;
            }

            series[deviceIndex] = new TaskManagerTrayGraphSeries(device.Color, values, secondaryValues, device.Edge);
        }

        return new TaskManagerTrayIconRenderInput(
            style,
            series,
            timeFractions,
            GapThresholdTicks / (double)HistoryWindowTicks);
    }

    private int PhysicalIndex(int chronologicalIndex) => (_historyStart + chronologicalIndex) % _history.Length;

    private static bool IsInTraySample(PerformanceDeviceKind kind) =>
        kind is PerformanceDeviceKind.CPU or PerformanceDeviceKind.Memory;

    /// <summary>
    /// Returns a device's value in one sample: the CPU and memory from the tray's own sample, any other device from the
    /// Performance snapshot held with it. NaN when that snapshot is older than its graphs' gap threshold, lacks the
    /// device, or has no reading for it.
    /// </summary>
    private static double SelectValue(
        in HistoryEntry entry,
        in TaskManagerTrayGraphDevice device,
        long performanceStaleTicks)
    {
        switch (device.Kind)
        {
            case PerformanceDeviceKind.CPU:
                return entry.Sample.CPUAveragePercent;
            case PerformanceDeviceKind.Memory:
                return entry.Sample.MemoryPercent;
        }

        PerformanceSnapshot performance = entry.Performance;
        if (performance.CapturedTimestamp == 0
            || entry.Timestamp - performance.CapturedTimestamp > performanceStaleTicks)
            return double.NaN;

        string deviceID = device.DeviceID;
        switch (device.Kind)
        {
            case PerformanceDeviceKind.GPU:
                foreach (GPUPerformanceSnapshot GPU in performance.GPUs.Span)
                {
                    if (string.Equals(GPU.DeviceID, deviceID, StringComparison.Ordinal))
                        return GPU.HasUtilizationSample ? GPU.UtilizationPercent : double.NaN;
                }

                break;
            case PerformanceDeviceKind.Network:
                foreach (NetworkPerformanceSnapshot network in performance.Networks.Span)
                {
                    if (string.Equals(network.DeviceID, deviceID, StringComparison.Ordinal))
                    {
                        return PerformanceDevicePresentationFactory.TryGetNetworkUtilization(
                            network,
                            out double utilizationPercent)
                            ? utilizationPercent
                            : double.NaN;
                    }
                }

                break;
            case PerformanceDeviceKind.Disk:
                foreach (DiskPerformanceSnapshot disk in performance.Disks.Span)
                {
                    if (string.Equals(disk.DeviceID, deviceID, StringComparison.Ordinal))
                        return disk.HasPerformanceSample ? disk.ActiveTimePercent : double.NaN;
                }

                break;
        }

        return double.NaN;
    }

    /// <summary>Renders a caller-owned native icon on the presenter's render thread.</summary>
    public NativeIcon RenderIcon(TaskManagerTrayIconRenderInput input, int iconSize)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TrayIconRasterizer.Render(iconSize, input, Draw);
    }

    internal static byte[] RenderPng(int size, TaskManagerTrayIconRenderInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TrayIconRasterizer.RenderPng(size, input, Draw);
    }

    private static void Draw(SKCanvas canvas, int size, TaskManagerTrayIconRenderInput input)
    {
        float renderedIconScaleX = RenderedIconScale * RenderedIconWidthScale;
        float renderedIconInsetX = size * (1.0f - renderedIconScaleX) / 2.0f;
        float renderedIconInsetY = size * (1.0f - RenderedIconScale) / 2.0f
                                   + RenderedIconVerticalOffset;
        canvas.Save();
        canvas.Translate(renderedIconInsetX, renderedIconInsetY);
        canvas.Scale(renderedIconScaleX, RenderedIconScale);

        float borderWidth = Math.Max(val1: 1.0f, size / 14.0f);
        float cornerRadius = Math.Max(val1: borderWidth * 2, size * CornerRadiusScale);
        SKRect surfaceBounds = new(left: 0, top: 0, right: size, bottom: size);
        canvas.DrawRoundRect(
            surfaceBounds,
            cornerRadius,
            cornerRadius,
            BackgroundPaint);

        SKRect graphBounds = new(
            borderWidth,
            borderWidth,
            size - borderWidth,
            size - borderWidth);
        float graphCornerRadius = Math.Max(val1: 0, cornerRadius - borderWidth);

        SizeLayers sizeLayers = GetSizeLayers(size, graphBounds, graphCornerRadius, borderWidth, cornerRadius);
        canvas.Save();
        canvas.ClipPath(sizeLayers.GraphClipPath, SKClipOperation.Intersect, antialias: true);
        // About one layer column per output pixel across the graph
        int columnCount = Math.Max(val1: 1, (int)MathF.Ceiling(graphBounds.Width * renderedIconScaleX));
        DrawGraph(canvas, graphBounds, columnCount, input);
        canvas.Restore();
        canvas.Restore();
        canvas.DrawImage(
            sizeLayers.BorderImage,
            new SKRect(left: 0, top: 0, right: size, bottom: size),
            new SKSamplingOptions(SKCubicResampler.Mitchell));
    }

    private static SizeLayers GetSizeLayers(
        int size,
        SKRect graphBounds,
        float graphCornerRadius,
        float borderWidth,
        float cornerRadius)
    {
        lock (SizeLayersGate)
        {
            if (SizeLayersBySize.TryGetValue(size, out SizeLayers? sizeLayers)) return sizeLayers;

            using SKPathBuilder graphClipBuilder = new();
            graphClipBuilder.AddRoundRect(
                graphBounds,
                graphCornerRadius,
                graphCornerRadius);
            sizeLayers = new SizeLayers(
                graphClipBuilder.Detach(),
                CreateBorderImage(size, borderWidth, cornerRadius));
            SizeLayersBySize.Add(size, sizeLayers);
            return sizeLayers;
        }
    }

    /// <summary>
    /// Draws every series' fill, then the grid, then every series' line. Both passes go through the same layer runs,
    /// which put a shorter graph in front of a longer one wherever they overlap, and every line lands on top of every
    /// fill, so a fill never hides a line.
    /// </summary>
    private static void DrawGraph(
        SKCanvas canvas,
        SKRect graphBounds,
        int columnCount,
        TaskManagerTrayIconRenderInput input)
    {
        TaskManagerTrayGraphSeries[] series = input.Series;
        if (series.Length == 0)
        {
            DrawGrid(canvas, graphBounds);
            return;
        }

        double[] timeFractions = input.TimeFractions;
        bool isLevel = input.Style == TrayGraphStyle.Current || timeFractions.Length < 2;
        Span<double> samplePositions = timeFractions.Length <= HistoryCapacity
            ? stackalloc double[HistoryCapacity]
            : new double[timeFractions.Length];
        samplePositions = isLevel ? [] : samplePositions[..timeFractions.Length];
        double firstValueFraction = isLevel ? double.NaN : PlaceSamples(timeFractions, samplePositions);
        TraceLayout layout = new(samplePositions, timeFractions, input.GapFraction, firstValueFraction);

        int orderCapacity = series.Length * (isLevel ? 1 : columnCount);
        Span<int> runEnds = columnCount <= MaximumStackLayerEntries
            ? stackalloc int[columnCount]
            : new int[columnCount];
        Span<int> runOrders = orderCapacity <= MaximumStackLayerEntries
            ? stackalloc int[orderCapacity]
            : new int[orderCapacity];
        int runCount;
        if (series.Length == 1)
        {
            runEnds[0] = columnCount;
            runOrders[0] = 0;
            runCount = 1;
        }
        else
            runCount = CreateLayerRuns(layout, series, columnCount, runEnds, runOrders);

        SeriesPaths[] paths = new SeriesPaths[series.Length];
        try
        {
            for (int seriesIndex = 0; seriesIndex < series.Length; seriesIndex++)
                paths[seriesIndex] = BuildSeriesPaths(graphBounds, layout, series[seriesIndex]);

            LayerRuns runs = new(graphBounds, columnCount, runEnds[..runCount], runOrders, series.Length);
            DrawLayer(canvas, runs, series, paths, drawLines: false);
            DrawGrid(canvas, graphBounds);
            DrawLayer(canvas, runs, series, paths, drawLines: true);
        }
        finally
        {
            for (int seriesIndex = 0; seriesIndex < paths.Length; seriesIndex++)
                paths[seriesIndex].Dispose();
        }
    }

    /// <summary>
    /// Places every sample across the graph and returns how far along the line to the second sample the first one is
    /// cut to the window start, or NaN when the first sample is inside the window.
    /// </summary>
    private static double PlaceSamples(double[] timeFractions, Span<double> samplePositions)
    {
        Span<double> placedFractions = timeFractions.Length <= HistoryCapacity
            ? stackalloc double[HistoryCapacity]
            : new double[timeFractions.Length];
        placedFractions = placedFractions[..timeFractions.Length];
        timeFractions.CopyTo(placedFractions);
        double firstValueFraction = double.NaN;
        if (placedFractions[0] < 0)
        {
            double nextFraction = timeFractions[1];
            firstValueFraction = nextFraction > 0 ? -timeFractions[0] / (nextFraction - timeFractions[0]) : 1;
            placedFractions[0] = 0;
        }

        TaskManagerTrayGraphSampler.CreateSamplePositions(placedFractions, samplePositions);
        return firstValueFraction;
    }

    private static SeriesPaths BuildSeriesPaths(
        SKRect graphBounds,
        in TraceLayout layout,
        TaskManagerTrayGraphSeries series)
    {
        bool fromTop = series.Edge == PerformanceDeviceTrayGraphEdge.Top;
        using SKPathBuilder fillBuilder = new();
        using SKPathBuilder lineBuilder = new();
        BuildTracePaths(graphBounds, layout, series.Values, fromTop, fillBuilder, lineBuilder);
        SKPath fill = fillBuilder.Detach();
        SKPath line = lineBuilder.Detach();
        if (series.SecondaryValues is not { } secondaryValues) return new SeriesPaths(fill, line, Secondary: null);

        using SKPathBuilder secondaryBuilder = new();
        BuildTracePaths(graphBounds, layout, secondaryValues, fromTop, fill: null, secondaryBuilder);
        return new SeriesPaths(fill, line, secondaryBuilder.Detach());
    }

    /// <summary>
    /// Adds one trace measured from the bottom edge, or from the top edge downward: in a level graph a flat line at
    /// the newest value, otherwise the samples joined wherever both have a value and they are at most the gap fraction
    /// apart, each run of joined samples closing its fill at that edge.
    /// </summary>
    private static void BuildTracePaths(
        SKRect graphBounds,
        in TraceLayout layout,
        double[] values,
        bool fromTop,
        SKPathBuilder? fill,
        SKPathBuilder line)
    {
        if (layout.IsLevel)
        {
            double level = values[^1];
            if (double.IsFinite(level)) BuildLevelPaths(graphBounds, level, fromTop, fill, line);
            return;
        }

        float edgeY = fromTop ? graphBounds.Top : graphBounds.Bottom;
        ReadOnlySpan<double> positions = layout.Positions;
        bool isFigureOpen = false;
        double previousValue = layout.ValueAt(values, sampleIndex: 0);
        SKPoint previousPoint = MarqueePoint(graphBounds, positions[0], previousValue, fromTop);
        for (int sampleIndex = 1; sampleIndex < values.Length; sampleIndex++)
        {
            double value = values[sampleIndex];
            SKPoint point = MarqueePoint(graphBounds, positions[sampleIndex], value, fromTop);
            if (layout.IsJoined(sampleIndex) && double.IsFinite(previousValue) && double.IsFinite(value))
            {
                if (!isFigureOpen)
                {
                    fill?.MoveTo(previousPoint.X, edgeY);
                    fill?.LineTo(previousPoint);
                    line.MoveTo(previousPoint);
                    isFigureOpen = true;
                }

                fill?.LineTo(point);
                line.LineTo(point);
            }
            else if (isFigureOpen)
            {
                fill?.LineTo(previousPoint.X, edgeY);
                fill?.Close();
                isFigureOpen = false;
            }

            previousPoint = point;
            previousValue = value;
        }

        if (!isFigureOpen) return;

        fill?.LineTo(previousPoint.X, edgeY);
        fill?.Close();
    }

    private static void BuildLevelPaths(
        SKRect graphBounds,
        double value,
        bool fromTop,
        SKPathBuilder? fill,
        SKPathBuilder line)
    {
        float edgeY = fromTop ? graphBounds.Top : graphBounds.Bottom;
        float levelY = ValueToY(graphBounds, value, fromTop);
        fill?.MoveTo(graphBounds.Left, edgeY);
        fill?.LineTo(graphBounds.Left, levelY);
        fill?.LineTo(graphBounds.Right, levelY);
        fill?.LineTo(graphBounds.Right, edgeY);
        fill?.Close();
        line.MoveTo(graphBounds.Left, levelY);
        line.LineTo(graphBounds.Right, levelY);
    }

    /// <summary>
    /// Splits the graph into runs of whole columns that each draw the series in one order: at the column's center the
    /// series reaching furthest from its edge first and the shortest last, so a shorter graph lands in front of every
    /// longer one, whichever edge each grows from. A series with no line at the column draws first, and of two equally
    /// long series the earlier one is in front.
    /// </summary>
    /// <returns>
    /// The run count. Run <c>r</c> ends before column <c>runEnds[r]</c> and draws the series in the order the
    /// <c>series.Length</c> entries of <paramref name="runOrders"/> from <c>r * series.Length</c> list.
    /// </returns>
    private static int CreateLayerRuns(
        in TraceLayout layout,
        TaskManagerTrayGraphSeries[] series,
        int columnCount,
        Span<int> runEnds,
        Span<int> runOrders)
    {
        int seriesCount = series.Length;
        Span<double> extents = seriesCount <= MaximumStackLayerEntries
            ? stackalloc double[seriesCount]
            : new double[seriesCount];
        Span<int> order = seriesCount <= MaximumStackLayerEntries
            ? stackalloc int[seriesCount]
            : new int[seriesCount];
        ReadOnlySpan<double> positions = layout.Positions;
        int runCount = 0;
        int segment = 1;
        for (int column = 0; column < columnCount; column++)
        {
            double position = (column + 0.5) / columnCount;
            while (segment < positions.Length - 1 && positions[segment] < position) segment++;

            for (int seriesIndex = 0; seriesIndex < seriesCount; seriesIndex++)
                extents[seriesIndex] = ExtentAt(layout, series[seriesIndex].Values, segment, position);
            SortDrawOrder(extents, order);

            if (runCount > 0 && order.SequenceEqual(runOrders.Slice((runCount - 1) * seriesCount, seriesCount)))
                runEnds[runCount - 1] = column + 1;
            else
            {
                order.CopyTo(runOrders.Slice(runCount * seriesCount, seriesCount));
                runEnds[runCount] = column + 1;
                runCount++;
            }

            if (!layout.IsLevel) continue;

            // A level graph draws every column in the same order
            runEnds[0] = columnCount;
            break;
        }

        return runCount;
    }

    /// <summary>
    /// How far a series' trace reaches from its edge where it crosses a position, 0 to 100, or NaN where it draws no
    /// line.
    /// </summary>
    private static double ExtentAt(in TraceLayout layout, double[] values, int segment, double position)
    {
        if (layout.IsLevel)
        {
            double level = values[^1];
            return double.IsFinite(level) ? NormalizePercent(level) : double.NaN;
        }

        ReadOnlySpan<double> positions = layout.Positions;
        double start = positions[segment - 1];
        double end = positions[segment];
        if (position < start || position > end || !layout.IsJoined(segment)) return double.NaN;

        double startValue = layout.ValueAt(values, segment - 1);
        double endValue = values[segment];
        if (!double.IsFinite(startValue) || !double.IsFinite(endValue)) return double.NaN;

        // The line joins the clamped end points, so the extent follows the clamped values
        startValue = NormalizePercent(startValue);
        endValue = NormalizePercent(endValue);
        double fraction = end > start ? (position - start) / (end - start) : 1;
        return startValue + (endValue - startValue) * fraction;
    }

    /// <summary>Sorts the series into their draw order at one column; see <see cref="CreateLayerRuns"/>.</summary>
    private static void SortDrawOrder(ReadOnlySpan<double> extents, Span<int> order)
    {
        for (int seriesIndex = 0; seriesIndex < order.Length; seriesIndex++)
        {
            int position = seriesIndex;
            while (position > 0 && DrawsBefore(seriesIndex, order[position - 1], extents))
            {
                order[position] = order[position - 1];
                position--;
            }

            order[position] = seriesIndex;
        }
    }

    private static bool DrawsBefore(int series, int other, ReadOnlySpan<double> extents)
    {
        double extent = extents[series];
        double otherExtent = extents[other];
        bool hasLine = !double.IsNaN(extent);
        bool otherHasLine = !double.IsNaN(otherExtent);
        if (!hasLine || !otherHasLine) return !hasLine && (otherHasLine || series < other);

        // Of two equally long series the earlier one draws last, in front
        return extent != otherExtent ? extent > otherExtent : series > other;
    }

    /// <summary>Draws one pass, every series' fill or every series' lines, run by run in each run's order.</summary>
    private static void DrawLayer(
        SKCanvas canvas,
        in LayerRuns runs,
        TaskManagerTrayGraphSeries[] series,
        SeriesPaths[] paths,
        bool drawLines)
    {
        SKPaint paint = drawLines ? GraphLinePaint : GraphFillPaint;
        int runCount = runs.Ends.Length;
        for (int run = 0; run < runCount; run++)
        {
            if (runCount > 1)
            {
                canvas.Save();
                canvas.ClipRect(runs.GetBounds(run), SKClipOperation.Intersect, antialias: false);
            }

            ReadOnlySpan<int> order = runs.GetOrder(run);
            for (int orderIndex = 0; orderIndex < order.Length; orderIndex++)
            {
                int seriesIndex = order[orderIndex];
                SKColor color = series[seriesIndex].Color;
                SeriesPaths seriesPaths = paths[seriesIndex];
                if (!drawLines)
                {
                    paint.Color = CreateUnderfillColor(color);
                    canvas.DrawPath(seriesPaths.Fill, paint);
                    continue;
                }

                if (seriesPaths.Secondary != null)
                {
                    paint.Color = color.WithAlpha(SecondaryGraphLineAlpha);
                    canvas.DrawPath(seriesPaths.Secondary, paint);
                }

                paint.Color = color.WithAlpha(GraphLineAlpha);
                canvas.DrawPath(seriesPaths.Line, paint);
            }

            if (runCount > 1) canvas.Restore();
        }
    }

    private static SKPoint MarqueePoint(SKRect graphBounds, double samplePosition, double value, bool fromTop) =>
        new(graphBounds.Left + (float)samplePosition * graphBounds.Width, ValueToY(graphBounds, value, fromTop));

    private static void DrawGrid(SKCanvas canvas, SKRect graphBounds)
    {
        for (int gridIndex = 1; gridIndex < 4; gridIndex++)
        {
            float fraction = gridIndex / 4.0f;
            float gridX = graphBounds.Left + fraction * graphBounds.Width;
            float gridY = graphBounds.Top + fraction * graphBounds.Height;
            canvas.DrawLine(gridX, graphBounds.Top, gridX, graphBounds.Bottom, GridPaint);
            canvas.DrawLine(graphBounds.Left, gridY, graphBounds.Right, gridY, GridPaint);
        }
    }

    private static SKImage CreateBorderImage(
        int size,
        float borderWidth,
        float cornerRadius)
    {
        int supersampledSize = checked(size * BorderSupersamplingScale);
        SKImageInfo imageInfo = new(
            supersampledSize,
            supersampledSize,
            SKColorType.Bgra8888,
            SKAlphaType.Premul);
        using SKBitmap bitmap = new(imageInfo);
        using (SKCanvas borderCanvas = new(bitmap))
        {
            borderCanvas.Clear(SKColors.Transparent);
            borderCanvas.Scale(BorderSupersamplingScale);
            float renderedIconScaleX = RenderedIconScale * RenderedIconWidthScale;
            float renderedIconInsetX = size * (1.0f - renderedIconScaleX) / 2.0f;
            float renderedIconInsetY = size * (1.0f - RenderedIconScale) / 2.0f
                                       + RenderedIconVerticalOffset;
            borderCanvas.Translate(renderedIconInsetX, renderedIconInsetY);
            borderCanvas.Scale(renderedIconScaleX, RenderedIconScale);

            SKRect outerBounds = new(left: 0, top: 0, right: size, bottom: size);
            // Counter the horizontal icon scaling so every border edge has equal device thickness
            float borderWidthX = borderWidth / RenderedIconWidthScale;
            float borderWidthY = borderWidth;
            SKRect innerBounds = new(
                borderWidthX,
                borderWidthY,
                size - borderWidthX,
                size - borderWidthY);
            float innerCornerRadiusX = Math.Max(val1: 0, cornerRadius - borderWidthX);
            float innerCornerRadiusY = Math.Max(val1: 0, cornerRadius - borderWidthY);
            using SKPathBuilder borderBuilder = new() { FillType = SKPathFillType.EvenOdd };
            borderBuilder.AddRoundRect(outerBounds, cornerRadius, cornerRadius);
            borderBuilder.AddRoundRect(innerBounds, innerCornerRadiusX, innerCornerRadiusY);
            using SKPath borderPath = borderBuilder.Detach();
            borderCanvas.DrawPath(borderPath, TopAndLeftBorderPaint);

            // Keep the right and bottom edges plus their adjoining corner arcs
            using SKPathBuilder visibleBorderBuilder = new();
            visibleBorderBuilder.AddRect(new SKRect(
                left: size - cornerRadius,
                top: 0,
                right: size,
                bottom: size));
            visibleBorderBuilder.AddRect(new SKRect(
                left: 0,
                top: size - cornerRadius,
                right: size,
                bottom: size));
            using SKPath visibleBorderPath = visibleBorderBuilder.Detach();
            borderCanvas.Save();
            borderCanvas.ClipPath(
                visibleBorderPath,
                SKClipOperation.Intersect,
                antialias: false);
            borderCanvas.DrawPaint(RightAndBottomBorderPaint);
            borderCanvas.Restore();

            DrawBorderCornerBlend(
                borderCanvas,
                new SKRect(size - cornerRadius, 0, size, cornerRadius),
                new SKPoint(size - cornerRadius, cornerRadius),
                startAngle: 270,
                endAngle: 360,
                TopRightCornerColors);
            DrawBorderCornerBlend(
                borderCanvas,
                new SKRect(0, size - cornerRadius, cornerRadius, size),
                new SKPoint(cornerRadius, size - cornerRadius),
                startAngle: 90,
                endAngle: 180,
                BottomLeftCornerColors);
        }

        return SKImage.FromBitmap(bitmap);
    }

    /// <summary>Blends border colors around a corner without changing the border's alpha coverage.</summary>
    private static void DrawBorderCornerBlend(
        SKCanvas canvas,
        SKRect cornerBounds,
        SKPoint cornerCenter,
        float startAngle,
        float endAngle,
        SKColor[] colors)
    {
        canvas.Save();
        canvas.ClipRect(cornerBounds, SKClipOperation.Intersect, antialias: false);
        using SKShader cornerShader = SKShader.CreateSweepGradient(
            cornerCenter,
            colors,
            SKShaderTileMode.Clamp,
            startAngle,
            endAngle);
        using SKPaint cornerPaint = new()
        {
            BlendMode = SKBlendMode.SrcATop,
            IsAntialias = true,
            IsDither = true,
            Shader = cornerShader,
            Style = SKPaintStyle.Fill
        };
        canvas.DrawPaint(cornerPaint);
        canvas.Restore();
    }

    private static SKColor CreateUnderfillColor(SKColor color) =>
        new(
            Darken(color.Red),
            Darken(color.Green),
            Darken(color.Blue),
            GraphUnderfillAlpha);

    private static byte Darken(byte component) =>
        (byte)Math.Max(val1: 0, component - GraphUnderfillDarkenAmount);

    /// <summary>The height of a percentage measured up from the bottom edge, or down from the top edge.</summary>
    private static float ValueToY(SKRect graphBounds, double percent, bool fromTop)
    {
        float extent = (float)(NormalizePercent(percent) / 100.0) * graphBounds.Height;
        return fromTop ? graphBounds.Top + extent : graphBounds.Bottom - extent;
    }

    private static double NormalizePercent(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, min: 0, max: 100) : 0;

    // Nothing to release: each render owns its bitmap and paths, the shared paints and size layers live as long as the
    // process, the recolored paints as long as their render thread, and the history is managed memory
    public void Dispose()
    {
    }

    /// <summary>One tray sample and the Performance snapshot that was the latest when it was taken.</summary>
    private readonly record struct HistoryEntry(
        long Timestamp,
        SystemPerformanceSample Sample,
        PerformanceSnapshot Performance);

    /// <summary>Where the samples sit across the graph, shared by every series of one render.</summary>
    private readonly ref struct TraceLayout
    {
        /// <summary>Each sample's horizontal position, 0 at the left edge and 1 at the right; empty in a level graph.</summary>
        public readonly ReadOnlySpan<double> Positions;

        private readonly double[] _timeFractions;
        private readonly double _gapFraction;
        private readonly double _firstValueFraction;

        public TraceLayout(
            ReadOnlySpan<double> positions,
            double[] timeFractions,
            double gapFraction,
            double firstValueFraction)
        {
            Positions = positions;
            _timeFractions = timeFractions;
            _gapFraction = gapFraction;
            _firstValueFraction = firstValueFraction;
        }

        /// <summary>Whether every series is a flat line at its newest value: the Current style, or a single sample.</summary>
        public bool IsLevel => Positions.IsEmpty;

        /// <summary>Whether a line may join a sample to the one before it, rather than leave a gap.</summary>
        public bool IsJoined(int sampleIndex) =>
            _timeFractions[sampleIndex] - _timeFractions[sampleIndex - 1] <= _gapFraction;

        /// <summary>
        /// A series' value at a sample; a first sample from before the window is cut to the window start along the line
        /// to the next one.
        /// </summary>
        public double ValueAt(double[] values, int sampleIndex) =>
            sampleIndex == 0 && !double.IsNaN(_firstValueFraction)
                ? values[0] + (values[1] - values[0]) * _firstValueFraction
                : values[sampleIndex];
    }

    /// <summary>The layer runs of one render: where each run's columns lie and the order it draws the series in.</summary>
    private readonly ref struct LayerRuns
    {
        /// <summary>The column each run ends before.</summary>
        public readonly ReadOnlySpan<int> Ends;

        private readonly SKRect _graphBounds;
        private readonly int _columnCount;
        private readonly ReadOnlySpan<int> _orders;
        private readonly int _seriesCount;

        public LayerRuns(
            SKRect graphBounds,
            int columnCount,
            ReadOnlySpan<int> ends,
            ReadOnlySpan<int> orders,
            int seriesCount)
        {
            Ends = ends;
            _graphBounds = graphBounds;
            _columnCount = columnCount;
            _orders = orders;
            _seriesCount = seriesCount;
        }

        public ReadOnlySpan<int> GetOrder(int run) => _orders.Slice(run * _seriesCount, _seriesCount);

        /// <summary>
        /// The run's clip: its columns, with the outer runs reaching past the graph's edges. Neighboring runs share one
        /// edge coordinate, so the pixel-snapped clips tile the graph without a gap or an overlap.
        /// </summary>
        public SKRect GetBounds(int run)
        {
            float columnWidth = _graphBounds.Width / _columnCount;
            float left = run == 0
                ? _graphBounds.Left - GraphLineThickness
                : _graphBounds.Left + Ends[run - 1] * columnWidth;
            float right = run == Ends.Length - 1
                ? _graphBounds.Right + GraphLineThickness
                : _graphBounds.Left + Ends[run] * columnWidth;
            return new SKRect(
                left,
                _graphBounds.Top - GraphLineThickness,
                right,
                _graphBounds.Bottom + GraphLineThickness);
        }
    }

    private readonly record struct SeriesPaths(SKPath Fill, SKPath Line, SKPath? Secondary) : IDisposable
    {
        // A render that failed while building paths leaves its later entries empty
        public void Dispose()
        {
            Fill?.Dispose();
            Line?.Dispose();
            Secondary?.Dispose();
        }
    }

    private sealed record SizeLayers(SKPath GraphClipPath, SKImage BorderImage);
}
