using System.Runtime.InteropServices;

namespace TaskManagerTrayAppDotNET.Interop;

/// <summary>QueryDosDeviceW with one growth policy for every caller (disk, volume and image-path mapping).</summary>
internal static class DosDevices
{
    private const int InitialBufferLength = 1_024;

    // The full DOS-device name list is a few tens of KiB on a typical machine; the cap only bounds a broken result
    private const int MaximumBufferLength = 1_048_576;
    private const int ErrorInsufficientBuffer = 122;

    /// <summary>
    /// Writes every DOS device name (QueryDosDevice with a null name) as a multi-string into a caller-owned buffer that
    /// grows as needed and is reused by the next call; returns the character count, 0 when the call fails.
    /// </summary>
    internal static int ListNames(ref char[] buffer) => Query(deviceName: null, ref buffer);

    /// <summary>The native targets of one DOS device name, current mapping first; empty when it has none.</summary>
    internal static string[] QueryTargets(string deviceName)
    {
        char[] buffer = [];
        int characterCount = Query(deviceName, ref buffer);
        return characterCount > 0 ? ParseMultiString(buffer.AsSpan(start: 0, characterCount)) : [];
    }

    /// <summary>Splits a double-null-terminated multi-string into its items.</summary>
    internal static string[] ParseMultiString(ReadOnlySpan<char> value)
    {
        List<string> items = [];
        int position = 0;
        while (TryReadMultiStringItem(value, ref position, out ReadOnlySpan<char> item))
            items.Add(item.ToString());

        return [.. items];
    }

    /// <summary>Reads the multi-string item at <paramref name="position"/> and advances past its terminator.</summary>
    internal static bool TryReadMultiStringItem(ReadOnlySpan<char> value, ref int position, out ReadOnlySpan<char> item)
    {
        item = [];
        if (position >= value.Length) return false;

        ReadOnlySpan<char> remaining = value[position..];
        int terminatorOffset = remaining.IndexOf('\0');
        int itemLength = terminatorOffset >= 0 ? terminatorOffset : remaining.Length;
        if (itemLength == 0) return false;

        item = remaining[..itemLength];
        position += itemLength + 1;
        return true;
    }

    private static int Query(string? deviceName, ref char[] buffer)
    {
        if (buffer.Length < InitialBufferLength) buffer = new char[InitialBufferLength];
        while (true)
        {
            uint characterCount = QueryDosDeviceW(deviceName, buffer, (uint)buffer.Length);
            if (characterCount > 0) return Math.Min(buffer.Length, checked((int)characterCount));

            if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer || buffer.Length >= MaximumBufferLength)
                return 0;

            buffer = new char[Math.Min(checked(buffer.Length * 2), MaximumBufferLength)];
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(
        string? deviceName,
        [Out] char[] targetPath,
        uint maximumCharacterCount);
}
