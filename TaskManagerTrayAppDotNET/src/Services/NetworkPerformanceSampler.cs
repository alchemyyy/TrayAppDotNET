using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace TaskManagerTrayAppDotNET.Services;

/// <summary>Samples connected hardware network interfaces through the Windows IP Helper table.</summary>
internal sealed unsafe class NetworkPerformanceSampler
{
    private const uint NoError = 0;
    private const uint IfOperStatusUp = 1;
    private const uint IfTypeSoftwareLoopback = 24;
    private const uint IfTypeTunnel = 131;
    private const byte HardwareInterfaceFlag = 1 << 0;
    private const byte FilterInterfaceFlag = 1 << 1;
    private const byte ConnectorPresentFlag = 1 << 2;
    private const byte NotMediaConnectedFlag = 1 << 4;
    private const byte EndPointInterfaceFlag = 1 << 7;
    private const int MaximumInterfaceCount = 16_384;
    private const int InterfaceStringLength = 257;
    private const int PhysicalAddressLength = 32;

    private static readonly int InterfaceTableOffset =
        checked((int)Marshal.OffsetOf<MIB_IF_TABLE2_HEADER>(nameof(MIB_IF_TABLE2_HEADER.FirstRow)));

    // One entry per interface identity keeps its device ID, display strings and counters between samples
    private readonly Dictionary<NetworkInterfaceKey, NetworkInterfaceState> _interfaces = [];
    private readonly List<NetworkInterfaceKey> _missingInterfaces = [];
    private readonly List<NetworkCandidate> _candidates = [];
    private long _generation;
    private int _activeInterfaceCount;

    /// <summary>Captures connected hardware interfaces and excludes filters, tunnels, and endpoints.</summary>
    public NetworkPerformanceSnapshot[] Sample(long timestamp)
    {
        _generation++;
        _activeInterfaceCount = 0;
        _candidates.Clear();

        uint status = GetIfTable2(out IntPtr table);
        if (status != NoError)
            throw new Win32Exception(checked((int)status));
        if (table == IntPtr.Zero)
            throw new InvalidOperationException("GetIfTable2 returned a null interface table.");

        try
        {
            uint nativeInterfaceCount = *(uint*)table;
            if (nativeInterfaceCount > MaximumInterfaceCount)
                throw new InvalidOperationException("GetIfTable2 returned an invalid interface count.");

            int interfaceCount = checked((int)nativeInterfaceCount);
            byte* firstRow = (byte*)table + InterfaceTableOffset;
            for (int interfaceIndex = 0; interfaceIndex < interfaceCount; interfaceIndex++)
            {
                MIB_IF_ROW2 row = *(MIB_IF_ROW2*)(firstRow + interfaceIndex * sizeof(MIB_IF_ROW2));
                byte flags = row.InterfaceAndOperStatusFlags;
                if (!IsMeaningfulInterface(
                        row.Type,
                        (flags & HardwareInterfaceFlag) != 0,
                        (flags & FilterInterfaceFlag) != 0,
                        (flags & ConnectorPresentFlag) != 0,
                        (flags & NotMediaConnectedFlag) != 0,
                        (flags & EndPointInterfaceFlag) != 0,
                        row.OperStatus == IfOperStatusUp))
                    continue;

                NetworkInterfaceState state = GetInterfaceState(row.InterfaceGuid, row.InterfaceLUID);
                long bytesReceived = ToSignedCounter(row.InOctets);
                long bytesSent = ToSignedCounter(row.OutOctets);
                double receiveBytesPerSecond = 0;
                double sendBytesPerSecond = 0;
                bool hasThroughputSample = state.HasCounters
                                           && TryCalculateThroughput(
                                               state.Counters.BytesReceived,
                                               state.Counters.BytesSent,
                                               state.Counters.Timestamp,
                                               bytesReceived,
                                               bytesSent,
                                               timestamp,
                                               out receiveBytesPerSecond,
                                               out sendBytesPerSecond);
                if (!hasThroughputSample)
                {
                    receiveBytesPerSecond = 0;
                    sendBytesPerSecond = 0;
                }

                state.Counters = new NetworkCounterState(
                    bytesReceived,
                    bytesSent,
                    timestamp);
                state.HasCounters = true;
                if (state.Generation != _generation)
                {
                    state.Generation = _generation;
                    _activeInterfaceCount++;
                }

                state.UpdateText(row.Alias, row.Description, row.Type);
                _candidates.Add(new NetworkCandidate(
                    state.DeviceID,
                    state.Name,
                    state.Description,
                    state.InterfaceType,
                    hasThroughputSample,
                    receiveBytesPerSecond,
                    sendBytesPerSecond,
                    ToSignedCounter(Math.Max(row.ReceiveLinkSpeed, row.TransmitLinkSpeed)),
                    bytesReceived,
                    bytesSent));
            }
        }
        finally
        {
            FreeMibTable(table);
        }

        RemoveMissingCounterStates();
        _candidates.Sort(static (left, right) =>
        {
            int nameComparison = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return nameComparison != 0
                ? nameComparison
                : StringComparer.OrdinalIgnoreCase.Compare(left.DeviceID, right.DeviceID);
        });

        NetworkPerformanceSnapshot[] snapshots = new NetworkPerformanceSnapshot[_candidates.Count];
        for (int candidateIndex = 0; candidateIndex < _candidates.Count; candidateIndex++)
        {
            NetworkCandidate candidate = _candidates[candidateIndex];
            snapshots[candidateIndex] = new NetworkPerformanceSnapshot(
                candidate.DeviceID,
                PerformanceDeviceKind.Network,
                candidateIndex,
                candidate.Name,
                candidate.Description,
                candidate.InterfaceType,
                IsOperational: true,
                candidate.HasThroughputSample,
                candidate.ReceiveBytesPerSecond,
                candidate.SendBytesPerSecond,
                candidate.LinkSpeedBitsPerSecond,
                candidate.TotalBytesReceived,
                candidate.TotalBytesSent);
        }

        return snapshots;
    }

