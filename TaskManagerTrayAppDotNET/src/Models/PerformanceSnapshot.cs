namespace TaskManagerTrayAppDotNET.Models;

/// <summary>One immutable, direct-OS snapshot for the Performance page.</summary>
internal sealed record PerformanceSnapshot(
    DateTimeOffset CapturedAt,
    long CapturedTimestamp,
    CPUPerformanceSnapshot CPU,
    MemoryPerformanceSnapshot Memory,
    ReadOnlyMemory<GPUPerformanceSnapshot> GPUs,
    ReadOnlyMemory<NetworkPerformanceSnapshot> Networks,
    ReadOnlyMemory<DiskPerformanceSnapshot> Disks)
{
    /// <summary>
    /// Gets whether this snapshot was restored from the previous session's saved history. It holds only graph
    /// samples, so it never stands in for a live snapshot's names and statistics.
    /// </summary>
    public bool IsRestored { get; init; }

    public static PerformanceSnapshot Empty { get; } = new(
        DateTimeOffset.MinValue,
        CapturedTimestamp: 0,
        CPUPerformanceSnapshot.Empty,
        MemoryPerformanceSnapshot.Empty,
        ReadOnlyMemory<GPUPerformanceSnapshot>.Empty,
        ReadOnlyMemory<NetworkPerformanceSnapshot>.Empty,
        ReadOnlyMemory<DiskPerformanceSnapshot>.Empty);
}

/// <summary>Aggregate and per-logical-processor CPU values measured from Windows kernel counters.</summary>
internal sealed record CPUPerformanceSnapshot(
    string DeviceID,
    PerformanceDeviceKind Kind,
    int SortKey,
    string Name,
    bool HasUtilizationSample,
    double UtilizationPercent,
    double HighestLogicalProcessorPercent,
    ReadOnlyMemory<double> LogicalProcessorUtilizationPercents,
    bool HasFrequencyData,
    ulong CurrentSpeedHertz,
    ulong BaseSpeedHertz,
    ulong PeakAllCoreSpeedHertz,
    int SocketCount,
    int CoreCount,
    int LogicalProcessorCount,
    bool IsVirtualizationFirmwareEnabled,
    ulong L1CacheBytes,
    ulong L2CacheBytes,
    ulong L3CacheBytes,
    bool HasProcessTotals,
    uint ProcessCount,
    uint ThreadCount,
    uint HandleCount,
    TimeSpan Uptime)
{
    public const string StableDeviceID = "cpu";

    /// <summary>Gets exact AMD core-to-CCD membership when the platform exposes it.</summary>
    public CPUCCDTopology CCDTopology { get; init; } = CPUCCDTopology.Empty;

    /// <summary>Gets the core efficiency classes Windows reports for every active physical core.</summary>
    public CPUCoreClassTopology CoreClassTopology { get; init; } = CPUCoreClassTopology.Empty;

    /// <summary>Gets whether <see cref="PowerWatts"/> holds a package power reading for this sample.</summary>
    public bool HasPowerData { get; init; }

    /// <summary>Gets the CPU package power over the last sampling interval, from Windows' energy meters.</summary>
    public double PowerWatts { get; init; }

    /// <summary>
    /// Gets every other channel Windows' energy meters declare (cores, integrated graphics, memory, SoC and any
    /// channel under its own name), in display order. A rail without <see cref="EnergyMeterRailSnapshot.HasPowerData"/>
    /// is declared but not metered, or has no reading in this sample.
    /// </summary>
    public ReadOnlyMemory<EnergyMeterRailSnapshot> PowerRails { get; init; }

    /// <summary>
    /// Gets the clock of the fastest logical processor while busy, from the latest collection in which any logical
    /// processor had enough busy time to measure, or zero before the first one.
    /// </summary>
    public ulong HighestCoreSpeedHertz { get; init; }

    /// <summary>
    /// Gets the highest clock any single logical processor ran at while busy since the app started, or zero before
    /// the first one is measured.
    /// </summary>
    public ulong PeakSingleCoreSpeedHertz { get; init; }

    public static CPUPerformanceSnapshot Empty { get; } = new(
        StableDeviceID,
        PerformanceDeviceKind.CPU,
        SortKey: 0,
        Name: "CPU",
        HasUtilizationSample: false,
        UtilizationPercent: 0,
        HighestLogicalProcessorPercent: 0,
        ReadOnlyMemory<double>.Empty,
        HasFrequencyData: false,
        CurrentSpeedHertz: 0,
        BaseSpeedHertz: 0,
        PeakAllCoreSpeedHertz: 0,
        SocketCount: 0,
        CoreCount: 0,
        LogicalProcessorCount: 0,
        IsVirtualizationFirmwareEnabled: false,
        L1CacheBytes: 0,
        L2CacheBytes: 0,
        L3CacheBytes: 0,
        HasProcessTotals: false,
        ProcessCount: 0,
        ThreadCount: 0,
        HandleCount: 0,
        TimeSpan.Zero);
}

