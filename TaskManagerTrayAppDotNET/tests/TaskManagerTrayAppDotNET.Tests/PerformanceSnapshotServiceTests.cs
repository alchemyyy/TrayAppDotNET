using System.Diagnostics;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.Services;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

public sealed class PerformanceSnapshotServiceTests
{
    [Fact]
    public void PeriodicSamplingRunsUntilDisposalAndAcceptsLiveConfiguration()
    {
        using PerformanceSnapshotService service = new(
            PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds,
            maximumHistoryCount: 8);
        service.Start();
        Assert.True(SpinWait.SpinUntil(
            () => service.GetLatestSnapshot().CapturedAt != DateTimeOffset.MinValue,
            TimeSpan.FromSeconds(5)));

        service.UpdateConfiguration(
            PerformanceSamplingSettings.MinimumSampleIntervalMilliseconds,
            maximumHistoryCount: 3);
        Assert.True(SpinWait.SpinUntil(
            () => service.GetSnapshotHistory().Count >= 3,
            TimeSpan.FromSeconds(5)));
        IReadOnlyList<PerformanceSnapshot> retainedHistory = service.GetSnapshotHistory();
        Assert.Equal(expected: 3, retainedHistory.Count);
        Assert.True(retainedHistory[0].CapturedTimestamp < retainedHistory[1].CapturedTimestamp);
        Assert.True(retainedHistory[1].CapturedTimestamp < retainedHistory[2].CapturedTimestamp);

        service.Dispose();
        DateTimeOffset disposedSnapshotTime = service.GetLatestSnapshot().CapturedAt;
        Thread.Sleep(TimeSpan.FromMilliseconds(500));

        Assert.Equal(disposedSnapshotTime, service.GetLatestSnapshot().CapturedAt);
    }

    [Fact]
    public void SnapshotHistoryRetainsNewestSamplesAcrossCapacityChanges()
    {
        using PerformanceSnapshotService service = new(
            PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds,
            maximumHistoryCount: 2);

        _ = service.SampleNow();
        PerformanceSnapshot secondSnapshot = service.SampleNow();
        PerformanceSnapshot thirdSnapshot = service.SampleNow();

        IReadOnlyList<PerformanceSnapshot> retainedHistory = service.GetSnapshotHistory();
        Assert.Equal(expected: 2, retainedHistory.Count);
        Assert.Equal(secondSnapshot.CapturedTimestamp, retainedHistory[0].CapturedTimestamp);
        Assert.Equal(thirdSnapshot.CapturedTimestamp, retainedHistory[1].CapturedTimestamp);

        service.UpdateConfiguration(
            PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds,
            maximumHistoryCount: 1);
        retainedHistory = service.GetSnapshotHistory();
        Assert.Single(retainedHistory);
        Assert.Equal(thirdSnapshot.CapturedTimestamp, retainedHistory[0].CapturedTimestamp);

        service.UpdateConfiguration(
            PerformanceSamplingSettings.DefaultSampleIntervalMilliseconds,
            maximumHistoryCount: 3);
        PerformanceSnapshot fourthSnapshot = service.SampleNow();
        retainedHistory = service.GetSnapshotHistory();
        Assert.Equal(expected: 2, retainedHistory.Count);
        Assert.Equal(thirdSnapshot.CapturedTimestamp, retainedHistory[0].CapturedTimestamp);
        Assert.Equal(fourthSnapshot.CapturedTimestamp, retainedHistory[1].CapturedTimestamp);

        IReadOnlyList<PerformanceSnapshot> incrementalHistory =
            service.GetSnapshotHistoryAfter(thirdSnapshot.CapturedTimestamp);
        Assert.Single(incrementalHistory);
        Assert.Equal(fourthSnapshot.CapturedTimestamp, incrementalHistory[0].CapturedTimestamp);
        Assert.Empty(service.GetSnapshotHistoryAfter(fourthSnapshot.CapturedTimestamp));
    }

