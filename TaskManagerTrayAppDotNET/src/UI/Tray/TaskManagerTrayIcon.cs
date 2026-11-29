using System.Diagnostics;
using SkiaSharp;
using TaskManagerTrayAppDotNET.Services;

namespace TaskManagerTrayAppDotNET.UI.Tray;

/// <param name="TimeFractions">
/// Each value's place in the graph window, 0 at its start and 1 at the newest sample; the sample kept from before the
/// window is negative.
/// </param>
/// <param name="GapFraction">The largest time-fraction step still joined by a line; a longer one shows a gap.</param>
internal sealed record TaskManagerTrayIconRenderInput(
    TrayGraphStyle Style,
    TrayGraphDataSource DataSource,
    double[] Values,
    double[] TimeFractions,
    double GapFraction,
    double[]? CPUHighestCoreValues = null);

internal sealed class TaskManagerTrayIcon : ITrayIconRenderer<TaskManagerTrayIconRenderInput>
{
    /// <summary>The span the tray graph shows; samples older than this expire.</summary>
    public const int HistorySeconds = 15;

    /// <summary>Room for one sample a second across the window, the edge sample, and early refreshes.</summary>
    public const int HistoryCapacity = 32;

    public static readonly long HistoryWindowTicks = Stopwatch.Frequency * HistorySeconds;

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
    private const float GraphUnderfillOpacity = 1f;
    private const int GraphUnderfillDarkenAmount = 20;
    private const float GridLineThickness = 0.75f;
    private const float GridOpacity = 92.0f / byte.MaxValue;

    private static readonly SKColor BackgroundColor = new(red: 28, green: 28, blue: 28, alpha: 255);
    private static readonly SKColor CPUGraphLineColor = new(red: 87, green: 192, blue: 255, alpha: 220);
    private static readonly SKColor CPUHighestCoreGraphLineColor = new(red: 87, green: 192, blue: 255, alpha: 200);

    private static readonly SKColor GridColor = new(red: 177, green: 180, blue: 178,
        (byte)Math.Round(byte.MaxValue * GridOpacity));

    private static readonly SKColor TopAndLeftBorderColor = new(red: 100, green: 100, blue: 100);
    private static readonly SKColor RightAndBottomBorderColor = new(red: 185, green: 185, blue: 185);

    private readonly TimedSystemPerformanceSample[] _history = new TimedSystemPerformanceSample[HistoryCapacity];
    private int _historyStart;
    private int _historyCount;

    public TrayGraphStyle Style { get; set; }
    public TrayGraphDataSource DataSource { get; set; }
    public bool ShowCPUHighestCoreTrace { get; set; }

