using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using TrayAppDotNETCommon.Interop;

namespace TrayAppDotNETCommon.Services;

/// <summary>How far one wheel notch or key press of a held hotkey moves its target.</summary>
public enum HotkeyHoldStep
{
    Standard,
    Fine,
    Coarse
}

/// <summary>
/// The input a held hotkey takes over until its key combination is released. The mouse wheel, precision touchpad
/// scrolling, Up and Down step the app's target, Page Up and Page Down step it coarsely, Left and Right move between
/// targets, and repeats of the held key are dropped. Shift makes a wheel notch, touchpad step or arrow press a fine step
/// and Ctrl a coarse one, unless the combination holds that modifier itself. Everything else reaches the foreground
/// window as usual. Events are raised on the UI thread; <see cref="Ended"/> is raised once, and nothing is raised after
/// it.
/// </summary>
/// <remarks>
/// Low-level keyboard and mouse hooks exist only while a session runs, on a thread of their own: Windows holds every
/// key press and mouse move on the desktop until a hook callback returns, so a busy UI thread would stall all input.
/// The callbacks only classify the event and post the result. Touchpad scrolling never reaches the mouse hook, so the
/// same thread also owns a tiny, practically invisible topmost window that follows the cursor: Windows sends touchpad
/// scrolling to the window under the cursor, so that window takes it from the app beneath, and it receives the
/// touchpad's raw HID reports the session steps by. The window steps aside while a mouse button is down, so clicks
/// still land. Releasing the held key or a modifier of the combination ends the session; a timer on the hook thread
/// also ends it once Windows no longer reports every modifier down, for releases the hooks never see (an elevated
/// foreground window, a secure desktop, a hook Windows removed after a timeout).
/// </remarks>
public sealed class HotkeyHoldSession : IDisposable
{
    // Each hook thread serves one session; a thread that is still unhooking never routes input to a newer session
    [ThreadStatic]
    private static HotkeyHoldSession? t_hookSession;

    private const int RawInputBufferInitialSize = 256;
    private const int MoveBlockerMessage = User32.WM_APP + 1;

    // Odd, so the cursor sits on the center pixel
    private const int BlockerSize = 3;

    private readonly HotkeyHoldInput _input;

    // Hook thread only
    private readonly PrecisionTouchpadScrollRecognizer _touchpadScroll = new();
    private byte[] _rawInputBuffer = new byte[RawInputBufferInitialSize];
    private Win32Window? _blocker;
    private User32.POINT _cursor;
    private bool _isBlockerMovePending;
    private bool _isBlockerSuspended;

    private uint _hookThreadID;
    private int _ended;
    private int _callbackFailureLogged;
    private bool _endedRaised;

    private HotkeyHoldSession(uint modifiers, uint virtualKey)
    {
        Modifiers = modifiers;
        VirtualKey = virtualKey;
        _input = new HotkeyHoldInput(modifiers, virtualKey, IsKeyDown);
    }

    /// <summary>The MOD_* flags of the held combination.</summary>
    public uint Modifiers { get; }

    /// <summary>The virtual key of the held combination.</summary>
    public uint VirtualKey { get; }

    /// <summary>Whether the session still takes input; false from the moment it ends.</summary>
    public bool IsActive => Volatile.Read(ref _ended) == 0;

    /// <summary>The target steps by the whole steps given (positive up) of the given size.</summary>
    public event Action<int, HotkeyHoldStep>? Adjusted;

    /// <summary>The selection moves by one target: -1 for Left, 1 for Right.</summary>
    public event Action<int>? SelectionMoved;

    /// <summary>The combination was released or the session was ended.</summary>
    public event Action? Ended;

    /// <summary>Starts taking the input of the held combination. Call on the UI thread.</summary>
    internal static HotkeyHoldSession Start(uint modifiers, uint virtualKey)
    {
        HotkeyHoldSession session = new(modifiers, virtualKey);
        Thread hookThread = new(session.RunHookThread)
        {
            IsBackground = true,
            Name = "TrayAppDotNET.HotkeyHold",
            // Every key press and mouse move on the desktop waits for this thread's callbacks
            Priority = ThreadPriority.Highest
        };
        hookThread.Start();
        return session;
    }

