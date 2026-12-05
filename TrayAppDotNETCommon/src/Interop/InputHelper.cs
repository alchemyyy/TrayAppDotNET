using System.Runtime.InteropServices;

namespace TrayAppDotNETCommon.Interop;

/// <summary>
/// Raw Input subscription helpers. Used by the shell tray icon host to receive WM_INPUT (mouse wheel and precision
/// touchpad reports) only while the cursor is over the tray icon, and by a held hotkey for touchpad reports while it
/// runs - no global hooks.
/// </summary>
/// <remarks>
/// Windows keeps one raw input target per usage for the whole process, and removing a usage removes it for every
/// window. Each window registers through here, so a usage goes to the window that registered it last, held-hotkey
/// windows ahead of the rest, and returns to the next window still asking for it when that one unregisters.
/// </remarks>
public static class InputHelper
{
    // x64 layout: RAWINPUTHEADER is 24 bytes, RAWHID's two counts follow it, then the report bytes
    private const int RawInputUnionOffset = 24;
    private const int RawHidDataOffset = RawInputUnionOffset + 8;

    private static readonly RawInputRegistration TouchpadRegistration =
        new(Name: "digitizer-touchpad", User32.HID_USAGE_PAGE_DIGITIZER, User32.HID_USAGE_DIGITIZER_TOUCH_PAD);

    private static readonly RawInputRegistration[] MouseRegistrations =
    [
        new(Name: "generic-mouse", User32.HID_USAGE_PAGE_GENERIC, User32.HID_USAGE_GENERIC_MOUSE),
        new(Name: "generic-pointer", User32.HID_USAGE_PAGE_GENERIC, User32.HID_USAGE_GENERIC_POINTER),
        new(Name: "generic-wheel", User32.HID_USAGE_PAGE_GENERIC, User32.HID_USAGE_GENERIC_WHEEL),
        TouchpadRegistration
    ];

    private static readonly RawInputRegistration[] TouchpadRegistrations = [TouchpadRegistration];

    private static readonly Lock RegistrationLock = new();

    // Later entries win a usage; entries that take precedence always follow the rest
    private static readonly List<RawInputOwner> Owners = [];

    /// <summary>Routes mouse, wheel and touchpad input to <paramref name="handle"/>, even in the background.</summary>
    public static bool RegisterForMouseInput(IntPtr handle) =>
        Register(new RawInputOwner(
            handle,
            MouseRegistrations,
            User32.RIDEV_INPUTSINK | User32.RIDEV_DEVNOTIFY,
            TakesPrecedence: false));

    /// <summary>
    /// Routes precision touchpad reports to <paramref name="handle"/>, even in the background, ahead of
    /// <see cref="RegisterForMouseInput"/> windows.
    /// </summary>
    public static bool RegisterForTouchpadInput(IntPtr handle) =>
        Register(new RawInputOwner(handle, TouchpadRegistrations, User32.RIDEV_INPUTSINK, TakesPrecedence: true));

    /// <summary>Stops routing input to <paramref name="handle"/>; its usages return to the windows still asking.</summary>
    public static bool UnregisterRawInput(IntPtr handle)
    {
        lock (RegistrationLock)
        {
            int index = Owners.FindIndex(owner => owner.Handle == handle);
            if (index < 0) return true;

            RawInputOwner removed = Owners[index];
            bool allApplied = true;
            foreach (RawInputRegistration registration in removed.Registrations)
            {
                // A later window holds the usage already and keeps it
                if (!ReferenceEquals(EffectiveOwner(registration), removed)) continue;

                allApplied &= Apply(registration, EffectiveOwner(registration, excluding: removed));
            }

            Owners.RemoveAt(index);
            return allApplied;
        }
    }

    private static bool Register(RawInputOwner owner)
    {
        lock (RegistrationLock)
        {
            int existing = Owners.FindIndex(o => o.Handle == owner.Handle);
            if (existing >= 0) Owners.RemoveAt(existing);

            int firstWithPrecedence = Owners.FindIndex(o => o.TakesPrecedence);
            Owners.Insert(
                owner.TakesPrecedence || firstWithPrecedence < 0 ? Owners.Count : firstWithPrecedence,
                owner);

            bool anyRouted = false;
            foreach (RawInputRegistration registration in owner.Registrations)
            {
                // A window that takes precedence keeps the usage; this one gets it once that one unregisters
                anyRouted |= !ReferenceEquals(EffectiveOwner(registration), owner) || Apply(registration, owner);
            }

            return anyRouted;
        }
    }

    // The window a usage goes to: the last one asking for it
    private static RawInputOwner? EffectiveOwner(RawInputRegistration registration, RawInputOwner? excluding = null)
    {
        for (int i = Owners.Count - 1; i >= 0; i--)
        {
            RawInputOwner owner = Owners[i];
            if (!ReferenceEquals(owner, excluding) && Array.IndexOf(owner.Registrations, registration) >= 0)
                return owner;
        }

        return null;
    }

