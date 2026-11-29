using System.Diagnostics;
using SkiaSharp;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.UI.Tray;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

public sealed class TaskManagerTrayIconTests
{
    private const double NoGap = 1;

    [Fact]
    public void HistoryExpiresSamplesOlderThanItsWindowAndKeepsAllDataSources()
    {
        using TaskManagerTrayIcon renderer = new();
        const int totalSampleCount = TaskManagerTrayIcon.HistorySeconds + 5;
        for (int sampleIndex = 0; sampleIndex < totalSampleCount; sampleIndex++)
        {
            renderer.AddSample(
                SecondsToTimestamp(sampleIndex),
                new SystemPerformanceSample(sampleIndex, 50 + sampleIndex, 80 + sampleIndex));
        }

        TaskManagerTrayIconRenderInput averageInput = renderer.CreateRenderInput(
            TrayGraphStyle.Marquee,
            TrayGraphDataSource.CPUAverage,
            showCPUHighestCoreTrace: true);
        TaskManagerTrayIconRenderInput highestCoreInput = renderer.CreateRenderInput(
            TrayGraphStyle.Marquee,
            TrayGraphDataSource.CPUHighestCore,
            showCPUHighestCoreTrace: true);
        TaskManagerTrayIconRenderInput secondaryTraceDisabledInput = renderer.CreateRenderInput(
            TrayGraphStyle.Marquee,
            TrayGraphDataSource.CPUAverage,
            showCPUHighestCoreTrace: false);

        // The newest sample is at 19 s, so the window starts at 4 s
        const int oldestRetained = totalSampleCount - 1 - TaskManagerTrayIcon.HistorySeconds;
        Assert.Equal(TaskManagerTrayIcon.HistorySeconds + 1, averageInput.Values.Length);
        Assert.Equal(expected: 0, averageInput.TimeFractions[0], precision: 9);
        Assert.Equal(expected: 1, averageInput.TimeFractions[^1]);
        Assert.Equal(TrayGraphDataSource.CPUAverage, averageInput.DataSource);
        Assert.Equal(TrayGraphDataSource.CPUHighestCore, highestCoreInput.DataSource);
        Assert.Equal(oldestRetained, averageInput.Values[0]);
        Assert.Equal(totalSampleCount - 1, averageInput.Values[^1]);
        Assert.NotNull(averageInput.CPUHighestCoreValues);
        Assert.Equal(50 + oldestRetained, averageInput.CPUHighestCoreValues[0]);
        Assert.Equal(50 + totalSampleCount - 1, averageInput.CPUHighestCoreValues[^1]);
        Assert.Equal(50 + oldestRetained, highestCoreInput.Values[0]);
        Assert.Equal(50 + totalSampleCount - 1, highestCoreInput.Values[^1]);
        Assert.Null(highestCoreInput.CPUHighestCoreValues);
        Assert.Null(secondaryTraceDisabledInput.CPUHighestCoreValues);
    }

    [Fact]
    public void SamplesAfterALongPauseLeaveAGapInsteadOfAJoiningLine()
    {
        using TaskManagerTrayIcon renderer = new();
        renderer.AddSample(SecondsToTimestamp(0), new SystemPerformanceSample(100, 100, 100));
        renderer.AddSample(SecondsToTimestamp(1), new SystemPerformanceSample(100, 100, 100));
        renderer.AddSample(SecondsToTimestamp(14), new SystemPerformanceSample(100, 100, 100));
        renderer.AddSample(SecondsToTimestamp(15), new SystemPerformanceSample(100, 100, 100));
        TaskManagerTrayIconRenderInput gapped = renderer.CreateRenderInput(
            TrayGraphStyle.Marquee,
            TrayGraphDataSource.CPUAverage,
            showCPUHighestCoreTrace: false);

        Assert.True(gapped.TimeFractions[2] - gapped.TimeFractions[1] > gapped.GapFraction);
        Assert.True(gapped.TimeFractions[1] - gapped.TimeFractions[0] <= gapped.GapFraction);

        // Halfway through the window the quadratic placement puts x at a quarter of the width, inside the gap
        const int iconSize = 64;
        using SKBitmap gappedBitmap = Decode(TaskManagerTrayIcon.RenderPng(iconSize, gapped));
        using SKBitmap joinedBitmap = Decode(TaskManagerTrayIcon.RenderPng(
            iconSize,
            gapped with { GapFraction = NoGap }));
        SKColor gappedPixel = gappedBitmap.GetPixel(iconSize / 4 + 2, iconSize * 3 / 4);
        SKColor joinedPixel = joinedBitmap.GetPixel(iconSize / 4 + 2, iconSize * 3 / 4);
        Assert.True(joinedPixel.Blue > gappedPixel.Blue);
    }

