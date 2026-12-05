using System.Diagnostics;
using System.Text;

namespace TaskManagerTrayAppDotNET.Services;

/// <summary>Saves the Performance and tray graphs' recent samples at exit and restores those still inside their windows at launch.</summary>
/// <remarks>
/// Only the values behind expiring graph histories are written: utilization, transfer rates, used memory, page file
/// use, GPU engines, power, clocks and dedicated memory, and the tray graph's CPU and memory percentages. Running
/// maxima such as the highest recorded CPU speed and static device metadata stay out, so restored snapshots carry
/// nothing but graph samples and the live sample after launch supplies every name and statistic. Samples are stored
/// by wall-clock time and re-anchored to the monotonic clock at load, so a sample keeps its age across the restart.
/// </remarks>
internal static class PerformanceHistoryFile
{
    private const string FileName = "performance-history.bin";
    private const int Magic = 0x48504D54; // "TMPH"
    private const int FormatVersion = 3;
    private const int MaximumListCount = 4_096;

    public static string GetDefaultPath() => Path.Combine(AppSettings.GetDefaultDirectory(), FileName);

    /// <summary>
    /// Writes, on a worker thread, the snapshots captured within <paramref name="snapshotWindow"/> before the clock's
    /// now and every tray sample.
    /// </summary>
    public static Task SaveAsync(
        string path,
        PerformanceHistoryFileContents contents,
        PerformanceHistoryClock clock,
        TimeSpan snapshotWindow) =>
        Task.Run(() =>
        {
            try
            {
                Save(path, contents, clock, snapshotWindow);
            }
            catch (Exception exception)
            {
                TADNLog.Log($"PerformanceHistoryFile.Save: {exception}");
            }
        });

