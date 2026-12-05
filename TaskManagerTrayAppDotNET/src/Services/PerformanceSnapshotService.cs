using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia.Threading;

namespace TaskManagerTrayAppDotNET.Services;

/// <summary>Retains and publishes direct-OS performance snapshots for the application lifetime.</summary>
internal sealed class PerformanceSnapshotService : IDisposable
{
    private const int DiskMetadataRefreshSeconds = 30;

    // Every provider runs on one thread, so a capture this slow visibly freezes all Performance values
    private const int SlowCaptureLogThresholdMilliseconds = 1_000;
    private const int SlowCaptureLogIntervalSeconds = 60;
    private const int MinimumPowerSpanMilliseconds = 5_000;
    private const int SamplingProviderCount = (int)SamplingProvider.Disk + 1;

    private static readonly long DiskMetadataRefreshIntervalTicks =
        checked(Stopwatch.Frequency * DiskMetadataRefreshSeconds);

    private static readonly long SlowCaptureLogThresholdTicks =
        Stopwatch.Frequency * SlowCaptureLogThresholdMilliseconds / 1_000;

    private static readonly long SlowCaptureLogIntervalTicks =
        checked(Stopwatch.Frequency * SlowCaptureLogIntervalSeconds);

    private readonly Lock _lifecycleGate = new();
    private readonly Lock _samplingGate = new();
    private readonly Lock _historyGate = new();
    private readonly AutoResetEvent _refreshWake = new(false);
    private readonly SystemPerformanceSampler _systemSampler = new();
    private readonly SystemPerformanceMetadataReader _metadataReader = new();
    private readonly CPUCCDTopology _cpuCCDTopology = CPUTopologyReader.ReadCCDTopology();
    private readonly CPUCoreClassTopology _cpuCoreClassTopology = CPUTopologyReader.ReadCoreClassTopology();
    private readonly MemoryCompositionSampler _memoryCompositionSampler = new();
    private readonly PhysicalMemoryMetadataReader _physicalMemoryMetadataReader = new();
    private readonly MemoryFirmwarePerformance _memoryFirmwarePerformance = MemoryFirmwarePerformanceReader.Read();
    private readonly PageFileReader _pageFileReader = new();
    private readonly NetworkPerformanceSampler _networkSampler = new();
    private readonly DiskPerformanceSampler _diskSampler = new();
    private readonly GPUPerformanceSampler _gpuSampler = new();
    private readonly GPUPerformanceDetailsReader _gpuDetailsReader = new();
    private readonly EnergyMeterSampler _energyMeterSampler = new();
    private readonly Thread _samplingThread;
    private readonly Action _notifySnapshotUpdated;
    private readonly GPUPerformanceDetailsFactory _createGPUDetails;
    private readonly IRecentProcessTotals? _sharedProcessTotals;
    private readonly long[] _providerElapsedTicks = new long[SamplingProviderCount];
    private PerformanceSnapshot[] _snapshotHistory;
    private DiskDeviceMetadataSnapshot[] _diskMetadata = [];
    private PerformanceSnapshot _latestSnapshot = PerformanceSnapshot.Empty;

    // The current sample's integrated-graphics rail, read with the CPU before the GPUs are sampled
    private EnergyMeterRailSnapshot _graphicsRail;
    private int _historyStartIndex;
    private int _historyCount;
    private int _sampleIntervalMilliseconds;
    private int _includeMemorySerialNumbers;
    private int _processTotalsRequested;
    private int _notificationPending;
    private int _refreshRequested;
    private int _started;
    private int _disposed;
    private int _resourcesDisposed;
    private long _nextDiskMetadataRefreshTimestamp;
    private long _nextSlowCaptureLogTimestamp;
    private ulong _peakAllCoreCPUSpeedHertz;
    private ulong _peakSingleCoreCPUSpeedHertz;
    private bool _systemFailureLogged;
    private bool _metadataFailureLogged;
    private bool _memoryCompositionFailureLogged;
    private bool _physicalMemoryFailureLogged;
    private bool _networkFailureLogged;
    private bool _diskFailureLogged;
    private bool _diskMetadataFailureLogged;
    private bool _gpuFailureLogged;
    private bool _gpuDetailsFailureLogged;
    private bool _gpuDetailsFailed;

    public PerformanceSnapshotService()
        : this(
            PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds,
            PerformanceSamplingSettings.CalculateMaximumHistoryCount(
                PerformanceSamplingSettings.DefaultHistoryLengthMinutes,
                PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds),
            includeMemorySerialNumbers: false)
    {
    }

