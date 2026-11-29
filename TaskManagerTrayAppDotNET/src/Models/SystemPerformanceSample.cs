namespace TaskManagerTrayAppDotNET.Models;

/// <summary>One normalized system-performance sample used by the tray graph.</summary>
internal readonly record struct SystemPerformanceSample(
    double CPUAveragePercent,
    double CPUHighestCorePercent,
    double MemoryPercent)
{
    public static SystemPerformanceSample Empty { get; } =
        new(CPUAveragePercent: 0, CPUHighestCorePercent: 0, MemoryPercent: 0);

    /// <summary>Returns the percentage selected for the tray graph.</summary>
    public double Select(TrayGraphDataSource dataSource) =>
        dataSource switch
        {
            TrayGraphDataSource.CPUAverage => CPUAveragePercent,
            TrayGraphDataSource.CPUHighestCore => CPUHighestCorePercent,
            TrayGraphDataSource.Memory => MemoryPercent,
            _ => CPUAveragePercent
        };
}

/// <summary>One tray-graph sample and the monotonic <see cref="System.Diagnostics.Stopwatch"/> time it was taken.</summary>
internal readonly record struct TimedSystemPerformanceSample(long Timestamp, SystemPerformanceSample Sample);