    [Fact]
    public void NativeSnapshotContainsDirectSystemDevicesAndStableIDs()
    {
        using PerformanceSnapshotService service = new();
        service.SetProcessTotalsRequested(true);

        PerformanceSnapshot initialSnapshot = service.SampleNow();
        Thread.Sleep(25);
        PerformanceSnapshot snapshot = service.SampleNow();

        Assert.NotEqual(DateTimeOffset.MinValue, snapshot.CapturedAt);
        Assert.True(snapshot.CapturedTimestamp > 0);
        Assert.Equal(CPUPerformanceSnapshot.StableDeviceID, snapshot.CPU.DeviceID);
        Assert.Equal(PerformanceDeviceKind.CPU, snapshot.CPU.Kind);
        Assert.True(snapshot.CPU.LogicalProcessorCount > 0);
        Assert.Equal(
            snapshot.CPU.LogicalProcessorCount,
            snapshot.CPU.LogicalProcessorUtilizationPercents.Length);
        Assert.InRange(snapshot.CPU.UtilizationPercent, low: 0, high: 100);
        Assert.True(snapshot.CPU.HasFrequencyData);
        Assert.True(snapshot.CPU.CurrentSpeedHertz > 0);
        Assert.True(snapshot.CPU.BaseSpeedHertz > 0);
        Assert.True(snapshot.CPU.PeakAllCoreSpeedHertz >= snapshot.CPU.CurrentSpeedHertz);
        Assert.True(
            snapshot.CPU.PeakAllCoreSpeedHertz
            >= initialSnapshot.CPU.PeakAllCoreSpeedHertz);
        Assert.True(snapshot.CPU.PeakSingleCoreSpeedHertz >= snapshot.CPU.HighestCoreSpeedHertz);
        Assert.True(
            snapshot.CPU.PeakSingleCoreSpeedHertz
            >= initialSnapshot.CPU.PeakSingleCoreSpeedHertz);
        Assert.True(snapshot.CPU.HasProcessTotals);
        Assert.True(snapshot.CPU.ProcessCount > 1);
        Assert.True(snapshot.CPU.ThreadCount > snapshot.CPU.ProcessCount);
        Assert.True(snapshot.CPU.HandleCount > snapshot.CPU.ThreadCount);
        Assert.Equal(MemoryPerformanceSnapshot.StableDeviceID, snapshot.Memory.DeviceID);
        Assert.Equal(PerformanceDeviceKind.Memory, snapshot.Memory.Kind);
        Assert.True(snapshot.Memory.HasMemoryData);
        Assert.True(snapshot.Memory.TotalPhysicalBytes > 0);
        Assert.True(snapshot.Memory.AvailablePhysicalBytes <= snapshot.Memory.TotalPhysicalBytes);
        Assert.True(snapshot.Memory.Composition.HasCompositionData);
        Assert.Equal(
            snapshot.Memory.TotalPhysicalBytes,
            snapshot.Memory.UsedPhysicalBytes
            + snapshot.Memory.Composition.ModifiedBytes
            + snapshot.Memory.Composition.StandbyBytes
            + snapshot.Memory.Composition.FreeBytes);
        Assert.Equal(
            snapshot.Memory.AvailablePhysicalBytes,
            snapshot.Memory.Composition.StandbyBytes + snapshot.Memory.Composition.FreeBytes);

        // Windows Server keeps memory compression off (Get-MMAgent), so a CI runner has no store to read. Where the
        // store's process holds compressed pages, the snapshot must report them
        MemoryCompositionSnapshot composition = snapshot.Memory.Composition;
        bool storeHoldsPages = Process.GetProcessesByName("Memory Compression")
            .Any(static store => store.WorkingSet64 >= 1024 * 1024);
        if (storeHoldsPages) Assert.True(composition.HasCompressionData);

        if (composition.HasCompressionData)
        {
            Assert.True(composition.EstimatedDataBytes >= composition.CompressedBytes);
            Assert.Equal(composition.EstimatedDataBytes - composition.CompressedBytes, composition.SavedBytes);
        }
        else
        {
            Assert.Equal(expected: 0UL, composition.CompressedBytes);
            Assert.Equal(expected: 0UL, composition.EstimatedDataBytes);
            Assert.Equal(expected: 0UL, composition.SavedBytes);
        }

        Assert.All(
            snapshot.Memory.Hardware.Modules.ToArray(),
            static module => Assert.Empty(module.SerialNumber));

        Assert.All(snapshot.GPUs.ToArray(), static gpu =>
        {
            Assert.StartsWith(expectedStartString: "gpu:", gpu.DeviceID, StringComparison.Ordinal);
            Assert.Equal(PerformanceDeviceKind.GPU, gpu.Kind);
            Assert.InRange(gpu.UtilizationPercent, low: 0, high: 100);
            Assert.NotNull(gpu.Details);
        });
        Assert.All(snapshot.Networks.ToArray(), static network =>
        {
            Assert.StartsWith(expectedStartString: "network:", network.DeviceID, StringComparison.Ordinal);
            Assert.Equal(PerformanceDeviceKind.Network, network.Kind);
            Assert.True(network.ReceiveBytesPerSecond >= 0);
            Assert.True(network.SendBytesPerSecond >= 0);
        });
        Assert.NotEmpty(snapshot.Disks.ToArray());
        Assert.All(snapshot.Disks.ToArray(), static disk =>
        {
            Assert.StartsWith(expectedStartString: "disk:", disk.DeviceID, StringComparison.Ordinal);
            Assert.Equal(PerformanceDeviceKind.Disk, disk.Kind);
            Assert.InRange(disk.ActiveTimePercent, low: 0, high: 100);
            Assert.NotNull(disk.Details);
        });
    }

