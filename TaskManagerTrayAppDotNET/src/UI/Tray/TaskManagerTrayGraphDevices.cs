using Avalonia.Media;
using SkiaSharp;
using TaskManagerTrayAppDotNET.UI.Performance;

namespace TaskManagerTrayAppDotNET.UI.Tray;

/// <summary>A device whose graph the tray icon draws, the color it draws it in, and the edge it grows from.</summary>
internal readonly record struct TaskManagerTrayGraphDevice(
    string DeviceID,
    PerformanceDeviceKind Kind,
    SKColor Color,
    PerformanceDeviceTrayGraphEdge Edge = PerformanceDeviceTrayGraphEdge.Bottom);

/// <summary>Picks the devices whose Performance card shows their graph in the tray icon.</summary>
internal static class TaskManagerTrayGraphDevices
{
    /// <summary>
    /// Replaces <paramref name="devices"/> with the devices of <paramref name="snapshot"/> whose card shows their
    /// graph in the tray icon, in the snapshot's kind order, each in its card's graph color and from its card's edge. A
    /// card on the default color draws the CPU in the tray icon's own blue and every other device in its kind's
    /// Performance color, which is read from the AXAML resources, so this runs on the UI thread.
    /// </summary>
    public static void Resolve(
        PerformanceSnapshot snapshot,
        IReadOnlyList<PerformanceDeviceCardCustomization> cards,
        List<TaskManagerTrayGraphDevice> devices)
    {
        devices.Clear();
        Add(devices, cards, snapshot.CPU.DeviceID, PerformanceDeviceKind.CPU);
        Add(devices, cards, snapshot.Memory.DeviceID, PerformanceDeviceKind.Memory);
        foreach (GPUPerformanceSnapshot GPU in snapshot.GPUs.Span)
            Add(devices, cards, GPU.DeviceID, PerformanceDeviceKind.GPU);
        foreach (NetworkPerformanceSnapshot network in snapshot.Networks.Span)
            Add(devices, cards, network.DeviceID, PerformanceDeviceKind.Network);
        foreach (DiskPerformanceSnapshot disk in snapshot.Disks.Span)
            Add(devices, cards, disk.DeviceID, PerformanceDeviceKind.Disk);
    }

    private static void Add(
        List<TaskManagerTrayGraphDevice> devices,
        IReadOnlyList<PerformanceDeviceCardCustomization> cards,
        string deviceID,
        PerformanceDeviceKind kind)
    {
        PerformanceDeviceCardCustomization? card = PerformanceDeviceCardCustomizationCollection.Find(cards, deviceID);
        if (!PerformanceDeviceCardCustomization.ShowsTrayGraph(card, kind)) return;

        devices.Add(new TaskManagerTrayGraphDevice(
            deviceID,
            kind,
            ResolveColor(card, kind),
            card?.TrayGraphEdge ?? PerformanceDeviceTrayGraphEdge.Bottom));
    }

    private static SKColor ResolveColor(PerformanceDeviceCardCustomization? card, PerformanceDeviceKind kind)
    {
        if (ColorMath.TryParseHexOrNull(card?.AccentColor) is { } customColor) return ToSKColor(customColor);

        return kind == PerformanceDeviceKind.CPU
            ? TaskManagerTrayIcon.DefaultCPUGraphColor
            : ToSKColor(PerformanceDevicePresentationFactory.GetAccent(kind));
    }

    private static SKColor ToSKColor(Color color) => new(color.R, color.G, color.B);
}