/// <summary>What an energy-meter rail measures; <see cref="Other"/> channels show their own name.</summary>
internal enum EnergyMeterRailKind
{
    Cores,
    Graphics,
    Memory,
    SoC,
    Other
}

/// <summary>One energy-meter rail's power over the last sampling interval.</summary>
internal readonly record struct EnergyMeterRailSnapshot(
    EnergyMeterRailKind Kind,
    string Name,
    bool HasPowerData,
    double PowerWatts);

/// <summary>Physical and committed-memory values measured from kernel memory APIs.</summary>
internal sealed record MemoryPerformanceSnapshot(
    string DeviceID,
    PerformanceDeviceKind Kind,
    int SortKey,
    bool HasMemoryData,
    double UtilizationPercent,
    ulong TotalPhysicalBytes,
    ulong AvailablePhysicalBytes,
    ulong UsedPhysicalBytes,
    ulong InstalledPhysicalBytes,
    ulong CommittedBytes,
    ulong CommitLimitBytes,
    ulong CachedBytes,
    ulong PagedPoolBytes,
    ulong NonPagedPoolBytes,
    ulong HardwareReservedBytes,
    MemoryCompositionSnapshot Composition,
    PhysicalMemoryHardwareSnapshot Hardware)
{
    public const string StableDeviceID = "memory";

    /// <summary>Memory latency and bandwidth the firmware declares in the ACPI HMAT, read once per boot.</summary>
    public MemoryFirmwarePerformance FirmwarePerformance { get; init; } = MemoryFirmwarePerformance.None;

    /// <summary>Every page file's size and use at this sample, in kernel order.</summary>
    public ReadOnlyMemory<PageFileSnapshot> PageFiles { get; init; } = ReadOnlyMemory<PageFileSnapshot>.Empty;

    public static MemoryPerformanceSnapshot Empty { get; } = new(
        StableDeviceID,
        PerformanceDeviceKind.Memory,
        SortKey: 0,
        HasMemoryData: false,
        UtilizationPercent: 0,
        TotalPhysicalBytes: 0,
        AvailablePhysicalBytes: 0,
        UsedPhysicalBytes: 0,
        InstalledPhysicalBytes: 0,
        CommittedBytes: 0,
        CommitLimitBytes: 0,
        CachedBytes: 0,
        PagedPoolBytes: 0,
        NonPagedPoolBytes: 0,
        HardwareReservedBytes: 0,
        MemoryCompositionSnapshot.Empty,
        PhysicalMemoryHardwareSnapshot.Empty);
}

/// <summary>One page file's size and use, in bytes.</summary>
/// <param name="Path">The Win32 path, such as <c>H:\pagefile.sys</c>.</param>
/// <param name="DriveName">The drive letter without a colon, or the whole path when it has none.</param>
/// <param name="PeakInUseBytes">The most this page file held since boot.</param>
internal sealed record PageFileSnapshot(
    string Path,
    string DriveName,
    ulong InUseBytes,
    ulong SizeBytes,
    ulong PeakInUseBytes);

/// <summary>The smallest and largest value of one HMAT metric across initiator and target domains; 0 when absent.</summary>
internal readonly record struct MemoryFirmwareMetricRange(ulong Minimum, ulong Maximum)
{
    public bool HasValue => Maximum > 0;
}

/// <summary>Firmware-declared memory latency in picoseconds and bandwidth in MB/s, from the ACPI HMAT.</summary>
internal sealed record MemoryFirmwarePerformance(
    MemoryFirmwareMetricRange AccessLatencyPicoseconds,
    MemoryFirmwareMetricRange ReadLatencyPicoseconds,
    MemoryFirmwareMetricRange WriteLatencyPicoseconds,
    MemoryFirmwareMetricRange AccessBandwidthMegabytesPerSecond,
    MemoryFirmwareMetricRange ReadBandwidthMegabytesPerSecond,
    MemoryFirmwareMetricRange WriteBandwidthMegabytesPerSecond)
{
    public static MemoryFirmwarePerformance None { get; } = new(
        default,
        default,
        default,
        default,
        default,
        default);

    public bool HasLatency => AccessLatencyPicoseconds.HasValue
                              || ReadLatencyPicoseconds.HasValue
                              || WriteLatencyPicoseconds.HasValue;

    public bool HasBandwidth => AccessBandwidthMegabytesPerSecond.HasValue
                                || ReadBandwidthMegabytesPerSecond.HasValue
                                || WriteBandwidthMegabytesPerSecond.HasValue;
}

