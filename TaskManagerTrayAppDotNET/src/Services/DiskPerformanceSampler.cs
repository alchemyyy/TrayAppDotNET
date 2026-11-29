using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using TaskManagerTrayAppDotNET.Interop;

namespace TaskManagerTrayAppDotNET.Services;

/// <summary>Discovers Windows physical disks and samples them through IOCTL_DISK_PERFORMANCE.</summary>
/// <remarks>
/// Per-disk state, query buffers and identity strings are kept between samples; an identity is decoded again only
/// when the disk's storage descriptors change.
/// </remarks>
internal sealed class DiskPerformanceSampler
{
    private const string PhysicalDrivePrefix = "PhysicalDrive";
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint IOCTLStorageGetDeviceNumber = 0x002D1080;
    private const uint IOCTLStorageQueryProperty = 0x002D1400;
    private const uint IOCTLDiskPerformance = 0x00070020;
    private const uint IOCTLDiskGetDriveGeometryEx = 0x000700A0;
    private const int StorageDeviceProperty = 0;
    private const int StorageDeviceIDProperty = 2;
    private const int PropertyStandardQuery = 0;
    private const int StoragePropertyQuerySize = 12;
    private const int StorageDescriptorBufferSize = 4_096;
    private const int StorageDeviceDescriptorMinimumSize = 36;
    private const int StorageDescriptorHeaderSize = 8;
    private const int StorageDeviceIDDescriptorHeaderSize = 12;
    private const int StorageIdentifierHeaderSize = 16;
    private const int MaximumStorageDeviceIDDescriptorSize = 1_048_576;
    private const int StorageIDAssociationDevice = 0;
    private const int StorageIDTypeVendorSpecific = 0;
    private const int StorageIDTypeVendorID = 1;
    private const int StorageIDTypeEUI64 = 2;
    private const int StorageIDTypeNAA = 3;
    private const int StorageIDTypeMD5LogicalUnitIdentifier = 7;
    private const int StorageIDTypeSCSINameString = 8;
    private const int DriveGeometryBufferSize = 256;
    private const int DiskSizeOffset = 24;
    private static readonly TimeSpan PhysicalDiskListLifetime = TimeSpan.FromSeconds(10);
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorNoSuchDevice = 433;
    private const int ErrorDeviceNotConnected = 1167;
    private const uint DriveRemovable = 2;
    private const uint DriveFixed = 3;
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint SemFailCriticalErrors = 0x0001;
    private const int DriveLetterCount = 26;
    private const double HundredNanosecondsPerSecond = TimeSpan.TicksPerSecond;
    private const double HundredNanosecondsPerMillisecond = TimeSpan.TicksPerMillisecond;

    private readonly Dictionary<string, DiskCounterState> _previousCounters =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _activeDeviceIDs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _usedDeviceIDs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _missingDeviceIDs = [];
    private readonly Dictionary<uint, DiskEntry> _disks = [];
    private readonly List<uint> _sampleDiskNumbers = [];
    private readonly List<uint> _staleDiskNumbers = [];
    private readonly List<uint> _parsedDiskNumbers = [];
    private readonly List<DiskPerformanceSnapshot> _snapshots = [];
    private readonly VolumeRoot?[] _volumeRoots = new VolumeRoot?[DriveLetterCount];
    private readonly byte[] _propertyQuery = new byte[StoragePropertyQuerySize];
    private readonly byte[] _deviceDescriptor = new byte[StorageDescriptorBufferSize];
    private readonly byte[] _deviceIDDescriptorHeader = new byte[StorageDescriptorHeaderSize];
    private readonly byte[] _driveGeometry = new byte[DriveGeometryBufferSize];
    private byte[] _deviceIDDescriptor = [];
    private char[] _dosDeviceNames = [];
    private uint[] _physicalDiskNumbers = [];
    private long _physicalDiskNumbersTimestamp;
    private long _generation;

    /// <summary>Captures every exposed physical disk and merges any ready-volume metadata.</summary>
    /// <param name="metadata">The static disk metadata the details of each snapshot combine with.</param>
    public DiskPerformanceSnapshot[] Sample(ReadOnlySpan<DiskDeviceMetadataSnapshot> metadata = default)
    {
        BeginSample();
        _usedDeviceIDs.Clear();
        _activeDeviceIDs.Clear();
        _snapshots.Clear();

        for (int diskIndex = 0; diskIndex < _sampleDiskNumbers.Count; diskIndex++)
        {
            uint physicalDiskNumber = _sampleDiskNumbers[diskIndex];
            DiskEntry disk = _disks[physicalDiskNumber];
            IntPtr diskHandle = OpenDevice(disk.DevicePath);
            bool hasHandle = diskHandle != Kernel32.INVALID_HANDLE_VALUE;
            if (!hasHandle && IsDiskGone(Marshal.GetLastPInvokeError()))
            {
                // Removed since the list was read: no ghost card, and re-read the list next tick
                _physicalDiskNumbersTimestamp = 0;
                continue;
            }

            try
            {
                _snapshots.Add(SampleDisk(disk, diskHandle, hasHandle, metadata));
            }
            finally
            {
                if (hasHandle) Kernel32.CloseHandle(diskHandle);
            }
        }

        RemoveStaleDisks();
        RemoveMissingCounterStates();
        DiskPerformanceSnapshot[] snapshots = [.. _snapshots];
        _snapshots.Clear();
        return snapshots;
    }

