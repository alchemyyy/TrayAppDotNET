using System.Diagnostics;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.Services;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

public sealed class PerformanceHistoryFileTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TrayWindow = TimeSpan.FromSeconds(15);

    [Fact]
    public void RestoresOnlySamplesStillInsideTheWindowAtTheirWallClockAge()
    {
        PerformanceSnapshot[] saved =
        [
            CreateSnapshot(Now.AddSeconds(-50), timestamp: 1, utilizationPercent: 10),
            CreateSnapshot(Now.AddSeconds(-20), timestamp: 2, utilizationPercent: 20),
            CreateSnapshot(Now.AddSeconds(-5), timestamp: 3, utilizationPercent: 30)
        ];
        using MemoryStream stream = Write(saved, []);

        // Relaunched 25 seconds after the last save with a one minute window: the oldest sample is now 75 seconds old
        DateTimeOffset relaunch = Now.AddSeconds(25);
        long relaunchTimestamp = Stopwatch.Frequency * 10_000;
        IReadOnlyList<PerformanceSnapshot> restored = PerformanceHistoryFile.Read(
            stream,
            new PerformanceHistoryClock(relaunch, relaunchTimestamp),
            OneMinute,
            TrayWindow).Snapshots;

        Assert.Equal(expected: 2, restored.Count);
        Assert.All(restored, snapshot => Assert.True(snapshot.IsRestored));
        Assert.Equal(20, restored[0].CPU.UtilizationPercent);
        Assert.Equal(30, restored[1].CPU.UtilizationPercent);
        Assert.Equal(relaunchTimestamp - 45 * Stopwatch.Frequency, restored[0].CapturedTimestamp);
        Assert.Equal(relaunchTimestamp - 30 * Stopwatch.Frequency, restored[1].CapturedTimestamp);
    }

    [Fact]
    public void RoundTripsGraphValuesButNotRunningMaxima()
    {
        PerformanceSnapshot source = CreateSnapshot(Now.AddSeconds(-1), timestamp: 1, utilizationPercent: 42);
        using MemoryStream stream = Write([source], []);

        PerformanceSnapshot restored = Assert.Single(PerformanceHistoryFile.Read(
            stream,
            new PerformanceHistoryClock(Now, Stopwatch.Frequency * 10_000),
            OneMinute,
            TrayWindow).Snapshots);

        Assert.Equal([5.0, 75.0], restored.CPU.LogicalProcessorUtilizationPercents.ToArray());
        Assert.Equal(75, restored.CPU.HighestLogicalProcessorPercent);
        Assert.Equal(0UL, restored.CPU.PeakAllCoreSpeedHertz);
        Assert.Equal(8_000UL, restored.Memory.UsedPhysicalBytes);
        PageFileSnapshot pageFile = Assert.Single(restored.Memory.PageFiles.ToArray());
        Assert.Equal(@"C:\pagefile.sys", pageFile.Path);
        Assert.Equal(512UL, pageFile.InUseBytes);
        Assert.Equal(0UL, pageFile.PeakInUseBytes);
        GPUPerformanceSnapshot gpu = Assert.Single(restored.GPUs.ToArray());
        Assert.Equal("gpu-1", gpu.DeviceID);
        Assert.Equal(PerformanceDeviceKind.GPU, gpu.Kind);
        Assert.Equal("3D", Assert.Single(gpu.Engines.ToArray()).Name);
        Assert.Equal(1_500_000_000UL, gpu.Details!.ClockHertz);
        Assert.Equal(55, gpu.Details.PowerPercent);
        Assert.True(gpu.Details.HasPowerWattsData);
        Assert.Equal(4.5, gpu.Details.PowerWatts);
        NetworkPerformanceSnapshot network = Assert.Single(restored.Networks.ToArray());
        Assert.Equal(1_000, network.SendBytesPerSecond);
        Assert.Equal(1_000_000_000, network.LinkSpeedBitsPerSecond);
        DiskPerformanceSnapshot disk = Assert.Single(restored.Disks.ToArray());
        Assert.Equal(PerformanceDeviceKind.Disk, disk.Kind);
        Assert.Equal(64, disk.WriteBytesPerSecond);
    }

    [Fact]
    public void DropsSamplesFromTheFutureAndBeforeTheMonotonicClockOrigin()
    {
        PerformanceSnapshot[] saved =
        [
            CreateSnapshot(Now.AddSeconds(-30), timestamp: 1, utilizationPercent: 10),
            CreateSnapshot(Now.AddSeconds(-2), timestamp: 2, utilizationPercent: 20),
            CreateSnapshot(Now.AddSeconds(30), timestamp: 3, utilizationPercent: 30)
        ];
        using MemoryStream stream = Write(saved, []);

        // A machine up for 10 seconds cannot place a sample captured 30 seconds ago
        PerformanceSnapshot restored = Assert.Single(PerformanceHistoryFile.Read(
            stream,
            new PerformanceHistoryClock(Now, Stopwatch.Frequency * 10),
            OneMinute,
            TrayWindow).Snapshots);

        Assert.Equal(20, restored.CPU.UtilizationPercent);
    }

    [Fact]
    public void RestoresTraySamplesStillInsideTheTrayWindowAtTheirAge()
    {
        long saveTimestamp = Stopwatch.Frequency * 5_000;
        TimedSystemPerformanceSample[] traySamples =
        [
            new(saveTimestamp - 12 * Stopwatch.Frequency, new SystemPerformanceSample(10, 11, 12)),
            new(saveTimestamp - 2 * Stopwatch.Frequency, new SystemPerformanceSample(20, 21, 22))
        ];
        using MemoryStream stream = new();
        PerformanceHistoryFile.Write(
            stream,
            new PerformanceHistoryFileContents([], traySamples),
            new PerformanceHistoryClock(Now, saveTimestamp),
            OneMinute);
        stream.Position = 0;

        // Relaunched 5 seconds later: the older sample is 17 seconds old and has left the 15 second tray window
        long relaunchTimestamp = Stopwatch.Frequency * 9_000;
        TimedSystemPerformanceSample restored = Assert.Single(PerformanceHistoryFile.Read(
            stream,
            new PerformanceHistoryClock(Now.AddSeconds(5), relaunchTimestamp),
            OneMinute,
            TrayWindow).TraySamples);

        Assert.Equal(new SystemPerformanceSample(20, 21, 22), restored.Sample);
        Assert.Equal(relaunchTimestamp - 7 * Stopwatch.Frequency, restored.Timestamp);
    }

    [Fact]
    public void UnrecognizedFileRestoresNothing()
    {
        using MemoryStream stream = new([1, 2, 3, 4, 5, 6, 7, 8]);

        PerformanceHistoryFileContents contents = PerformanceHistoryFile.Read(
            stream,
            new PerformanceHistoryClock(Now, Stopwatch.Frequency),
            OneMinute,
            TrayWindow);

        Assert.Empty(contents.Snapshots);
        Assert.Empty(contents.TraySamples);
    }

    [Fact]
    public void ServiceRestoresNewestSnapshotsAsHistoryWithoutReplacingTheLatestSnapshot()
    {
        using PerformanceSnapshotService service = new(
            PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds,
            maximumHistoryCount: 2);
        PerformanceSnapshot[] restored =
        [
            CreateSnapshot(Now.AddSeconds(-3), timestamp: 1, utilizationPercent: 10) with { IsRestored = true },
            CreateSnapshot(Now.AddSeconds(-2), timestamp: 2, utilizationPercent: 20) with { IsRestored = true },
            CreateSnapshot(Now.AddSeconds(-1), timestamp: 3, utilizationPercent: 30) with { IsRestored = true }
        ];

        service.RestoreSnapshots(restored);

        IReadOnlyList<PerformanceSnapshot> history = service.GetSnapshotHistory();
        Assert.Equal([restored[1], restored[2]], history);
        Assert.Same(PerformanceSnapshot.Empty, service.GetLatestSnapshot());
    }

    private static MemoryStream Write(
        PerformanceSnapshot[] snapshots,
        TimedSystemPerformanceSample[] traySamples)
    {
        MemoryStream stream = new();
        PerformanceHistoryFile.Write(
            stream,
            new PerformanceHistoryFileContents(snapshots, traySamples),
            new PerformanceHistoryClock(Now, Stopwatch.Frequency * 1_000),
            OneMinute);
        stream.Position = 0;
        return stream;
    }

    private static PerformanceSnapshot CreateSnapshot(
        DateTimeOffset capturedAt,
        long timestamp,
        double utilizationPercent) =>
        new(
            capturedAt,
            timestamp,
            CPUPerformanceSnapshot.Empty with
            {
                HasUtilizationSample = true,
                UtilizationPercent = utilizationPercent,
                HighestLogicalProcessorPercent = 75,
                LogicalProcessorUtilizationPercents = new[] { 5.0, 75.0 },
                PeakAllCoreSpeedHertz = 5_000_000_000
            },
            MemoryPerformanceSnapshot.Empty with
            {
                HasMemoryData = true,
                UtilizationPercent = 50,
                UsedPhysicalBytes = 8_000,
                PageFiles = new[] { new PageFileSnapshot(@"C:\pagefile.sys", "C", 512, 1_024, 900) }
            },
            new[]
            {
                new GPUPerformanceSnapshot(
                    "gpu-1",
                    PerformanceDeviceKind.GPU,
                    SortKey: 1,
                    "GPU",
                    AdapterLUID: 7,
                    PhysicalAdapterIndex: 0,
                    HasUtilizationSample: true,
                    UtilizationPercent: 12,
                    new[] { new GPUPerformanceEngineSnapshot(0, "3D", 12) },
                    HasDedicatedMemoryData: true,
                    DedicatedMemoryBytes: 2_048,
                    DedicatedMemoryCapacityBytes: 4_096,
                    HasSharedMemoryData: false,
                    SharedMemoryBytes: 0,
                    SharedMemoryCapacityBytes: 0)
                {
                    Details = GPUPerformanceDetailsSnapshot.Empty with
                    {
                        HasPowerData = true,
                        PowerPercent = 55,
                        HasPowerWattsData = true,
                        PowerWatts = 4.5,
                        HasClockData = true,
                        ClockHertz = 1_500_000_000,
                        MaximumClockHertz = 2_000_000_000
                    }
                }
            },
            new[]
            {
                new NetworkPerformanceSnapshot(
                    "net-1",
                    PerformanceDeviceKind.Network,
                    SortKey: 0,
                    "Ethernet",
                    "Adapter",
                    "Ethernet",
                    IsOperational: true,
                    HasThroughputSample: true,
                    ReceiveBytesPerSecond: 2_000,
                    SendBytesPerSecond: 1_000,
                    LinkSpeedBitsPerSecond: 1_000_000_000,
                    TotalBytesReceived: 10,
                    TotalBytesSent: 20)
            },
            new[]
            {
                new DiskPerformanceSnapshot(
                    "disk-0",
                    PerformanceDeviceKind.Disk,
                    SortKey: 0,
                    "Disk 0",
                    "C:",
                    "SSD",
                    HasPerformanceSample: true,
                    ActiveTimePercent: 3,
                    ReadBytesPerSecond: 32,
                    WriteBytesPerSecond: 64,
                    AverageResponseTimeMilliseconds: 1,
                    QueueDepth: 0,
                    CapacityBytes: 1,
                    FormattedCapacityBytes: 1,
                    AvailableBytes: 1)
            });
}
