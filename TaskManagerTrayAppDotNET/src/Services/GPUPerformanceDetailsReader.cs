namespace TaskManagerTrayAppDotNET.Services;

/// <summary>Combines cached adapter metadata with current GPU temperature and engine samples.</summary>
internal sealed class GPUPerformanceDetailsReader
{
    private const int MaximumDetailEngineCount = 4;
    private const int MetadataFailureRetrySeconds = 30;
    private const int MetadataRefreshMinutes = 5;
    private const long MillisecondsPerSecond = 1_000;
    private const long SecondsPerMinute = 60;

    private const long MetadataFailureRetryMilliseconds =
        MetadataFailureRetrySeconds * MillisecondsPerSecond;

    private const long MetadataRefreshIntervalMilliseconds =
        MetadataRefreshMinutes * SecondsPerMinute * MillisecondsPerSecond;

    // Video Decode precedes Video Encode because the combined video graph draws decode as its solid trace
    private static readonly string[] PreferredEngineNames =
    [
        "3D",
        "Copy",
        "Video Decode",
        "Video Encode",
        "Compute",
        "Video Processing",
        "Optical Flow"
    ];

    private readonly Dictionary<GPUAdapterKey, CachedGPUAdapterMetadata> _metadata = [];

    /// <summary>Samples optional detail values for one GPU card from its adapter key and live engine values.</summary>
    public GPUPerformanceDetailsSnapshot Sample(
        GPUAdapterKey key,
        ulong dedicatedMemoryCapacityBytes,
        ReadOnlySpan<GPUPerformanceEngineSnapshot> liveEngines,
        bool hasUtilizationSample,
        out string? error)
    {
        long currentTick = Environment.TickCount64;
        bool hasCachedMetadata = _metadata.TryGetValue(
            key,
            out CachedGPUAdapterMetadata? cachedMetadata);
        if (!hasCachedMetadata || currentTick >= cachedMetadata!.NextRefreshTick)
        {
            GPUAdapterHardwareMetadata hardware = GPUAdapterNativeDetailsReader.ReadMetadata(
                key,
                dedicatedMemoryCapacityBytes,
                out string? metadataError);
            bool hasMetadataError = !string.IsNullOrWhiteSpace(metadataError);
            bool preserveCachedMetadata = hasMetadataError
                                          && cachedMetadata?.Metadata.HasMetadata == true;
            GPUAdapterHardwareMetadata effectiveHardware = SelectMetadataAfterRefresh(
                cachedMetadata?.Metadata ?? GPUAdapterHardwareMetadata.Empty,
                hardware,
                hasMetadataError);
            cachedMetadata = new CachedGPUAdapterMetadata(
                effectiveHardware,
                metadataError,
                CalculateNextMetadataRefreshTick(
                    currentTick,
                    hasMetadataError),
                preserveCachedMetadata ? cachedMetadata!.EngineSlots : null);
            _metadata[key] = cachedMetadata;
        }

        GPUAdapterHardwareMetadata metadata = cachedMetadata.Metadata;
        cachedMetadata.EnsureEngineSlots(
            liveEngines,
            hasUtilizationSample);
        GPUPerformanceDetailEngineSnapshot[] engines = CreateEngineSamples(
            cachedMetadata.EngineSlots,
            liveEngines,
            hasUtilizationSample);
        GPUAdapterPerformanceData performanceData = GPUAdapterNativeDetailsReader.ReadPerformanceData(
            key,
            metadata.ClockNodeOrdinal);
        error = cachedMetadata.Error;

        return new GPUPerformanceDetailsSnapshot(
            engines,
            performanceData.HasTemperature,
            performanceData.TemperatureCelsius,
            performanceData.HasPower,
            performanceData.PowerPercent,
            performanceData.HasClock,
            performanceData.ClockHertz,
            performanceData.MaximumClockHertz,
            performanceData.HasMemoryClock,
            performanceData.MemoryClockHertz,
            metadata.DriverVersion,
            metadata.DriverDate,
            metadata.DirectXVersion,
            metadata.FeatureLevel,
            metadata.PhysicalLocation,
            metadata.HasHardwareReservedMemoryData,
            metadata.HardwareReservedMemoryBytes,
            metadata.Identity);
    }

