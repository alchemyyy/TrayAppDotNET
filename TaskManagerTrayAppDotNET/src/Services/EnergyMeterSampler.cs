using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TaskManagerTrayAppDotNET.Services;

/// <summary>
/// Reads every channel of Windows' Energy Meter Interface (EMI), as Chromium's <c>energy_metrics_provider_win.cc</c>
/// does. The processor power driver exposes one EMI device per core, each repeating the socket-wide channels; other
/// drivers may add devices of their own. The package channel (<c>RAPL_Package0_PKG</c>, or an AMD APU's socket
/// channel) gives CPU package power, and the rest become rails: cores, integrated graphics, memory, SoC, and any
/// channel under its own name. EMI needs no elevation and no third-party driver. Power is the energy difference
/// between two samples over the driver's own timestamps.
/// </summary>
internal sealed class EnergyMeterSampler : IDisposable
{
    // emi.h: CTL_CODE(FILE_DEVICE_UNKNOWN, n, METHOD_BUFFERED, FILE_READ_ACCESS)
    private const uint IOCTLEMIGetVersion = 0x00224000;
    private const uint IOCTLEMIGetMetadataSize = 0x00224004;
    private const uint IOCTLEMIGetMetadata = 0x00224008;
    private const uint IOCTLEMIGetMeasurement = 0x0022400C;
    private const ushort EMIVersion1 = 1;
    private const ushort EMIVersion2 = 2;
    private const int EMINameBytes = 16 * sizeof(char);
    private const int ChannelMeasurementBytes = 2 * sizeof(ulong);
    private const int MaximumMetadataBytes = 64 * 1024;

    // EMI_METADATA_V1: MeasurementUnit, HardwareOEM, HardwareModel, HardwareRevision, MeteredHardwareNameSize
    private const int MetadataV1NameSizeOffset = sizeof(int) + 2 * EMINameBytes + sizeof(ushort);
    private const int MetadataV1NameOffset = MetadataV1NameSizeOffset + sizeof(ushort);

    // EMI_METADATA_V2: HardwareOEM, HardwareModel, HardwareRevision, ChannelCount, then packed EMI_CHANNEL_V2s
    private const int MetadataV2ChannelCountOffset = 2 * EMINameBytes + sizeof(ushort);
    private const int MetadataV2ChannelsOffset = MetadataV2ChannelCountOffset + sizeof(ushort);
    private const int ChannelV2NameOffset = sizeof(int) + sizeof(ushort);

    private const uint GenericRead = 0x80000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const int ConfigManagerSuccess = 0;
    private const int ConfigManagerBufferSmall = 0x1A;
    private const uint InterfaceListPresent = 0;

    // 1 pWh = 3.6e-9 J and the EMI timestamps count 100 ns intervals
    private const double JoulesPerPicowattHour = 3.6e-9;
    private const double SecondsPerTimeUnit = 1e-7;

    private const string RAPLPackagePrefix = "RAPL_Package";
    private const string EnergySuffix = " Energy";

    private static readonly Guid EnergyMeterInterface = new("45bd8344-7ed6-49cf-a440-c276c933b053");

    private static readonly string[] SocketChannelNames = ["Current Socket Energy", "Apu Energy"];

    private MeterDevice[] _devices = [];
    private Channel[] _channels = [];
    private int[] _packageChannels = [];
    private RailPlan[] _rails = [];
    private bool _initialized;
    private bool _disposed;