/// <summary>Physical-memory list and compression-store values used by the composition bar.</summary>
internal readonly record struct MemoryCompositionSnapshot(
    bool HasCompositionData,
    ulong ModifiedBytes,
    ulong StandbyBytes,
    ulong FreeBytes,
    bool HasCompressionData,
    ulong CompressedBytes,
    ulong EstimatedDataBytes,
    ulong SavedBytes)
{
    public static MemoryCompositionSnapshot Empty { get; } = new(
        HasCompositionData: false,
        ModifiedBytes: 0,
        StandbyBytes: 0,
        FreeBytes: 0,
        HasCompressionData: false,
        CompressedBytes: 0,
        EstimatedDataBytes: 0,
        SavedBytes: 0);
}

/// <summary>Static physical-memory array and module metadata read from CIM/WMI.</summary>
internal readonly record struct PhysicalMemoryHardwareSnapshot(
    ulong SpeedMegatransfersPerSecond,
    int UsedSlotCount,
    int TotalSlotCount,
    string FormFactor,
    ReadOnlyMemory<PhysicalMemoryModuleSnapshot> Modules)
{
    public static PhysicalMemoryHardwareSnapshot Empty { get; } = new(
        SpeedMegatransfersPerSecond: 0,
        UsedSlotCount: 0,
        TotalSlotCount: 0,
        FormFactor: "Unknown",
        ReadOnlyMemory<PhysicalMemoryModuleSnapshot>.Empty);
}

/// <summary>Identity and capacity for one installed physical-memory module.</summary>
internal sealed record PhysicalMemoryModuleSnapshot(
    string BankLabel,
    ulong CapacityBytes,
    string PartNumber,
    string SerialNumber);

/// <summary>One GPU engine's aggregate utilization across all owning processes.</summary>
internal readonly record struct GPUPerformanceEngineSnapshot(
    int EngineIndex,
    string Name,
    double UtilizationPercent);

/// <summary>One directly enumerated GPU adapter and its raw PDH engine data.</summary>
internal sealed record GPUPerformanceSnapshot(
    string DeviceID,
    PerformanceDeviceKind Kind,
    int SortKey,
    string Name,
    ulong AdapterLUID,
    int PhysicalAdapterIndex,
    bool HasUtilizationSample,
    double UtilizationPercent,
    ReadOnlyMemory<GPUPerformanceEngineSnapshot> Engines,
    bool HasDedicatedMemoryData,
    ulong DedicatedMemoryBytes,
    ulong DedicatedMemoryCapacityBytes,
    bool HasSharedMemoryData,
    ulong SharedMemoryBytes,
    ulong SharedMemoryCapacityBytes)
{
    /// <summary>Optional adapter details gathered after the high-frequency PDH sample.</summary>
    public GPUPerformanceDetailsSnapshot? Details { get; init; }
}

/// <summary>One network adapter sampled from cumulative interface byte counters.</summary>
internal sealed record NetworkPerformanceSnapshot(
    string DeviceID,
    PerformanceDeviceKind Kind,
    int SortKey,
    string Name,
    string Description,
    string InterfaceType,
    bool IsOperational,
    bool HasThroughputSample,
    double ReceiveBytesPerSecond,
    double SendBytesPerSecond,
    long LinkSpeedBitsPerSecond,
    long TotalBytesReceived,
    long TotalBytesSent);

/// <summary>One physical disk sampled through its kernel disk-performance counters.</summary>
internal sealed record DiskPerformanceSnapshot(
    string DeviceID,
    PerformanceDeviceKind Kind,
    int SortKey,
    string Name,
    string VolumeNames,
    string DeviceType,
    bool HasPerformanceSample,
    double ActiveTimePercent,
    double ReadBytesPerSecond,
    double WriteBytesPerSecond,
    double AverageResponseTimeMilliseconds,
    uint QueueDepth,
    ulong CapacityBytes,
    ulong FormattedCapacityBytes,
    ulong AvailableBytes)
{
    /// <summary>Optional storage-role and media details gathered after the kernel counter sample.</summary>
    public DiskPerformanceDetailsSnapshot? Details { get; init; }
}
