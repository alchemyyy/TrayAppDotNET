using Avalonia;
using Avalonia.Media;

namespace TaskManagerTrayAppDotNET.UI.Performance;

/// <summary>Provides shared color and geometry calculations for Performance graph rendering.</summary>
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

    private static byte Darken(byte component, int amount) =>
        (byte)Math.Max(val1: 0, component - amount);
}
