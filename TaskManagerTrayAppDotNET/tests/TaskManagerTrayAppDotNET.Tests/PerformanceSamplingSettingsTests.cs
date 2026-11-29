using System.Diagnostics;
using TaskManagerTrayAppDotNET.Models;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

public sealed class PerformanceSamplingSettingsTests
{
    [Fact]
    public void DefaultsRetainOneMinuteAtOneSecondIntervals()
    {
        Assert.Equal(expected: 1, PerformanceSamplingSettings.DefaultHistoryLengthMinutes);
        Assert.Equal(expected: 1_000, PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds);
        Assert.Equal(
            expected: 62,
            PerformanceSamplingSettings.CalculateMaximumHistoryCount(
                PerformanceSamplingSettings.DefaultHistoryLengthMinutes,
                PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds));
    }

    [Theory]
    [InlineData(int.MinValue, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(30, 30)]
    [InlineData(60, 60)]
    [InlineData(61, 60)]
    [InlineData(int.MaxValue, 60)]
    public void HistoryLengthNormalizationClampsToSupportedMinutes(int value, int expected) =>
        Assert.Equal(expected, PerformanceSamplingSettings.NormalizeHistoryLengthMinutes(value));

    [Theory]
    [InlineData(int.MinValue, 250)]
    [InlineData(0, 250)]
    [InlineData(1, 250)]
    [InlineData(250, 250)]
    [InlineData(1_000, 1_000)]
    [InlineData(60_000, 60_000)]
    [InlineData(60_001, 60_000)]
    [InlineData(int.MaxValue, 60_000)]
    public void SampleIntervalNormalizationClampsToSupportedMilliseconds(
        int value,
        int expected) =>
        Assert.Equal(expected, PerformanceSamplingSettings.NormalizeSampleIntervalMilliseconds(value));

    [Theory]
    [InlineData(1, 1, 242)]
    [InlineData(1, 700, 87)]
    [InlineData(1, 60_000, 3)]
    [InlineData(5, 1_000, 302)]
    [InlineData(60, 1, 14_402)]
    [InlineData(0, int.MaxValue, 3)]
    public void MaximumHistoryCountCoversTheNormalizedWindowPlusTwoEdgeSamples(
        int historyLengthMinutes,
        int sampleIntervalMilliseconds,
        int expected)
    {
        Assert.Equal(
            expected,
            PerformanceSamplingSettings.CalculateMaximumHistoryCount(
                historyLengthMinutes,
                sampleIntervalMilliseconds));
    }

    [Theory]
    [InlineData(250, 5_000)]
    [InlineData(1_000, 5_000)]
    [InlineData(2_500, 5_000)]
    [InlineData(10_000, 20_000)]
    [InlineData(60_000, 120_000)]
    public void GraphGapThresholdIsFiveSecondsOrTwoIntervalsWhenLonger(
        int sampleIntervalMilliseconds,
        int expectedMilliseconds)
    {
        Assert.Equal(
            Stopwatch.Frequency * expectedMilliseconds / 1_000,
            PerformanceSamplingSettings.CalculateGraphGapThresholdTicks(sampleIntervalMilliseconds));
    }

    [Fact]
    public void NoAllowedCombinationExceedsTheSampleCap()
    {
        for (int minutes = PerformanceSamplingSettings.MinimumHistoryLengthMinutes;
             minutes <= PerformanceSamplingSettings.MaximumHistoryLengthMinutes;
             minutes++)
        {
            Assert.InRange(
                PerformanceSamplingSettings.CalculateMaximumHistoryCount(minutes, sampleIntervalMilliseconds: 1),
                low: 1,
                PerformanceSamplingSettings.MaximumHistorySampleCount);
        }
    }
}
