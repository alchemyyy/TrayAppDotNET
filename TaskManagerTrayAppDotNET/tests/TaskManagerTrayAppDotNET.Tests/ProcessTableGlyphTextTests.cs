using System.Globalization;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.UI.ProcessesPage;
using TrayAppDotNETCommon.Visuals;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

/// <summary>
/// Compares live-cell glyph layout with the one-line trimmed <see cref="TextLayout"/> the Processes table lays static
/// cells out with, under Skia's system fonts and HarfBuzz shaping, so kerning, ellipsis trimming and widths match
/// what the user would otherwise see.
/// </summary>
/// <remarks>
/// The Skia session replaces Avalonia's process-wide services while it runs, so these tests share the non-parallel
/// canvas collection.
/// </remarks>
[Collection(ProcessTableCanvasSemanticGroupTestCollection.CollectionName)]
public sealed class ProcessTableGlyphTextTests
{
    private const string Ellipsis = "\u2026";

    private static readonly Lazy<HeadlessUnitTestSession> SkiaSession =
        new(static () => HeadlessUnitTestSession.StartNew(typeof(SkiaTestAppBuilder), AvaloniaTestIsolationLevel.PerTest));

    private static readonly double[] FontSizes = [AppSettings.GridFontSizeDefault, 9.5, 14.75, 21];

    private static readonly FontWeight[] FontWeights = [FontWeight.Normal, FontWeight.SemiBold];

    private static readonly string[] CultureNames = ["en-US", "de-DE", "fr-FR", "de-CH", "sv-SE", "pt-BR", "hi-IN"];

    [Fact]
    public void ComposedGlyphsMatchTheTrimmedTextLayout() => RunWithSkia(static () =>
    {
        string[] texts = CreateTexts();
        foreach (FontWeight fontWeight in FontWeights)
        {
            Typeface typeface = new(TADNFontResolver.SegoeUIFamilyName, FontStyle.Normal, fontWeight);
            foreach (double fontSize in FontSizes)
            {
                ProcessTableGlyphText glyphText = new(typeface, fontSize);
                // The system font, whose weights are faces such as "Segoe UI Semibold", not a headless stand-in, so
                // the shaping and kerning compared are real
                Assert.StartsWith(TADNFontResolver.SegoeUIFamilyName, glyphText.GlyphTypeface.FamilyName);
                using ProcessTableGlyphCell cell = new();
                double ellipsisWidth = MeasureWidth(Ellipsis, typeface, fontSize);
                foreach (string text in texts)
                {
                    double fullWidth = MeasureWidth(text, typeface, fontSize);
                    double[] maximumWidths =
                    [
                        double.PositiveInfinity, fullWidth, fullWidth - 0.25, fullWidth / 2, ellipsisWidth,
                        ellipsisWidth - 0.01, 1, 0
                    ];
                    foreach (double maximumWidth in maximumWidths)
                        AssertSameLayout(glyphText, cell, text, Math.Max(val1: 0, maximumWidth));
                }
            }
        }
    });

    [Fact]
    public void TextsThatNeedShapingOrTrailingWhiteSpaceAreRefused() => RunWithSkia(static () =>
    {
        ProcessTableGlyphText glyphText = new(
            new Typeface(TADNFontResolver.SegoeUIFamilyName),
            AppSettings.GridFontSizeDefault);
        using ProcessTableGlyphCell cell = new();

        Assert.False(glyphText.TryLayout("12 \u041A\u0411", double.PositiveInfinity, cell, out _));
        Assert.False(glyphText.TryLayout("12 K ", double.PositiveInfinity, cell, out _));
        Assert.False(glyphText.TryLayout("1\u0301", double.PositiveInfinity, cell, out _));
        Assert.Empty(cell);
    });

