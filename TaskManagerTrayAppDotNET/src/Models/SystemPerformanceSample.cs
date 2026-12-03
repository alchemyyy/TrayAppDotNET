namespace TaskManagerTrayAppDotNET.Models;

/// <summary>One normalized system-performance sample used by the tray graph.</summary>
internal readonly record struct SystemPerformanceSample(
    double CPUAveragePercent,
    double CPUHighestCorePercent,
    double MemoryPercent)
{
    public static SystemPerformanceSample Empty { get; } =
        new(CPUAveragePercent: 0, CPUHighestCorePercent: 0, MemoryPercent: 0);
}

/// <summary>One tray-graph sample and the monotonic <see cref="System.Diagnostics.Stopwatch"/> time it was taken.</summary>
internal readonly record struct TimedSystemPerformanceSample(long Timestamp, SystemPerformanceSample Sample);