    /// <summary>Reads the samples still inside their windows and deletes the file, which is single-use.</summary>
    public static PerformanceHistoryFileContents LoadAndDelete(
        string path,
        PerformanceHistoryClock clock,
        TimeSpan snapshotWindow,
        TimeSpan trayWindow)
    {
        if (!File.Exists(path)) return PerformanceHistoryFileContents.Empty;

        try
        {
            using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);
            return Read(stream, clock, snapshotWindow, trayWindow);
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or InvalidDataException)
        {
            TADNLog.Log($"PerformanceHistoryFile.Load: {exception}");
            return PerformanceHistoryFileContents.Empty;
        }
        finally
        {
            Delete(path);
        }
    }

    public static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TADNLog.Log($"PerformanceHistoryFile.Delete: {exception}");
        }
    }

    private static void Save(
        string path,
        PerformanceHistoryFileContents contents,
        PerformanceHistoryClock clock,
        TimeSpan snapshotWindow)
    {
        DateTimeOffset oldestCapturedAt = clock.Now - snapshotWindow;
        if (CountSaved(contents.Snapshots, oldestCapturedAt) == 0 && contents.TraySamples.Count == 0)
        {
            Delete(path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporaryPath = path + ".tmp";
        using (FileStream stream = new(
                   temporaryPath,
                   FileMode.Create,
                   FileAccess.Write,
                   FileShare.None,
                   bufferSize: 64 * 1024))
            Write(stream, contents, clock, snapshotWindow);

        File.Move(temporaryPath, path, overwrite: true);
    }

    internal static void Write(
        Stream stream,
        PerformanceHistoryFileContents contents,
        PerformanceHistoryClock clock,
        TimeSpan snapshotWindow)
    {
        DateTimeOffset oldestCapturedAt = clock.Now - snapshotWindow;
        IReadOnlyList<PerformanceSnapshot> snapshots = contents.Snapshots;
        using BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write(CountSaved(snapshots, oldestCapturedAt));
        for (int snapshotIndex = 0; snapshotIndex < snapshots.Count; snapshotIndex++)
        {
            PerformanceSnapshot snapshot = snapshots[snapshotIndex];
            if (!IsSaved(snapshot, oldestCapturedAt)) continue;

            writer.Write(snapshot.CapturedAt.UtcTicks);
            WriteCPU(writer, snapshot.CPU);
            WriteMemory(writer, snapshot.Memory);
            WriteGPUs(writer, snapshot.GPUs.Span);
            WriteNetworks(writer, snapshot.Networks.Span);
            WriteDisks(writer, snapshot.Disks.Span);
        }

        IReadOnlyList<TimedSystemPerformanceSample> traySamples = contents.TraySamples;
        writer.Write(traySamples.Count);
        for (int sampleIndex = 0; sampleIndex < traySamples.Count; sampleIndex++)
        {
            TimedSystemPerformanceSample traySample = traySamples[sampleIndex];
            writer.Write(clock.ToUtcTicks(traySample.Timestamp));
            writer.Write(traySample.Sample.CPUAveragePercent);
            writer.Write(traySample.Sample.CPUHighestCorePercent);
            writer.Write(traySample.Sample.MemoryPercent);
        }
    }

    /// <summary>
    /// Reads every sample taken within its window before the clock's now, re-anchored so its monotonic age matches
    /// its wall-clock age. A sample from the future, or one that would land at or before the monotonic clock's origin
    /// as after a reboot, is dropped.
    /// </summary>
    internal static PerformanceHistoryFileContents Read(
        Stream stream,
        PerformanceHistoryClock clock,
        TimeSpan snapshotWindow,
        TimeSpan trayWindow)
    {
        using BinaryReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadInt32() != Magic || reader.ReadInt32() != FormatVersion)
            return PerformanceHistoryFileContents.Empty;

        int snapshotCount = ReadCount(reader, PerformanceSamplingSettings.MaximumHistorySampleCount);
        Dictionary<string, string> strings = new(StringComparer.Ordinal);
        List<PerformanceSnapshot> snapshots = new(snapshotCount);
        long previousTimestamp = 0;
        for (int snapshotIndex = 0; snapshotIndex < snapshotCount; snapshotIndex++)
        {
            long capturedTicks = reader.ReadInt64();
            CPUPerformanceSnapshot cpu = ReadCPU(reader);
            MemoryPerformanceSnapshot memory = ReadMemory(reader, strings);
            GPUPerformanceSnapshot[] gpus = ReadGPUs(reader, strings);
            NetworkPerformanceSnapshot[] networks = ReadNetworks(reader, strings);
            DiskPerformanceSnapshot[] disks = ReadDisks(reader, strings);
            if (!TryRestoreTimestamp(clock, capturedTicks, snapshotWindow, previousTimestamp, out long timestamp))
                continue;

            previousTimestamp = timestamp;
            snapshots.Add(new PerformanceSnapshot(
                new DateTimeOffset(capturedTicks, TimeSpan.Zero),
                timestamp,
                cpu,
                memory,
                gpus,
                networks,
                disks)
            {
                IsRestored = true
            });
        }

        int traySampleCount = ReadCount(reader, MaximumListCount);
        List<TimedSystemPerformanceSample> traySamples = new(traySampleCount);
        previousTimestamp = 0;
        for (int sampleIndex = 0; sampleIndex < traySampleCount; sampleIndex++)
        {
            long capturedTicks = reader.ReadInt64();
            SystemPerformanceSample sample = new(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
            if (!TryRestoreTimestamp(clock, capturedTicks, trayWindow, previousTimestamp, out long timestamp))
                continue;

            previousTimestamp = timestamp;
            traySamples.Add(new TimedSystemPerformanceSample(timestamp, sample));
        }

        return new PerformanceHistoryFileContents(snapshots, traySamples);
    }

    private static bool TryRestoreTimestamp(
        PerformanceHistoryClock clock,
        long capturedTicks,
        TimeSpan window,
        long previousTimestamp,
        out long timestamp)
    {
        long nowTicks = clock.Now.UtcTicks;
        timestamp = clock.ToTimestamp(capturedTicks);
        return capturedTicks >= nowTicks - window.Ticks
               && capturedTicks <= nowTicks
               && timestamp > previousTimestamp;
    }

    private static bool IsSaved(PerformanceSnapshot snapshot, DateTimeOffset oldestCapturedAt) =>
        snapshot.CapturedTimestamp > 0 && snapshot.CapturedAt >= oldestCapturedAt;

    private static int CountSaved(IReadOnlyList<PerformanceSnapshot> snapshots, DateTimeOffset oldestCapturedAt)
    {
        int count = 0;
        for (int snapshotIndex = 0; snapshotIndex < snapshots.Count; snapshotIndex++)
        {
            if (IsSaved(snapshots[snapshotIndex], oldestCapturedAt)) count++;
        }

        return count;
    }

    private static void WriteCPU(BinaryWriter writer, CPUPerformanceSnapshot cpu)
    {
        writer.Write(cpu.HasUtilizationSample);
        writer.Write(cpu.UtilizationPercent);
        writer.Write(cpu.HighestLogicalProcessorPercent);
        ReadOnlySpan<double> processors = cpu.LogicalProcessorUtilizationPercents.Span;
        writer.Write(processors.Length);
        for (int processorIndex = 0; processorIndex < processors.Length; processorIndex++)
            writer.Write(processors[processorIndex]);
    }

    private static CPUPerformanceSnapshot ReadCPU(BinaryReader reader)
    {
        bool hasUtilizationSample = reader.ReadBoolean();
        double utilizationPercent = reader.ReadDouble();
        double highestLogicalProcessorPercent = reader.ReadDouble();
        double[] processors = new double[ReadCount(reader, MaximumListCount)];
        for (int processorIndex = 0; processorIndex < processors.Length; processorIndex++)
            processors[processorIndex] = reader.ReadDouble();

        return CPUPerformanceSnapshot.Empty with
        {
            HasUtilizationSample = hasUtilizationSample,
            UtilizationPercent = utilizationPercent,
            HighestLogicalProcessorPercent = highestLogicalProcessorPercent,
            LogicalProcessorUtilizationPercents = processors,
            LogicalProcessorCount = processors.Length
        };
    }

    private static void WriteMemory(BinaryWriter writer, MemoryPerformanceSnapshot memory)
    {
        writer.Write(memory.HasMemoryData);
        writer.Write(memory.UtilizationPercent);
        writer.Write(memory.UsedPhysicalBytes);
        ReadOnlySpan<PageFileSnapshot> pageFiles = memory.PageFiles.Span;
        writer.Write(pageFiles.Length);
        for (int pageFileIndex = 0; pageFileIndex < pageFiles.Length; pageFileIndex++)
        {
            PageFileSnapshot pageFile = pageFiles[pageFileIndex];
            writer.Write(pageFile.Path);
            writer.Write(pageFile.DriveName);
            writer.Write(pageFile.InUseBytes);
            writer.Write(pageFile.SizeBytes);
        }
    }

    private static MemoryPerformanceSnapshot ReadMemory(BinaryReader reader, Dictionary<string, string> strings)
    {
        bool hasMemoryData = reader.ReadBoolean();
        double utilizationPercent = reader.ReadDouble();
        ulong usedPhysicalBytes = reader.ReadUInt64();
        PageFileSnapshot[] pageFiles = new PageFileSnapshot[ReadCount(reader, MaximumListCount)];
        for (int pageFileIndex = 0; pageFileIndex < pageFiles.Length; pageFileIndex++)
        {
            pageFiles[pageFileIndex] = new PageFileSnapshot(
                ReadString(reader, strings),
                ReadString(reader, strings),
                reader.ReadUInt64(),
                reader.ReadUInt64(),
                PeakInUseBytes: 0);
        }

        return MemoryPerformanceSnapshot.Empty with
        {
            HasMemoryData = hasMemoryData,
            UtilizationPercent = utilizationPercent,
            UsedPhysicalBytes = usedPhysicalBytes,
            PageFiles = pageFiles
        };
    }

    private static void WriteGPUs(BinaryWriter writer, ReadOnlySpan<GPUPerformanceSnapshot> gpus)
    {
        writer.Write(gpus.Length);
        for (int gpuIndex = 0; gpuIndex < gpus.Length; gpuIndex++)
        {
            GPUPerformanceSnapshot gpu = gpus[gpuIndex];
            writer.Write(gpu.DeviceID);
            writer.Write(gpu.HasUtilizationSample);
            writer.Write(gpu.UtilizationPercent);
            ReadOnlySpan<GPUPerformanceEngineSnapshot> engines = gpu.Engines.Span;
            writer.Write(engines.Length);
            for (int engineIndex = 0; engineIndex < engines.Length; engineIndex++)
            {
                GPUPerformanceEngineSnapshot engine = engines[engineIndex];
                writer.Write(engine.EngineIndex);
                writer.Write(engine.Name);
                writer.Write(engine.UtilizationPercent);
            }

            writer.Write(gpu.HasDedicatedMemoryData);
            writer.Write(gpu.DedicatedMemoryBytes);
            writer.Write(gpu.DedicatedMemoryCapacityBytes);
            GPUPerformanceDetailsSnapshot? details = gpu.Details;
            writer.Write(details != null);
            if (details == null) continue;

            ReadOnlySpan<GPUPerformanceDetailEngineSnapshot> detailEngines = details.Engines.Span;
            writer.Write(detailEngines.Length);
            for (int engineIndex = 0; engineIndex < detailEngines.Length; engineIndex++)
            {
                GPUPerformanceDetailEngineSnapshot engine = detailEngines[engineIndex];
                writer.Write(engine.EngineIndex);
                writer.Write(engine.Name);
                writer.Write(engine.HasUtilizationSample);
                writer.Write(engine.UtilizationPercent);
            }

            writer.Write(details.HasPowerData);
            writer.Write(details.PowerPercent);
            writer.Write(details.HasPowerWattsData);
            writer.Write(details.PowerWatts);
            writer.Write(details.HasClockData);
            writer.Write(details.ClockHertz);
            writer.Write(details.MaximumClockHertz);
            writer.Write(details.HasMemoryClockData);
            writer.Write(details.MemoryClockHertz);
            writer.Write(details.HasHardwareReservedMemoryData);
            writer.Write(details.HardwareReservedMemoryBytes);
        }
    }

    private static GPUPerformanceSnapshot[] ReadGPUs(BinaryReader reader, Dictionary<string, string> strings)
    {
        GPUPerformanceSnapshot[] gpus = new GPUPerformanceSnapshot[ReadCount(reader, MaximumListCount)];
        for (int gpuIndex = 0; gpuIndex < gpus.Length; gpuIndex++)
        {
            string deviceID = ReadString(reader, strings);
            bool hasUtilizationSample = reader.ReadBoolean();
            double utilizationPercent = reader.ReadDouble();
            GPUPerformanceEngineSnapshot[] engines =
                new GPUPerformanceEngineSnapshot[ReadCount(reader, MaximumListCount)];
            for (int engineIndex = 0; engineIndex < engines.Length; engineIndex++)
            {
                engines[engineIndex] = new GPUPerformanceEngineSnapshot(
                    reader.ReadInt32(),
                    ReadString(reader, strings),
                    reader.ReadDouble());
            }

            bool hasDedicatedMemoryData = reader.ReadBoolean();
            ulong dedicatedMemoryBytes = reader.ReadUInt64();
            ulong dedicatedMemoryCapacityBytes = reader.ReadUInt64();
            GPUPerformanceDetailsSnapshot? details = reader.ReadBoolean() ? ReadGPUDetails(reader, strings) : null;
            gpus[gpuIndex] = new GPUPerformanceSnapshot(
                deviceID,
                PerformanceDeviceKind.GPU,
                SortKey: 0,
                Name: string.Empty,
                AdapterLUID: 0,
                PhysicalAdapterIndex: 0,
                hasUtilizationSample,
                utilizationPercent,
                engines,
                hasDedicatedMemoryData,
                dedicatedMemoryBytes,
                dedicatedMemoryCapacityBytes,
                HasSharedMemoryData: false,
                SharedMemoryBytes: 0,
                SharedMemoryCapacityBytes: 0)
            {
                Details = details
            };
        }

        return gpus;
    }

    private static GPUPerformanceDetailsSnapshot ReadGPUDetails(
        BinaryReader reader,
        Dictionary<string, string> strings)
    {
        GPUPerformanceDetailEngineSnapshot[] engines =
            new GPUPerformanceDetailEngineSnapshot[ReadCount(reader, MaximumListCount)];
        for (int engineIndex = 0; engineIndex < engines.Length; engineIndex++)
        {
            engines[engineIndex] = new GPUPerformanceDetailEngineSnapshot(
                reader.ReadInt32(),
                ReadString(reader, strings),
                reader.ReadBoolean(),
                reader.ReadDouble());
        }

        return GPUPerformanceDetailsSnapshot.Empty with
        {
            Engines = engines,
            HasPowerData = reader.ReadBoolean(),
            PowerPercent = reader.ReadDouble(),
            HasPowerWattsData = reader.ReadBoolean(),
            PowerWatts = reader.ReadDouble(),
            HasClockData = reader.ReadBoolean(),
            ClockHertz = reader.ReadUInt64(),
            MaximumClockHertz = reader.ReadUInt64(),
            HasMemoryClockData = reader.ReadBoolean(),
            MemoryClockHertz = reader.ReadUInt64(),
            HasHardwareReservedMemoryData = reader.ReadBoolean(),
            HardwareReservedMemoryBytes = reader.ReadUInt64()
        };
    }

    private static void WriteNetworks(BinaryWriter writer, ReadOnlySpan<NetworkPerformanceSnapshot> networks)
    {
        writer.Write(networks.Length);
        for (int networkIndex = 0; networkIndex < networks.Length; networkIndex++)
        {
            NetworkPerformanceSnapshot network = networks[networkIndex];
            writer.Write(network.DeviceID);
            writer.Write(network.HasThroughputSample);
            writer.Write(network.ReceiveBytesPerSecond);
            writer.Write(network.SendBytesPerSecond);
            writer.Write(network.LinkSpeedBitsPerSecond);
        }
    }

    private static NetworkPerformanceSnapshot[] ReadNetworks(
        BinaryReader reader,
        Dictionary<string, string> strings)
    {
        NetworkPerformanceSnapshot[] networks = new NetworkPerformanceSnapshot[ReadCount(reader, MaximumListCount)];
        for (int networkIndex = 0; networkIndex < networks.Length; networkIndex++)
        {
            networks[networkIndex] = new NetworkPerformanceSnapshot(
                ReadString(reader, strings),
                PerformanceDeviceKind.Network,
                SortKey: 0,
                Name: string.Empty,
                Description: string.Empty,
                InterfaceType: string.Empty,
                IsOperational: true,
                HasThroughputSample: reader.ReadBoolean(),
                ReceiveBytesPerSecond: reader.ReadDouble(),
                SendBytesPerSecond: reader.ReadDouble(),
                LinkSpeedBitsPerSecond: reader.ReadInt64(),
                TotalBytesReceived: 0,
                TotalBytesSent: 0);
        }

        return networks;
    }

    private static void WriteDisks(BinaryWriter writer, ReadOnlySpan<DiskPerformanceSnapshot> disks)
    {
        writer.Write(disks.Length);
        for (int diskIndex = 0; diskIndex < disks.Length; diskIndex++)
        {
            DiskPerformanceSnapshot disk = disks[diskIndex];
            writer.Write(disk.DeviceID);
            writer.Write(disk.HasPerformanceSample);
            writer.Write(disk.ActiveTimePercent);
            writer.Write(disk.ReadBytesPerSecond);
            writer.Write(disk.WriteBytesPerSecond);
        }
    }

    private static DiskPerformanceSnapshot[] ReadDisks(BinaryReader reader, Dictionary<string, string> strings)
    {
        DiskPerformanceSnapshot[] disks = new DiskPerformanceSnapshot[ReadCount(reader, MaximumListCount)];
        for (int diskIndex = 0; diskIndex < disks.Length; diskIndex++)
        {
            disks[diskIndex] = new DiskPerformanceSnapshot(
                ReadString(reader, strings),
                PerformanceDeviceKind.Disk,
                SortKey: 0,
                Name: string.Empty,
                VolumeNames: string.Empty,
                DeviceType: string.Empty,
                HasPerformanceSample: reader.ReadBoolean(),
                ActiveTimePercent: reader.ReadDouble(),
                ReadBytesPerSecond: reader.ReadDouble(),
                WriteBytesPerSecond: reader.ReadDouble(),
                AverageResponseTimeMilliseconds: 0,
                QueueDepth: 0,
                CapacityBytes: 0,
                FormattedCapacityBytes: 0,
                AvailableBytes: 0);
        }

        return disks;
    }

    private static int ReadCount(BinaryReader reader, int maximum)
    {
        int count = reader.ReadInt32();
        if ((uint)count > (uint)maximum)
            throw new InvalidDataException($"Performance history list count {count} exceeds {maximum}.");

        return count;
    }

    // Every sample repeats the same device IDs and engine names, so one instance of each is shared
    private static string ReadString(BinaryReader reader, Dictionary<string, string> strings)
    {
        string value = reader.ReadString();
        if (strings.TryGetValue(value, out string? shared)) return shared;

        strings.Add(value, value);
        return value;
    }
}

/// <summary>The Performance snapshots and tray-graph samples saved across a restart, oldest first.</summary>
internal sealed record PerformanceHistoryFileContents(
    IReadOnlyList<PerformanceSnapshot> Snapshots,
    IReadOnlyList<TimedSystemPerformanceSample> TraySamples)
{
    public static PerformanceHistoryFileContents Empty { get; } = new([], []);
}

/// <summary>One moment on both clocks, used to convert sample times between wall-clock and monotonic time.</summary>
internal readonly record struct PerformanceHistoryClock(DateTimeOffset Now, long NowTimestamp)
{
    public static PerformanceHistoryClock Capture() => new(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());

    /// <summary>Converts a monotonic <see cref="Stopwatch"/> timestamp to UTC ticks of the same age.</summary>
    public long ToUtcTicks(long timestamp) =>
        Now.UtcTicks - (long)((NowTimestamp - timestamp) / (double)Stopwatch.Frequency * TimeSpan.TicksPerSecond);

    /// <summary>Converts UTC ticks to a monotonic <see cref="Stopwatch"/> timestamp of the same age.</summary>
    public long ToTimestamp(long utcTicks) =>
        NowTimestamp - (long)((Now.UtcTicks - utcTicks) / (double)TimeSpan.TicksPerSecond * Stopwatch.Frequency);
}