    // Routes the usage to the owner's window, or removes it from the process without one
    private static unsafe bool Apply(RawInputRegistration registration, RawInputOwner? owner)
    {
        User32.RAWINPUTDEVICE device = new()
        {
            usUsagePage = registration.UsagePage,
            usUsage = registration.Usage,
            dwFlags = owner?.Flags ?? User32.RIDEV_REMOVE,
            hwndTarget = owner?.Handle ?? IntPtr.Zero
        };

        if (User32.RegisterRawInputDevices((IntPtr)(&device), numDevices: 1, (uint)sizeof(User32.RAWINPUTDEVICE)))
            return true;

        TADNLog.LogDebug(
            $"TrayInputDiag.RawInput.{(owner == null ? "Unregister" : "Register")} failed: "
            + $"{registration.Name} page=0x{registration.UsagePage:X2} usage=0x{registration.Usage:X2} "
            + $"target=0x{device.hwndTarget:X} error={Marshal.GetLastPInvokeError()}");
        return false;
    }

    /// <summary>
    /// Copies one WM_INPUT packet into <paramref name="buffer"/>, growing it only when a packet is larger than any
    /// before, and decodes its header. HID report bytes stay in the buffer; read them with
    /// <see cref="RawInputPacket.HidReport"/>.
    /// </summary>
    public static unsafe bool TryReadRawInput(IntPtr lParam, ref byte[] buffer, out RawInputPacket packet)
    {
        packet = default;

        uint headerSize = (uint)sizeof(User32.RAWINPUTHEADER);
        uint inputDataSize = 0;
        if (User32.GetRawInputData(lParam, User32.RID_INPUT, IntPtr.Zero, ref inputDataSize, headerSize) != 0)
            return false;

        if (inputDataSize < headerSize) return false;
        if (buffer.Length < inputDataSize) buffer = new byte[inputDataSize];

        uint written;
        fixed (byte* data = buffer)
            written = User32.GetRawInputData(lParam, User32.RID_INPUT, (IntPtr)data, ref inputDataSize, headerSize);

        if (written != inputDataSize) return false;

        packet = RawInputPacket.Decode(buffer.AsSpan(start: 0, (int)written));
        return packet.Length > 0;
    }

    private sealed record RawInputRegistration(string Name, ushort UsagePage, ushort Usage);

    private sealed record RawInputOwner(
        IntPtr Handle,
        RawInputRegistration[] Registrations,
        uint Flags,
        bool TakesPrecedence);

    /// <summary>The decoded header of one raw input packet.</summary>
    public readonly record struct RawInputPacket(
        uint Type,
        IntPtr Device,
        ushort MouseButtonFlags,
        int WheelDelta,
        int HorizontalWheelDelta,
        int HidReportSize,
        int HidReportCount,
        int Length)
    {
        public bool IsMouse => Type == User32.RIM_TYPEMOUSE;
        public bool IsHid => Type == User32.RIM_TYPEHID;

        /// <summary>Returns one HID report of this packet from the buffer it was read into.</summary>
        public ReadOnlySpan<byte> HidReport(ReadOnlySpan<byte> buffer, int index)
        {
            if (!IsHid || (uint)index >= (uint)HidReportCount || HidReportSize <= 0) return default;

            long start = RawHidDataOffset + (long)index * HidReportSize;
            if (start + HidReportSize > Length || start + HidReportSize > buffer.Length) return default;

            return buffer.Slice((int)start, HidReportSize);
        }

        /// <summary>Decodes the header, the mouse fields and the HID report layout of one packet.</summary>
        internal static RawInputPacket Decode(ReadOnlySpan<byte> data)
        {
            if (data.Length < RawInputUnionOffset) return default;

            User32.RAWINPUTHEADER header = MemoryMarshal.Read<User32.RAWINPUTHEADER>(data);
            switch (header.dwType)
            {
                case User32.RIM_TYPEMOUSE when data.Length >= RawInputUnionOffset + Marshal.SizeOf<User32.RAWMOUSE>():
                {
                    User32.RAWMOUSE mouse = MemoryMarshal.Read<User32.RAWMOUSE>(data[RawInputUnionOffset..]);
                    int wheel = (mouse.usButtonFlags & User32.RI_MOUSE_WHEEL) != 0 ? mouse.usButtonData : 0;
                    int horizontalWheel = (mouse.usButtonFlags & User32.RI_MOUSE_HWHEEL) != 0 ? mouse.usButtonData : 0;
                    return new RawInputPacket(
                        header.dwType,
                        header.hDevice,
                        mouse.usButtonFlags,
                        wheel,
                        horizontalWheel,
                        HidReportSize: 0,
                        HidReportCount: 0,
                        data.Length);
                }
                case User32.RIM_TYPEHID when data.Length >= RawHidDataOffset:
                {
                    User32.RAWHID hid = MemoryMarshal.Read<User32.RAWHID>(data[RawInputUnionOffset..]);
                    long available = data.Length - RawHidDataOffset;
                    int reportSize = (int)Math.Min(hid.dwSizeHid, int.MaxValue);
                    int reportCount = reportSize == 0 ? 0 : (int)Math.Min(hid.dwCount, available / reportSize);
                    return new RawInputPacket(
                        header.dwType,
                        header.hDevice,
                        MouseButtonFlags: 0,
                        WheelDelta: 0,
                        HorizontalWheelDelta: 0,
                        reportSize,
                        reportCount,
                        data.Length);
                }
                default:
                    return new RawInputPacket(
                        header.dwType,
                        header.hDevice,
                        MouseButtonFlags: 0,
                        WheelDelta: 0,
                        HorizontalWheelDelta: 0,
                        HidReportSize: 0,
                        HidReportCount: 0,
                        data.Length);
            }
        }
    }
}
