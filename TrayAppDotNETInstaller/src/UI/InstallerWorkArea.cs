using System.Runtime.InteropServices;
using System.Windows;

namespace TrayAppDotNETInstaller.UI;

/// <summary>The current monitor's usable desktop in WPF units, excluding the taskbar and other app bars.</summary>
internal static class InstallerWorkArea
{
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    public static IntPtr MonitorForWindow(IntPtr windowHandle) =>
        MonitorFromWindow(windowHandle, MONITOR_DEFAULTTONEAREST);

    public static Rect GetBounds(IntPtr monitor, DpiScale dpi, double inset)
    {
        MONITORINFO info = new() { Size = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info))
            return CalculateBounds(SystemParameters.WorkArea, scaleX: 1, scaleY: 1, inset);

        RECT area = info.WorkArea;
        Rect pixels = new(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top);
        return CalculateBounds(pixels, dpi.DpiScaleX, dpi.DpiScaleY, inset);
    }

    /// <summary>Convert the virtual desktop origin as well as the extent before applying the DIP inset.</summary>
    internal static Rect CalculateBounds(Rect workArea, double scaleX, double scaleY, double inset) => new(
        workArea.X / scaleX + inset,
        workArea.Y / scaleY + inset,
        workArea.Width / scaleX - 2 * inset,
        workArea.Height / scaleY - 2 * inset);

    /// <summary>Preserve the user's position unless the window would extend past a work area edge.</summary>
    public static Point FitPosition(Rect bounds, Point position, Size size) => new(
        Math.Max(bounds.Left, Math.Min(position.X, bounds.Right - size.Width)),
        Math.Max(bounds.Top, Math.Min(position.Y, bounds.Bottom - size.Height)));

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int Size;
        public RECT Monitor;
        public RECT WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr windowHandle, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
}
