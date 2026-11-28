namespace BrightnessTrayAppDotNET.Interop.DisplayIdentifier;

/// <summary>
/// Win32 side of the display identifier overlay: monitor DPI lookup and the click-through, non-activating,
/// Alt+Tab-hidden window chrome that Avalonia cannot express.
/// </summary>
internal static class DisplayIdentifierOverlayNative
{
    /// <summary>Effective DPI scale of the monitor nearest the centre of the physical-pixel rect; 1.0 when unknown.</summary>
    public static double ResolveDPIScale(int pxLeft, int pxTop, int pxWidth, int pxHeight)
    {
        User32.POINT point = new() { X = pxLeft + pxWidth / 2, Y = pxTop + pxHeight / 2 };

        IntPtr monitor = User32.MonitorFromPoint(point, User32.MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero
            && User32.GetDpiForMonitor(monitor, User32.MDT_EFFECTIVE_DPI, out uint DPIX, out _) == 0
            && DPIX > 0)
            return Math.Max(val1: 0.25, DPIX / 96.0);

        return 1.0;
    }

    /// <summary>
    /// Makes the window click-through, non-activating and absent from Alt+Tab, then pins it to the exact
    /// physical-pixel rect so DPI rounding cannot shift it.
    /// </summary>
    public static void ApplyOverlayChrome(IntPtr hwnd, int pxLeft, int pxTop, int pxWidth, int pxHeight)
    {
        long exStyle = User32.GetWindowLongPtr(hwnd, User32.GWL_EXSTYLE).ToInt64();
        exStyle |= User32.WS_EX_TRANSPARENT | User32.WS_EX_TOOLWINDOW | User32.WS_EX_NOACTIVATE;
        _ = User32.SetWindowLongPtr(hwnd, User32.GWL_EXSTYLE, new IntPtr(exStyle));
        _ = User32.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            pxLeft,
            pxTop,
            pxWidth,
            pxHeight,
            User32.SWP_NOZORDER | User32.SWP_NOACTIVATE);
    }
}