    /// <summary>
    /// Adds one sample and expires those older than <see cref="HistorySeconds"/>, keeping the newest one from before
    /// the window so the trace reaches the graph's left edge. A sample no newer than the latest is ignored.
    /// </summary>
    public void AddSample(long timestamp, SystemPerformanceSample sample)
    {
        if (_historyCount > 0 && timestamp <= _history[PhysicalIndex(_historyCount - 1)].Timestamp) return;

        if (_historyCount == _history.Length)
        {
            _historyStart = (_historyStart + 1) % _history.Length;
            _historyCount--;
        }

        _history[PhysicalIndex(_historyCount)] = new TimedSystemPerformanceSample(timestamp, sample);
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

    /// <summary>Returns the retained samples, oldest first.</summary>
    public TimedSystemPerformanceSample[] GetSamples()
    {
        TimedSystemPerformanceSample[] samples = new TimedSystemPerformanceSample[_historyCount];
        for (int sampleIndex = 0; sampleIndex < _historyCount; sampleIndex++)
            samples[sampleIndex] = _history[PhysicalIndex(sampleIndex)];
        return samples;
    }

    /// <summary>Creates the render input of the current settings and history; every sample changes it.</summary>
    public TaskManagerTrayIconRenderInput CreateRenderInput() =>
        CreateRenderInput(Style, DataSource, ShowCPUHighestCoreTrace);

    /// <summary>Creates an immutable background-render input from the selected metric.</summary>
    public TaskManagerTrayIconRenderInput CreateRenderInput(
        TrayGraphStyle style,
        TrayGraphDataSource dataSource,
        bool showCPUHighestCoreTrace)
    {
        int valueCount = Math.Max(val1: 1, _historyCount);
        double[] values = new double[valueCount];
        double[] timeFractions = new double[valueCount];
        timeFractions[^1] = 1;
        bool includeCPUHighestCoreValues = showCPUHighestCoreTrace
                                           && style == TrayGraphStyle.Marquee
                                           && dataSource == TrayGraphDataSource.CPUAverage;
        double[]? cpuHighestCoreValues = includeCPUHighestCoreValues
            ? new double[valueCount]
            : null;
        long windowStartTimestamp = _historyCount > 0
            ? _history[PhysicalIndex(_historyCount - 1)].Timestamp - HistoryWindowTicks
            : 0;
        for (int valueIndex = 0; valueIndex < _historyCount; valueIndex++)
        {
            TimedSystemPerformanceSample timedSample = _history[PhysicalIndex(valueIndex)];
            values[valueIndex] = timedSample.Sample.Select(dataSource);
            timeFractions[valueIndex] =
                (timedSample.Timestamp - windowStartTimestamp) / (double)HistoryWindowTicks;
            if (cpuHighestCoreValues != null)
                cpuHighestCoreValues[valueIndex] = timedSample.Sample.CPUHighestCorePercent;
        }

        return new TaskManagerTrayIconRenderInput(
            style,
            dataSource,
            values,
            timeFractions,
            GapThresholdTicks / (double)HistoryWindowTicks,
            cpuHighestCoreValues);
    }

    private int PhysicalIndex(int chronologicalIndex) => (_historyStart + chronologicalIndex) % _history.Length;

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
        using (SKPaint backgroundPaint = new()
        {
            Color = BackgroundColor,
            IsAntialias = true,
            Style = SKPaintStyle.Fill
        })
        {
            canvas.DrawRoundRect(
                surfaceBounds,
                cornerRadius,
                cornerRadius,
                backgroundPaint);
        }

        SKRect graphBounds = new(
            borderWidth,
            borderWidth,
            size - borderWidth,
            size - borderWidth);
        float graphCornerRadius = Math.Max(val1: 0, cornerRadius - borderWidth);

        canvas.Save();
        using SKPathBuilder graphClipBuilder = new();
        graphClipBuilder.AddRoundRect(
            graphBounds,
            graphCornerRadius,
            graphCornerRadius);
        using SKPath graphClipPath = graphClipBuilder.Detach();
        canvas.ClipPath(graphClipPath, SKClipOperation.Intersect, antialias: true);
        DrawGraph(canvas, graphBounds, input);
        canvas.Restore();
        canvas.Restore();
        DrawBorder(canvas, size, borderWidth, cornerRadius);
    }

    private static void DrawGraph(
        SKCanvas canvas,
        SKRect graphBounds,
        TaskManagerTrayIconRenderInput input)
    {
        using SKPathBuilder underfillBuilder = new();
        using SKPathBuilder lineBuilder = new();
        switch (input.Style)
        {
            case TrayGraphStyle.Current:
                BuildCurrentGraphPaths(
                    graphBounds,
                    input.Values,
                    underfillBuilder,
                    lineBuilder);
                break;

            case TrayGraphStyle.Marquee:
            default:
                BuildMarqueeGraphPaths(
                    graphBounds,
                    input.Values,
                    input,
                    underfillBuilder,
                    lineBuilder);
                break;
        }

        using SKPath underfillPath = underfillBuilder.Detach();
        using SKPath linePath = lineBuilder.Detach();

        SKColor lineColor = GetGraphLineColor(input.DataSource);
        using (SKPaint underfillPaint = new()
        {
            Color = CreateUnderfillColor(lineColor),
            IsAntialias = true,
            Style = SKPaintStyle.Fill
        })
        {
            canvas.DrawPath(underfillPath, underfillPaint);
        }

        DrawGrid(canvas, graphBounds);
        DrawCPUHighestCoreMarqueeLine(canvas, graphBounds, input);
        using SKPaint linePaint = CreateGraphLinePaint(lineColor);
        canvas.DrawPath(linePath, linePaint);
    }