    /// <summary>
    /// Returns the package power and every rail since the previous call. The first call, a counter reset, and a gap
    /// longer than <paramref name="maximumSampleSpan"/> (sleep, a stalled sampler) only re-establish the baseline. A
    /// channel whose counter has not moved since the meter was opened reports no power: the hardware does not meter
    /// it.
    /// </summary>
    public bool TrySample(
        TimeSpan maximumSampleSpan,
        out double packageWatts,
        out ReadOnlyMemory<EnergyMeterRailSnapshot> rails)
    {
        packageWatts = 0;
        rails = ReadOnlyMemory<EnergyMeterRailSnapshot>.Empty;
        if (_disposed) return false;

        if (!_initialized)
        {
            _initialized = true;
            Open();
        }

        if (_channels.Length == 0) return false;

        foreach (MeterDevice device in _devices)
            device.Read();

        foreach (Channel channel in _channels)
            channel.Sample(maximumSampleSpan);

        if (_rails.Length > 0)
        {
            EnergyMeterRailSnapshot[] railSnapshots = new EnergyMeterRailSnapshot[_rails.Length];
            for (int railIndex = 0; railIndex < _rails.Length; railIndex++)
            {
                RailPlan rail = _rails[railIndex];
                bool hasPower = TrySum(rail.Channels, out double railWatts);
                railSnapshots[railIndex] = new EnergyMeterRailSnapshot(
                    rail.Kind,
                    rail.Name,
                    hasPower,
                    hasPower ? railWatts : 0);
            }

            rails = railSnapshots;
        }

        return TrySum(_packageChannels, out packageWatts);
    }

    private bool TrySum(int[] channelIndexes, out double watts)
    {
        watts = 0;
        if (channelIndexes.Length == 0) return false;

        foreach (int channelIndex in channelIndexes)
        {
            Channel channel = _channels[channelIndex];
            if (!channel.HasPower) return false;

            watts += channel.Watts;
        }

        return true;
    }

    /// <summary>Converts two cumulative picowatt-hour readings and their 100 ns timestamps to watts.</summary>
    internal static bool TryCalculateWatts(
        ulong previousEnergy,
        ulong previousTime,
        ulong energy,
        ulong time,
        TimeSpan maximumSampleSpan,
        out double watts)
    {
        watts = 0;
        if (time <= previousTime || energy < previousEnergy) return false;

        ulong elapsed = time - previousTime;
        if (elapsed > (ulong)maximumSampleSpan.Ticks) return false;

        watts = (energy - previousEnergy) * JoulesPerPicowattHour / (elapsed * SecondsPerTimeUnit);
        return double.IsFinite(watts);
    }

    /// <summary>Reads the channel names from an <c>EMI_METADATA_V1</c> or <c>EMI_METADATA_V2</c> buffer.</summary>
    internal static string[] ParseChannelNames(ReadOnlySpan<byte> metadata, ushort version)
    {
        if (version == EMIVersion1)
        {
            if (metadata.Length < MetadataV1NameOffset) return [];

            int nameBytes = BinaryPrimitives.ReadUInt16LittleEndian(metadata[MetadataV1NameSizeOffset..]);
            return metadata.Length - MetadataV1NameOffset < nameBytes
                ? []
                : [DecodeName(metadata.Slice(MetadataV1NameOffset, nameBytes))];
        }

        if (version != EMIVersion2 || metadata.Length < MetadataV2ChannelsOffset) return [];

        int channelCount = BinaryPrimitives.ReadUInt16LittleEndian(metadata[MetadataV2ChannelCountOffset..]);
        string[] names = new string[channelCount];
        int offset = MetadataV2ChannelsOffset;
        for (int channelIndex = 0; channelIndex < channelCount; channelIndex++)
        {
            if (metadata.Length - offset < ChannelV2NameOffset) return [];

            int nameBytes = BinaryPrimitives.ReadUInt16LittleEndian(metadata[(offset + sizeof(int))..]);
            int nameOffset = offset + ChannelV2NameOffset;
            if (metadata.Length - nameOffset < nameBytes) return [];

            names[channelIndex] = DecodeName(metadata.Slice(nameOffset, nameBytes));
            offset = nameOffset + nameBytes;
        }

        return names;
    }