    /// <summary>Decides whether structured IP Helper metadata represents a useful connected adapter.</summary>
    internal static bool IsMeaningfulInterface(
        uint interfaceType,
        bool isHardwareInterface,
        bool isFilterInterface,
        bool isConnectorPresent,
        bool isMediaDisconnected,
        bool isEndPointInterface,
        bool isOperational)
    {
        if (interfaceType is IfTypeSoftwareLoopback or IfTypeTunnel) return false;
        return isHardwareInterface
               && !isFilterInterface
               && isConnectorPresent
               && !isMediaDisconnected
               && !isEndPointInterface
               && isOperational;
    }

    /// <summary>Calculates byte rates while rejecting counter resets and invalid intervals.</summary>
    internal static bool TryCalculateThroughput(
        long previousBytesReceived,
        long previousBytesSent,
        long previousTimestamp,
        long currentBytesReceived,
        long currentBytesSent,
        long currentTimestamp,
        out double receiveBytesPerSecond,
        out double sendBytesPerSecond)
    {
        receiveBytesPerSecond = 0;
        sendBytesPerSecond = 0;
        if (previousBytesReceived < 0
            || previousBytesSent < 0
            || currentBytesReceived < previousBytesReceived
            || currentBytesSent < previousBytesSent
            || currentTimestamp <= previousTimestamp)
            return false;

        double elapsedSeconds = (currentTimestamp - previousTimestamp) / (double)Stopwatch.Frequency;
        if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0) return false;