    /// <summary>Draws highest-core utilization behind the overall CPU marquee trace.</summary>
    private static void DrawCPUHighestCoreMarqueeLine(
        SKCanvas canvas,
        SKRect graphBounds,
        TaskManagerTrayIconRenderInput input)
    {
        if (input.Style != TrayGraphStyle.Marquee
            || input.CPUHighestCoreValues is not { Length: > 0 } cpuHighestCoreValues)
            return;

        using SKPathBuilder unusedUnderfillBuilder = new();
        using SKPathBuilder lineBuilder = new();
        BuildMarqueeGraphPaths(
            graphBounds,
            cpuHighestCoreValues,
            input,
            unusedUnderfillBuilder,
            lineBuilder);
        using SKPath linePath = lineBuilder.Detach();
        using SKPaint linePaint = CreateGraphLinePaint(CPUHighestCoreGraphLineColor);
        canvas.DrawPath(linePath, linePaint);
    }

    private static void BuildCurrentGraphPaths(
        SKRect graphBounds,
        double[] values,
        SKPathBuilder underfillPath,
        SKPathBuilder linePath)
    {
        double currentPercent = values.Length > 0 ? NormalizePercent(values[^1]) : 0;
        float graphTop = PercentToY(graphBounds, currentPercent);
        underfillPath.MoveTo(graphBounds.Left, graphBounds.Bottom);
        underfillPath.LineTo(graphBounds.Left, graphTop);
        underfillPath.LineTo(graphBounds.Right, graphTop);
        underfillPath.LineTo(graphBounds.Right, graphBounds.Bottom);
        underfillPath.Close();
        linePath.MoveTo(graphBounds.Left, graphTop);
        linePath.LineTo(graphBounds.Right, graphTop);
    }

    /// <summary>
    /// Builds the marquee trace on the time-based window, joining neighbors at most the gap fraction apart and leaving
    /// a gap otherwise. A sample from before the window is cut to the window start along the line to the next one.
    /// </summary>
    private static void BuildMarqueeGraphPaths(
        SKRect graphBounds,
        double[] values,
        TaskManagerTrayIconRenderInput input,
        SKPathBuilder underfillPath,
        SKPathBuilder linePath)
    {
        if (values.Length == 0) return;
        if (values.Length == 1)
        {
            BuildCurrentGraphPaths(graphBounds, values, underfillPath, linePath);
            return;
        }

        double[] timeFractions = input.TimeFractions;
        double[] placedFractions = (double[])timeFractions.Clone();
        double firstValue = values[0];
        if (placedFractions[0] < 0)
        {
            double nextFraction = timeFractions[1];
            double clipFraction = nextFraction > 0 ? -timeFractions[0] / (nextFraction - timeFractions[0]) : 1;
            firstValue = values[0] + (values[1] - values[0]) * clipFraction;
            placedFractions[0] = 0;
        }

        double[] samplePositions = TaskManagerTrayGraphSampler.CreateSamplePositions(placedFractions);
        bool isFigureOpen = false;
        SKPoint previousPoint = MarqueePoint(graphBounds, samplePositions[0], firstValue);
        for (int sampleIndex = 1; sampleIndex < values.Length; sampleIndex++)
        {
            SKPoint currentPoint = MarqueePoint(graphBounds, samplePositions[sampleIndex], values[sampleIndex]);
            if (timeFractions[sampleIndex] - timeFractions[sampleIndex - 1] <= input.GapFraction)
            {
                if (!isFigureOpen)
                {
                    underfillPath.MoveTo(previousPoint.X, graphBounds.Bottom);
                    underfillPath.LineTo(previousPoint);
                    linePath.MoveTo(previousPoint);
                    isFigureOpen = true;
                }

                underfillPath.LineTo(currentPoint);
                linePath.LineTo(currentPoint);
            }
            else if (isFigureOpen)
            {
                underfillPath.LineTo(previousPoint.X, graphBounds.Bottom);
                underfillPath.Close();
                isFigureOpen = false;
            }

            previousPoint = currentPoint;
        }

        if (!isFigureOpen) return;

        underfillPath.LineTo(previousPoint.X, graphBounds.Bottom);
        underfillPath.Close();
    }

    private static SKPoint MarqueePoint(SKRect graphBounds, double samplePosition, double value) =>
        new(graphBounds.Left + (float)samplePosition * graphBounds.Width, PercentToY(graphBounds, value));

