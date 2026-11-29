using Avalonia;
using Avalonia.Media;

namespace TaskManagerTrayAppDotNET.UI.Performance;

/// <summary>Provides shared color and geometry calculations for Performance graph rendering.</summary>
/// <remarks>
/// Neighboring samples are joined by a line only while they are at most the history's gap threshold apart; a longer
/// stretch without samples, such as the app being closed or the sampler stalling, shows as a gap.
/// </remarks>
internal static class PerformanceGraphRendering
{
    /// <summary>Creates a translucent darker shade derived from a graph line color.</summary>
    public static Color CreateUnderfillColor(
        Color lineColor,
        double opacity,
        int darkenAmount)
    {
        double normalizedOpacity = double.IsFinite(opacity)
            ? Math.Clamp(opacity, min: 0, max: 1)
            : 0;
        int normalizedDarkenAmount = Math.Clamp(darkenAmount, min: 0, byte.MaxValue);
        byte alpha = (byte)Math.Round(
            lineColor.A / (double)byte.MaxValue * normalizedOpacity * byte.MaxValue,
            MidpointRounding.AwayFromZero);
        return Color.FromArgb(
            alpha,
            Darken(lineColor.R, normalizedDarkenAmount),
            Darken(lineColor.G, normalizedDarkenAmount),
            Darken(lineColor.B, normalizedDarkenAmount));
    }

    /// <summary>
    /// Moves a trace's oldest point, which may lie before the graph's left edge, onto that edge along the segment to
    /// the next point, so the trace starts at the window start instead of one sample interval inside it.
    /// </summary>
    public static Point ClipToLeftEdge(Point oldest, Point next)
    {
        if (oldest.X >= 0) return oldest;
        if (next.X <= 0) return new Point(x: 0, next.Y);

        double fraction = -oldest.X / (next.X - oldest.X);
        return new Point(x: 0, oldest.Y + (next.Y - oldest.Y) * fraction);
    }

    /// <summary>Reports whether two neighboring samples are close enough in time to be joined by a line.</summary>
    public static bool IsJoined(long previousTimestamp, long currentTimestamp, long gapThresholdTicks) =>
        currentTimestamp - previousTimestamp <= gapThresholdTicks;

    /// <summary>Draws a history trace, leaving a gap wherever neighboring samples are too far apart.</summary>
    public static void DrawTrace<TSamples>(DrawingContext context, Pen pen, TSamples samples)
        where TSamples : struct, IGraphSamples
    {
        int sampleCount = samples.Count;
        if (sampleCount < 2) return;

        Point previousPoint = samples.GetPoint(0);
        long previousTimestamp = samples.GetTimestamp(0);
        for (int sampleIndex = 1; sampleIndex < sampleCount; sampleIndex++)
        {
            Point currentPoint = samples.GetPoint(sampleIndex);
            long currentTimestamp = samples.GetTimestamp(sampleIndex);
            if (IsJoined(previousTimestamp, currentTimestamp, samples.GapThresholdTicks))
                context.DrawLine(pen, ClipToLeftEdge(previousPoint, currentPoint), currentPoint);

            previousPoint = currentPoint;
            previousTimestamp = currentTimestamp;
        }
    }

    /// <summary>Fills the area between each joined run of a history trace and the graph baseline.</summary>
    public static void FillUnderfill<TSamples>(DrawingContext context, IBrush brush, double height, TSamples samples)
        where TSamples : struct, IGraphSamples
    {
        int sampleCount = samples.Count;
        if (sampleCount < 2) return;

        bool hasFigure = false;
        StreamGeometry geometry = new();
        using (StreamGeometryContext geometryContext = geometry.Open())
        {
            bool isFigureOpen = false;
            Point previousPoint = samples.GetPoint(0);
            long previousTimestamp = samples.GetTimestamp(0);
            for (int sampleIndex = 1; sampleIndex < sampleCount; sampleIndex++)
            {
                Point currentPoint = samples.GetPoint(sampleIndex);
                long currentTimestamp = samples.GetTimestamp(sampleIndex);
                if (IsJoined(previousTimestamp, currentTimestamp, samples.GapThresholdTicks))
                {
                    if (!isFigureOpen)
                    {
                        Point startPoint = ClipToLeftEdge(previousPoint, currentPoint);
                        geometryContext.BeginFigure(new Point(startPoint.X, height), isFilled: true);
                        geometryContext.LineTo(startPoint);
                        isFigureOpen = true;
                        hasFigure = true;
                    }

                    geometryContext.LineTo(currentPoint);
                }
                else if (isFigureOpen)
                {
                    geometryContext.LineTo(new Point(previousPoint.X, height));
                    geometryContext.EndFigure(true);
                    isFigureOpen = false;
                }

                previousPoint = currentPoint;
                previousTimestamp = currentTimestamp;
            }

            if (isFigureOpen)
            {
                geometryContext.LineTo(new Point(previousPoint.X, height));
                geometryContext.EndFigure(true);
            }
        }

        if (hasFigure) context.DrawGeometry(brush, pen: null, geometry);
    }

    private static byte Darken(byte component, int amount) =>
        (byte)Math.Max(val1: 0, component - amount);
}

/// <summary>One history's samples, oldest first, as graph points with the timestamps that decide where gaps fall.</summary>
internal interface IGraphSamples
{
    int Count { get; }
    long GapThresholdTicks { get; }
    long GetTimestamp(int sampleIndex);
    Point GetPoint(int sampleIndex);
}