    /// <summary>Stops taking input and raises <see cref="Ended"/> on the UI thread. Safe from any thread.</summary>
    public void End()
    {
        if (Interlocked.Exchange(ref _ended, value: 1) != 0) return;

        uint hookThreadID = Volatile.Read(ref _hookThreadID);
        if (hookThreadID != 0
            && !User32.PostThreadMessage(hookThreadID, User32.WM_QUIT, IntPtr.Zero, IntPtr.Zero))
            TADNLog.Log($"HotkeyHoldSession: stopping the hook thread failed: {Marshal.GetLastPInvokeError()}");

        Dispatcher.UIThread.Post(RaiseEnded, DispatcherPriority.Input);
    }

    public void Dispose() => End();

    /// <summary>
    /// Owns both hooks and the scroll blocker for the whole session; their input arrives while it waits for messages.
    /// </summary>
    private unsafe void RunHookThread()
    {
        // The message queue exists before the thread ID is published, so End can always post WM_QUIT to it. The
        // exchange is a full fence: either End reads the ID, or the IsActive check below sees the session ended
        _ = User32.PeekMessage(out _, IntPtr.Zero, User32.WM_USER, User32.WM_USER, User32.PM_NOREMOVE);
        Interlocked.Exchange(ref _hookThreadID, Kernel32.GetCurrentThreadId());
        t_hookSession = this;

        IntPtr keyboardHook = IntPtr.Zero;
        IntPtr mouseHook = IntPtr.Zero;
        UIntPtr releasePoll = UIntPtr.Zero;
        bool isTouchpadRegistered = false;
        try
        {
            // End may have run before the thread ID was visible to it
            if (!IsActive) return;

            IntPtr module = Kernel32.GetModuleHandle(lpModuleName: null);
            keyboardHook = User32.SetWindowsHookEx(User32.WH_KEYBOARD_LL, &KeyboardHookProcedure, module, threadID: 0);
            if (keyboardHook == IntPtr.Zero)
            {
                TADNLog.Log($"HotkeyHoldSession: keyboard hook failed: {Marshal.GetLastPInvokeError()}");
                return;
            }

            mouseHook = User32.SetWindowsHookEx(User32.WH_MOUSE_LL, &MouseHookProcedure, module, threadID: 0);
            if (mouseHook == IntPtr.Zero)
            {
                TADNLog.Log($"HotkeyHoldSession: mouse hook failed: {Marshal.GetLastPInvokeError()}");
                return;
            }

            // Touchpad scrolling is a convenience: the session runs on without it
            try
            {
                _blocker = new Win32Window();
                _blocker.Initialize(
                    "TrayAppDotNETCommon.HotkeyHold.ScrollBlocker",
                    BlockerWindowProcedure,
                    IntPtr.Zero,
                    User32.WS_POPUP,
                    User32.WS_EX_TOPMOST | User32.WS_EX_TOOLWINDOW | User32.WS_EX_NOACTIVATE | User32.WS_EX_LAYERED,
                    // Without a class cursor nothing sets one over the window and Windows shows the busy cursor
                    User32.LoadCursor(IntPtr.Zero, User32.IDC_ARROW));

                // Nearly but not fully transparent: the cursor must still hit the window for it to take the scrolling
                if (!User32.SetLayeredWindowAttributes(_blocker.Handle, crKey: 0, bAlpha: 1, User32.LWA_ALPHA))
                    TADNLog.Log($"HotkeyHoldSession: blocker transparency failed: {Marshal.GetLastPInvokeError()}");

                if (User32.GetCursorPos(out _cursor)) MoveBlocker();

                isTouchpadRegistered = InputHelper.RegisterForTouchpadInput(_blocker.Handle);
                if (!isTouchpadRegistered) TADNLog.Log("HotkeyHoldSession: touchpad raw input registration failed");
            }
            catch (Exception exception)
            {
                TADNLog.Log($"HotkeyHoldSession: scroll blocker failed: {exception.Message}");
            }

            releasePoll = User32.SetTimer(
                IntPtr.Zero,
                UIntPtr.Zero,
                TimeConstants.HotkeyHoldReleasePollIntervalMs,
                IntPtr.Zero);

            // A release before the hooks were in place shows only in the key state
            if (!_input.AreModifiersHeld()) return;

            while (User32.GetMessage(out User32.MSG message, IntPtr.Zero, wMsgFilterMin: 0, wMsgFilterMax: 0) > 0)
            {
                if (message.hwnd == IntPtr.Zero && message.message == MoveBlockerMessage)
                {
                    _isBlockerMovePending = false;
                    MoveBlocker();
                    continue;
                }

                if (message.message != User32.WM_TIMER)
                {
                    _ = User32.DispatchMessage(in message);
                    continue;
                }

                if (!IsActive || !_input.AreModifiersHeld()) break;
            }
        }
        catch (Exception exception)
        {
            TADNLog.Log($"HotkeyHoldSession hook thread failed: {exception}");
        }
        finally
        {
            if (releasePoll != UIntPtr.Zero) _ = User32.KillTimer(IntPtr.Zero, releasePoll);
            if (_blocker != null)
            {
                if (isTouchpadRegistered) _ = InputHelper.UnregisterRawInput(_blocker.Handle);
                _blocker.Dispose();
                _blocker = null;
            }

            if (mouseHook != IntPtr.Zero && !User32.UnhookWindowsHookEx(mouseHook))
                TADNLog.Log($"HotkeyHoldSession: removing the mouse hook failed: {Marshal.GetLastPInvokeError()}");
            if (keyboardHook != IntPtr.Zero && !User32.UnhookWindowsHookEx(keyboardHook))
                TADNLog.Log($"HotkeyHoldSession: removing the keyboard hook failed: {Marshal.GetLastPInvokeError()}");

            t_hookSession = null;

            // Every way out of the thread ends the session, so its owner always hears about it
            End();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe IntPtr KeyboardHookProcedure(int code, IntPtr message, IntPtr eventData)
    {
        HotkeyHoldSession? session = t_hookSession;
        try
        {
            if (code == User32.HC_ACTION && session != null && eventData != IntPtr.Zero && session.IsActive)
            {
                long messageID = message.ToInt64();
                bool isPressed = messageID is User32.WM_KEYDOWN or User32.WM_SYSKEYDOWN;
                if ((isPressed || messageID is User32.WM_KEYUP or User32.WM_SYSKEYUP)
                    && session.Apply(session._input.OnKey(((User32.KBDLLHOOKSTRUCT*)eventData)->vkCode, isPressed)))
                    return 1;
            }
        }
        catch (Exception exception)
        {
            session?.LogCallbackFailure(exception);
        }

        return User32.CallNextHookEx(IntPtr.Zero, code, message, eventData);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe IntPtr MouseHookProcedure(int code, IntPtr message, IntPtr eventData)
    {
        HotkeyHoldSession? session = t_hookSession;
        try
        {
            if (code == User32.HC_ACTION && session != null && eventData != IntPtr.Zero && session.IsActive)
            {
                User32.MSLLHOOKSTRUCT* data = (User32.MSLLHOOKSTRUCT*)eventData;
                switch (message.ToInt64())
                {
                    case User32.WM_MOUSEWHEEL:
                        // The high word of mouseData is the signed wheel delta
                        short delta = unchecked((short)(data->mouseData >> 16));
                        if (session.Apply(session._input.OnWheel(delta))) return 1;
                        break;
                    case User32.WM_MOUSEMOVE:
                        session.FollowCursor(data->pt);
                        break;
                    case User32.WM_LBUTTONDOWN or User32.WM_RBUTTONDOWN or User32.WM_MBUTTONDOWN
                        or User32.WM_XBUTTONDOWN:
                        session.SuspendBlocker();
                        break;
                    case User32.WM_LBUTTONUP or User32.WM_RBUTTONUP or User32.WM_MBUTTONUP or User32.WM_XBUTTONUP:
                        session._isBlockerSuspended = false;
                        session.FollowCursor(data->pt);
                        break;
                }
            }
        }
        catch (Exception exception)
        {
            session?.LogCallbackFailure(exception);
        }

        return User32.CallNextHookEx(IntPtr.Zero, code, message, eventData);
    }

    // Hook thread: moves are coalesced into one reposition per pass of the message loop, off the hook callback
    private void FollowCursor(User32.POINT cursor)
    {
        _cursor = cursor;
        if (_blocker == null || _isBlockerMovePending) return;

        _isBlockerMovePending = User32.PostThreadMessage(
            Kernel32.GetCurrentThreadId(),
            MoveBlockerMessage,
            IntPtr.Zero,
            IntPtr.Zero);
    }

    private void MoveBlocker()
    {
        if (_blocker == null || _isBlockerSuspended) return;

        const int offset = BlockerSize / 2;
        _ = User32.SetWindowPos(
            _blocker.Handle,
            User32.HWND_TOPMOST,
            _cursor.X - offset,
            _cursor.Y - offset,
            BlockerSize,
            BlockerSize,
            User32.SWP_NOACTIVATE | User32.SWP_SHOWWINDOW);
    }

    // Hook thread: hidden before the hook returns, so Windows hit-tests the click against the window beneath
    private void SuspendBlocker()
    {
        _isBlockerSuspended = true;
        if (_blocker == null) return;

        const uint hide = User32.SWP_NOMOVE | User32.SWP_NOSIZE | User32.SWP_NOZORDER | User32.SWP_NOACTIVATE
                          | User32.SWP_HIDEWINDOW;
        _ = User32.SetWindowPos(_blocker.Handle, IntPtr.Zero, x: 0, y: 0, cx: 0, cy: 0, hide);
    }

    // Hook thread: takes the scrolling under the cursor and reads the touchpad's raw HID reports
    private IntPtr BlockerWindowProcedure(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == User32.WM_MOUSEACTIVATE)
        {
            handled = true;
            return User32.MA_NOACTIVATE;
        }

        // DefWindowProc still runs for WM_INPUT, so Windows frees the raw input data, and for the wheel and pointer
        // messages, which go no further than this window
        if (message != User32.WM_INPUT || !IsActive) return IntPtr.Zero;
        if (!InputHelper.TryReadRawInput(lParam, ref _rawInputBuffer, out InputHelper.RawInputPacket packet))
            return IntPtr.Zero;

        int steps = _touchpadScroll.Process(packet, _rawInputBuffer, Environment.TickCount64);
        _ = Apply(_input.OnTouchpadScroll(steps));
        return IntPtr.Zero;
    }

    // Hook thread: posts what the event means and returns whether the event is taken from the foreground window
    private bool Apply(HotkeyHoldDecision decision)
    {
        switch (decision.Action)
        {
            case HotkeyHoldAction.Adjust:
                int steps = decision.Amount;
                HotkeyHoldStep step = decision.Step;
                Dispatcher.UIThread.Post(() => RaiseAdjusted(steps, step), DispatcherPriority.Input);
                return true;
            case HotkeyHoldAction.MoveSelection:
                int direction = decision.Amount;
                Dispatcher.UIThread.Post(() => RaiseSelectionMoved(direction), DispatcherPriority.Input);
                return true;
            case HotkeyHoldAction.Swallow:
                return true;
            case HotkeyHoldAction.End:
                End();
                return false;
            default:
                return false;
        }
    }

    private void RaiseAdjusted(int steps, HotkeyHoldStep step)
    {
        if (_endedRaised) return;

        try { Adjusted?.Invoke(steps, step); }
        catch (Exception exception) { TADNLog.Log($"HotkeyHoldSession.Adjusted handler threw: {exception}"); }
    }

    private void RaiseSelectionMoved(int direction)
    {
        if (_endedRaised) return;

        try { SelectionMoved?.Invoke(direction); }
        catch (Exception exception) { TADNLog.Log($"HotkeyHoldSession.SelectionMoved handler threw: {exception}"); }
    }

    private void RaiseEnded()
    {
        if (_endedRaised) return;

        _endedRaised = true;
        Action? ended = Ended;
        Adjusted = null;
        SelectionMoved = null;
        Ended = null;
        try { ended?.Invoke(); }
        catch (Exception exception) { TADNLog.Log($"HotkeyHoldSession.Ended handler threw: {exception}"); }
    }

    private void LogCallbackFailure(Exception exception)
    {
        if (Interlocked.Exchange(ref _callbackFailureLogged, value: 1) != 0) return;

        TADNLog.Log($"HotkeyHoldSession hook callback failed: {exception}");
    }

    private static bool IsKeyDown(int virtualKey) => (User32.GetAsyncKeyState(virtualKey) & 0x8000) != 0;
}
