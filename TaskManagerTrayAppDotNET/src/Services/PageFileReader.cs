using System.Runtime.InteropServices;

namespace TaskManagerTrayAppDotNET.Services;

/// <summary>Reads every page file's size and use from <c>SystemPageFileInformationEx</c>.</summary>
/// <remarks>
/// One small kernel query per sample that needs no administrator rights. Sizes come back in pages. An unchanged page
/// file set returns the previous array, and unchanged paths and entries are reused when sizes change.
/// </remarks>
internal sealed unsafe class PageFileReader
{
    private const int SystemPageFileInformationEx = 144;
    private const int InitialBufferSize = 512;
    private const int MaximumBufferSize = 64 * 1024;

    private byte[] _buffer = new byte[InitialBufferSize];
    private PageFileSnapshot[] _previous = [];

    /// <summary>Returns the current page files in kernel order, or none when the query fails.</summary>
    public PageFileSnapshot[] Read()
    {
        while (true)
        {
            int status;
            uint returnLength;
            fixed (byte* buffer = _buffer)
            {
                status = NtDll.NtQuerySystemInformation(
                    SystemPageFileInformationEx,
                    buffer,
                    (uint)_buffer.Length,
                    &returnLength);
                if (status >= 0) return _previous = Parse(buffer, (int)Math.Min(returnLength, (uint)_buffer.Length));
            }

            if (status != NtDll.StatusInfoLengthMismatch || _buffer.Length >= MaximumBufferSize) return _previous = [];
            _buffer = new byte[Math.Min(MaximumBufferSize, Math.Max(_buffer.Length * 2, (int)returnLength))];
        }
    }

    private PageFileSnapshot[] Parse(byte* buffer, int length)
    {
        if (length < sizeof(SYSTEM_PAGEFILE_INFORMATION_EX)) return [];

        ulong pageSize = (ulong)Environment.SystemPageSize;
        int count = 0;
        bool unchanged = true;
        for (int offset = 0; TryReadEntry(buffer, length, ref offset, out SYSTEM_PAGEFILE_INFORMATION_EX* entry);)
        {
            unchanged = unchanged
                        && count < _previous.Length
                        && Matches(_previous[count], entry, pageSize);
            count++;
        }

        if (unchanged && count == _previous.Length) return _previous;

        PageFileSnapshot[] pageFiles = new PageFileSnapshot[count];
        int index = 0;
        for (int offset = 0; TryReadEntry(buffer, length, ref offset, out SYSTEM_PAGEFILE_INFORMATION_EX* entry);)
            pageFiles[index++] = CreateSnapshot(entry, pageSize);
        return pageFiles;
    }

    /// <summary>Reads the entry at <paramref name="offset"/> and advances it; -1 marks the end of the list.</summary>
    private static bool TryReadEntry(
        byte* buffer,
        int length,
        ref int offset,
        out SYSTEM_PAGEFILE_INFORMATION_EX* entry)
    {
        if (offset < 0 || offset + sizeof(SYSTEM_PAGEFILE_INFORMATION_EX) > length)
        {
            entry = null;
            return false;
        }

        entry = (SYSTEM_PAGEFILE_INFORMATION_EX*)(buffer + offset);
        offset = entry->NextEntryOffset == 0 ? -1 : offset + (int)entry->NextEntryOffset;
        return true;
    }

    private PageFileSnapshot CreateSnapshot(SYSTEM_PAGEFILE_INFORMATION_EX* entry, ulong pageSize)
    {
        ReadOnlySpan<char> path = ReadPath(entry);
        for (int index = 0; index < _previous.Length; index++)
        {
            PageFileSnapshot previous = _previous[index];
            if (!path.SequenceEqual(previous.Path)) continue;

            return Matches(previous, entry, pageSize)
                ? previous
                : previous with
                {
                    InUseBytes = entry->TotalInUse * pageSize,
                    SizeBytes = entry->TotalSize * pageSize,
                    PeakInUseBytes = entry->PeakUsage * pageSize
                };
        }

        string newPath = new(path);
        return new PageFileSnapshot(
            newPath,
            GetDriveName(newPath),
            entry->TotalInUse * pageSize,
            entry->TotalSize * pageSize,
            entry->PeakUsage * pageSize);
    }

    private static bool Matches(PageFileSnapshot previous, SYSTEM_PAGEFILE_INFORMATION_EX* entry, ulong pageSize) =>
        previous.InUseBytes == entry->TotalInUse * pageSize
        && previous.SizeBytes == entry->TotalSize * pageSize
        && previous.PeakInUseBytes == entry->PeakUsage * pageSize
        && ReadPath(entry).SequenceEqual(previous.Path);

    private static ReadOnlySpan<char> ReadPath(SYSTEM_PAGEFILE_INFORMATION_EX* entry)
    {
        ReadOnlySpan<char> nativePath = entry->PageFileName.Buffer == IntPtr.Zero
            ? []
            : new ReadOnlySpan<char>((char*)entry->PageFileName.Buffer, entry->PageFileName.Length / 2);
        return nativePath.StartsWith(@"\??\") ? nativePath[4..] : nativePath;
    }

    /// <summary>Returns the drive letter a page file path starts with, or the whole path without one.</summary>
    internal static string GetDriveName(string path) =>
        path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':'
            ? char.ToUpperInvariant(path[0]).ToString()
            : path;

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_PAGEFILE_INFORMATION_EX
    {
        public uint NextEntryOffset;
        public uint TotalSize;
        public uint TotalInUse;
        public uint PeakUsage;
        public UNICODE_STRING PageFileName;
        public uint MinimumSize;
        public uint MaximumSize;
    }
}