        receiveBytesPerSecond = (currentBytesReceived - previousBytesReceived) / elapsedSeconds;
        sendBytesPerSecond = (currentBytesSent - previousBytesSent) / elapsedSeconds;
        return double.IsFinite(receiveBytesPerSecond)
               && double.IsFinite(sendBytesPerSecond)
               && receiveBytesPerSecond >= 0
               && sendBytesPerSecond >= 0;
    }

    private NetworkInterfaceState GetInterfaceState(Guid interfaceGuid, ulong interfaceLUID)
    {
        // The device ID derives from the GUID alone when there is one, otherwise from the LUID
        NetworkInterfaceKey key = interfaceGuid != Guid.Empty
            ? new NetworkInterfaceKey(interfaceGuid, InterfaceLUID: 0)
            : new NetworkInterfaceKey(Guid.Empty, interfaceLUID);
        if (_interfaces.TryGetValue(key, out NetworkInterfaceState? state)) return state;

        state = new NetworkInterfaceState(CreateDeviceID(interfaceGuid, interfaceLUID));
        _interfaces.Add(key, state);
        return state;
    }

    private static string CreateDeviceID(Guid interfaceGuid, ulong interfaceLUID) =>
        interfaceGuid != Guid.Empty
            ? "network:" + interfaceGuid.ToString("D").ToLowerInvariant()
            : string.Create(
                CultureInfo.InvariantCulture,
                $"network:luid:{interfaceLUID:x16}");

    private static string ResolveDisplayName(string alias, string description)
    {
        if (!string.IsNullOrWhiteSpace(alias)) return alias.Trim();
        if (!string.IsNullOrWhiteSpace(description)) return description.Trim();
        return "Network adapter";
    }

    private static ReadOnlySpan<char> ReadFixedText(char* value, int maximumLength)
    {
        int length = 0;
        while (length < maximumLength && value[length] != '\0')
            length++;
        return new ReadOnlySpan<char>(value, length).Trim();
    }

    private static long ToSignedCounter(ulong value) =>
        value > long.MaxValue ? long.MaxValue : (long)value;

    private void RemoveMissingCounterStates()
    {
        if (_interfaces.Count == _activeInterfaceCount) return;

        _missingInterfaces.Clear();
        foreach (KeyValuePair<NetworkInterfaceKey, NetworkInterfaceState> pair in _interfaces)
        {
            if (pair.Value.Generation != _generation)
                _missingInterfaces.Add(pair.Key);
        }

        for (int missingIndex = 0; missingIndex < _missingInterfaces.Count; missingIndex++)
            _interfaces.Remove(_missingInterfaces[missingIndex]);
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIfTable2(out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_IF_TABLE2_HEADER
    {
        public uint InterfaceCount;
        public MIB_IF_ROW2 FirstRow;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MIB_IF_ROW2
    {
        public ulong InterfaceLUID;
        public uint InterfaceIndex;
        public Guid InterfaceGuid;
        public fixed char Alias[InterfaceStringLength];
        public fixed char Description[InterfaceStringLength];
        public uint PhysicalAddressByteCount;
        public fixed byte PhysicalAddress[PhysicalAddressLength];
        public fixed byte PermanentPhysicalAddress[PhysicalAddressLength];
        public uint MTU;
        public uint Type;
        public uint TunnelType;
        public uint MediaType;
        public uint PhysicalMediumType;
        public uint AccessType;
        public uint DirectionType;
        public byte InterfaceAndOperStatusFlags;
        public uint OperStatus;
        public uint AdminStatus;
        public uint MediaConnectState;
        public Guid NetworkGuid;
        public uint ConnectionType;
        public ulong TransmitLinkSpeed;
        public ulong ReceiveLinkSpeed;
        public ulong InOctets;
        public ulong InUnicastPackets;
        public ulong InNonUnicastPackets;
        public ulong InDiscards;
        public ulong InErrors;
        public ulong InUnknownProtocols;
        public ulong InUnicastOctets;
        public ulong InMulticastOctets;
        public ulong InBroadcastOctets;
        public ulong OutOctets;
        public ulong OutUnicastPackets;
        public ulong OutNonUnicastPackets;
        public ulong OutDiscards;
        public ulong OutErrors;
        public ulong OutUnicastOctets;
        public ulong OutMulticastOctets;
        public ulong OutBroadcastOctets;
        public ulong OutQueueLength;
    }

    private readonly record struct NetworkCounterState(
        long BytesReceived,
        long BytesSent,
        long Timestamp);

    private readonly record struct NetworkInterfaceKey(Guid InterfaceGuid, ulong InterfaceLUID);

    /// <summary>One interface's counters and display strings, rebuilt only when the native text changes.</summary>
    private sealed class NetworkInterfaceState(string deviceID)
    {
        private uint _type;

        public string DeviceID { get; } = deviceID;
        public string Alias { get; private set; } = string.Empty;
        public string Description { get; private set; } = string.Empty;
        public string Name { get; private set; } = string.Empty;
        public string InterfaceType { get; private set; } = string.Empty;
        public NetworkCounterState Counters { get; set; }
        public bool HasCounters { get; set; }
        public long Generation { get; set; }

        public void UpdateText(char* alias, char* description, uint type)
        {
            bool isInitialized = Name.Length > 0;
            bool textChanged = !isInitialized;
            ReadOnlySpan<char> aliasText = ReadFixedText(alias, InterfaceStringLength);
            if (!aliasText.SequenceEqual(Alias))
            {
                Alias = new string(aliasText);
                textChanged = true;
            }

            ReadOnlySpan<char> descriptionText = ReadFixedText(description, InterfaceStringLength);
            if (!descriptionText.SequenceEqual(Description))
            {
                Description = new string(descriptionText);
                textChanged = true;
            }

            if (textChanged) Name = ResolveDisplayName(Alias, Description);
            if (isInitialized && type == _type) return;

            _type = type;
            InterfaceType = ((NetworkInterfaceType)type).ToString();
        }
    }

    private readonly record struct NetworkCandidate(
        string DeviceID,
        string Name,
        string Description,
        string InterfaceType,
        bool HasThroughputSample,
        double ReceiveBytesPerSecond,
        double SendBytesPerSecond,
        long LinkSpeedBitsPerSecond,
        long TotalBytesReceived,
        long TotalBytesSent);
}
