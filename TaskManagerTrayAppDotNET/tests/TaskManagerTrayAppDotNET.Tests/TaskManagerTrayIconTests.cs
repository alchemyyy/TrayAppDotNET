using System.Diagnostics;
using SkiaSharp;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.UI.Tray;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

public sealed class TaskManagerTrayIconTests
{
    private const double NoGap = 1;
    private const string GPUDeviceID = "gpu:0";

    private static readonly SKColor Red = new(red: 255, green: 0, blue: 0);
    private static readonly SKColor Green = new(red: 0, green: 255, blue: 0);

    private static readonly TaskManagerTrayGraphDevice CPUDevice = new(
        CPUPerformanceSnapshot.StableDeviceID,
        PerformanceDeviceKind.CPU,
        TaskManagerTrayIcon.DefaultCPUGraphColor);

    private static readonly TaskManagerTrayGraphDevice MemoryDevice = new(
        MemoryPerformanceSnapshot.StableDeviceID,
        PerformanceDeviceKind.Memory,
        Green);

    private static readonly TaskManagerTrayGraphDevice GPUDevice = new(GPUDeviceID, PerformanceDeviceKind.GPU, Red);

    [Fact]
    public void HistoryExpiresSamplesOlderThanItsWindowAndFeedsTheCPUAndMemoryGraphs()
    {
        using TaskManagerTrayIcon renderer = new();
        const int totalSampleCount = TaskManagerTrayIcon.HistorySeconds + 5;
        for (int sampleIndex = 0; sampleIndex < totalSampleCount; sampleIndex++)
        {
            renderer.AddSample(
                SecondsToTimestamp(sampleIndex),
                new SystemPerformanceSample(sampleIndex, 50 + sampleIndex, 80 + sampleIndex),
                PerformanceSnapshot.Empty);
        }

        TaskManagerTrayIconRenderInput input = renderer.CreateRenderInput(
            TrayGraphStyle.Marquee,
            [CPUDevice, MemoryDevice],
            showCPUHighestCoreTrace: true);
        TaskManagerTrayIconRenderInput currentInput = renderer.CreateRenderInput(
            TrayGraphStyle.Current,
            [CPUDevice],
            showCPUHighestCoreTrace: true);
        TaskManagerTrayIconRenderInput traceDisabledInput = renderer.CreateRenderInput(
            TrayGraphStyle.Marquee,
            [CPUDevice],
            showCPUHighestCoreTrace: false);

        // The newest sample is at 19 s, so the window starts at 4 s
        const int oldestRetained = totalSampleCount - 1 - TaskManagerTrayIcon.HistorySeconds;
        Assert.Equal(TaskManagerTrayIcon.HistorySeconds + 1, input.TimeFractions.Length);
        Assert.Equal(expected: 0, input.TimeFractions[0], precision: 9);
        Assert.Equal(expected: 1, input.TimeFractions[^1]);
        TaskManagerTrayGraphSeries cpu = input.Series[0];
        TaskManagerTrayGraphSeries memory = input.Series[1];
        Assert.Equal(oldestRetained, cpu.Values[0]);
        Assert.Equal(totalSampleCount - 1, cpu.Values[^1]);
        Assert.Equal(80 + oldestRetained, memory.Values[0]);
        Assert.Equal(80 + totalSampleCount - 1, memory.Values[^1]);
        Assert.NotNull(cpu.SecondaryValues);
        Assert.Equal(50 + oldestRetained, cpu.SecondaryValues[0]);
        Assert.Equal(50 + totalSampleCount - 1, cpu.SecondaryValues[^1]);
        Assert.Null(memory.SecondaryValues);
        Assert.Null(currentInput.Series[0].SecondaryValues);
        Assert.Null(traceDisabledInput.Series[0].SecondaryValues);
    }

