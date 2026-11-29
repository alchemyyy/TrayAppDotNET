using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace TrayAppDotNETCommon.UI;

/// <summary>
/// While none of the app's windows is on screen (all hidden, closed or minimized), the app runs in the background:
/// <list type="bullet">
/// <item>its memory priority is low, so Windows trims its pages first when memory runs short;</item>
/// <item>EcoQoS throttles its execution speed, so the samplers that keep running use the most efficient cores and
/// clocks;</item>
/// <item>a moment after it got there, <see cref="TrayAppDotNETMemoryRelease.ReleaseBackgroundMemory"/> trims the
/// render device's caches and compacts the GC heap when it was collected since its last compaction.</item>
/// </list>
/// A window coming on screen restores the defaults at once. The working set is not forced out (EmptyWorkingSet):
/// that only pages it out, and the next window would page it back in.
/// </summary>
public static class TrayAppDotNETBackgroundMode
{
    // A tray menu or flyout that opens and closes again quickly does not trigger a release
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromSeconds(2);

    private const int ProcessMemoryPriority = 0;
    private const int ProcessPowerThrottling = 4;
    private const uint MemoryPriorityLow = 2;
    private const uint MemoryPriorityNormal = 5;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    private static DispatcherTimer? _releaseTimer;
    private static bool _evaluationQueued;

    /// <summary>Whether the app is in the background mode now.</summary>
    public static bool IsInBackground { get; private set; }

    /// <summary>
    /// Follows the app's windows from now on and enters the background mode at once when none is on screen. Call on
    /// the UI thread once the application lifetime exists; later calls do nothing.
    /// </summary>
    public static void Install()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_releaseTimer != null) return;

        _releaseTimer = new DispatcherTimer { Interval = ReleaseDelay };
        _releaseTimer.Tick += OnReleaseTimerTick;
        Visual.IsVisibleProperty.Changed.AddClassHandler<Window>(static (_, _) => QueueEvaluation());
        Window.WindowStateProperty.Changed.AddClassHandler<Window>(static (_, _) => QueueEvaluation());
        Window.WindowOpenedEvent.AddClassHandler<Window>(static (_, _) => QueueEvaluation());
        Window.WindowClosedEvent.AddClassHandler<Window>(static (_, _) => QueueEvaluation());
        Evaluate();
    }

    // Several windows may change in one dispatcher turn (a flyout hiding while the main window shows)
    private static void QueueEvaluation()
    {
        if (_evaluationQueued) return;

        _evaluationQueued = true;
        Dispatcher.UIThread.Post(static () =>
        {
            _evaluationQueued = false;
            Evaluate();
        });
    }

    private static void Evaluate()
    {
        bool anyWindowShown = AnyWindowShown();
        if (anyWindowShown == !IsInBackground) return;

        IsInBackground = !anyWindowShown;
        ApplyProcessHints(IsInBackground);
        if (IsInBackground) _releaseTimer?.Start();
        else _releaseTimer?.Stop();
    }

    private static bool AnyWindowShown()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return true;

        foreach (Window window in desktop.Windows)
        {
            if (window.IsVisible && window.WindowState != WindowState.Minimized) return true;
        }

        return false;
    }

    private static void OnReleaseTimerTick(object? sender, EventArgs e)
    {
        _releaseTimer?.Stop();
        if (IsInBackground) TrayAppDotNETMemoryRelease.ReleaseBackgroundMemory();
    }

    private static void ApplyProcessHints(bool background)
    {
        IntPtr process = GetCurrentProcess();
        MEMORY_PRIORITY_INFORMATION memoryPriority = new()
        {
            MemoryPriority = background ? MemoryPriorityLow : MemoryPriorityNormal
        };
        if (!SetProcessInformation(
                process,
                ProcessMemoryPriority,
                ref memoryPriority,
                (uint)Marshal.SizeOf<MEMORY_PRIORITY_INFORMATION>()))
            TADNLog.Log($"TrayAppDotNETBackgroundMode: memory priority failed ({Marshal.GetLastPInvokeError()})");

        // Leaving the mode hands execution speed back to Windows' own policy rather than forcing it on
        PROCESS_POWER_THROTTLING_STATE throttling = new()
        {
            Version = ProcessPowerThrottlingCurrentVersion,
            ControlMask = background ? ProcessPowerThrottlingExecutionSpeed : 0,
            StateMask = background ? ProcessPowerThrottlingExecutionSpeed : 0
        };
        if (!SetProcessInformation(
                process,
                ProcessPowerThrottling,
                ref throttling,
                (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>()))
            TADNLog.Log($"TrayAppDotNETBackgroundMode: EcoQoS failed ({Marshal.GetLastPInvokeError()})");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_PRIORITY_INFORMATION
    {
        public uint MemoryPriority;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr process,
        int informationClass,
        ref MEMORY_PRIORITY_INFORMATION information,
        uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr process,
        int informationClass,
        ref PROCESS_POWER_THROTTLING_STATE information,
        uint size);
}
