using System.Globalization;
using System.Text;
using TaskManagerTrayAppDotNET.UI.Performance;

namespace TaskManagerTrayAppDotNET.UI.Tray;

/// <summary>
/// Formats the latest performance snapshot for the tray tooltip. Text equal to the previous tooltip returns the
/// previous string, and the first network is resolved again only when the networks or the device order change.
/// </summary>
internal sealed class TaskManagerTrayTooltipFormatter
{
    private const int InitialBufferLength = 256;

    private char[] _buffer = new char[InitialBufferLength];
    private string _text = string.Empty;
    private CompositeFormat? _CPUFormat;
    private CompositeFormat? _memoryFormat;
    private CompositeFormat? _diskFormat;
    private CompositeFormat? _networkFormat;
    private PerformanceDeviceOrderItem[] _networkItems = [];
    private int _networkItemCount = -1;
    private string[] _deviceOrder = [];
    private int _deviceOrderCount;
    private string? _firstNetworkID;

    /// <summary>Builds the compact four-line tooltip.</summary>
    public string Format(
        PerformanceSnapshot snapshot,
        IReadOnlyList<string>? performanceDeviceOrder = null,
        CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        CultureInfo effectiveCulture = culture ?? CultureInfo.CurrentCulture;
        TooltipPercent CPU = new(snapshot.CPU.HasUtilizationSample, snapshot.CPU.UtilizationPercent);
        TooltipPercent memory = new(snapshot.Memory.HasMemoryData, snapshot.Memory.UtilizationPercent);
        TooltipPercent disk = GetDisk(snapshot.Disks.Span);
        TooltipPercent network = GetNetwork(snapshot.Networks.Span, performanceDeviceOrder);
        CompositeFormat CPUFormat = GetFormat(ref _CPUFormat, AppStrings.Tray_Tooltip_CPU_Format);
        CompositeFormat memoryFormat = GetFormat(ref _memoryFormat, AppStrings.Tray_Tooltip_Memory_Format);
        CompositeFormat diskFormat = GetFormat(ref _diskFormat, AppStrings.Tray_Tooltip_Disk_Format);
        CompositeFormat networkFormat = GetFormat(ref _networkFormat, AppStrings.Tray_Tooltip_Network_Format);

        int length;
        while (!TryWriteLines(
                   _buffer,
                   effectiveCulture,
                   CPUFormat,
                   CPU,
                   memoryFormat,
                   memory,
                   diskFormat,
                   disk,
                   networkFormat,
                   network,
                   out length))
            _buffer = new char[_buffer.Length * 2];

        ReadOnlySpan<char> text = _buffer.AsSpan(start: 0, length);
        if (!text.SequenceEqual(_text)) _text = text.ToString();
        return _text;
    }

    private static CompositeFormat GetFormat(ref CompositeFormat? cached, string format)
    {
        if (cached != null && string.Equals(cached.Format, format, StringComparison.Ordinal)) return cached;
        cached = CompositeFormat.Parse(format);
        return cached;
    }

    private static bool TryWriteLines(
        Span<char> destination,
        CultureInfo culture,
        CompositeFormat CPUFormat,
        TooltipPercent CPU,
        CompositeFormat memoryFormat,
        TooltipPercent memory,
        CompositeFormat diskFormat,
        TooltipPercent disk,
        CompositeFormat networkFormat,
        TooltipPercent network,
        out int length)
    {
        length = 0;
        return TryWriteLine(destination, ref length, culture, CPUFormat, CPU, isLastLine: false)
               && TryWriteLine(destination, ref length, culture, memoryFormat, memory, isLastLine: false)
               && TryWriteLine(destination, ref length, culture, diskFormat, disk, isLastLine: false)
               && TryWriteLine(destination, ref length, culture, networkFormat, network, isLastLine: true);
    }

    private static bool TryWriteLine(
        Span<char> destination,
        ref int length,
        CultureInfo culture,
        CompositeFormat format,
        TooltipPercent value,
        bool isLastLine)
    {
        if (!destination[length..].TryWrite(culture, format, out int written, value)) return false;
        length += written;
        if (isLastLine) return true;
        if (length == destination.Length) return false;

        destination[length++] = '\n';
        return true;
    }

    private static TooltipPercent GetDisk(ReadOnlySpan<DiskPerformanceSnapshot> disks)
    {
        bool hasSample = false;
        double highestActiveTimePercent = 0;
        for (int diskIndex = 0; diskIndex < disks.Length; diskIndex++)
        {
            DiskPerformanceSnapshot disk = disks[diskIndex];
            DiskPerformanceDetailsSnapshot? details = disk.Details;
            bool hasPerformanceSample = details?.HasPerformanceSample
                                        ?? disk.HasPerformanceSample;
            double activeTimePercent = details?.ActiveTimePercent
                                       ?? disk.ActiveTimePercent;
            if (!hasPerformanceSample || !double.IsFinite(activeTimePercent))
                continue;

            hasSample = true;
            highestActiveTimePercent = Math.Max(
                highestActiveTimePercent,
                Math.Clamp(activeTimePercent, min: 0, max: 100));
        }

        return new TooltipPercent(hasSample, highestActiveTimePercent);
    }