    [Fact]
    public void DeviceGraphsShowTheHeldPerformanceSampleOnlyWhileItIsRecentAndHasTheDevice()
    {
        // At the default 1 s interval a Performance sample older than 5 s would show as a gap on its own graphs
        using TaskManagerTrayIcon renderer = new() { PerformanceSampleIntervalMilliseconds = 1_000 };
        SystemPerformanceSample sample = new(CPUAveragePercent: 5, CPUHighestCorePercent: 6, MemoryPercent: 7);
        renderer.AddSample(SecondsToTimestamp(0), sample, SnapshotWithGPU(SecondsToTimestamp(-0.5), 10));
        renderer.AddSample(SecondsToTimestamp(1), sample, SnapshotWithGPU(SecondsToTimestamp(1), 20));
        renderer.AddSample(
            SecondsToTimestamp(2),
            sample,
            PerformanceSnapshot.Empty with { CapturedTimestamp = SecondsToTimestamp(2) });
        renderer.AddSample(SecondsToTimestamp(9), sample, SnapshotWithGPU(SecondsToTimestamp(3), 30));
        renderer.AddSample(SecondsToTimestamp(10), sample, SnapshotWithGPU(SecondsToTimestamp(6), 40));
        renderer.AddSample(
            SecondsToTimestamp(11),
            sample,
            SnapshotWithGPU(SecondsToTimestamp(11), 50, hasUtilizationSample: false));

        TaskManagerTrayIconRenderInput input = renderer.CreateRenderInput(
            TrayGraphStyle.Marquee,
            [CPUDevice, GPUDevice],
            showCPUHighestCoreTrace: false);

        Assert.Equal([5, 5, 5, 5, 5, 5], input.Series[0].Values);
        Assert.Equal([10, 20, double.NaN, double.NaN, 40, double.NaN], input.Series[1].Values);
    }

    [Fact]
    public void RestoredSamplesHoldTheNewestRestoredSnapshotTakenAtOrBeforeThem()
    {
        using TaskManagerTrayIcon renderer = new();
        TimedSystemPerformanceSample[] traySamples =
        [
            new(SecondsToTimestamp(0), new SystemPerformanceSample(1, 2, 3)),
            new(SecondsToTimestamp(1), new SystemPerformanceSample(4, 5, 6)),
            new(SecondsToTimestamp(2), new SystemPerformanceSample(7, 8, 9))
        ];

        renderer.RestoreSamples(
            traySamples,
            [SnapshotWithGPU(SecondsToTimestamp(0.5), 50), SnapshotWithGPU(SecondsToTimestamp(1), 60)]);

        TaskManagerTrayIconRenderInput input = renderer.CreateRenderInput(
            TrayGraphStyle.Marquee,
            [GPUDevice],
            showCPUHighestCoreTrace: false);
        Assert.Equal([double.NaN, 60, 60], input.Series[0].Values);
        Assert.Equal(traySamples, renderer.GetSamples());
    }