    /// <summary>
    /// Picks the channel that covers the whole package: Intel's and AMD's <c>RAPL_PackageN_PKG</c>, or the socket
    /// channel AMD APUs report instead. Per-core, DRAM and voltage-rail channels are parts of it and never summed.
    /// </summary>
    internal static int SelectPackageChannel(ReadOnlySpan<string> channelNames)
    {
        for (int channelIndex = 0; channelIndex < channelNames.Length; channelIndex++)
        {
            if (IsRAPLChannel(channelNames[channelIndex], suffix: "_PKG")) return channelIndex;
        }

        foreach (string socketChannelName in SocketChannelNames)
        {
            for (int channelIndex = 0; channelIndex < channelNames.Length; channelIndex++)
            {
                if (string.Equals(channelNames[channelIndex], socketChannelName, StringComparison.OrdinalIgnoreCase))
                    return channelIndex;
            }
        }

        return -1;
    }

    /// <summary>
    /// Groups the channels that are not the package into rails, in display order: cores, graphics, memory and SoC,
    /// then every other channel under its own name. Cores come from the first source present, <c>PP0</c>, then AMD's
    /// <c>VDDCR_VDD</c> core voltage rail, then the per-core channels summed, since each covers the next.
    /// </summary>
    internal static RailPlan[] PlanRails(ReadOnlySpan<string> channelNames, ReadOnlySpan<bool> isPackage)
    {
        List<int>[] cores = [[], [], []];
        List<int> graphics = [];
        List<int> memory = [];
        List<int> soc = [];
        List<RailPlan> others = [];
        for (int channelIndex = 0; channelIndex < channelNames.Length; channelIndex++)
        {
            if (isPackage[channelIndex]) continue;

            string name = channelNames[channelIndex];
            if (IsRAPLChannel(name, suffix: "_PP0")) cores[0].Add(channelIndex);
            else if (string.Equals(name, "VDDCR_VDD Energy", StringComparison.OrdinalIgnoreCase))
                cores[1].Add(channelIndex);
            else if (IsRAPLCoreChannel(name)) cores[2].Add(channelIndex);
            else if (IsRAPLChannel(name, suffix: "_PP1")) graphics.Add(channelIndex);
            else if (IsRAPLChannel(name, suffix: "_DRAM")) memory.Add(channelIndex);
            else if (string.Equals(name, "VDDCR_SOC Energy", StringComparison.OrdinalIgnoreCase))
                soc.Add(channelIndex);
            else others.Add(new RailPlan(EnergyMeterRailKind.Other, GetDisplayName(name), [channelIndex]));
        }

        List<RailPlan> rails = [];
        foreach (List<int> coreSource in cores)
        {
            if (coreSource.Count == 0) continue;

            rails.Add(new RailPlan(EnergyMeterRailKind.Cores, string.Empty, [.. coreSource]));
            break;
        }

        if (graphics.Count > 0) rails.Add(new RailPlan(EnergyMeterRailKind.Graphics, string.Empty, [.. graphics]));
        if (memory.Count > 0) rails.Add(new RailPlan(EnergyMeterRailKind.Memory, string.Empty, [.. memory]));
        if (soc.Count > 0) rails.Add(new RailPlan(EnergyMeterRailKind.SoC, string.Empty, [.. soc]));
        rails.AddRange(others);
        return [.. rails];
    }