    [Theory]
    [InlineData(TrayGraphStyle.Current)]
    [InlineData(TrayGraphStyle.Marquee)]
    public void RenderedPNGHasRoundedCornersAndUsesTheInterior(TrayGraphStyle style)
    {
        const int iconSize = 16;
        TaskManagerTrayIconRenderInput input = Input(style, TrayGraphDataSource.CPUAverage, [10, 30, 20, 60]);

        byte[] imageBytes = TaskManagerTrayIcon.RenderPng(iconSize, input);
        using SKBitmap bitmap = SKBitmap.Decode(imageBytes)
                                ?? throw new InvalidOperationException("Tray icon PNG could not be decoded.");

        Assert.Equal(iconSize, bitmap.Width);
        Assert.Equal(iconSize, bitmap.Height);
        Assert.True(bitmap.GetPixel(x: 0, y: 0).Alpha < byte.MaxValue);
        Assert.True(bitmap.GetPixel(iconSize - 1, iconSize - 1).Alpha < byte.MaxValue);
        Assert.Equal(byte.MaxValue, bitmap.GetPixel(x: 8, y: 8).Alpha);
        Assert.True(bitmap.GetPixel(x: 6, y: 13).Green > bitmap.GetPixel(x: 6, y: 2).Green);
    }

    [Fact]
    public void CurrentAndMarqueeStylesProduceDifferentGraphs()
    {
        const int iconSize = 32;
        double[] values = [10, 80, 20, 60];

        byte[] currentImageBytes = TaskManagerTrayIcon.RenderPng(
            iconSize,
            Input(TrayGraphStyle.Current, TrayGraphDataSource.CPUAverage, values));
        byte[] marqueeImageBytes = TaskManagerTrayIcon.RenderPng(
            iconSize,
            Input(TrayGraphStyle.Marquee, TrayGraphDataSource.CPUAverage, values));

        Assert.False(currentImageBytes.SequenceEqual(marqueeImageBytes));
    }

    [Fact]
    public void CPUDataSourceSelectsItsGraphLineColor()
    {
        const int iconSize = 32;
        double[] values = [10, 80, 20, 60];

        byte[] cpuImageBytes = TaskManagerTrayIcon.RenderPng(
            iconSize,
            Input(TrayGraphStyle.Marquee, TrayGraphDataSource.CPUAverage, values));
        byte[] highestCoreImageBytes = TaskManagerTrayIcon.RenderPng(
            iconSize,
            Input(TrayGraphStyle.Marquee, TrayGraphDataSource.CPUHighestCore, values));

        Assert.False(cpuImageBytes.SequenceEqual(highestCoreImageBytes));
    }

    [Fact]
    public void CPUAverageMarqueeIncludesHighestCoreTrace()
    {
        const int iconSize = 32;
        double[] averageValues = [10, 20, 15, 25];

        byte[] averageOnlyImageBytes = TaskManagerTrayIcon.RenderPng(
            iconSize,
            Input(TrayGraphStyle.Marquee, TrayGraphDataSource.CPUAverage, averageValues));
        byte[] combinedImageBytes = TaskManagerTrayIcon.RenderPng(
            iconSize,
            Input(TrayGraphStyle.Marquee, TrayGraphDataSource.CPUAverage, averageValues) with
            {
                CPUHighestCoreValues = [50, 70, 60, 80]
            });

        Assert.False(averageOnlyImageBytes.SequenceEqual(combinedImageBytes));
    }

    private static long SecondsToTimestamp(double seconds) =>
        Stopwatch.Frequency * 1_000 + (long)(seconds * Stopwatch.Frequency);

    /// <summary>Spreads the values evenly across the window with no gaps.</summary>
    private static TaskManagerTrayIconRenderInput Input(
        TrayGraphStyle style,
        TrayGraphDataSource dataSource,
        double[] values)
    {
        double[] timeFractions = new double[values.Length];
        for (int valueIndex = 0; valueIndex < values.Length; valueIndex++)
            timeFractions[valueIndex] = values.Length == 1 ? 1 : valueIndex / (double)(values.Length - 1);

        return new TaskManagerTrayIconRenderInput(style, dataSource, values, timeFractions, NoGap);
    }

    private static SKBitmap Decode(byte[] imageBytes) =>
        SKBitmap.Decode(imageBytes) ?? throw new InvalidOperationException("Tray icon PNG could not be decoded.");
}