    /// <summary>Schedules quick failure retries and periodic successful metadata refreshes.</summary>
    internal static long CalculateNextMetadataRefreshTick(long currentTick, bool hasError)
    {
        long delay = hasError
            ? MetadataFailureRetryMilliseconds
            : MetadataRefreshIntervalMilliseconds;
        return currentTick <= long.MaxValue - delay
            ? currentTick + delay
            : long.MaxValue;
    }

    /// <summary>Retains valid cached fields when a periodic metadata refresh fails.</summary>
    internal static GPUAdapterHardwareMetadata SelectMetadataAfterRefresh(
        GPUAdapterHardwareMetadata previousMetadata,
        GPUAdapterHardwareMetadata refreshedMetadata,
        bool hasError) =>
        hasError && previousMetadata.HasMetadata
            ? previousMetadata
            : refreshedMetadata;

    /// <summary>Selects deterministic Task Manager-style graph lanes from a GPU engine catalog.</summary>
    internal static GPUPerformanceDetailEngineSnapshot[] SelectEngineSlots(
        ReadOnlySpan<GPUAdapterEngineIdentity> catalog,
        ReadOnlySpan<GPUPerformanceEngineSnapshot> liveEngines,
        bool hasUtilizationSample)
    {
        Dictionary<int, GPUAdapterEngineIdentity> identitiesByIndex = [];
        for (int catalogIndex = 0; catalogIndex < catalog.Length; catalogIndex++)
        {
            GPUAdapterEngineIdentity identity = catalog[catalogIndex];
            if (identity.EngineIndex < 0) continue;

            string normalizedName = GPUEngineNames.Normalize(identity.Name);
            identitiesByIndex.TryAdd(
                identity.EngineIndex,
                identity with { Name = normalizedName });
        }

        Dictionary<int, GPUPerformanceEngineSnapshot> liveByIndex = [];
        for (int engineIndex = 0; engineIndex < liveEngines.Length; engineIndex++)
        {
            GPUPerformanceEngineSnapshot engine = liveEngines[engineIndex];
            if (engine.EngineIndex < 0) continue;

            liveByIndex[engine.EngineIndex] = engine;
            if (!identitiesByIndex.ContainsKey(engine.EngineIndex))
            {
                identitiesByIndex.Add(
                    engine.EngineIndex,
                    new GPUAdapterEngineIdentity(
                        engine.EngineIndex,
                        GPUEngineNames.Normalize(engine.Name)));
            }
        }

        List<GPUAdapterEngineIdentity> candidates = new(identitiesByIndex.Count);
        foreach (GPUAdapterEngineIdentity identity in identitiesByIndex.Values)
            candidates.Add(identity);
        candidates.Sort(static (left, right) => left.EngineIndex.CompareTo(right.EngineIndex));

        List<GPUAdapterEngineIdentity> selected = new(MaximumDetailEngineCount);
        HashSet<int> selectedIndexes = [];
        HashSet<string> selectedNames = new(StringComparer.OrdinalIgnoreCase);
        for (int preferredIndex = 0;
             preferredIndex < PreferredEngineNames.Length
             && selected.Count < MaximumDetailEngineCount;
             preferredIndex++)
        {
            string preferredName = PreferredEngineNames[preferredIndex];
            for (int candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
            {
                GPUAdapterEngineIdentity candidate = candidates[candidateIndex];
                if (!candidate.Name.Equals(preferredName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!selectedIndexes.Add(candidate.EngineIndex)) continue;

                selected.Add(candidate);
                selectedNames.Add(candidate.Name);
                break;
            }
        }

        for (int candidateIndex = 0;
             candidateIndex < candidates.Count && selected.Count < MaximumDetailEngineCount;
             candidateIndex++)
        {
            GPUAdapterEngineIdentity candidate = candidates[candidateIndex];
            if (!selectedIndexes.Add(candidate.EngineIndex)) continue;
            if (!selectedNames.Add(candidate.Name)) continue;
            selected.Add(candidate);
        }

        GPUPerformanceDetailEngineSnapshot[] result =
            new GPUPerformanceDetailEngineSnapshot[selected.Count];
        for (int selectedIndex = 0; selectedIndex < selected.Count; selectedIndex++)
        {
            GPUAdapterEngineIdentity identity = selected[selectedIndex];
            bool hasLiveEngine = liveByIndex.TryGetValue(
                identity.EngineIndex,
                out GPUPerformanceEngineSnapshot liveEngine);
            double utilizationPercent = hasLiveEngine
                                        && double.IsFinite(liveEngine.UtilizationPercent)
                ? Math.Clamp(liveEngine.UtilizationPercent, min: 0, max: 100)
                : 0;
            result[selectedIndex] = new GPUPerformanceDetailEngineSnapshot(
                identity.EngineIndex,
                identity.Name,
                hasUtilizationSample,
                utilizationPercent);
        }

        return result;
    }

    private static GPUPerformanceDetailEngineSnapshot[] CreateEngineSamples(
        ReadOnlySpan<GPUAdapterEngineIdentity> engineSlots,
        ReadOnlySpan<GPUPerformanceEngineSnapshot> liveEngines,
        bool hasUtilizationSample)
    {
        if (engineSlots.IsEmpty) return [];

        GPUPerformanceDetailEngineSnapshot[] result =
            new GPUPerformanceDetailEngineSnapshot[engineSlots.Length];
        for (int slotIndex = 0; slotIndex < engineSlots.Length; slotIndex++)
        {
            GPUAdapterEngineIdentity identity = engineSlots[slotIndex];
            double utilizationPercent = 0;
            for (int liveIndex = 0; liveIndex < liveEngines.Length; liveIndex++)
            {
                GPUPerformanceEngineSnapshot liveEngine = liveEngines[liveIndex];
                if (liveEngine.EngineIndex != identity.EngineIndex) continue;

                if (double.IsFinite(liveEngine.UtilizationPercent))
                {
                    utilizationPercent = Math.Clamp(
                        liveEngine.UtilizationPercent,
                        min: 0,
                        max: 100);
                }

                break;
            }

            result[slotIndex] = new GPUPerformanceDetailEngineSnapshot(
                identity.EngineIndex,
                identity.Name,
                hasUtilizationSample,
                utilizationPercent);
        }

        return result;
    }

    private sealed class CachedGPUAdapterMetadata
    {
        public CachedGPUAdapterMetadata(
            GPUAdapterHardwareMetadata metadata,
            string? error,
            long nextRefreshTick,
            GPUAdapterEngineIdentity[]? retainedEngineSlots)
        {
            Metadata = metadata;
            Error = error;
            NextRefreshTick = nextRefreshTick;
            if (retainedEngineSlots is { Length: > 0 })
            {
                EngineSlots = retainedEngineSlots;
                return;
            }

            GPUPerformanceDetailEngineSnapshot[] selectedEngines = SelectEngineSlots(
                metadata.EngineCatalog.Span,
                [],
                hasUtilizationSample: false);
            EngineSlots = CopyEngineIdentities(selectedEngines);
        }

        public GPUAdapterHardwareMetadata Metadata { get; }
        public string? Error { get; }
        public long NextRefreshTick { get; }
        public GPUAdapterEngineIdentity[] EngineSlots { get; private set; }

        public void EnsureEngineSlots(
            ReadOnlySpan<GPUPerformanceEngineSnapshot> liveEngines,
            bool hasUtilizationSample)
        {
            if (EngineSlots.Length > 0 || liveEngines.Length == 0) return;

            GPUPerformanceDetailEngineSnapshot[] selectedEngines = SelectEngineSlots(
                [],
                liveEngines,
                hasUtilizationSample);
            EngineSlots = CopyEngineIdentities(selectedEngines);
        }

        private static GPUAdapterEngineIdentity[] CopyEngineIdentities(
            ReadOnlySpan<GPUPerformanceDetailEngineSnapshot> engines)
        {
            GPUAdapterEngineIdentity[] identities = new GPUAdapterEngineIdentity[engines.Length];
            for (int engineIndex = 0; engineIndex < engines.Length; engineIndex++)
            {
                GPUPerformanceDetailEngineSnapshot engine = engines[engineIndex];
                identities[engineIndex] = new GPUAdapterEngineIdentity(
                    engine.EngineIndex,
                    engine.Name);
            }

            return identities;
        }
    }
}