    private static void DrawGrid(SKCanvas canvas, SKRect graphBounds)
    {
        using SKPaint gridPaint = new()
        {
            Color = GridColor,
            IsAntialias = true,
            StrokeWidth = GridLineThickness,
            Style = SKPaintStyle.Stroke
        };
        for (int gridIndex = 1; gridIndex < 4; gridIndex++)
        {
            float fraction = gridIndex / 4.0f;
            float gridX = graphBounds.Left + fraction * graphBounds.Width;
            float gridY = graphBounds.Top + fraction * graphBounds.Height;
            canvas.DrawLine(gridX, graphBounds.Top, gridX, graphBounds.Bottom, gridPaint);
            canvas.DrawLine(graphBounds.Left, gridY, graphBounds.Right, gridY, gridPaint);
        }
    }

    private static void DrawBorder(
        SKCanvas canvas,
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
            using (SKPaint topAndLeftBorderPaint = new()
            {
                Color = TopAndLeftBorderColor,
                IsAntialias = true,
                Style = SKPaintStyle.Fill
            })
            {
                borderCanvas.DrawPath(borderPath, topAndLeftBorderPaint);
            }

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
            using SKPaint rightAndBottomBorderPaint = new()
            {
                BlendMode = SKBlendMode.SrcATop,
                Color = RightAndBottomBorderColor,
                IsAntialias = true,
                Style = SKPaintStyle.Fill
            };
            borderCanvas.DrawPaint(rightAndBottomBorderPaint);
            borderCanvas.Restore();

            DrawBorderCornerBlend(
                borderCanvas,
                new SKRect(size - cornerRadius, 0, size, cornerRadius),
                new SKPoint(size - cornerRadius, cornerRadius),
                startAngle: 270,
                endAngle: 360,
                TopAndLeftBorderColor,
                RightAndBottomBorderColor);
            DrawBorderCornerBlend(
                borderCanvas,
                new SKRect(0, size - cornerRadius, cornerRadius, size),
                new SKPoint(cornerRadius, size - cornerRadius),
                startAngle: 90,
                endAngle: 180,
                RightAndBottomBorderColor,
                TopAndLeftBorderColor);
        }

        using SKImage borderImage = SKImage.FromBitmap(bitmap);
        canvas.DrawImage(
            borderImage,
            new SKRect(left: 0, top: 0, right: size, bottom: size),
            new SKSamplingOptions(SKCubicResampler.Mitchell));
    }

    /// <summary>Blends border colors around a corner without changing the border's alpha coverage.</summary>
    private static void DrawBorderCornerBlend(
        SKCanvas canvas,
        SKRect cornerBounds,
        SKPoint cornerCenter,
        float startAngle,
        float endAngle,
        SKColor startColor,
        SKColor endColor)
    {
        canvas.Save();
        canvas.ClipRect(cornerBounds, SKClipOperation.Intersect, antialias: false);
        using SKShader cornerShader = SKShader.CreateSweepGradient(
            cornerCenter,
            [startColor, endColor],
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

    private static SKPaint CreateGraphLinePaint(SKColor lineColor) =>
        new()
        {
            Color = lineColor,
            IsAntialias = true,
            StrokeWidth = GraphLineThickness,
            StrokeCap = SKStrokeCap.Square,
            StrokeJoin = SKStrokeJoin.Round,
            Style = SKPaintStyle.Stroke
        };

    private static SKColor GetGraphLineColor(TrayGraphDataSource dataSource) =>
        dataSource switch
        {
            TrayGraphDataSource.CPUHighestCore => CPUHighestCoreGraphLineColor,
            TrayGraphDataSource.CPUAverage => CPUGraphLineColor,
            _ => CPUGraphLineColor
        };

    private static SKColor CreateUnderfillColor(SKColor lineColor)
    {
        byte alpha = (byte)Math.Round(
            lineColor.Alpha * GraphUnderfillOpacity,
            MidpointRounding.AwayFromZero);
        return new SKColor(
            Darken(lineColor.Red),
            Darken(lineColor.Green),
            Darken(lineColor.Blue),
            alpha);
    }

    private static byte Darken(byte component) =>
        (byte)Math.Max(val1: 0, component - GraphUnderfillDarkenAmount);

    private static float PercentToY(SKRect graphBounds, double percent) =>
        graphBounds.Bottom - (float)(NormalizePercent(percent) / 100.0) * graphBounds.Height;

    private static double NormalizePercent(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, min: 0, max: 100) : 0;

    // Nothing to release: each render owns its bitmap and the history is managed memory
    public void Dispose()
    {
    }
}