    [Fact]
    public void OnlyAnIntelIntegratedGPUWithoutDriverPowerTakesTheGraphicsRail()
    {
        EnergyMeterRailSnapshot graphics = new(EnergyMeterRailKind.Graphics, string.Empty, HasPowerData: true, PowerWatts: 4.2);
        GPUPerformanceDetailsSnapshot integrated = DetailsAt(GPUVendorFormatting.IntelVendorID, bus: 0, device: 2);

        GPUPerformanceDetailsSnapshot result = PerformanceSnapshotService.ApplyGraphicsRail(integrated, graphics);
        Assert.True(result.HasPowerWattsData);
        Assert.Equal(4.2, result.PowerWatts);

        // A discrete Arc card, another vendor, a driver that reports power, or an unmetered rail keep their own
        Assert.False(PerformanceSnapshotService.ApplyGraphicsRail(
            DetailsAt(GPUVendorFormatting.IntelVendorID, bus: 3, device: 0), graphics).HasPowerWattsData);
        Assert.False(PerformanceSnapshotService.ApplyGraphicsRail(
            DetailsAt(GPUVendorFormatting.NVIDIAVendorID, bus: 0, device: 2), graphics).HasPowerWattsData);
        Assert.False(PerformanceSnapshotService.ApplyGraphicsRail(
            integrated with { HasPowerData = true, PowerPercent = 30 }, graphics).HasPowerWattsData);
        Assert.False(PerformanceSnapshotService.ApplyGraphicsRail(
            integrated, graphics with { HasPowerData = false }).HasPowerWattsData);
    }

    private static GPUPerformanceDetailsSnapshot DetailsAt(ushort vendorID, uint bus, uint device) =>
        GPUPerformanceDetailsSnapshot.Empty with
        {
            Identity = GPUAdapterIdentity.Empty with
            {
                HardwareID = new GPUHardwareID(HasValue: true, vendorID, DeviceID: 0x7D55, 0, 0, Revision: 0),
                Address = new GPUPCIAddress(HasValue: true, bus, device, Function: 0)
            }
        };
}
