namespace TaskManagerTrayAppDotNET.Services;

/// <summary>Normalizes live disk counters and static metadata for detail-view consumption.</summary>
internal static class DiskPerformanceDetailsFactory
{
    private const string GenericDiskType = "Disk";
    private const string SolidStateType = "SSD";
    private const string RotationalType = "HDD";

    public static DiskPerformanceDetailsSnapshot Create(
        DiskPerformanceSnapshot performance,
        DiskDeviceMetadataSnapshot metadata)
    {
        ArgumentNullException.ThrowIfNull(performance);

        return Create(
            performance.DeviceID,
            performance.SortKey,
            performance.Name,
            performance.VolumeNames,
            FormatDeviceType(GetMatchingMediaKind(performance.SortKey, metadata), performance.DeviceType),
            performance.HasPerformanceSample,
            performance.ActiveTimePercent,
            performance.ReadBytesPerSecond,
            performance.WriteBytesPerSecond,
            performance.AverageResponseTimeMilliseconds,
            performance.CapacityBytes,
            performance.FormattedCapacityBytes,
            metadata);
    }

    /// <summary>
    /// Creates the details from one disk's sampled values before its snapshot exists. <paramref name="deviceType"/>
    /// is already formatted by <see cref="FormatDeviceType"/>.
    /// </summary>
    internal static DiskPerformanceDetailsSnapshot Create(
        string deviceID,
        int physicalDiskNumber,
        string model,
        string volumeNames,
        string deviceType,
        bool hasPerformanceSample,
        double activeTimePercent,
        double readBytesPerSecond,
        double writeBytesPerSecond,
        double averageResponseTimeMilliseconds,
        ulong capacityBytes,
        ulong formattedCapacityBytes,
        DiskDeviceMetadataSnapshot metadata)
    {
        bool hasMatchingMetadata = HasMatchingMetadata(physicalDiskNumber, metadata);
        double normalizedReadBytesPerSecond = hasPerformanceSample
            ? NormalizeNonnegative(readBytesPerSecond)
            : 0;
        double normalizedWriteBytesPerSecond = hasPerformanceSample
            ? NormalizeNonnegative(writeBytesPerSecond)
            : 0;
        double transferBytesPerSecond = SaturatingAdd(
            normalizedReadBytesPerSecond,
            normalizedWriteBytesPerSecond);

        string detailVolumeNames = hasMatchingMetadata
                                   && !string.IsNullOrWhiteSpace(metadata.VolumeNames)
            ? metadata.VolumeNames
            : volumeNames;
        ulong detailFormattedCapacityBytes = hasMatchingMetadata && metadata.HasVolumeData
            ? metadata.FormattedCapacityBytes
            : formattedCapacityBytes;

        return new DiskPerformanceDetailsSnapshot(
            deviceID,
            physicalDiskNumber,
            model,
            detailVolumeNames,
            deviceType,
            hasPerformanceSample,
            hasPerformanceSample ? NormalizePercent(activeTimePercent) : 0,
            transferBytesPerSecond,
            normalizedReadBytesPerSecond,
            normalizedWriteBytesPerSecond,
            hasPerformanceSample
                ? NormalizeNonnegative(averageResponseTimeMilliseconds)
                : 0,
            capacityBytes,
            detailFormattedCapacityBytes,
            hasMatchingMetadata && metadata.HasSystemDiskData,
            hasMatchingMetadata && metadata.IsSystemDisk,
            hasMatchingMetadata && metadata.HasPageFileData,
            hasMatchingMetadata && metadata.HasPageFile);
    }

    /// <summary>The metadata's media kind when it describes this disk; unknown otherwise.</summary>
    internal static DiskMediaKind GetMatchingMediaKind(int physicalDiskNumber, DiskDeviceMetadataSnapshot metadata) =>
        HasMatchingMetadata(physicalDiskNumber, metadata)
            ? metadata.MediaKind
            : DiskMediaKind.Unknown;

    private static bool HasMatchingMetadata(int physicalDiskNumber, DiskDeviceMetadataSnapshot metadata) =>
        metadata.HasDeviceData
        && physicalDiskNumber >= 0
        && metadata.PhysicalDiskNumber == (uint)physicalDiskNumber;

    /// <summary>Combines the media behavior and storage bus into Task Manager's type form.</summary>
    internal static string FormatDeviceType(DiskMediaKind mediaKind, string busType)
    {
        string normalizedBusType = busType.Trim();
        if (normalizedBusType.StartsWith(SolidStateType, StringComparison.OrdinalIgnoreCase)
            || normalizedBusType.StartsWith(RotationalType, StringComparison.OrdinalIgnoreCase))
            return normalizedBusType;

        string mediaType = mediaKind switch
        {
            DiskMediaKind.SolidState => SolidStateType,
            DiskMediaKind.Rotational => RotationalType,
            _ => string.Empty
        };
        if (mediaType.Length == 0)
            return normalizedBusType.Length > 0 ? normalizedBusType : GenericDiskType;
        if (normalizedBusType.Length == 0
            || normalizedBusType.Equals(GenericDiskType, StringComparison.OrdinalIgnoreCase)
            || normalizedBusType.Equals(value: "Unknown", StringComparison.OrdinalIgnoreCase))
            return mediaType;

        return string.Concat(mediaType, str1: " (", normalizedBusType, str3: ")");
    }

    private static double NormalizePercent(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, min: 0, max: 100) : 0;

    private static double NormalizeNonnegative(double value) =>
        double.IsFinite(value) ? Math.Max(val1: 0, value) : 0;

    private static double SaturatingAdd(double left, double right)
    {
        double sum = left + right;
        return double.IsFinite(sum) ? sum : double.MaxValue;
    }
}
