using System.Collections;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace TaskManagerTrayAppDotNET.UI.ProcessesPage;

/// <summary>
/// Lays out short one-line texts in one typeface and size from glyphs shaped one character, and one adjacent pair, at
/// a time and then remembered, so a live cell gets the glyphs, advances, kerning and trailing ellipsis a one-line
/// <see cref="TextLayout"/> with <see cref="TextTrimming.CharacterEllipsis"/> gives it without shaping each value.
/// </summary>
/// <remarks>
/// A text is refused, for the caller to lay out as text, when it ends in white space or holds a character outside
/// Latin and common punctuation, one the font has no glyph for, or a pair the font substitutes, merges or positions
/// beyond an advance adjustment of the first glyph.
/// </remarks>
internal sealed class ProcessTableGlyphText
{
    private const char EllipsisCharacter = '\u2026';
    private const int MaximumTextLength = 256;
    private const int InitialLayoutCapacity = 32;

    // The relative epsilon Avalonia's text layout compares widths with
    private const double DoubleEpsilon = 2.2204460492503131e-016;

    private readonly Dictionary<char, GlyphEntry> _glyphs = [];
    private readonly Dictionary<int, double> _pairAdvances = [];
    private readonly char[] _characterText = new char[1];
    private readonly char[] _pairText = new char[2];
    private readonly TextShaperOptions _shaperOptions;
    private GlyphInfo[] _layoutGlyphs = new GlyphInfo[InitialLayoutCapacity];

    public ProcessTableGlyphText(Typeface typeface, double fontSize)
    {
        Typeface = typeface;
        FontSize = fontSize;
        GlyphTypeface = typeface.GlyphTypeface;
        _shaperOptions = new TextShaperOptions(GlyphTypeface, fontSize);
        using TextLayout probe = new(text: "0", typeface, fontSize);
        Baseline = probe.Baseline;
    }

    public Typeface Typeface { get; }

    public double FontSize { get; }

    public GlyphTypeface GlyphTypeface { get; }

    /// <summary>The distance from the top of a one-line layout in this typeface and size to its baseline.</summary>
    public double Baseline { get; }

    /// <summary>
    /// Writes the glyphs <paramref name="text"/> shows within <paramref name="maximumWidth"/> into
    /// <paramref name="cell"/>, ending in an ellipsis when the text does not fit, and returns their total advance.
    /// Returns false and leaves <paramref name="cell"/> unchanged when the text has to be laid out as text.
    /// </summary>
    public bool TryLayout(
        ReadOnlySpan<char> text,
        double maximumWidth,
        ProcessTableGlyphCell cell,
        out double width)
    {
        width = 0;
        int length = text.Length;
        if (length == 0 || length > MaximumTextLength || char.IsWhiteSpace(text[length - 1])) return false;

        // One more slot for the ellipsis
        if (_layoutGlyphs.Length <= length)
            _layoutGlyphs = new GlyphInfo[Math.Max(length + 1, _layoutGlyphs.Length * 2)];

        Span<GlyphInfo> glyphs = _layoutGlyphs;
        double textWidth = 0;
        for (int index = 0; index < length; index++)
        {
            if (!TryGetGlyph(text[index], out GlyphEntry glyph)) return false;

            double advance = glyph.Advance;
            if (index + 1 < length && !TryGetPairAdvance(text[index], text[index + 1], out advance)) return false;

            glyphs[index] = new GlyphInfo(glyph.GlyphIndex, index, advance);
            textWidth += advance;
        }

        // A layout without room lays out an empty line
        if (IsZero(maximumWidth))
        {
            cell.SetGlyphs(ReadOnlySpan<GlyphInfo>.Empty);
            return true;
        }

        if (!GreaterThan(textWidth, maximumWidth))
        {
            cell.SetGlyphs(glyphs[..length]);
            width = textWidth;
            return true;
        }

        // A trailing character ellipsis keeps the leading characters that fit beside it, and drops everything when
        // the ellipsis itself does not fit
        if (!TryGetGlyph(EllipsisCharacter, out GlyphEntry ellipsis)) return false;
        if (maximumWidth < ellipsis.Advance)
        {
            cell.SetGlyphs(ReadOnlySpan<GlyphInfo>.Empty);
            return true;
        }

        double availableWidth = maximumWidth - ellipsis.Advance;
        int keptLength = 0;
        double keptWidth = 0;
        if (availableWidth > 0)
        {
            while (keptLength < length
                   && LessThanOrClose(keptWidth + glyphs[keptLength].GlyphAdvance, availableWidth))
            {
                keptWidth += glyphs[keptLength].GlyphAdvance;
                keptLength++;
            }
        }

        glyphs[keptLength] = new GlyphInfo(ellipsis.GlyphIndex, keptLength, ellipsis.Advance);
        cell.SetGlyphs(glyphs[..(keptLength + 1)]);
        width = keptWidth + ellipsis.Advance;
        return true;
    }

    private bool TryGetGlyph(char character, out GlyphEntry glyph)
    {
        if (!_glyphs.TryGetValue(character, out glyph))
        {
            glyph = IsComposable(character) ? ShapeCharacter(character) : default;
            _glyphs.Add(character, glyph);
        }

        return glyph.GlyphIndex != 0;
    }