    private TooltipPercent GetNetwork(
        ReadOnlySpan<NetworkPerformanceSnapshot> networks,
        IReadOnlyList<string>? performanceDeviceOrder)
    {
        string? firstDeviceID = ResolveFirstNetworkID(networks, performanceDeviceOrder);
        if (firstDeviceID == null) return TooltipPercent.Unavailable;

        for (int networkIndex = 0; networkIndex < networks.Length; networkIndex++)
        {
            NetworkPerformanceSnapshot network = networks[networkIndex];
            if (!string.Equals(network.DeviceID, firstDeviceID, StringComparison.Ordinal))
                continue;

            double utilizationPercent = 0;
            bool hasUtilization = network.IsOperational
                                  && PerformanceDevicePresentationFactory.TryGetNetworkUtilization(
                                      network,
                                      out utilizationPercent);
            return new TooltipPercent(hasUtilization, utilizationPercent);
        }

        return TooltipPercent.Unavailable;
    }

    private string? ResolveFirstNetworkID(
        ReadOnlySpan<NetworkPerformanceSnapshot> networks,
        IReadOnlyList<string>? performanceDeviceOrder)
    {
        if (!UpdateNetworkOrderKey(networks, performanceDeviceOrder)) return _firstNetworkID;

        List<PerformanceDeviceOrderItem> orderItems = new(networks.Length);
        for (int networkIndex = 0; networkIndex < networks.Length; networkIndex++)
            orderItems.Add(_networkItems[networkIndex]);

        List<PerformanceDeviceOrderItem> sortedItems = PerformanceDeviceOrdering.Resolve(
            orderItems,
            priority: null,
            explicitDeviceIDs: performanceDeviceOrder);
        _firstNetworkID = sortedItems.Count == 0 ? null : sortedItems[0].ID;
        return _firstNetworkID;
    }

    /// <summary>Records the networks and device order the first network depends on; returns whether they changed.</summary>
    private bool UpdateNetworkOrderKey(
        ReadOnlySpan<NetworkPerformanceSnapshot> networks,
        IReadOnlyList<string>? performanceDeviceOrder)
    {
        bool changed = _networkItemCount != networks.Length;
        if (_networkItems.Length < networks.Length) _networkItems = new PerformanceDeviceOrderItem[networks.Length];
        for (int networkIndex = 0; networkIndex < networks.Length; networkIndex++)
        {
            NetworkPerformanceSnapshot network = networks[networkIndex];
            PerformanceDeviceOrderItem item = new(network.DeviceID, network.Kind, network.SortKey);
            if (!changed && _networkItems[networkIndex] == item) continue;

            _networkItems[networkIndex] = item;
            changed = true;
        }

        _networkItemCount = networks.Length;

        int deviceOrderCount = performanceDeviceOrder?.Count ?? 0;
        if (_deviceOrderCount != deviceOrderCount) changed = true;
        if (_deviceOrder.Length < deviceOrderCount) _deviceOrder = new string[deviceOrderCount];
        for (int orderIndex = 0; orderIndex < deviceOrderCount; orderIndex++)
        {
            string deviceID = performanceDeviceOrder![orderIndex];
            if (!changed && string.Equals(_deviceOrder[orderIndex], deviceID, StringComparison.Ordinal)) continue;

            _deviceOrder[orderIndex] = deviceID;
            changed = true;
        }

        _deviceOrderCount = deviceOrderCount;
        return changed;
    }

    /// <summary>A rounded whole percent, or the unavailable text, formatted without an intermediate string.</summary>
    private readonly struct TooltipPercent(bool isAvailable, double percent) : ISpanFormattable
    {
        public static TooltipPercent Unavailable => new(isAvailable: false, percent: 0);

        private bool IsAvailable => isAvailable && double.IsFinite(percent);

        private int RoundedPercent => (int)Math.Round(
            Math.Clamp(percent, min: 0, max: 100),
            MidpointRounding.AwayFromZero);

        public bool TryFormat(
            Span<char> destination,
            out int charsWritten,
            ReadOnlySpan<char> format,
            IFormatProvider? provider)
        {
            if (!IsAvailable)
            {
                string unavailable = AppStrings.Tray_Tooltip_Unavailable;
                charsWritten = unavailable.TryCopyTo(destination) ? unavailable.Length : 0;
                return charsWritten == unavailable.Length;
            }

            if (!RoundedPercent.TryFormat(destination, out int digitCount, provider: provider)
                || digitCount == destination.Length)
            {
                charsWritten = 0;
                return false;
            }

            destination[digitCount] = '%';
            charsWritten = digitCount + 1;
            return true;
        }

        public string ToString(string? format, IFormatProvider? formatProvider) =>
            IsAvailable
                ? string.Concat(RoundedPercent.ToString(formatProvider), str1: "%")
                : AppStrings.Tray_Tooltip_Unavailable;

        public override string ToString() => ToString(format: null, CultureInfo.CurrentCulture);
    }
}
