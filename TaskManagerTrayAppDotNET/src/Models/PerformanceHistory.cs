using System.Diagnostics;

namespace TaskManagerTrayAppDotNET.Models;

/// <summary>Stores a fixed-duration normalized utilization history without per-sample allocation.</summary>
internal sealed class PerformanceHistory
{
    private const int SecondsPerMinute = 60;

    private readonly PerformanceHistorySample[] _samples;
    private readonly long _windowDurationTicks;
    private readonly long _gapThresholdTicks;
    private int _oldestIndex;
    private long _currentTimestamp;
    private bool _hasCurrentTimestamp;

    public PerformanceHistory()
        : this(
            PerformanceSamplingSettings.DefaultHistoryLengthMinutes,
            PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds)
    {
    }

    public PerformanceHistory(int capacity)
        : this(
            capacity,
            CalculateWindowDurationTicks(
                PerformanceSamplingSettings.DefaultHistoryLengthMinutes),
            PerformanceSamplingSettings.CalculateGraphGapThresholdTicks(
                PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds))
    {
    }

    public PerformanceHistory(int historyLengthMinutes, int sampleIntervalMilliseconds)
        : this(
            PerformanceSamplingSettings.CalculateMaximumHistoryCount(
                historyLengthMinutes,
                sampleIntervalMilliseconds),
            CalculateWindowDurationTicks(
                PerformanceSamplingSettings.NormalizeHistoryLengthMinutes(historyLengthMinutes)),
            PerformanceSamplingSettings.CalculateGraphGapThresholdTicks(sampleIntervalMilliseconds))
    {
    }

    private PerformanceHistory(int capacity, long windowDurationTicks, long gapThresholdTicks)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));

        _samples = new PerformanceHistorySample[capacity];
        _windowDurationTicks = windowDurationTicks;
        _gapThresholdTicks = gapThresholdTicks;
    }

    public int Capacity => _samples.Length;
    public int Count { get; private set; }
    public long CurrentTimestamp => _currentTimestamp;
    public long WindowDurationTicks => _windowDurationTicks;

    /// <summary>Gets the largest spacing between two samples that the graph still joins with a line.</summary>
    public long GapThresholdTicks => _gapThresholdTicks;

    /// <summary>Adds one finite percentage, clamped to the graph's normalized range.</summary>
    public void Add(long timestamp, double value)
    {
        double normalizedValue = double.IsFinite(value)
            ? Math.Clamp(value, min: 0, max: 100)
            : 0;
        AdvanceTo(timestamp);
        if (Count > 0)
        {
            int newestIndex = PhysicalIndex(Count - 1);
            long newestTimestamp = _samples[newestIndex].Timestamp;
            if (timestamp == newestTimestamp)
            {
                _samples[newestIndex] = new PerformanceHistorySample(timestamp, normalizedValue);
                return;
            }
        }

        if (Count == _samples.Length)
        {
            _oldestIndex = (_oldestIndex + 1) % _samples.Length;
            Count--;
        }

        int insertionIndex = PhysicalIndex(Count);
        _samples[insertionIndex] = new PerformanceHistorySample(timestamp, normalizedValue);
        Count++;
    }

    /// <summary>Moves the history window forward even when the current sample is unavailable.</summary>
    public void AdvanceTo(long timestamp)
    {
        if (_hasCurrentTimestamp && timestamp < _currentTimestamp)
            Clear();

        _currentTimestamp = timestamp;
        _hasCurrentTimestamp = true;
        long cutoffTimestamp = timestamp >= _windowDurationTicks
            ? timestamp - _windowDurationTicks
            : long.MinValue;
        // Keep the newest sample from before the window while a newer one follows it, so the graph can draw the trace
        // from the window's start instead of from the first sample inside it
        while (Count > 0
               && _samples[_oldestIndex].Timestamp < cutoffTimestamp
               && (Count == 1 || _samples[PhysicalIndex(1)].Timestamp <= cutoffTimestamp))
        {
            _oldestIndex = (_oldestIndex + 1) % _samples.Length;
            Count--;
        }
    }

    /// <summary>Removes every sample so a future trace starts at the current wall-clock interval.</summary>
    public void Clear()
    {
        Array.Clear(_samples);
        _oldestIndex = 0;
        _currentTimestamp = 0;
        _hasCurrentTimestamp = false;
        Count = 0;
    }

    /// <summary>Gets a sample by chronological index, oldest first.</summary>
    public double GetChronological(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));

        return _samples[PhysicalIndex(index)].Value;
    }

    /// <summary>Gets the monotonic sample timestamp by chronological index.</summary>
    public long GetTimestampChronological(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        return _samples[PhysicalIndex(index)].Timestamp;
    }

    /// <summary>Finds the normalized sample at an exact timestamp.</summary>
    public bool TryGetExact(long timestamp, out double value)
    {
        value = 0;
        int lowerBound = 0;
        int upperBound = Count - 1;
        while (lowerBound <= upperBound)
        {
            int middleIndex = lowerBound + (upperBound - lowerBound) / 2;
            long sampleTimestamp = GetTimestampChronological(middleIndex);
            if (sampleTimestamp == timestamp)
            {
                value = GetChronological(middleIndex);
                return true;
            }

            if (sampleTimestamp < timestamp)
                lowerBound = middleIndex + 1;
            else
                upperBound = middleIndex - 1;
        }

        return false;
    }

    private int PhysicalIndex(int chronologicalIndex) =>
        (_oldestIndex + chronologicalIndex) % _samples.Length;

    private static long CalculateWindowDurationTicks(int historyLengthMinutes) =>
        checked(Stopwatch.Frequency * historyLengthMinutes * SecondsPerMinute);

    private readonly record struct PerformanceHistorySample(long Timestamp, double Value);
}