    private DiskPerformanceSnapshot SampleDisk(
        DiskEntry disk,
        IntPtr diskHandle,
        bool hasHandle,
        ReadOnlySpan<DiskDeviceMetadataSnapshot> metadata)
    {
        uint physicalDiskNumber = disk.PhysicalDiskNumber;
        DiskIdentity identity = hasHandle
            ? ReadDiskIdentity(diskHandle, disk)
            : disk.GetFallbackIdentity();
        string deviceID = identity.DeviceID;
        if (!_usedDeviceIDs.Add(deviceID))
        {
            deviceID = disk.GetDuplicateDeviceID(deviceID);
            _usedDeviceIDs.Add(deviceID);
        }

        ulong capacityBytes = hasHandle
            ? ReadDiskCapacityBytes(diskHandle, disk.FormattedCapacityBytes)
            : disk.FormattedCapacityBytes;
        bool hasPerformanceSample = false;
        DiskPerformanceDelta delta = default;
        DISK_PERFORMANCE currentCounters = default;
        if (hasHandle && TryReadDiskPerformance(diskHandle, out currentCounters))
        {
            hasPerformanceSample = _previousCounters.TryGetValue(deviceID, out DiskCounterState previous)
                                   && TryCalculatePerformance(
                                       previous.Counters,
                                       currentCounters,
                                       out delta);
            _previousCounters[deviceID] = new DiskCounterState(currentCounters);
            _activeDeviceIDs.Add(deviceID);
        }

        int sortKey = checked((int)Math.Min(physicalDiskNumber, int.MaxValue));
        string volumeNames = disk.GetVolumeNames();
        DiskDeviceMetadataSnapshot matchingMetadata = FindDiskMetadata(metadata, sortKey);
        DiskPerformanceDetailsSnapshot details = DiskPerformanceDetailsFactory.Create(
            deviceID,
            sortKey,
            identity.Name,
            volumeNames,
            disk.FormatDeviceType(
                DiskPerformanceDetailsFactory.GetMatchingMediaKind(sortKey, matchingMetadata),
                identity.DeviceType),
            hasPerformanceSample,
            delta.ActiveTimePercent,
            delta.ReadBytesPerSecond,
            delta.WriteBytesPerSecond,
            delta.AverageResponseTimeMilliseconds,
            capacityBytes,
            disk.FormattedCapacityBytes,
            matchingMetadata);
        return new DiskPerformanceSnapshot(
            deviceID,
            PerformanceDeviceKind.Disk,
            sortKey,
            identity.Name,
            volumeNames,
            identity.DeviceType,
            hasPerformanceSample,
            delta.ActiveTimePercent,
            delta.ReadBytesPerSecond,
            delta.WriteBytesPerSecond,
            delta.AverageResponseTimeMilliseconds,
            currentCounters.QueueDepth,
            capacityBytes,
            disk.FormattedCapacityBytes,
            disk.AvailableBytes)
        {
            Details = details
        };
    }

    private static DiskDeviceMetadataSnapshot FindDiskMetadata(
        ReadOnlySpan<DiskDeviceMetadataSnapshot> metadata,
        int physicalDiskNumber)
    {
        if (physicalDiskNumber < 0)
            return DiskDeviceMetadataSnapshot.Unavailable(0);

        uint expectedDiskNumber = checked((uint)physicalDiskNumber);
        for (int metadataIndex = 0; metadataIndex < metadata.Length; metadataIndex++)
        {
            if (metadata[metadataIndex].PhysicalDiskNumber == expectedDiskNumber)
                return metadata[metadataIndex];
        }

        return DiskDeviceMetadataSnapshot.Unavailable(expectedDiskNumber);
    }

    /// <summary>Calculates disk rates from two cumulative kernel counter snapshots.</summary>
    internal static bool TryCalculatePerformance(
        DiskPerformanceCounters previous,
        DiskPerformanceCounters current,
        out DiskPerformanceDelta delta)
    {
        delta = default;
        if (current.QueryTime <= previous.QueryTime
            || current.BytesRead < previous.BytesRead
            || current.BytesWritten < previous.BytesWritten
            || current.ReadTime < previous.ReadTime
            || current.WriteTime < previous.WriteTime
            || current.IdleTime < previous.IdleTime
            || current.ReadCount < previous.ReadCount
            || current.WriteCount < previous.WriteCount)
            return false;

        long queryTimeDelta = current.QueryTime - previous.QueryTime;
        long idleTimeDelta = Math.Clamp(current.IdleTime - previous.IdleTime, min: 0, queryTimeDelta);
        double elapsedSeconds = queryTimeDelta / HundredNanosecondsPerSecond;
        if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0) return false;