    // "RAPL_Package<N><suffix>"
    private static bool IsRAPLChannel(string name, string suffix)
    {
        if (name.Length <= RAPLPackagePrefix.Length + suffix.Length
            || !name.StartsWith(RAPLPackagePrefix, StringComparison.OrdinalIgnoreCase)
            || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;

        return IsAsciiDigits(name.AsSpan(
            RAPLPackagePrefix.Length,
            name.Length - RAPLPackagePrefix.Length - suffix.Length));
    }

    // "RAPL_Package<N>_Core<M>_CORE"
    private static bool IsRAPLCoreChannel(string name)
    {
        const string coreInfix = "_Core";
        const string suffix = "_CORE";
        if (!name.StartsWith(RAPLPackagePrefix, StringComparison.OrdinalIgnoreCase)
            || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;

        ReadOnlySpan<char> middle = name.AsSpan(
            RAPLPackagePrefix.Length,
            Math.Max(0, name.Length - RAPLPackagePrefix.Length - suffix.Length));
        int infix = middle.IndexOf(coreInfix, StringComparison.OrdinalIgnoreCase);
        return infix > 0
               && IsAsciiDigits(middle[..infix])
               && IsAsciiDigits(middle[(infix + coreInfix.Length)..]);
    }

    private static bool IsAsciiDigits(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return false;

        foreach (char character in text)
        {
            if (!char.IsAsciiDigit(character)) return false;
        }

        return true;
    }

    // "Apu Energy" reads as "Apu"; every EMI channel counts energy, so the suffix says nothing
    private static string GetDisplayName(string channelName) =>
        channelName.Length > EnergySuffix.Length
        && channelName.EndsWith(EnergySuffix, StringComparison.OrdinalIgnoreCase)
            ? channelName[..^EnergySuffix.Length].TrimEnd()
            : channelName;

    private static string DecodeName(ReadOnlySpan<byte> name) =>
        Encoding.Unicode.GetString(name[..(name.Length & ~1)]).TrimEnd('\0').Trim();

    private void Open()
    {
        List<MeterDevice> devices = [];
        List<Channel> channels = [];
        List<string> names = [];
        List<bool> isPackage = [];
        HashSet<string> seenNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (string devicePath in ReadInterfacePaths())
        {
            SafeFileHandle handle = CreateFileW(
                devicePath,
                GenericRead,
                FileShareReadWrite,
                IntPtr.Zero,
                OpenExisting,
                flagsAndAttributes: 0,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                continue;
            }

            string[] deviceNames = ReadChannelNames(handle);
            int packageIndex = SelectPackageChannel(deviceNames);
            MeterDevice device = new(handle, deviceNames.Length);
            bool addedChannel = false;
            for (int channelIndex = 0; channelIndex < deviceNames.Length; channelIndex++)
            {
                // Every core's device repeats the socket-wide channels; count each once
                string name = deviceNames[channelIndex];
                if (name.Length == 0 || !seenNames.Add(name)) continue;

                channels.Add(new Channel(device, channelIndex));
                names.Add(name);
                isPackage.Add(channelIndex == packageIndex);
                addedChannel = true;
            }

            if (addedChannel) devices.Add(device);
            else handle.Dispose();
        }

        List<int> packageChannels = [];
        for (int channelIndex = 0; channelIndex < isPackage.Count; channelIndex++)
        {
            if (isPackage[channelIndex]) packageChannels.Add(channelIndex);
        }

        _devices = [.. devices];
        _channels = [.. channels];
        _packageChannels = [.. packageChannels];
        _rails = PlanRails(
            CollectionsMarshal.AsSpan(names),
            CollectionsMarshal.AsSpan(isPackage));
    }

    private static string[] ReadChannelNames(SafeFileHandle device)
    {
        byte[] versionBuffer = new byte[sizeof(ushort)];
        if (!Query(device, IOCTLEMIGetVersion, versionBuffer, out int versionBytes) || versionBytes < sizeof(ushort))
            return [];

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(versionBuffer);
        if (version is not (EMIVersion1 or EMIVersion2)) return [];

        byte[] sizeBuffer = new byte[sizeof(uint)];
        if (!Query(device, IOCTLEMIGetMetadataSize, sizeBuffer, out int sizeBytes) || sizeBytes < sizeof(uint))
            return [];

        uint metadataSize = BinaryPrimitives.ReadUInt32LittleEndian(sizeBuffer);
        if (metadataSize is 0 or > MaximumMetadataBytes) return [];

        byte[] metadata = new byte[metadataSize];
        return Query(device, IOCTLEMIGetMetadata, metadata, out int metadataBytes)
            ? ParseChannelNames(metadata.AsSpan(0, metadataBytes), version)
            : [];
    }

    private static bool Query(SafeFileHandle device, uint controlCode, byte[] output, out int bytesReturned)
    {
        bool result = DeviceIoControl(
            device,
            controlCode,
            IntPtr.Zero,
            inputBufferSize: 0,
            output,
            (uint)output.Length,
            out uint returned,
            IntPtr.Zero);
        bytesReturned = (int)Math.Min(returned, (uint)output.Length);
        return result;
    }

    private static List<string> ReadInterfacePaths()
    {
        Guid interfaceClass = EnergyMeterInterface;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_Interface_List_SizeW(out uint length, ref interfaceClass, deviceID: null, InterfaceListPresent)
                    != ConfigManagerSuccess
                || length <= 1)
                return [];

            char[] buffer = new char[length];
            int result = CM_Get_Device_Interface_ListW(ref interfaceClass, deviceID: null, buffer, length, InterfaceListPresent);
            if (result == ConfigManagerBufferSmall) continue;
            if (result != ConfigManagerSuccess) return [];

            List<string> paths = [];
            int start = 0;
            for (int index = 0; index < buffer.Length; index++)
            {
                if (buffer[index] != '\0') continue;
                if (index == start) break;

                paths.Add(new string(buffer, start, index - start));
                start = index + 1;
            }

            return paths;
        }

        return [];
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        foreach (MeterDevice device in _devices)
            device.Dispose();
        _devices = [];
        _channels = [];
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        IntPtr inputBuffer,
        uint inputBufferSize,
        [Out] byte[] outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(
        out uint length,
        ref Guid interfaceClass,
        string? deviceID,
        uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(
        ref Guid interfaceClass,
        string? deviceID,
        [Out] char[] buffer,
        uint bufferLength,
        uint flags);

    /// <summary>One rail: its kind, the name an <see cref="EnergyMeterRailKind.Other"/> channel shows, its channels.</summary>
    internal sealed record RailPlan(EnergyMeterRailKind Kind, string Name, int[] Channels);

    /// <summary>One open EMI device and the latest reading of all its channels, taken once per sample.</summary>
    private sealed class MeterDevice(SafeFileHandle handle, int channelCount) : IDisposable
    {
        private readonly byte[] _measurement = new byte[channelCount * ChannelMeasurementBytes];
        private int _bytesRead;

        public void Read()
        {
            if (!Query(handle, IOCTLEMIGetMeasurement, _measurement, out _bytesRead)) _bytesRead = 0;
        }

        public bool TryGet(int channelIndex, out ulong energy, out ulong time)
        {
            energy = 0;
            time = 0;
            if (_bytesRead < (channelIndex + 1) * ChannelMeasurementBytes) return false;

            ReadOnlySpan<byte> channel = _measurement.AsSpan(channelIndex * ChannelMeasurementBytes);
            energy = BinaryPrimitives.ReadUInt64LittleEndian(channel);
            time = BinaryPrimitives.ReadUInt64LittleEndian(channel[sizeof(ulong)..]);
            return true;
        }

        public void Dispose() => handle.Dispose();
    }

    /// <summary>One distinct channel and its cumulative reading at the previous sample.</summary>
    private sealed class Channel(MeterDevice device, int channelIndex)
    {
        private ulong _energy;
        private ulong _time;
        private ulong _firstEnergy;
        private bool _hasBaseline;
        private bool _hasFirstEnergy;
        private bool _hasAdvanced;

        public bool HasPower { get; private set; }
        public double Watts { get; private set; }

        public void Sample(TimeSpan maximumSampleSpan)
        {
            HasPower = false;
            Watts = 0;
            if (!device.TryGet(channelIndex, out ulong energy, out ulong time))
            {
                _hasBaseline = false;
                return;
            }

            if (!_hasFirstEnergy)
            {
                _hasFirstEnergy = true;
                _firstEnergy = energy;
            }

            // A channel the hardware does not meter stays at its first value; it reports nothing, never zero watts
            _hasAdvanced |= energy != _firstEnergy;
            if (_hasBaseline
                && _hasAdvanced
                && TryCalculateWatts(_energy, _time, energy, time, maximumSampleSpan, out double watts))
            {
                HasPower = true;
                Watts = watts;
            }

            _energy = energy;
            _time = time;
            _hasBaseline = true;
        }
    }
}