    [Fact]
    public void SamplesAfterALongPauseLeaveAGapInsteadOfAJoiningLine()
    {
        using TaskManagerTrayIcon renderer = new();
        SystemPerformanceSample sample = new(100, 100, 100);
        renderer.AddSample(SecondsToTimestamp(0), sample, PerformanceSnapshot.Empty);
        renderer.AddSample(SecondsToTimestamp(1), sample, PerformanceSnapshot.Empty);
        renderer.AddSample(SecondsToTimestamp(14), sample, PerformanceSnapshot.Empty);
        renderer.AddSample(SecondsToTimestamp(15), sample, PerformanceSnapshot.Empty);
        TaskManagerTrayIconRenderInput gapped = renderer.CreateRenderInput(
            TrayGraphStyle.Marquee,
            [CPUDevice],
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

    [Fact]
    public void SamplesWithoutAValueLeaveAGap()
    {
        // Five even samples sit at 0, 1/16, 1/4, 9/16 and 1 of the width, so a missing middle one empties 1/16 to 9/16
        const int iconSize = 64;
        using SKBitmap gappedBitmap = Decode(TaskManagerTrayIcon.RenderPng(
            iconSize,
            Input(TrayGraphStyle.Marquee, new TaskManagerTrayGraphSeries(Red, [100, 100, double.NaN, 100, 100]))));
        using SKBitmap fullBitmap = Decode(TaskManagerTrayIcon.RenderPng(
            iconSize,
            Input(TrayGraphStyle.Marquee, new TaskManagerTrayGraphSeries(Red, [100, 100, 100, 100, 100]))));

        SKColor gappedPixel = gappedBitmap.GetPixel(iconSize / 4 + 2, iconSize * 3 / 4);
        SKColor fullPixel = fullBitmap.GetPixel(iconSize / 4 + 2, iconSize * 3 / 4);
        Assert.True(fullPixel.Red > gappedPixel.Red + 100);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossingGraphsSwapLayersSoTheShorterOneIsAlwaysInFront(bool reverseSeries)
    {
        // The red graph starts below the green one and ends above it
        TaskManagerTrayGraphSeries rising = new(Red, [20, 20, 90, 90]);
        TaskManagerTrayGraphSeries falling = new(Green, [90, 90, 20, 20]);

        using SKBitmap bitmap = Decode(TaskManagerTrayIcon.RenderPng(
            size: 128,
            Input(TrayGraphStyle.Marquee, reverseSeries ? [falling, rising] : [rising, falling])));

        // Low in the graph both fills overlap, so the color there is the graph in front
        SKColor left = bitmap.GetPixel(x: 24, y: 100);
        SKColor right = bitmap.GetPixel(x: 100, y: 100);
        Assert.True(left.Red > left.Green, $"red is shorter on the left and must be in front there, got {left}");
        Assert.True(right.Green > right.Red, $"green is shorter on the right and must be in front there, got {right}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentStyleDrawsTheShorterLevelInFrontOfTheTallerOne(bool reverseSeries)
    {
        TaskManagerTrayGraphSeries shorter = new(Red, [90, 20]);
        TaskManagerTrayGraphSeries taller = new(Green, [20, 90]);

        using SKBitmap bitmap = Decode(TaskManagerTrayIcon.RenderPng(
            size: 128,
            Input(TrayGraphStyle.Current, reverseSeries ? [taller, shorter] : [shorter, taller])));

        SKColor belowBoth = bitmap.GetPixel(x: 56, y: 100);
        SKColor betweenThem = bitmap.GetPixel(x: 56, y: 75);
        Assert.True(belowBoth.Red > belowBoth.Green, $"the shorter red level must be in front, got {belowBoth}");
        Assert.True(betweenThem.Green > betweenThem.Red, $"the taller green level must show above it, got {betweenThem}");
    }

    [Theory]
    [InlineData(PerformanceDeviceTrayGraphEdge.Bottom)]
    [InlineData(PerformanceDeviceTrayGraphEdge.Top)]
    public void AGraphFillsFromItsOwnEdge(PerformanceDeviceTrayGraphEdge edge)
    {
        using SKBitmap bitmap = Decode(TaskManagerTrayIcon.RenderPng(
            size: 128,
            Input(TrayGraphStyle.Current, new TaskManagerTrayGraphSeries(Red, [30, 30], Edge: edge))));

        // 30% reaches from the top edge down to y = 45, or from the bottom edge up to y = 83
        SKColor nearTop = bitmap.GetPixel(x: 56, y: 30);
        SKColor nearBottom = bitmap.GetPixel(x: 56, y: 100);
        bool fromTop = edge == PerformanceDeviceTrayGraphEdge.Top;
        Assert.Equal(fromTop, nearTop.Red > 150);
        Assert.Equal(!fromTop, nearBottom.Red > 150);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GraphsFromOppositeEdgesPutTheShorterOneInFrontWhereTheyOverlap(bool reverseSeries)
    {
        TaskManagerTrayGraphSeries rising = new(Red, [70, 70]);
        TaskManagerTrayGraphSeries hanging = new(Green, [60, 60], Edge: PerformanceDeviceTrayGraphEdge.Top);

        using SKBitmap bitmap = Decode(TaskManagerTrayIcon.RenderPng(
            size: 128,
            Input(TrayGraphStyle.Current, reverseSeries ? [hanging, rising] : [rising, hanging])));

        // The red fill reaches up to y = 45 and the green one down to y = 74, so both cover y = 58
        SKColor overlap = bitmap.GetPixel(x: 56, y: 58);
        SKColor redOnly = bitmap.GetPixel(x: 56, y: 100);
        SKColor greenOnly = bitmap.GetPixel(x: 56, y: 30);
        Assert.True(overlap.Green > overlap.Red, $"the shorter green graph must be in front, got {overlap}");
        Assert.True(redOnly.Red > redOnly.Green, $"the red graph must show below the overlap, got {redOnly}");
        Assert.True(greenOnly.Green > greenOnly.Red, $"the green graph must show above the overlap, got {greenOnly}");
    }

    [Theory]
    [InlineData(TrayGraphStyle.Current)]
    [InlineData(TrayGraphStyle.Marquee)]
    public void RenderedPNGHasRoundedCornersAndUsesTheInterior(TrayGraphStyle style)
    {
        const int iconSize = 16;
        TaskManagerTrayIconRenderInput input = Input(
            style,
            new TaskManagerTrayGraphSeries(TaskManagerTrayIcon.DefaultCPUGraphColor, [10, 30, 20, 60]));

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
        TaskManagerTrayGraphSeries series = new(TaskManagerTrayIcon.DefaultCPUGraphColor, [10, 80, 20, 60]);

        byte[] currentImageBytes = TaskManagerTrayIcon.RenderPng(iconSize, Input(TrayGraphStyle.Current, series));
        byte[] marqueeImageBytes = TaskManagerTrayIcon.RenderPng(iconSize, Input(TrayGraphStyle.Marquee, series));

        Assert.False(currentImageBytes.SequenceEqual(marqueeImageBytes));
    }

    [Fact]
    public void SecondaryValuesDrawAnExtraTrace()
    {
        const int iconSize = 32;
        double[] averageValues = [10, 20, 15, 25];

        byte[] averageOnlyImageBytes = TaskManagerTrayIcon.RenderPng(
            iconSize,
            Input(
                TrayGraphStyle.Marquee,
                new TaskManagerTrayGraphSeries(TaskManagerTrayIcon.DefaultCPUGraphColor, averageValues)));
        byte[] combinedImageBytes = TaskManagerTrayIcon.RenderPng(
            iconSize,
            Input(
                TrayGraphStyle.Marquee,
                new TaskManagerTrayGraphSeries(
                    TaskManagerTrayIcon.DefaultCPUGraphColor,
                    averageValues,
                    SecondaryValues: [50, 70, 60, 80])));

        Assert.False(averageOnlyImageBytes.SequenceEqual(combinedImageBytes));
    }

    private static long SecondsToTimestamp(double seconds) =>
        Stopwatch.Frequency * 1_000 + (long)(seconds * Stopwatch.Frequency);

    private static PerformanceSnapshot SnapshotWithGPU(
        long capturedTimestamp,
        double utilizationPercent,
        bool hasUtilizationSample = true) =>
        PerformanceSnapshot.Empty with
        {
            CapturedTimestamp = capturedTimestamp,
            GPUs = new[]
            {
                new GPUPerformanceSnapshot(
                    GPUDeviceID,
                    PerformanceDeviceKind.GPU,
                    SortKey: 0,
                    Name: "GPU",
                    AdapterLUID: 0,
                    PhysicalAdapterIndex: 0,
                    hasUtilizationSample,
                    utilizationPercent,
                    ReadOnlyMemory<GPUPerformanceEngineSnapshot>.Empty,
                    HasDedicatedMemoryData: false,
                    DedicatedMemoryBytes: 0,
                    DedicatedMemoryCapacityBytes: 0,
                    HasSharedMemoryData: false,
                    SharedMemoryBytes: 0,
                    SharedMemoryCapacityBytes: 0)
            }
        };

    /// <summary>Spreads the values evenly across the window with no gaps.</summary>
    private static TaskManagerTrayIconRenderInput Input(TrayGraphStyle style, params TaskManagerTrayGraphSeries[] series)
    {
        int valueCount = series[0].Values.Length;
        double[] timeFractions = new double[valueCount];
        for (int valueIndex = 0; valueIndex < valueCount; valueIndex++)
            timeFractions[valueIndex] = valueCount == 1 ? 1 : valueIndex / (double)(valueCount - 1);

        return new TaskManagerTrayIconRenderInput(style, series, timeFractions, NoGap);
    }

    private static SKBitmap Decode(byte[] imageBytes) =>
        SKBitmap.Decode(imageBytes) ?? throw new InvalidOperationException("Tray icon PNG could not be decoded.");
}