    /// <param name="sharedProcessTotals">
    /// The process sampler's latest totals; while recent, the Performance page reuses them instead of a second
    /// kernel process snapshot per tick.
    /// </param>
    public PerformanceSnapshotService(
        int sampleIntervalMilliseconds,
        int maximumHistoryCount,
        bool includeMemorySerialNumbers = false,
        IRecentProcessTotals? sharedProcessTotals = null)
    {
        ValidateMaximumHistoryCount(maximumHistoryCount);
        _sampleIntervalMilliseconds =
            PerformanceSamplingSettings.NormalizeSampleIntervalMilliseconds(
                sampleIntervalMilliseconds);
        _includeMemorySerialNumbers = includeMemorySerialNumbers ? 1 : 0;
        _sharedProcessTotals = sharedProcessTotals;
        _snapshotHistory = CreateHistoryBuffer(maximumHistoryCount);
        _notifySnapshotUpdated = NotifySnapshotUpdated;
        _createGPUDetails = CreateGPUDetails;
        _samplingThread = new Thread(SamplingLoop)
        {
            IsBackground = true,
            Name = Constants.ApplicationName + ".PerformanceSampler",
            // Below normal starves whenever normal-priority work saturates every core, which is exactly
            // when the Performance page is watched; one capture costs only a few milliseconds
            Priority = ThreadPriority.Normal
        };
    }

    public event EventHandler<PerformanceSnapshot>? SnapshotUpdated;