    private static void AssertSameLayout(
        ProcessTableGlyphText glyphText,
        ProcessTableGlyphCell cell,
        string text,
        double maximumWidth)
    {
        using TextLayout layout = CreateBoundedText(text, glyphText.Typeface, glyphText.FontSize, maximumWidth);
        string context = $"'{text}' in {glyphText.Typeface.Weight} {glyphText.FontSize} within {maximumWidth}";
        List<GlyphInfo> expected = [];
        foreach (TextLine line in layout.TextLines)
        {
            Assert.True(
                line.Start == 0,
                $"{context}: line starts at {line.Start}, width {line.Width}, layout {layout.Width}");
            foreach (TextRun run in line.TextRuns)
            {
                if (run is ShapedTextRun shapedRun) expected.AddRange(shapedRun.GlyphRun.GlyphInfos);
            }
        }

        // A layout without room draws one zero-width space to carry its line metrics; drawing nothing looks the same
        ushort spaceGlyph = glyphText.GlyphTypeface.CharacterToGlyphMap[' '];
        if (expected.TrueForAll(glyph => glyph.GlyphIndex == spaceGlyph && glyph.GlyphAdvance == 0)) expected.Clear();

        Assert.True(glyphText.TryLayout(text, maximumWidth, cell, out double width), context);
        Assert.True(expected.Count == cell.Count, $"{context}: {cell.Count} glyphs, expected {expected.Count}");
        for (int glyphIndex = 0; glyphIndex < expected.Count; glyphIndex++)
        {
            GlyphInfo expectedGlyph = expected[glyphIndex];
            GlyphInfo glyph = cell[glyphIndex];
            Assert.True(
                expectedGlyph.GlyphIndex == glyph.GlyphIndex
                && Math.Abs(expectedGlyph.GlyphAdvance - glyph.GlyphAdvance) < 1e-9
                && expectedGlyph.GlyphOffset == glyph.GlyphOffset,
                $"{context}: glyph {glyphIndex} is {glyph}, expected {expectedGlyph}");
        }

        Assert.True(Math.Abs(layout.Width - width) < 1e-9, $"{context}: width {width}, expected {layout.Width}");
        // A line with nothing to draw has no baseline of its own
        if (expected.Count > 0) Assert.Equal(layout.Baseline, glyphText.Baseline);
    }

    private static double MeasureWidth(string text, Typeface typeface, double fontSize)
    {
        using TextLayout layout = CreateBoundedText(text, typeface, fontSize, double.PositiveInfinity);
        return layout.Width;
    }

    // The bounded one-line layout ProcessTableCanvas.CreateBoundedText builds
    private static TextLayout CreateBoundedText(string text, Typeface typeface, double fontSize, double maximumWidth) =>
        new(
            text,
            typeface,
            fontSize,
            Brushes.White,
            textWrapping: TextWrapping.NoWrap,
            textTrimming: TextTrimming.CharacterEllipsis,
            maxWidth: maximumWidth,
            maxLines: 1);

    /// <summary>Cell texts the live columns write, in the number formats of several cultures, and every pair.</summary>
    private static string[] CreateTexts()
    {
        List<string> texts = ["0", "0 K", "0:00:00", "0 MB/s", "0 Mbps", "12d 3:04:05", "0123456789", "9876543210"];
        foreach (string cultureName in CultureNames)
        {
            CultureInfo culture = CultureInfo.GetCultureInfo(cultureName);
            texts.Add(string.Create(culture, $"{1_234_567:N0} K"));
            texts.Add(string.Create(culture, $"{-98_765:N0} K"));
            texts.Add(string.Create(culture, $"{1_234.5:N1} MB"));
            texts.Add(string.Create(culture, $"{12.3:N1} GB"));
            texts.Add(string.Create(culture, $"{0.3:0.0}%"));
            texts.Add(string.Create(culture, $"{100:0}%"));
            texts.Add(string.Create(culture, $"{12.3:N1} MB/s"));
            texts.Add(string.Create(culture, $"{1_048.6:N1} Mbps"));
            texts.Add(string.Create(culture, $"{9_876_543_210:N0}"));
            texts.Add(string.Create(culture, $"{-42:N0}"));
            texts.Add(string.Create(culture, $"{123}:{4:00}:{56:00}"));
        }

        const string PairCharacters = "0123456789,.:%- KMGB/sbp\u2026";
        foreach (char first in PairCharacters)
        {
            foreach (char second in PairCharacters)
            {
                if (second != ' ') texts.Add(string.Concat(first.ToString(), second.ToString()));
            }
        }

        return [.. texts];
    }

    private static void RunWithSkia(Action test)
    {
        // GlyphRun keeps the first render interface it meets for the process; a headless one keeps the other
        // sessions' glyph runs valid after this session's Skia services come and go
        AvaloniaTestHost.Run(static () =>
        {
            using TextLayout primer = new("0", Typeface.Default, fontSize: 12);
        });
        SkiaSession.Value.Dispatch(test, CancellationToken.None).GetAwaiter().GetResult();
    }

    private sealed class SkiaTestApplication : Application;

    private static class SkiaTestAppBuilder
    {
        // Called through reflection by HeadlessUnitTestSession.StartNew
        public static AppBuilder BuildAvaloniaApp() => AppBuilder
            .Configure<SkiaTestApplication>()
            .UseSkia()
            .UseHarfBuzz()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }
}
