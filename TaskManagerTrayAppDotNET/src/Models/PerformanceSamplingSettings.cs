using System.Diagnostics;

namespace TaskManagerTrayAppDotNET.Models;

/// <summary>Defines normalized Performance sampling and history-retention bounds.</summary>
/// <remarks>
/// Every history and the snapshot ring preallocate their full capacity, so the bounds keep the worst case small:
/// the 250 ms floor at the 60 minute maximum is 14,402 samples, and <see cref="MaximumHistorySampleCount"/> caps any
/// combination. Stored settings below the floor load as the floor.
/// </remarks>
internal static class PerformanceSamplingSettings
{
    public const int DefaultHistoryLengthMinutes = 1;
    public const int MinimumHistoryLengthMinutes = 1;
    public const int MaximumHistoryLengthMinutes = 60;
    public const int DefaultSampleIntervalMilliseconds = 1_000;
    public const int MinimumSampleIntervalMilliseconds = 250;
    public const int MaximumSampleIntervalMilliseconds = 60_000;

    /// <summary>The most samples one history may hold, whatever the length and interval.</summary>
    public const int MaximumHistorySampleCount = 36_000;

    /// <summary>The shortest stretch without samples that a graph draws as a gap instead of a joining line.</summary>
    public const int MinimumGraphGapMilliseconds = 5_000;

    private const int MillisecondsPerMinute = 60_000;

    /// <summary>Clamps a requested history length to the supported minute range.</summary>
    public static int NormalizeHistoryLengthMinutes(int value) =>
        Math.Clamp(value, MinimumHistoryLengthMinutes, MaximumHistoryLengthMinutes);

    /// <summary>Clamps a requested sampling interval to the supported millisecond range.</summary>
    public static int NormalizeSampleIntervalMilliseconds(int value) =>
        Math.Clamp(value, MinimumSampleIntervalMilliseconds, MaximumSampleIntervalMilliseconds);

    /// <summary>
    /// Calculates how far apart two samples may be and still be joined by a line; farther apart, the graph shows a gap.
    /// It is <see cref="MinimumGraphGapMilliseconds"/>, or two sample intervals when that is longer, so slow sampling
    /// still draws a continuous trace.
    /// </summary>
    public static long CalculateGraphGapThresholdTicks(int sampleIntervalMilliseconds)
    {
        long thresholdMilliseconds = Math.Max(
            MinimumGraphGapMilliseconds,
            2L * NormalizeSampleIntervalMilliseconds(sampleIntervalMilliseconds));
        return Stopwatch.Frequency * thresholdMilliseconds / 1_000;
    }

    /// <summary>
    /// Calculates the bounded number of samples retained by one history: one per interval across the window, one from
    /// before the window so the trace reaches the graph's left edge, and one for samples arriving slightly early.
    /// </summary>
    public static int CalculateMaximumHistoryCount(
        int historyLengthMinutes,
        int sampleIntervalMilliseconds)
    {
        int normalizedHistoryLength = NormalizeHistoryLengthMinutes(historyLengthMinutes);
        int normalizedSampleInterval = NormalizeSampleIntervalMilliseconds(
            sampleIntervalMilliseconds);
        int maximumHistoryCount = normalizedHistoryLength
                                  * MillisecondsPerMinute
                                  / normalizedSampleInterval
                                  + 2;
        return Math.Clamp(maximumHistoryCount, min: 1, MaximumHistorySampleCount);
    }
}