    /// <summary>Starts application-lifetime sampling immediately and exactly once.</summary>
    public void Start()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_started != 0) return;

            _started = 1;
            try
            {
                _samplingThread.Start();
            }
            catch
            {
                _started = 0;
                throw;
            }
        }
    }

    /// <summary>Returns the latest immutable snapshot without blocking the sampling worker.</summary>
    public PerformanceSnapshot GetLatestSnapshot() => Volatile.Read(ref _latestSnapshot);

    /// <summary>Returns a stable chronological copy of all retained snapshots.</summary>
    public IReadOnlyList<PerformanceSnapshot> GetSnapshotHistory()
    {
        lock (_historyGate)
        {
            if (_historyCount == 0) return [];

            PerformanceSnapshot[] snapshots = new PerformanceSnapshot[_historyCount];
            for (int historyIndex = 0; historyIndex < _historyCount; historyIndex++)
            {
                int sourceIndex = (_historyStartIndex + historyIndex) % _snapshotHistory.Length;
                snapshots[historyIndex] = _snapshotHistory[sourceIndex];
            }

            return snapshots;
        }
    }

    /// <summary>Returns retained snapshots newer than a monotonic capture timestamp.</summary>
    public IReadOnlyList<PerformanceSnapshot> GetSnapshotHistoryAfter(long capturedTimestamp)
    {
        lock (_historyGate)
        {
            int firstMatchingIndex = 0;
            while (firstMatchingIndex < _historyCount)
            {
                int sourceIndex = (
                    _historyStartIndex
                    + firstMatchingIndex) % _snapshotHistory.Length;
                if (_snapshotHistory[sourceIndex].CapturedTimestamp > capturedTimestamp) break;
                firstMatchingIndex++;
            }

            int matchingCount = _historyCount - firstMatchingIndex;
            if (matchingCount == 0) return [];

            PerformanceSnapshot[] snapshots = new PerformanceSnapshot[matchingCount];
            for (int matchingIndex = 0; matchingIndex < matchingCount; matchingIndex++)
            {
                int sourceIndex = (
                    _historyStartIndex
                    + firstMatchingIndex
                    + matchingIndex) % _snapshotHistory.Length;
                snapshots[matchingIndex] = _snapshotHistory[sourceIndex];
            }

            return snapshots;
        }
    }

    /// <summary>
    /// Seeds the empty archive with snapshots restored from the previous session, keeping the newest that fit. They
    /// are history only: <see cref="GetLatestSnapshot"/> stays unchanged until the first live capture.
    /// </summary>
    public void RestoreSnapshots(IReadOnlyList<PerformanceSnapshot> snapshots)
    {
        lock (_historyGate)
        {
            if (_historyCount != 0) return;

            int skippedCount = Math.Max(val1: 0, snapshots.Count - _snapshotHistory.Length);
            for (int snapshotIndex = skippedCount; snapshotIndex < snapshots.Count; snapshotIndex++)
            {
                int destinationIndex = (_historyStartIndex + _historyCount) % _snapshotHistory.Length;
                _snapshotHistory[destinationIndex] = snapshots[snapshotIndex];
                _historyCount++;
            }
        }
    }

    /// <summary>Applies live sampling and retention settings without discarding retained data.</summary>
    public void UpdateConfiguration(int sampleIntervalMilliseconds, int maximumHistoryCount) =>
        UpdateConfiguration(
            sampleIntervalMilliseconds,
            maximumHistoryCount,
            Volatile.Read(ref _includeMemorySerialNumbers) != 0);

    /// <summary>Applies live sampling, retention, and memory-privacy settings.</summary>
    public void UpdateConfiguration(
        int sampleIntervalMilliseconds,
        int maximumHistoryCount,
        bool includeMemorySerialNumbers)
    {
        ValidateMaximumHistoryCount(maximumHistoryCount);
        int normalizedSampleInterval =
            PerformanceSamplingSettings.NormalizeSampleIntervalMilliseconds(
                sampleIntervalMilliseconds);

        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;

            ResizeHistory(maximumHistoryCount);
            int previousSampleInterval = Interlocked.Exchange(
                ref _sampleIntervalMilliseconds,
                normalizedSampleInterval);
            int serialNumberSetting = includeMemorySerialNumbers ? 1 : 0;
            int previousSerialNumberSetting = Interlocked.Exchange(
                ref _includeMemorySerialNumbers,
                serialNumberSetting);
            if (_started != 0
                && (previousSampleInterval != normalizedSampleInterval
                    || previousSerialNumberSetting != serialNumberSetting))
            {
                Interlocked.Exchange(ref _refreshRequested, value: 1);
                _refreshWake.Set();
            }
        }
    }

    /// <summary>Turns the per-sample process walk behind the CPU process, thread, and handle counts on or off.</summary>
    /// <remarks>
    /// One SystemProcessInformation walk took a median 13 ms with about 960 processes and 18,500 threads, so it
    /// only runs while a page shows the counts. Turning it on wakes the worker so the counts arrive without
    /// waiting for the next interval.
    /// </remarks>
    public void SetProcessTotalsRequested(bool isRequested)
    {
        int requestedValue = isRequested ? 1 : 0;
        if (Interlocked.Exchange(ref _processTotalsRequested, requestedValue) == requestedValue
            || !isRequested)
            return;

        RequestRefresh();
    }

    /// <summary>Wakes the worker for an early refresh without queuing another worker.</summary>
    public void RequestRefresh()
    {
        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _started == 0) return;
            Interlocked.Exchange(ref _refreshRequested, value: 1);
            _refreshWake.Set();
        }
    }

    /// <summary>Captures synchronously for focused service tests without posting a UI callback.</summary>
    internal PerformanceSnapshot SampleNow()
    {
        PerformanceSnapshot snapshot;
        lock (_samplingGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            snapshot = CaptureSnapshot(Stopwatch.GetTimestamp());
            StoreSnapshot(snapshot);
        }

        return snapshot;
    }

    private void SamplingLoop()
    {
        long previousSamplingTimestamp = 0;
        try
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                bool refreshRequested = Interlocked.Exchange(ref _refreshRequested, value: 0) != 0;
                if (!refreshRequested && previousSamplingTimestamp > 0)
                {
                    int sampleIntervalMilliseconds = Volatile.Read(
                        ref _sampleIntervalMilliseconds);
                    int waitMilliseconds = CalculateWaitMilliseconds(
                        previousSamplingTimestamp,
                        sampleIntervalMilliseconds);
                    if (waitMilliseconds > 0)
                    {
                        _refreshWake.WaitOne(waitMilliseconds);
                        continue;
                    }
                }

                try
                {
                    lock (_samplingGate)
                    {
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            long samplingTimestamp = Stopwatch.GetTimestamp();
                            previousSamplingTimestamp = samplingTimestamp;
                            PerformanceSnapshot snapshot = CaptureSnapshot(samplingTimestamp);
                            if (Volatile.Read(ref _disposed) == 0)
                                Publish(snapshot);
                        }
                    }
                }
                catch (Exception exception)
                {
                    TADNLog.Log($"PerformanceSnapshotService.CaptureSnapshot: {exception}");
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _disposed, value: 1);
            SnapshotUpdated = null;
            DisposeSamplingResources();
        }
    }

    private PerformanceSnapshot CaptureSnapshot(long samplingTimestamp)
    {
        long providerStart = Stopwatch.GetTimestamp();
        SystemPerformanceSample systemSample = SampleSystem();
        providerStart = RecordProviderTime(SamplingProvider.System, providerStart);
        SystemPerformanceMetadataSample metadata = SampleMetadata();
        providerStart = RecordProviderTime(SamplingProvider.Metadata, providerStart);
        MemoryCompositionSample memoryComposition = SampleMemoryComposition();
        providerStart = RecordProviderTime(SamplingProvider.MemoryComposition, providerStart);
        PhysicalMemoryHardwareMetadata physicalMemory = SamplePhysicalMemoryMetadata();
        providerStart = RecordProviderTime(SamplingProvider.PhysicalMemory, providerStart);
        CPUPerformanceSnapshot cpu = CreateCPUSnapshot(systemSample, metadata);
        MemoryPerformanceSnapshot memory = CreateMemorySnapshot(
            metadata,
            memoryComposition,
            physicalMemory);
        GPUPerformanceSnapshot[] gpus = SampleGPUs();
        providerStart = RecordProviderTime(SamplingProvider.GPU, providerStart);
        NetworkPerformanceSnapshot[] networks = SampleNetworks();
        providerStart = RecordProviderTime(SamplingProvider.Network, providerStart);
        DiskPerformanceSnapshot[] disks = SampleDisks(samplingTimestamp);
        _ = RecordProviderTime(SamplingProvider.Disk, providerStart);
        LogSlowCapture(samplingTimestamp);
        return new PerformanceSnapshot(
            DateTimeOffset.UtcNow,
            samplingTimestamp,
            cpu,
            memory,
            gpus,
            networks,
            disks);
    }

    private long RecordProviderTime(SamplingProvider provider, long providerStart)
    {
        long providerEnd = Stopwatch.GetTimestamp();
        _providerElapsedTicks[(int)provider] = providerEnd - providerStart;
        return providerEnd;
    }

    /// <summary>Logs a per-provider breakdown, at most once a minute, when one capture blocks the sampler.</summary>
    private void LogSlowCapture(long samplingTimestamp)
    {
        long captureEnd = Stopwatch.GetTimestamp();
        long captureTicks = captureEnd - samplingTimestamp;
        if (captureTicks < SlowCaptureLogThresholdTicks || captureEnd < _nextSlowCaptureLogTimestamp) return;

        _nextSlowCaptureLogTimestamp = captureEnd + SlowCaptureLogIntervalTicks;
        StringBuilder breakdown = new();
        for (int providerIndex = 0; providerIndex < _providerElapsedTicks.Length; providerIndex++)
        {
            if (providerIndex > 0) breakdown.Append(", ");
            breakdown.Append((SamplingProvider)providerIndex)
                .Append(' ')
                .Append(FormatMilliseconds(_providerElapsedTicks[providerIndex]));
        }

        TADNLog.Log(
            $"PerformanceSnapshotService slow capture took {FormatMilliseconds(captureTicks)} ({breakdown})");
    }

    private static string FormatMilliseconds(long elapsedTicks) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{elapsedTicks * 1_000.0 / Stopwatch.Frequency:F0} ms");

    private SystemPerformanceSample SampleSystem()
    {
        try
        {
            SystemPerformanceSample sample = _systemSampler.Sample();
            _systemFailureLogged = false;
            return sample;
        }
        catch (Exception exception) when (IsRecoverableProviderException(exception))
        {
            LogFailureOnce(ref _systemFailureLogged, provider: "system", exception);
            return SystemPerformanceSample.Empty;
        }
    }

    private SystemPerformanceMetadataSample SampleMetadata()
    {
        try
        {
            SystemPerformanceMetadataSample sample = _metadataReader.Sample(
                Volatile.Read(ref _processTotalsRequested) != 0,
                _sharedProcessTotals);
            _metadataFailureLogged = false;
            return sample;
        }
        catch (Exception exception) when (IsRecoverableProviderException(exception))
        {
            LogFailureOnce(ref _metadataFailureLogged, provider: "metadata", exception);
            return default;
        }
    }

    private MemoryCompositionSample SampleMemoryComposition()
    {
        try
        {
            MemoryCompositionSample sample = _memoryCompositionSampler.Sample();
            _memoryCompositionFailureLogged = false;
            return sample;
        }
        catch (Exception exception) when (IsRecoverableProviderException(exception))
        {
            LogFailureOnce(ref _memoryCompositionFailureLogged, provider: "memory composition", exception);
            return default;
        }
    }

    private PhysicalMemoryHardwareMetadata SamplePhysicalMemoryMetadata()
    {
        bool includeSerialNumbers = Volatile.Read(ref _includeMemorySerialNumbers) != 0;
        PhysicalMemoryHardwareMetadata metadata = _physicalMemoryMetadataReader.Get(
            includeSerialNumbers,
            out string? error);
        if (string.IsNullOrWhiteSpace(error))
        {
            _physicalMemoryFailureLogged = false;
            return metadata;
        }

        if (!_physicalMemoryFailureLogged)
        {
            _physicalMemoryFailureLogged = true;
            TADNLog.Log($"PerformanceSnapshotService physical memory provider: {error}");
        }

        return metadata;
    }

    private GPUPerformanceSnapshot[] SampleGPUs()
    {
        try
        {
            _gpuDetailsFailed = false;
            GPUPerformanceSnapshot[] snapshots = _gpuSampler.Sample(_createGPUDetails);
            _gpuFailureLogged = false;
            if (!_gpuDetailsFailed) _gpuDetailsFailureLogged = false;
            return snapshots;
        }
        catch (Exception exception) when (IsRecoverableProviderException(exception))
        {
            LogFailureOnce(ref _gpuFailureLogged, provider: "GPU", exception);
            return [];
        }
    }

    private GPUPerformanceDetailsSnapshot CreateGPUDetails(
        GPUAdapterKey key,
        ulong dedicatedMemoryCapacityBytes,
        ReadOnlySpan<GPUPerformanceEngineSnapshot> engines,
        bool hasUtilizationSample)
    {
        try
        {
            GPUPerformanceDetailsSnapshot details = _gpuDetailsReader.Sample(
                key,
                dedicatedMemoryCapacityBytes,
                engines,
                hasUtilizationSample,
                out string? error);
            if (string.IsNullOrWhiteSpace(error)) return ApplyGraphicsRail(details, _graphicsRail);

            _gpuDetailsFailed = true;
            if (!_gpuDetailsFailureLogged)
            {
                _gpuDetailsFailureLogged = true;
                TADNLog.Log($"PerformanceSnapshotService GPU details provider: {error}");
            }

            return ApplyGraphicsRail(details, _graphicsRail);
        }
        catch (Exception exception) when (IsRecoverableProviderException(exception))
        {
            _gpuDetailsFailed = true;
            LogFailureOnce(ref _gpuDetailsFailureLogged, provider: "GPU details", exception);
            return GPUPerformanceDetailsSnapshot.Empty;
        }
    }

    /// <summary>
    /// Gives an Intel integrated GPU whose driver reports no power the RAPL graphics channel (<c>PP1</c>), which
    /// meters the graphics inside the CPU package. Intel puts its integrated GPU at PCI 00:02.0; a discrete Arc card
    /// sits behind a root port on another bus, so the address alone tells them apart.
    /// </summary>
    internal static GPUPerformanceDetailsSnapshot ApplyGraphicsRail(
        GPUPerformanceDetailsSnapshot details,
        EnergyMeterRailSnapshot graphicsRail)
    {
        GPUAdapterIdentity identity = details.Identity;
        if (details.HasPowerData
            || graphicsRail is not { Kind: EnergyMeterRailKind.Graphics, HasPowerData: true }
            || !identity.HardwareID.HasValue
            || identity.HardwareID.VendorID != GPUVendorFormatting.IntelVendorID
            || identity.Address is not { HasValue: true, Bus: 0, Device: 2, Function: 0 })
            return details;

        return details with { HasPowerWattsData = true, PowerWatts = graphicsRail.PowerWatts };
    }

    private NetworkPerformanceSnapshot[] SampleNetworks()
    {
        try
        {
            NetworkPerformanceSnapshot[] snapshots = _networkSampler.Sample(Stopwatch.GetTimestamp());
            _networkFailureLogged = false;
            return snapshots;
        }
        catch (Exception exception) when (IsRecoverableProviderException(exception))
        {
            LogFailureOnce(ref _networkFailureLogged, provider: "network", exception);
            return [];
        }
    }

    private DiskPerformanceSnapshot[] SampleDisks(long samplingTimestamp)
    {
        DiskDeviceMetadataSnapshot[] metadata = ReadDiskMetadata(samplingTimestamp);
        try
        {
            DiskPerformanceSnapshot[] snapshots = _diskSampler.Sample(metadata);
            _diskFailureLogged = false;
            return snapshots;
        }
        catch (Exception exception) when (IsRecoverableProviderException(exception))
        {
            LogFailureOnce(ref _diskFailureLogged, provider: "disk", exception);
            return [];
        }
    }

    private DiskDeviceMetadataSnapshot[] ReadDiskMetadata(long samplingTimestamp)
    {
        if (samplingTimestamp < _nextDiskMetadataRefreshTimestamp)
            return _diskMetadata;

        _nextDiskMetadataRefreshTimestamp = samplingTimestamp
                                            <= long.MaxValue - DiskMetadataRefreshIntervalTicks
            ? samplingTimestamp + DiskMetadataRefreshIntervalTicks
            : long.MaxValue;
        try
        {
            // A fresh listing, so a disk added since the sampler's last one gets its metadata now
            _diskMetadata = DiskDeviceMetadataReader.Read(_diskSampler.GetPhysicalDiskNumbers(forceRefresh: true));
            _diskMetadataFailureLogged = false;
        }
        catch (Exception exception) when (IsRecoverableProviderException(exception))
        {
            LogFailureOnce(ref _diskMetadataFailureLogged, provider: "disk metadata", exception);
        }

        return _diskMetadata;
    }

    private CPUPerformanceSnapshot CreateCPUSnapshot(
        SystemPerformanceSample systemSample,
        SystemPerformanceMetadataSample metadata)
    {
        int logicalProcessorCount = _systemSampler.LastLogicalProcessorCount;
        if (logicalProcessorCount <= 0)
            logicalProcessorCount = Math.Max(val1: 0, metadata.LogicalProcessorCount);

        double[] logicalProcessorPercents = new double[logicalProcessorCount];
        int copiedProcessorCount = _systemSampler.CopyLastLogicalProcessorPercents(
            logicalProcessorPercents);
        if (copiedProcessorCount != logicalProcessorPercents.Length)
            Array.Resize(ref logicalProcessorPercents, copiedProcessorCount);

        SystemProcessTotals processTotals = metadata.ProcessTotals;
        if (metadata.HasFrequencyData)
        {
            _peakAllCoreCPUSpeedHertz = Math.Max(
                _peakAllCoreCPUSpeedHertz,
                metadata.CurrentSpeedHertz);
        }

        _peakSingleCoreCPUSpeedHertz = Math.Max(
            _peakSingleCoreCPUSpeedHertz,
            metadata.HighestCoreSpeedHertz);

        // A gap of several intervals means sleep or a stalled sampler; averaging over it would understate power
        TimeSpan maximumPowerSpan = TimeSpan.FromMilliseconds(
            Math.Max(4L * Volatile.Read(ref _sampleIntervalMilliseconds), MinimumPowerSpanMilliseconds));
        bool hasPowerData = _energyMeterSampler.TrySample(
            maximumPowerSpan,
            out double powerWatts,
            out ReadOnlyMemory<EnergyMeterRailSnapshot> powerRails);
        _graphicsRail = FindGraphicsRail(powerRails.Span);

        return new CPUPerformanceSnapshot(
            CPUPerformanceSnapshot.StableDeviceID,
            PerformanceDeviceKind.CPU,
            SortKey: 0,
            string.IsNullOrWhiteSpace(metadata.ProcessorName) ? "CPU" : metadata.ProcessorName,
            _systemSampler.LastProcessorSampleAvailable,
            systemSample.CPUAveragePercent,
            systemSample.CPUHighestCorePercent,
            logicalProcessorPercents,
            metadata.HasFrequencyData,
            metadata.CurrentSpeedHertz,
            metadata.BaseSpeedHertz,
            _peakAllCoreCPUSpeedHertz,
            metadata.SocketCount,
            metadata.CoreCount,
            logicalProcessorCount,
            metadata.IsVirtualizationFirmwareEnabled,
            metadata.L1CacheBytes,
            metadata.L2CacheBytes,
            metadata.L3CacheBytes,
            metadata.HasProcessTotals,
            processTotals.ProcessCount,
            processTotals.ThreadCount,
            processTotals.HandleCount,
            metadata.Uptime)
        {
            CCDTopology = _cpuCCDTopology,
            CoreClassTopology = _cpuCoreClassTopology,
            HasPowerData = hasPowerData,
            PowerWatts = powerWatts,
            PowerRails = powerRails,
            HighestCoreSpeedHertz = metadata.HighestCoreSpeedHertz,
            PeakSingleCoreSpeedHertz = _peakSingleCoreCPUSpeedHertz
        };
    }

    private static EnergyMeterRailSnapshot FindGraphicsRail(ReadOnlySpan<EnergyMeterRailSnapshot> rails)
    {
        foreach (EnergyMeterRailSnapshot rail in rails)
        {
            if (rail.Kind == EnergyMeterRailKind.Graphics) return rail;
        }

        return default;
    }

    private MemoryPerformanceSnapshot CreateMemorySnapshot(
        SystemPerformanceMetadataSample metadata,
        MemoryCompositionSample compositionSample,
        PhysicalMemoryHardwareMetadata physicalMemory)
    {
        SystemMemoryStatus memoryStatus = _systemSampler.GetLastMemoryStatus();
        NormalizedMemoryComposition composition = MemoryCompositionSampler.Normalize(
            memoryStatus.TotalPhysicalBytes,
            memoryStatus.AvailablePhysicalBytes,
            compositionSample);
        double utilizationPercent = memoryStatus.TotalPhysicalBytes > 0
            ? composition.InUseBytes / (double)memoryStatus.TotalPhysicalBytes * 100.0
            : 0;
        SystemPerformanceInformation information = metadata.PerformanceInformation;
        ulong cachedBytes = composition.HasCompositionData
            ? composition.CachedBytes
            : metadata.HasPerformanceInformation
                ? information.CachedBytes
                : 0;
        ulong hardwareReservedBytes = metadata.InstalledPhysicalMemoryBytes
                                      >= memoryStatus.TotalPhysicalBytes
            ? metadata.InstalledPhysicalMemoryBytes - memoryStatus.TotalPhysicalBytes
            : 0;
        return new MemoryPerformanceSnapshot(
            MemoryPerformanceSnapshot.StableDeviceID,
            PerformanceDeviceKind.Memory,
            SortKey: 0,
            _systemSampler.LastMemorySampleAvailable,
            utilizationPercent,
            memoryStatus.TotalPhysicalBytes,
            composition.AvailableBytes,
            composition.InUseBytes,
            metadata.InstalledPhysicalMemoryBytes,
            metadata.HasPerformanceInformation ? information.CommittedBytes : 0,
            metadata.HasPerformanceInformation ? information.CommitLimitBytes : 0,
            cachedBytes,
            metadata.HasPerformanceInformation ? information.PagedPoolBytes : 0,
            metadata.HasPerformanceInformation ? information.NonPagedPoolBytes : 0,
            hardwareReservedBytes,
            new MemoryCompositionSnapshot(
                composition.HasCompositionData,
                composition.ModifiedBytes,
                composition.StandbyBytes,
                composition.FreeBytes,
                composition.HasCompressionData,
                composition.CompressedBytes,
                composition.EstimatedDataBytes,
                composition.SavedBytes),
            new PhysicalMemoryHardwareSnapshot(
                physicalMemory.SpeedMegatransfersPerSecond,
                physicalMemory.UsedSlotCount,
                physicalMemory.TotalSlotCount,
                physicalMemory.FormFactor,
                physicalMemory.Modules))
        {
            FirmwarePerformance = _memoryFirmwarePerformance,
            PageFiles = _pageFileReader.Read()
        };
    }

    private void Publish(PerformanceSnapshot snapshot)
    {
        StoreSnapshot(snapshot);
        if (SnapshotUpdated == null) return;
        if (Interlocked.Exchange(ref _notificationPending, value: 1) != 0) return;
        Dispatcher.UIThread.Post(_notifySnapshotUpdated, DispatcherPriority.Background);
    }

    private void NotifySnapshotUpdated()
    {
        Interlocked.Exchange(ref _notificationPending, value: 0);
        if (Volatile.Read(ref _disposed) != 0) return;

        try
        {
            SnapshotUpdated?.Invoke(this, GetLatestSnapshot());
        }
        catch (Exception exception)
        {
            TADNLog.Log($"PerformanceSnapshotService.SnapshotUpdated: {exception}");
        }
    }

    private void StoreSnapshot(PerformanceSnapshot snapshot)
    {
        lock (_historyGate)
        {
            int destinationIndex;
            if (_historyCount < _snapshotHistory.Length)
            {
                destinationIndex = (_historyStartIndex + _historyCount) % _snapshotHistory.Length;
                _historyCount++;
            }
            else
            {
                destinationIndex = _historyStartIndex;
                _historyStartIndex = (_historyStartIndex + 1) % _snapshotHistory.Length;
            }

            _snapshotHistory[destinationIndex] = snapshot;
            Volatile.Write(ref _latestSnapshot, snapshot);
        }
    }

    private void ResizeHistory(int maximumHistoryCount)
    {
        lock (_historyGate)
        {
            if (_snapshotHistory.Length == maximumHistoryCount) return;

            PerformanceSnapshot[] resizedHistory = CreateHistoryBuffer(maximumHistoryCount);
            int retainedCount = Math.Min(_historyCount, maximumHistoryCount);
            int skippedCount = _historyCount - retainedCount;
            for (int historyIndex = 0; historyIndex < retainedCount; historyIndex++)
            {
                int sourceIndex = (
                    _historyStartIndex
                    + skippedCount
                    + historyIndex) % _snapshotHistory.Length;
                resizedHistory[historyIndex] = _snapshotHistory[sourceIndex];
            }

            _snapshotHistory = resizedHistory;
            _historyStartIndex = 0;
            _historyCount = retainedCount;
        }
    }

    private static PerformanceSnapshot[] CreateHistoryBuffer(int maximumHistoryCount)
    {
        PerformanceSnapshot[] history = new PerformanceSnapshot[maximumHistoryCount];
        Array.Fill(history, PerformanceSnapshot.Empty);
        return history;
    }

    private static void ValidateMaximumHistoryCount(int maximumHistoryCount)
    {
        int supportedMaximum = PerformanceSamplingSettings.CalculateMaximumHistoryCount(
            PerformanceSamplingSettings.MaximumHistoryLengthMinutes,
            PerformanceSamplingSettings.MinimumSampleIntervalMilliseconds);
        if (maximumHistoryCount < 1 || maximumHistoryCount > supportedMaximum)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumHistoryCount),
                maximumHistoryCount,
                $"History capacity must be between 1 and {supportedMaximum} snapshots.");
        }
    }

    private static bool IsRecoverableProviderException(Exception exception) =>
        exception is InvalidOperationException
            or IOException
            or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception
            or System.Runtime.InteropServices.ExternalException
            or PlatformNotSupportedException
            or NotSupportedException
            or DllNotFoundException
            or EntryPointNotFoundException
            or BadImageFormatException;

    private static void LogFailureOnce(ref bool failureLogged, string provider, Exception exception)
    {
        if (failureLogged) return;
        failureLogged = true;
        TADNLog.Log($"PerformanceSnapshotService {provider} provider: {exception}");
    }

    private static int CalculateWaitMilliseconds(
        long samplingTimestamp,
        int sampleIntervalMilliseconds)
    {
        if (samplingTimestamp <= 0) return sampleIntervalMilliseconds;

        long elapsedTicks = Stopwatch.GetTimestamp() - samplingTimestamp;
        long intervalTicks = (long)Math.Ceiling(
            Stopwatch.Frequency * sampleIntervalMilliseconds / 1_000.0);
        if (elapsedTicks >= intervalTicks) return 0;

        double remainingMilliseconds = (intervalTicks - elapsedTicks)
                                       * 1_000.0
                                       / Stopwatch.Frequency;
        return Math.Max(val1: 1, (int)Math.Ceiling(remainingMilliseconds));
    }

    public void Dispose()
    {
        bool disposeResourcesSynchronously;
        bool waitForSamplingThread;
        lock (_lifecycleGate)
        {
            if (Interlocked.Exchange(ref _disposed, value: 1) != 0) return;

            SnapshotUpdated = null;
            disposeResourcesSynchronously = _started == 0;
            waitForSamplingThread = !disposeResourcesSynchronously
                                    && Thread.CurrentThread != _samplingThread;
            if (!disposeResourcesSynchronously) _refreshWake.Set();
        }

        // A running worker owns provider cleanup so native handles cannot be freed mid-sample
        if (disposeResourcesSynchronously)
        {
            DisposeSamplingResources();
            return;
        }

        if (waitForSamplingThread && !_samplingThread.Join(TimeSpan.FromSeconds(5)))
            TADNLog.Log("PerformanceSnapshotService worker did not stop within five seconds.");
    }

    private void DisposeSamplingResources()
    {
        if (Interlocked.Exchange(ref _resourcesDisposed, value: 1) != 0) return;

        lock (_samplingGate)
        {
            try
            {
                _energyMeterSampler.Dispose();
            }
            catch (Exception exception)
            {
                TADNLog.Log($"PerformanceSnapshotService energy meter disposal: {exception}");
            }

            try
            {
                _gpuSampler.Dispose();
            }
            catch (Exception exception)
            {
                TADNLog.Log($"PerformanceSnapshotService GPU disposal: {exception}");
            }

            try
            {
                _systemSampler.Dispose();
            }
            catch (Exception exception)
            {
                TADNLog.Log($"PerformanceSnapshotService system disposal: {exception}");
            }

            try
            {
                _memoryCompositionSampler.Dispose();
            }
            catch (Exception exception)
            {
                TADNLog.Log($"PerformanceSnapshotService memory composition disposal: {exception}");
            }

            try
            {
                _metadataReader.Dispose();
            }
            catch (Exception exception)
            {
                TADNLog.Log($"PerformanceSnapshotService metadata disposal: {exception}");
            }

            try
            {
                _refreshWake.Dispose();
            }
            catch (Exception exception)
            {
                TADNLog.Log($"PerformanceSnapshotService wake disposal: {exception}");
            }
        }
    }

    // Capture order of the providers timed for slow-capture diagnostics
    private enum SamplingProvider
    {
        System,
        Metadata,
        MemoryComposition,
        PhysicalMemory,
        GPU,
        Network,
        Disk
    }
}