    private GlyphEntry ShapeCharacter(char character)
    {
        _characterText[0] = character;
        using ShapedBuffer shaped = TextShaper.Current.ShapeText(_characterText, _shaperOptions);
        if (shaped.Length != 1) return default;

        GlyphInfo info = shaped[0];
        return info.GlyphOffset == default && info.GlyphAdvance >= 0
            ? new GlyphEntry(info.GlyphIndex, info.GlyphAdvance)
            : default;
    }

    /// <summary>Returns the first character's advance when <paramref name="second"/> follows it.</summary>
    private bool TryGetPairAdvance(char first, char second, out double advance)
    {
        int key = (first << 16) | second;
        if (!_pairAdvances.TryGetValue(key, out advance))
        {
            advance = ShapePair(first, second);
            _pairAdvances.Add(key, advance);
        }

        return !double.IsNaN(advance);
    }

    private double ShapePair(char first, char second)
    {
        if (!TryGetGlyph(first, out GlyphEntry firstGlyph) || !TryGetGlyph(second, out GlyphEntry secondGlyph))
            return double.NaN;

        _pairText[0] = first;
        _pairText[1] = second;
        using ShapedBuffer shaped = TextShaper.Current.ShapeText(_pairText, _shaperOptions);
        if (shaped.Length != 2) return double.NaN;

        // Only a pair whose glyphs stay apart, unmoved, with the second one's advance intact composes
        GlyphInfo firstInfo = shaped[0];
        GlyphInfo secondInfo = shaped[1];
        return firstInfo.GlyphIndex == firstGlyph.GlyphIndex
               && secondInfo.GlyphIndex == secondGlyph.GlyphIndex
               && firstInfo.GlyphCluster == 0
               && secondInfo.GlyphCluster == 1
               && firstInfo.GlyphOffset == default
               && secondInfo.GlyphOffset == default
               && secondInfo.GlyphAdvance == secondGlyph.Advance
               && firstInfo.GlyphAdvance >= 0
            ? firstInfo.GlyphAdvance
            : double.NaN;
    }

    /// <summary>
    /// Characters whose glyph and advance do not depend on script shaping: Latin letters, digits, spaces, common
    /// punctuation, currency signs and the minus sign some cultures write negative numbers with.
    /// </summary>
    private static bool IsComposable(char character) => character switch
    {
        >= '\u0020' and <= '\u007E' => true,
        '\u00AD' => false,
        >= '\u00A0' and <= '\u017F' => true,
        >= '\u2000' and <= '\u200A' => true,
        >= '\u2010' and <= '\u2027' => true,
        '\u202F' => true,
        >= '\u2030' and <= '\u205E' => true,
        >= '\u20A0' and <= '\u20C0' => true,
        '\u2212' => true,
        _ => false
    };

    private static bool AreClose(double value1, double value2)
    {
        if (value1 == value2) return true;

        double epsilon = (Math.Abs(value1) + Math.Abs(value2) + 10.0) * DoubleEpsilon;
        double delta = value1 - value2;
        return -epsilon < delta && epsilon > delta;
    }

    private static bool GreaterThan(double value1, double value2) => value1 > value2 && !AreClose(value1, value2);

    private static bool LessThanOrClose(double value1, double value2) => value1 < value2 || AreClose(value1, value2);

    private static bool IsZero(double value) => Math.Abs(value) < 10.0 * DoubleEpsilon;

    private readonly record struct GlyphEntry(ushort GlyphIndex, double Advance);
}

/// <summary>
/// A live cell's glyph run, kept for the cell's lifetime. A new value rewrites the glyphs in place and resets the run,
/// so the next frame builds its platform glyph run from the new glyphs.
/// </summary>
internal sealed class ProcessTableGlyphCell : IReadOnlyList<GlyphInfo>, IDisposable
{
    private GlyphInfo[] _glyphs = [];
    private int _count;
    private GlyphRun? _glyphRun;

    public int Count => _count;

    public GlyphInfo this[int index] =>
        (uint)index < (uint)_count ? _glyphs[index] : throw new ArgumentOutOfRangeException(nameof(index));

    public IEnumerator<GlyphInfo> GetEnumerator()
    {
        for (int index = 0; index < _count; index++)
            yield return _glyphs[index];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Places the glyphs last written with the baseline origin at <paramref name="baselineOrigin"/>.</summary>
    public void Show(GlyphTypeface glyphTypeface, double fontSize, Point baselineOrigin)
    {
        if (_glyphRun != null
            && ReferenceEquals(_glyphRun.GlyphTypeface, glyphTypeface)
            && _glyphRun.FontRenderingEmSize.Equals(fontSize))
        {
            // Each setter releases the run's platform glyphs; a frame still drawing them holds its own reference
            _glyphRun.GlyphInfos = this;
            _glyphRun.BaselineOrigin = baselineOrigin;
            return;
        }

        _glyphRun?.Dispose();
        _glyphRun = new GlyphRun(glyphTypeface, fontSize, ReadOnlyMemory<char>.Empty, this, baselineOrigin);
    }

    public void Draw(DrawingContext context, IBrush brush)
    {
        if (_count > 0 && _glyphRun != null) context.DrawGlyphRun(brush, _glyphRun);
    }

    public void Dispose()
    {
        _glyphRun?.Dispose();
        _glyphRun = null;
    }

    internal void SetGlyphs(ReadOnlySpan<GlyphInfo> glyphs)
    {
        if (_glyphs.Length < glyphs.Length) _glyphs = new GlyphInfo[glyphs.Length];
        glyphs.CopyTo(_glyphs);
        _count = glyphs.Length;
    }
}
