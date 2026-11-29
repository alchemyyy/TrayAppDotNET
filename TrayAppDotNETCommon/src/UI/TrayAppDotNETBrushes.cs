using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace TrayAppDotNETCommon.UI;

/// <summary>
/// Shared immutable solid color brushes for programmatic UI. A flyout or settings page assigns the same few palette
/// colors to hundreds of properties every time it is built; sharing one immutable brush per color allocates none of
/// them again and leaves the compositor no brush objects to track.
/// </summary>
public static class TrayAppDotNETBrushes
{
    // Palettes and their opacity variants need a few dozen; the bound keeps animated colors from growing the cache
    private const int MaxCachedBrushes = 256;

    private static readonly Dictionary<Color, IImmutableSolidColorBrush> s_brushes = [];
    private static readonly Lock s_gate = new();

    /// <summary>
    /// Returns the shared brush of <paramref name="color"/>, or <see cref="Brushes.Transparent"/> for transparent.
    /// </summary>
    public static IImmutableSolidColorBrush Solid(Color color)
    {
        if (color == Colors.Transparent) return Brushes.Transparent;

        lock (s_gate)
        {
            if (s_brushes.TryGetValue(color, out IImmutableSolidColorBrush? brush)) return brush;

            if (s_brushes.Count >= MaxCachedBrushes) s_brushes.Clear();
            brush = new ImmutableSolidColorBrush(color);
            s_brushes.Add(color, brush);
            return brush;
        }
    }
}