        double activeTimePercent = (1.0 - idleTimeDelta / (double)queryTimeDelta) * 100.0;
        double readBytesPerSecond = (current.BytesRead - previous.BytesRead) / elapsedSeconds;
        double writeBytesPerSecond = (current.BytesWritten - previous.BytesWritten) / elapsedSeconds;
        ulong operationCount = (ulong)(current.ReadCount - previous.ReadCount)
            + current.WriteCount - previous.WriteCount;
        double averageResponseTimeMilliseconds = operationCount == 0
            ? 0
            : (current.ReadTime - previous.ReadTime
               + (current.WriteTime - previous.WriteTime))
              / HundredNanosecondsPerMillisecond
              / operationCount;
        if (!double.IsFinite(activeTimePercent)
            || !double.IsFinite(readBytesPerSecond)
            || !double.IsFinite(writeBytesPerSecond)
            || !double.IsFinite(averageResponseTimeMilliseconds))
            return false;

        delta = new DiskPerformanceDelta(
            Math.Clamp(activeTimePercent, min: 0, max: 100),
            Math.Max(val1: 0, readBytesPerSecond),
            Math.Max(val1: 0, writeBytesPerSecond),
            Math.Max(val1: 0, averageResponseTimeMilliseconds));
        return true;
    }

    /// <summary>Whether opening a PhysicalDrive failed because the disk is no longer there.</summary>
    internal static bool IsDiskGone(int win32Error) =>
        win32Error is ErrorFileNotFound or ErrorPathNotFound or ErrorNoSuchDevice or ErrorDeviceNotConnected;

    /// <summary>
    /// The PhysicalDrive numbers, re-read at most every <see cref="PhysicalDiskListLifetime"/> unless
    /// <paramref name="forceRefresh"/>: listing every DOS device name returns tens of KiB, too much to repeat each
    /// tick. A disk that disappears in between fails to open with a not-found error; it is skipped and the list is
    /// re-read on the next tick.
    /// </summary>
    internal uint[] GetPhysicalDiskNumbers(bool forceRefresh)
    {
        long now = Stopwatch.GetTimestamp();
        if (forceRefresh
            || _physicalDiskNumbersTimestamp == 0
            || Stopwatch.GetElapsedTime(_physicalDiskNumbersTimestamp, now) >= PhysicalDiskListLifetime)
        {
            int characterCount = DosDevices.ListNames(ref _dosDeviceNames);
            _parsedDiskNumbers.Clear();
            AddPhysicalDiskNumbers(_dosDeviceNames.AsSpan(start: 0, characterCount), _parsedDiskNumbers);
            if (!CollectionsMarshal.AsSpan(_parsedDiskNumbers).SequenceEqual(_physicalDiskNumbers))
                _physicalDiskNumbers = [.. _parsedDiskNumbers];
            _physicalDiskNumbersTimestamp = now;
        }

        return _physicalDiskNumbers;
    }

    /// <summary>Collects this sample's disks, PhysicalDrive numbers and ready-volume disks, in disk-number order.</summary>
    private void BeginSample()
    {
        _generation++;
        _sampleDiskNumbers.Clear();
        uint[] physicalDiskNumbers = GetPhysicalDiskNumbers(forceRefresh: false);
        for (int diskIndex = 0; diskIndex < physicalDiskNumbers.Length; diskIndex++)
            _ = GetSampleDisk(physicalDiskNumbers[diskIndex]);

        AddReadyVolumeMetadata();
        _sampleDiskNumbers.Sort();
    }

    private DiskEntry GetSampleDisk(uint physicalDiskNumber)
    {
        if (!_disks.TryGetValue(physicalDiskNumber, out DiskEntry? disk))
        {
            disk = new DiskEntry(physicalDiskNumber);
            _disks.Add(physicalDiskNumber, disk);
        }

        if (disk.Generation != _generation)
        {
            disk.BeginSample(_generation);
            _sampleDiskNumbers.Add(physicalDiskNumber);
        }

        return disk;
    }

    private void RemoveStaleDisks()
    {
        if (_disks.Count == _sampleDiskNumbers.Count) return;

        _staleDiskNumbers.Clear();
        foreach (KeyValuePair<uint, DiskEntry> pair in _disks)
        {
            if (pair.Value.Generation != _generation)
                _staleDiskNumbers.Add(pair.Key);
        }

        for (int staleIndex = 0; staleIndex < _staleDiskNumbers.Count; staleIndex++)
            _disks.Remove(_staleDiskNumbers[staleIndex]);
    }

    /// <summary>Enumerates PhysicalDrive DOS-device names without probing arbitrary indices.</summary>
    internal static uint[] EnumeratePhysicalDiskNumbers()
    {
        char[] deviceNames = [];
        int characterCount = DosDevices.ListNames(ref deviceNames);
        return ParsePhysicalDiskNumbers(deviceNames.AsSpan(start: 0, characterCount));
    }

    /// <summary>Parses, de-duplicates, and sorts PhysicalDrive names from a DOS-device multi-string.</summary>
    internal static uint[] ParsePhysicalDiskNumbers(ReadOnlySpan<char> deviceNames)
    {
        List<uint> physicalDiskNumbers = [];
        AddPhysicalDiskNumbers(deviceNames, physicalDiskNumbers);
        return [.. physicalDiskNumbers];
    }

    private static void AddPhysicalDiskNumbers(ReadOnlySpan<char> deviceNames, List<uint> physicalDiskNumbers)
    {
        int position = 0;
        while (DosDevices.TryReadMultiStringItem(deviceNames, ref position, out ReadOnlySpan<char> deviceName))
        {
            if (deviceName.StartsWith(PhysicalDrivePrefix, StringComparison.OrdinalIgnoreCase)
                && uint.TryParse(
                    deviceName[PhysicalDrivePrefix.Length..],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out uint physicalDiskNumber)
                && !physicalDiskNumbers.Contains(physicalDiskNumber))
                physicalDiskNumbers.Add(physicalDiskNumber);
        }

        physicalDiskNumbers.Sort();
    }

    /// <summary>Adds the size and free space of every ready fixed or removable drive-letter volume to its disk.</summary>
    private void AddReadyVolumeMetadata()
    {
        uint logicalDrives = GetLogicalDrives();
        if (logicalDrives == 0) return;

        // Like DriveInfo, a removable drive without media must not raise a critical-error dialog
        bool hasErrorMode = SetThreadErrorMode(SemFailCriticalErrors, out uint previousErrorMode);
        try
        {
            for (int letterIndex = 0; letterIndex < DriveLetterCount; letterIndex++)
            {
                if ((logicalDrives & (1U << letterIndex)) == 0) continue;

                VolumeRoot volume = _volumeRoots[letterIndex] ??= new VolumeRoot((char)('A' + letterIndex));
                AddVolumeMetadata(volume);
            }
        }
        finally
        {
            if (hasErrorMode) _ = SetThreadErrorMode(previousErrorMode, out _);
        }
    }

    private void AddVolumeMetadata(VolumeRoot volume)
    {
        // NOTE: the drive type needs no I/O, but a readiness check on a disconnected network share blocks for about
        // 21 seconds and stalls every Performance metric, so the type filter must run first
        uint driveType = GetDriveTypeW(volume.RootPath);
        if (driveType is not (DriveFixed or DriveRemovable) || !IsReady(volume.RootPath)) return;

        IntPtr volumeHandle = OpenDevice(volume.DevicePath);
        if (volumeHandle == Kernel32.INVALID_HANDLE_VALUE) return;

        STORAGE_DEVICE_NUMBER deviceNumber;
        try
        {
            if (!TryReadStorageDeviceNumber(volumeHandle, out deviceNumber)) return;
        }
        finally
        {
            Kernel32.CloseHandle(volumeHandle);
        }

        DiskEntry disk = GetSampleDisk(deviceNumber.DeviceNumber);
        if (!GetDiskFreeSpaceExW(
                volume.RootPath,
                out ulong availableBytes,
                out ulong totalBytes,
                out _))
        {
            // A volume can be removed or become unavailable during enumeration
            TADNLog.LogDebug(
                $"DiskPerformanceSampler skipped volume '{volume.RootPath}': error {Marshal.GetLastPInvokeError()}");
            return;
        }

        disk.AddVolume(volume.Name, totalBytes, availableBytes);
    }

    private static bool IsReady(string rootPath)
    {
        uint attributes = GetFileAttributesW(rootPath);
        return attributes != InvalidFileAttributes && (attributes & FileAttributeDirectory) != 0;
    }

    private static IntPtr OpenDevice(string path) =>
        CreateFileW(
            path,
            desiredAccess: 0,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            flagsAndAttributes: 0,
            IntPtr.Zero);

    private static bool TryReadStorageDeviceNumber(
        IntPtr handle,
        out STORAGE_DEVICE_NUMBER deviceNumber) =>
        DeviceIoControlStorageDeviceNumber(
            handle,
            IOCTLStorageGetDeviceNumber,
            IntPtr.Zero,
            inputBufferSize: 0,
            out deviceNumber,
            (uint)Marshal.SizeOf<STORAGE_DEVICE_NUMBER>(),
            out uint bytesReturned,
            IntPtr.Zero)
        && bytesReturned >= Marshal.SizeOf<STORAGE_DEVICE_NUMBER>();

    /// <summary>Reads both storage descriptors and decodes the identity only when either differs from last time.</summary>
    private DiskIdentity ReadDiskIdentity(IntPtr handle, DiskEntry disk)
    {
        WritePropertyQuery(StorageDeviceProperty);
        bool hasDeviceDescriptor = DeviceIoControlByteBuffers(
                                       handle,
                                       IOCTLStorageQueryProperty,
                                       _propertyQuery,
                                       (uint)_propertyQuery.Length,
                                       _deviceDescriptor,
                                       (uint)_deviceDescriptor.Length,
                                       out uint bytesReturned,
                                       IntPtr.Zero)
                                   && bytesReturned >= StorageDeviceDescriptorMinimumSize;
        ReadOnlySpan<byte> deviceDescriptor = hasDeviceDescriptor
            ? _deviceDescriptor.AsSpan(start: 0, (int)Math.Min(bytesReturned, (uint)_deviceDescriptor.Length))
            : [];
        int deviceIDDescriptorLength = ReadPage83Descriptor(handle);
        ReadOnlySpan<byte> deviceIDDescriptor = deviceIDDescriptorLength > 0
            ? _deviceIDDescriptor.AsSpan(start: 0, deviceIDDescriptorLength)
            : [];
        if (disk.HasIdentityFor(deviceDescriptor, deviceIDDescriptor)) return disk.Identity;

        string vendor = string.Empty;
        string product = string.Empty;
        string serial = string.Empty;
        string busName = "Disk";
        if (hasDeviceDescriptor)
        {
            vendor = ReadDescriptorString(_deviceDescriptor, bytesReturned, offsetFieldOffset: 12);
            product = ReadDescriptorString(_deviceDescriptor, bytesReturned, offsetFieldOffset: 16);
            serial = ReadDescriptorString(_deviceDescriptor, bytesReturned, offsetFieldOffset: 24);
            busName = ResolveBusType(BitConverter.ToInt32(_deviceDescriptor, startIndex: 28));
        }

        uint physicalDiskNumber = disk.PhysicalDiskNumber;
        string name = string.Join(
            separator: " ",
            new[] { vendor, product }.Where(static value => value.Length > 0));
        if (name.Length == 0)
            name = string.Create(CultureInfo.InvariantCulture, $"Disk {physicalDiskNumber}");

        string page83DeviceID = deviceIDDescriptorLength > 0
                                && TryCreatePage83DeviceID(deviceIDDescriptor, out string vpdDeviceID)
            ? vpdDeviceID
            : string.Empty;
        string deviceID;
        if (page83DeviceID.Length > 0)
            deviceID = page83DeviceID;
        else if (serial.Length > 0)
            deviceID = "disk:" + NormalizeIdentity(busName) + ":" + NormalizeIdentity(serial);
        else
        {
            deviceID = string.Create(
                CultureInfo.InvariantCulture,
                $"disk:physical:{physicalDiskNumber}");
        }

        DiskIdentity identity = new(deviceID, name, busName);
        disk.SetIdentity(identity, deviceDescriptor, deviceIDDescriptor);
        return identity;
    }

    /// <summary>Reads the VPD page 0x83 device-ID descriptor into the reused buffer; returns its length, 0 when absent.</summary>
    private int ReadPage83Descriptor(IntPtr handle)
    {
        WritePropertyQuery(StorageDeviceIDProperty);
        if (!DeviceIoControlByteBuffers(
                handle,
                IOCTLStorageQueryProperty,
                _propertyQuery,
                (uint)_propertyQuery.Length,
                _deviceIDDescriptorHeader,
                (uint)_deviceIDDescriptorHeader.Length,
                out uint headerBytesReturned,
                IntPtr.Zero)
            || headerBytesReturned < StorageDescriptorHeaderSize)
            return 0;

        uint descriptorSize = BinaryPrimitives.ReadUInt32LittleEndian(
            _deviceIDDescriptorHeader.AsSpan(sizeof(uint)));
        if (descriptorSize is < StorageDeviceIDDescriptorHeaderSize
            or > MaximumStorageDeviceIDDescriptorSize)
            return 0;

        if (_deviceIDDescriptor.Length < descriptorSize) _deviceIDDescriptor = new byte[descriptorSize];
        if (!DeviceIoControlByteBuffers(
                handle,
                IOCTLStorageQueryProperty,
                _propertyQuery,
                (uint)_propertyQuery.Length,
                _deviceIDDescriptor,
                descriptorSize,
                out uint bytesReturned,
                IntPtr.Zero))
            return 0;

        return (int)Math.Min(descriptorSize, bytesReturned);
    }

    private void WritePropertyQuery(int propertyID)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_propertyQuery, propertyID);
        BinaryPrimitives.WriteInt32LittleEndian(_propertyQuery.AsSpan(sizeof(int)), PropertyStandardQuery);
    }

    /// <summary>Selects a deterministic device-associated identifier from a VPD page 0x83 descriptor.</summary>
    internal static bool TryCreatePage83DeviceID(
        ReadOnlySpan<byte> descriptor,
        out string deviceID)
    {
        deviceID = string.Empty;
        if (descriptor.Length < StorageDeviceIDDescriptorHeaderSize) return false;

        uint declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[sizeof(uint)..]);
        if (declaredSize < StorageDeviceIDDescriptorHeaderSize
            || declaredSize > descriptor.Length)
            return false;

        uint identifierCount = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[(sizeof(uint) * 2)..]);
        int validLength = checked((int)declaredSize);
        int identifierOffset = StorageDeviceIDDescriptorHeaderSize;
        Page83IdentifierCandidate bestCandidate = default;
        bool hasBestCandidate = false;
        for (uint identifierIndex = 0; identifierIndex < identifierCount; identifierIndex++)
        {
            if (identifierOffset > validLength - StorageIdentifierHeaderSize) return false;

            ReadOnlySpan<byte> identifierHeader = descriptor.Slice(
                identifierOffset,
                StorageIdentifierHeaderSize);
            int codeSet = BinaryPrimitives.ReadInt32LittleEndian(identifierHeader);
            int identifierType = BinaryPrimitives.ReadInt32LittleEndian(identifierHeader[sizeof(int)..]);
            ushort identifierSize = BinaryPrimitives.ReadUInt16LittleEndian(identifierHeader[(sizeof(int) * 2)..]);
            ushort nextOffset = BinaryPrimitives.ReadUInt16LittleEndian(
                identifierHeader[(sizeof(int) * 2 + sizeof(ushort))..]);
            int association = BinaryPrimitives.ReadInt32LittleEndian(identifierHeader[12..]);
            int identifierEnd = checked(identifierOffset + StorageIdentifierHeaderSize + identifierSize);
            if (identifierEnd > validLength) return false;

            int priority = GetPage83IdentifierPriority(identifierType);
            ReadOnlySpan<byte> identifier = descriptor.Slice(
                identifierOffset + StorageIdentifierHeaderSize,
                identifierSize);
            if (association == StorageIDAssociationDevice
                && priority < int.MaxValue
                && ContainsNonzeroByte(identifier))
            {
                string hexadecimalIdentifier = Convert.ToHexString(identifier).ToLowerInvariant();
                Page83IdentifierCandidate candidate = new(
                    priority,
                    identifierType,
                    codeSet,
                    hexadecimalIdentifier);
                if (!hasBestCandidate || candidate.CompareTo(bestCandidate) < 0)
                {
                    bestCandidate = candidate;
                    hasBestCandidate = true;
                }
            }

            if (nextOffset == 0)
            {
                if (identifierIndex + 1 < identifierCount) return false;
                break;
            }

            if (nextOffset < StorageIdentifierHeaderSize + identifierSize
                || nextOffset > validLength - identifierOffset)
                return false;
            identifierOffset += nextOffset;
        }

        if (!hasBestCandidate) return false;
        deviceID = string.Create(
            CultureInfo.InvariantCulture,
            $"disk:vpd83:{bestCandidate.IdentifierType}:{bestCandidate.CodeSet}:{bestCandidate.HexadecimalIdentifier}");
        return true;
    }

    private static int GetPage83IdentifierPriority(int identifierType) => identifierType switch
    {
        StorageIDTypeNAA => 0,
        StorageIDTypeEUI64 => 1,
        StorageIDTypeSCSINameString => 2,
        StorageIDTypeMD5LogicalUnitIdentifier => 3,
        StorageIDTypeVendorID => 4,
        StorageIDTypeVendorSpecific => 5,
        _ => int.MaxValue
    };

    private static bool ContainsNonzeroByte(ReadOnlySpan<byte> value)
    {
        for (int byteIndex = 0; byteIndex < value.Length; byteIndex++)
        {
            if (value[byteIndex] != 0)
                return true;
        }

        return false;
    }

    private static string ReadDescriptorString(byte[] descriptor, uint validLength, int offsetFieldOffset)
    {
        uint stringOffset = BitConverter.ToUInt32(descriptor, offsetFieldOffset);
        if (stringOffset == 0 || stringOffset >= validLength || stringOffset >= descriptor.Length)
            return string.Empty;

        int maximumLength = (int)Math.Min(validLength, (uint)descriptor.Length);
        int end = (int)stringOffset;
        while (end < maximumLength && descriptor[end] != 0)
            end++;
        return Encoding.ASCII.GetString(descriptor, (int)stringOffset, end - (int)stringOffset).Trim();
    }

    private static string NormalizeIdentity(string value)
    {
        StringBuilder normalized = new(value.Length);
        for (int characterIndex = 0; characterIndex < value.Length; characterIndex++)
        {
            char character = char.ToLowerInvariant(value[characterIndex]);
            normalized.Append(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'
                ? character
                : '_');
        }

        return normalized.ToString().Trim('_');
    }

    private static string ResolveBusType(int busType) => busType switch
    {
        1 => "SCSI",
        2 => "ATAPI",
        3 => "ATA",
        4 => "IEEE 1394",
        6 => "Fibre Channel",
        7 => "USB",
        8 => "RAID",
        9 => "iSCSI",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        13 => "MMC",
        14 => "Virtual",
        15 => "File-backed virtual",
        16 => "Storage Spaces",
        17 => "NVMe",
        18 => "SCM",
        19 => "UFS",
        _ => "Disk"
    };

    private ulong ReadDiskCapacityBytes(IntPtr handle, ulong fallback)
    {
        if (!DeviceIoControlOutputBuffer(
                handle,
                IOCTLDiskGetDriveGeometryEx,
                IntPtr.Zero,
                inputBufferSize: 0,
                _driveGeometry,
                (uint)_driveGeometry.Length,
                out uint bytesReturned,
                IntPtr.Zero)
            || bytesReturned < DiskSizeOffset + sizeof(long))
            return fallback;

        return ToUnsigned(BitConverter.ToInt64(_driveGeometry, DiskSizeOffset));
    }

    private static bool TryReadDiskPerformance(
        IntPtr handle,
        out DISK_PERFORMANCE counters) =>
        DeviceIoControlDiskPerformance(
            handle,
            IOCTLDiskPerformance,
            IntPtr.Zero,
            inputBufferSize: 0,
            out counters,
            (uint)Marshal.SizeOf<DISK_PERFORMANCE>(),
            out uint bytesReturned,
            IntPtr.Zero)
        && bytesReturned >= Marshal.SizeOf<DISK_PERFORMANCE>();

    private void RemoveMissingCounterStates()
    {
        if (_previousCounters.Count == _activeDeviceIDs.Count) return;

        _missingDeviceIDs.Clear();
        foreach (string deviceID in _previousCounters.Keys)
        {
            if (!_activeDeviceIDs.Contains(deviceID))
                _missingDeviceIDs.Add(deviceID);
        }

        for (int missingIndex = 0; missingIndex < _missingDeviceIDs.Count; missingIndex++)
            _previousCounters.Remove(_missingDeviceIDs[missingIndex]);
    }

    private static ulong ToUnsigned(long value) => value > 0 ? (ulong)value : 0;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll")]
    private static extern uint GetLogicalDrives();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string rootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string fileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string directoryName,
        out ulong freeBytesAvailableToCaller,
        out ulong totalNumberOfBytes,
        out ulong totalNumberOfFreeBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint newMode, out uint oldMode);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlStorageDeviceNumber(
        IntPtr device,
        uint controlCode,
        IntPtr inputBuffer,
        uint inputBufferSize,
        out STORAGE_DEVICE_NUMBER outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlDiskPerformance(
        IntPtr device,
        uint controlCode,
        IntPtr inputBuffer,
        uint inputBufferSize,
        out DISK_PERFORMANCE outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlByteBuffers(
        IntPtr device,
        uint controlCode,
        byte[] inputBuffer,
        uint inputBufferSize,
        byte[] outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlOutputBuffer(
        IntPtr device,
        uint controlCode,
        IntPtr inputBuffer,
        uint inputBufferSize,
        byte[] outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_DEVICE_NUMBER
    {
        public uint DeviceType;
        public uint DeviceNumber;
        public uint PartitionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DISK_PERFORMANCE
    {
        public long BytesRead;
        public long BytesWritten;
        public long ReadTime;
        public long WriteTime;
        public long IdleTime;
        public uint ReadCount;
        public uint WriteCount;
        public uint QueueDepth;
        public uint SplitCount;
        public long QueryTime;
        public uint StorageDeviceNumber;
        public fixed char StorageManagerName[8];

        public static implicit operator DiskPerformanceCounters(DISK_PERFORMANCE value) => new(
            value.BytesRead,
            value.BytesWritten,
            value.ReadTime,
            value.WriteTime,
            value.IdleTime,
            value.ReadCount,
            value.WriteCount,
            value.QueryTime);
    }

    /// <summary>The cached path strings of one drive letter.</summary>
    private sealed class VolumeRoot(char driveLetter)
    {
        public string RootPath { get; } = string.Concat(driveLetter.ToString(), @":\");
        public string DevicePath { get; } = string.Concat(@"\\.\", driveLetter.ToString(), ":");
        public string Name { get; } = string.Concat(driveLetter.ToString(), ":");
    }

    /// <summary>One physical disk's per-sample volume totals and the strings derived from its unchanged inputs.</summary>
    private sealed class DiskEntry(uint physicalDiskNumber)
    {
        private readonly List<string> _volumeNames = [];
        private string[] _joinedVolumeNames = [];
        private string _volumeNamesText = string.Empty;
        private byte[]? _deviceDescriptor;
        private byte[]? _deviceIDDescriptor;
        private DiskIdentity? _fallbackIdentity;
        private string? _duplicateBaseDeviceID;
        private string _duplicateDeviceID = string.Empty;
        private string? _formattedBusType;
        private DiskMediaKind _formattedMediaKind;
        private string _formattedDeviceType = string.Empty;

        public uint PhysicalDiskNumber { get; } = physicalDiskNumber;

        public string DevicePath { get; } = string.Create(
            CultureInfo.InvariantCulture,
            $@"\\.\PhysicalDrive{physicalDiskNumber}");

        public long Generation { get; private set; }
        public ulong FormattedCapacityBytes { get; private set; }
        public ulong AvailableBytes { get; private set; }
        public DiskIdentity Identity { get; private set; }

        public void BeginSample(long generation)
        {
            Generation = generation;
            _volumeNames.Clear();
            FormattedCapacityBytes = 0;
            AvailableBytes = 0;
        }

        public void AddVolume(string volumeName, ulong formattedCapacityBytes, ulong availableBytes)
        {
            _volumeNames.Add(volumeName);
            FormattedCapacityBytes = SaturatingAdd(FormattedCapacityBytes, formattedCapacityBytes);
            AvailableBytes = SaturatingAdd(AvailableBytes, availableBytes);
        }

        public string GetVolumeNames()
        {
            if (CollectionsMarshal.AsSpan(_volumeNames).SequenceEqual(_joinedVolumeNames)) return _volumeNamesText;

            _joinedVolumeNames = [.. _volumeNames];
            _volumeNamesText = string.Join(separator: ", ", _joinedVolumeNames);
            return _volumeNamesText;
        }

        public bool HasIdentityFor(ReadOnlySpan<byte> deviceDescriptor, ReadOnlySpan<byte> deviceIDDescriptor) =>
            _deviceDescriptor != null
            && deviceDescriptor.SequenceEqual(_deviceDescriptor)
            && deviceIDDescriptor.SequenceEqual(_deviceIDDescriptor);

        public void SetIdentity(
            DiskIdentity identity,
            ReadOnlySpan<byte> deviceDescriptor,
            ReadOnlySpan<byte> deviceIDDescriptor)
        {
            Identity = identity;
            _deviceDescriptor = deviceDescriptor.ToArray();
            _deviceIDDescriptor = deviceIDDescriptor.ToArray();
        }

        public DiskIdentity GetFallbackIdentity() =>
            _fallbackIdentity ??= DiskIdentity.Fallback(PhysicalDiskNumber);

        /// <summary>Distinguishes a device ID that an earlier disk of this sample already uses.</summary>
        public string GetDuplicateDeviceID(string deviceID)
        {
            if (string.Equals(deviceID, _duplicateBaseDeviceID, StringComparison.Ordinal)) return _duplicateDeviceID;

            _duplicateBaseDeviceID = deviceID;
            _duplicateDeviceID = string.Create(
                CultureInfo.InvariantCulture,
                $"{deviceID}:physical:{PhysicalDiskNumber}");
            return _duplicateDeviceID;
        }

        public string FormatDeviceType(DiskMediaKind mediaKind, string busType)
        {
            if (mediaKind == _formattedMediaKind
                && string.Equals(busType, _formattedBusType, StringComparison.Ordinal))
                return _formattedDeviceType;

            _formattedMediaKind = mediaKind;
            _formattedBusType = busType;
            _formattedDeviceType = DiskPerformanceDetailsFactory.FormatDeviceType(mediaKind, busType);
            return _formattedDeviceType;
        }

        private static ulong SaturatingAdd(ulong left, ulong right) =>
            left > ulong.MaxValue - right ? ulong.MaxValue : left + right;
    }

    private readonly record struct Page83IdentifierCandidate(
        int Priority,
        int IdentifierType,
        int CodeSet,
        string HexadecimalIdentifier)
    {
        public int CompareTo(Page83IdentifierCandidate other)
        {
            int comparison = Priority.CompareTo(other.Priority);
            if (comparison != 0) return comparison;
            comparison = IdentifierType.CompareTo(other.IdentifierType);
            if (comparison != 0) return comparison;
            comparison = CodeSet.CompareTo(other.CodeSet);
            return comparison != 0
                ? comparison
                : StringComparer.Ordinal.Compare(HexadecimalIdentifier, other.HexadecimalIdentifier);
        }
    }

    private readonly record struct DiskIdentity(string DeviceID, string Name, string DeviceType)
    {
        public static DiskIdentity Fallback(uint physicalDiskNumber) => new(
            string.Create(CultureInfo.InvariantCulture, $"disk:physical:{physicalDiskNumber}"),
            string.Create(CultureInfo.InvariantCulture, $"Disk {physicalDiskNumber}"),
            DeviceType: "Disk");
    }

    private readonly record struct DiskCounterState(DiskPerformanceCounters Counters);
}

internal readonly record struct DiskPerformanceCounters(
    long BytesRead,
    long BytesWritten,
    long ReadTime,
    long WriteTime,
    long IdleTime,
    uint ReadCount,
    uint WriteCount,
    long QueryTime);

internal readonly record struct DiskPerformanceDelta(
    double ActiveTimePercent,
    double ReadBytesPerSecond,
    double WriteBytesPerSecond,
    double AverageResponseTimeMilliseconds);
