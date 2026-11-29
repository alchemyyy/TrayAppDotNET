using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TaskManagerTrayAppDotNET.Services;

/// <summary>Reads all core process counters with one SystemProcessInformation query.</summary>
// Records are read in place from the native buffer (no Marshal.PtrToStructure boxing per process and thread per tick)
internal sealed unsafe class SystemProcessSnapshot : IDisposable
{
    private const int SystemProcessInformation = 5;
    private const int SystemFullProcessInformation = 148;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);
    private const int InitialBufferSize = 1024 * 1024;
    private const int BufferGrowthSlack = 64 * 1024;
    private const int MaximumBufferSize = 64 * 1024 * 1024;
    private const int DiskCountersPrefixSize = sizeof(long) * 2;
    private const uint WaitingThreadState = 5;
    private const uint SuspendedWaitReason = 5;

    private static readonly int ProcessHeaderSize = Marshal.SizeOf<SYSTEM_PROCESS_INFORMATION>();
    private static readonly int ThreadEntrySize = Marshal.SizeOf<SYSTEM_THREAD_INFORMATION>();
    private static readonly int ExtendedThreadEntrySize = Marshal.SizeOf<SYSTEM_EXTENDED_THREAD_INFORMATION>();
    private static readonly int ProcessExtensionSize = Marshal.SizeOf<SYSTEM_PROCESS_INFORMATION_EXTENSION>();

    private IntPtr _buffer;
    private int _bufferSize;
    private int _activeThreadEntrySize = ThreadEntrySize;
    private bool _hasJobObjectIDs;
    private bool _lastRequestedJobObjectIDs;
    private bool _disposed;

    public bool HasJobObjectIDs => _hasJobObjectIDs;

    /// <summary>Totals of the last successful <see cref="TryCapture"/>, counted like <see cref="TryCaptureTotals"/>.</summary>
    public SystemProcessTotals LastCaptureTotals { get; private set; }

    public bool TryCapture(
        Dictionary<int, SystemProcessData> destination,
        bool includeJobObjectIDs = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(destination);

        if (_lastRequestedJobObjectIDs != includeJobObjectIDs)
        {
            ReleaseBuffer();
            _lastRequestedJobObjectIDs = includeJobObjectIDs;
        }

        if (includeJobObjectIDs
            && TryCaptureCore(
                destination,
                SystemFullProcessInformation,
                hasFullProcessInformation: true))
            return true;

        return TryCaptureCore(
            destination,
            SystemProcessInformation,
            hasFullProcessInformation: false);
    }

    /// <summary>Counts every process entry and sums their thread and handle counts the way Task Manager does.</summary>
    /// <remarks>
    /// Taskmgr.exe fills its CPU page Processes, Threads, and Handles values in WdcApplicationsMonitor::Update,
    /// which adds NumberOfThreads and HandleCount over every SystemProcessInformation entry, the Idle process
    /// included. The query reuses the snapshot buffer, so it invalidates entry offsets from an earlier capture.
    /// </remarks>
    public bool TryCaptureTotals(out SystemProcessTotals totals)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        totals = default;
        if (!TryQuery(SystemProcessInformation, out int validLength)) return false;

        uint processCount = 0;
        ulong threadCount = 0;
        ulong handleCount = 0;
        int entryOffset = 0;
        while (entryOffset + ProcessHeaderSize <= validLength)
        {
            ref readonly SYSTEM_PROCESS_INFORMATION process =
                ref *(SYSTEM_PROCESS_INFORMATION*)IntPtr.Add(_buffer, entryOffset);
            processCount++;
            threadCount += process.NumberOfThreads;
            handleCount += process.HandleCount;
            if (process.NextEntryOffset == 0)
            {
                totals = new SystemProcessTotals(
                    processCount,
                    ToUInt32(threadCount),
                    ToUInt32(handleCount));
                return true;
            }

            if (process.NextEntryOffset > int.MaxValue
                || process.NextEntryOffset < ProcessHeaderSize
                || entryOffset > validLength - (int)process.NextEntryOffset)
                return false;

            entryOffset += (int)process.NextEntryOffset;
        }

        return false;
    }

    public void ReleaseQueryBuffer()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ReleaseBuffer();
    }

    private bool TryCaptureCore(
        Dictionary<int, SystemProcessData> destination,
        int informationClass,
        bool hasFullProcessInformation)
    {
        destination.Clear();
        if (!TryQuery(informationClass, out int validLength)) return false;

        _hasJobObjectIDs = hasFullProcessInformation;
        _activeThreadEntrySize = hasFullProcessInformation
            ? ExtendedThreadEntrySize
            : ThreadEntrySize;
        return ParseSnapshot(destination, validLength, hasFullProcessInformation);
    }

    /// <summary>Runs one query, growing the buffer until the whole snapshot fits.</summary>
    private bool TryQuery(int informationClass, out int validLength)
    {
        validLength = 0;
        EnsureBuffer(InitialBufferSize);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint requiredLength;
            int status = NtDll.NtQuerySystemInformation(
                informationClass,
                (void*)_buffer,
                (uint)_bufferSize,
                &requiredLength);
            if (status >= 0)
            {
                validLength = requiredLength > 0 ? checked((int)requiredLength) : _bufferSize;
                return true;
            }

            if (!IsBufferSizeStatus(status) || _bufferSize >= MaximumBufferSize)
                return false;

            int requestedSize = requiredLength > _bufferSize
                ? checked((int)requiredLength + BufferGrowthSlack)
                : checked(_bufferSize * 2);
            EnsureBuffer(Math.Min(MaximumBufferSize, requestedSize));
        }

        return false;
    }

    private bool ParseSnapshot(
        Dictionary<int, SystemProcessData> destination,
        int validLength,
        bool hasFullProcessInformation)
    {
        int entryOffset = 0;
        uint processCount = 0;
        ulong totalThreadCount = 0;
        ulong totalHandleCount = 0;
        while (entryOffset >= 0 && entryOffset + ProcessHeaderSize <= validLength)
        {
            IntPtr entryAddress = IntPtr.Add(_buffer, entryOffset);
            ref readonly SYSTEM_PROCESS_INFORMATION process = ref *(SYSTEM_PROCESS_INFORMATION*)entryAddress;
            processCount++;
            totalThreadCount += process.NumberOfThreads;
            totalHandleCount += process.HandleCount;
            long processIDValue = process.UniqueProcessID.ToInt64();
            if (processIDValue is >= 0 and <= int.MaxValue)
            {
                int processID = (int)processIDValue;
                int entryLength = process.NextEntryOffset == 0
                    ? validLength - entryOffset
                    : (int)Math.Min(process.NextEntryOffset, int.MaxValue);
                int threadEntrySize = hasFullProcessInformation
                    ? ExtendedThreadEntrySize
                    : ThreadEntrySize;
                int availableThreadCount = Math.Max(val1: 0, (entryLength - ProcessHeaderSize) / threadEntrySize);
                int threadCount = (int)Math.Min(process.NumberOfThreads, (uint)availableThreadCount);
                bool hasDiskCounters = TryReadDiskCounters(
                    entryAddress,
                    entryLength,
                    threadEntrySize,
                    threadCount,
                    out ulong diskReadBytes,
                    out ulong diskWriteBytes);
                long jobObjectID = hasFullProcessInformation
                    ? ReadJobObjectID(entryAddress, entryLength, threadCount)
                    : -1;
                destination[processID] = new SystemProcessData(
                    process.CreateTime,
                    ToProcessID(process.InheritedFromUniqueProcessID),
                    SaturatingAdd(process.KernelTime, process.UserTime),
                    process.CycleTime,
                    ToNonNegativeLong(process.WorkingSetSize),
                    ToNonNegativeLong(process.PeakWorkingSetSize),
                    Math.Max(val1: 0, process.WorkingSetPrivateSize),
                    ToNonNegativeLong(process.PrivatePageCount),
                    ToNonNegativeLong(process.QuotaPagedPoolUsage),
                    ToNonNegativeLong(process.QuotaNonPagedPoolUsage),
                    process.PageFaultCount,
                    process.BasePriority,
                    ToInt32(process.HandleCount),
                    ToInt32(process.SessionID),
                    threadCount,
                    entryOffset,
                    ToNonNegativeUInt64(process.ReadOperationCount),
                    ToNonNegativeUInt64(process.WriteOperationCount),
                    ToNonNegativeUInt64(process.OtherOperationCount),
                    ToNonNegativeUInt64(process.ReadTransferCount),
                    ToNonNegativeUInt64(process.WriteTransferCount),
                    ToNonNegativeUInt64(process.OtherTransferCount),
                    diskReadBytes,
                    diskWriteBytes,
                    hasDiskCounters,
                    jobObjectID);
            }

            if (process.NextEntryOffset == 0)
            {
                LastCaptureTotals = new SystemProcessTotals(
                    processCount,
                    ToUInt32(totalThreadCount),
                    ToUInt32(totalHandleCount));
                return true;
            }

            if (process.NextEntryOffset > int.MaxValue
                || process.NextEntryOffset < ProcessHeaderSize
                || entryOffset > validLength - (int)process.NextEntryOffset)
            {
                destination.Clear();
                return false;
            }

            entryOffset += (int)process.NextEntryOffset;
        }

        destination.Clear();
        return false;
    }

    private static bool TryReadDiskCounters(
        IntPtr entryAddress,
        int entryLength,
        int threadEntrySize,
        int threadCount,
        out ulong bytesRead,
        out ulong bytesWritten)
    {
        bytesRead = 0;
        bytesWritten = 0;
        // Windows appends PROCESS_DISK_COUNTERS immediately after the process thread array
        long extensionOffset = ProcessHeaderSize + (long)threadCount * threadEntrySize;
        if (extensionOffset < 0 || extensionOffset > entryLength - DiskCountersPrefixSize)
            return false;

        IntPtr extensionAddress = IntPtr.Add(entryAddress, (int)extensionOffset);
        bytesRead = unchecked((ulong)Marshal.ReadInt64(extensionAddress));
        bytesWritten = unchecked((ulong)Marshal.ReadInt64(extensionAddress, sizeof(long)));
        return true;
    }

    private static long ReadJobObjectID(IntPtr entryAddress, int entryLength, int threadCount)
    {
        long extensionOffset = ProcessHeaderSize + (long)threadCount * ExtendedThreadEntrySize;
        if (extensionOffset < 0 || extensionOffset > entryLength - ProcessExtensionSize) return -1;

        IntPtr extensionAddress = IntPtr.Add(entryAddress, (int)extensionOffset);
        SYSTEM_PROCESS_INFORMATION_EXTENSION extension = *(SYSTEM_PROCESS_INFORMATION_EXTENSION*)extensionAddress;
        return extension.JobObjectID;
    }

    public ProcessExecutionState ReadExecutionState(SystemProcessData process)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (process.NativeEntryOffset < 0 || process.NativeEntryOffset > _bufferSize - ProcessHeaderSize)
            return ProcessExecutionState.Running;

        IntPtr processAddress = IntPtr.Add(_buffer, process.NativeEntryOffset);
        return AreAllThreadsSuspended(processAddress, process.ThreadCount)
            ? ProcessExecutionState.Suspended
            : ProcessExecutionState.Running;
    }

    /// <summary>Copies cumulative CPU counters for the threads belonging to one process.</summary>
    public int ReadThreadCPUSamples(
        SystemProcessData process,
        Span<SystemThreadCPUSample> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (process.NativeEntryOffset < 0
            || process.NativeEntryOffset > _bufferSize - ProcessHeaderSize
            || process.ThreadCount <= 0
            || destination.IsEmpty)
            return 0;

        int maximumSampleCount = Math.Min(process.ThreadCount, destination.Length);
        IntPtr threadAddress = IntPtr.Add(
            IntPtr.Add(_buffer, process.NativeEntryOffset),
            ProcessHeaderSize);
        int sampleCount = 0;
        for (int threadIndex = 0; threadIndex < maximumSampleCount; threadIndex++)
        {
            ref readonly SYSTEM_THREAD_INFORMATION thread = ref *(SYSTEM_THREAD_INFORMATION*)threadAddress;
            long threadID = thread.ClientID.UniqueThread.ToInt64();
            if (threadID > 0)
            {
                destination[sampleCount] = new SystemThreadCPUSample(
                    threadID,
                    thread.CreateTime,
                    SaturatingAdd(thread.KernelTime, thread.UserTime));
                sampleCount++;
            }

            threadAddress = IntPtr.Add(threadAddress, _activeThreadEntrySize);
        }

        return sampleCount;
    }

    private bool AreAllThreadsSuspended(IntPtr processAddress, int threadCount)
    {
        if (threadCount <= 0) return false;

        IntPtr threadAddress = IntPtr.Add(processAddress, ProcessHeaderSize);
        for (int threadIndex = 0; threadIndex < threadCount; threadIndex++)
        {
            ref readonly SYSTEM_THREAD_INFORMATION thread = ref *(SYSTEM_THREAD_INFORMATION*)threadAddress;
            if (thread.ThreadState != WaitingThreadState || thread.WaitReason != SuspendedWaitReason)
                return false;
            threadAddress = IntPtr.Add(threadAddress, _activeThreadEntrySize);
        }

        return true;
    }

    /// <summary>Materializes a process name only when a new process identity needs static data.</summary>
    public string ReadImageName(SystemProcessData process)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (process.NativeEntryOffset < 0 || process.NativeEntryOffset > _bufferSize - ProcessHeaderSize)
            return string.Empty;

        IntPtr processAddress = IntPtr.Add(_buffer, process.NativeEntryOffset);
        ref readonly SYSTEM_PROCESS_INFORMATION nativeProcess = ref *(SYSTEM_PROCESS_INFORMATION*)processAddress;
        if (nativeProcess.ImageName.Buffer == IntPtr.Zero || nativeProcess.ImageName.Length == 0)
            return string.Empty;

        return Marshal.PtrToStringUni(
            nativeProcess.ImageName.Buffer,
            nativeProcess.ImageName.Length / sizeof(char));
    }

    private void EnsureBuffer(int requiredSize)
    {
        if (_buffer != IntPtr.Zero && _bufferSize >= requiredSize) return;

        if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
        _buffer = Marshal.AllocHGlobal(requiredSize);
        _bufferSize = requiredSize;
    }

    private void ReleaseBuffer()
    {
        if (_buffer == IntPtr.Zero) return;

        Marshal.FreeHGlobal(_buffer);
        _buffer = IntPtr.Zero;
        _bufferSize = 0;
    }

    // Without the cast ReSharper reads the comparison as nuint and reports CS0652
    // ReSharper disable once RedundantCast
    private static long ToNonNegativeLong(nuint value) => (ulong)value > long.MaxValue ? long.MaxValue : (long)value;

    private static ulong ToNonNegativeUInt64(long value) => value <= 0 ? 0 : (ulong)value;

    private static int ToInt32(uint value) => value > int.MaxValue ? int.MaxValue : (int)value;

    private static uint ToUInt32(ulong value) => value > uint.MaxValue ? uint.MaxValue : (uint)value;

    private static int ToProcessID(IntPtr value)
    {
        long processID = value.ToInt64();
        return processID is >= 0 and <= int.MaxValue ? (int)processID : -1;
    }

    private static bool IsBufferSizeStatus(int status) =>
        status is StatusInfoLengthMismatch or StatusBufferOverflow or StatusBufferTooSmall;

    private static long SaturatingAdd(long left, long right)
    {
        if (left <= 0) return Math.Max(val1: 0, right);
        if (right <= 0) return left;
        return left > long.MaxValue - right ? long.MaxValue : left + right;
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        ReleaseBuffer();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_PROCESS_INFORMATION
    {
        public uint NextEntryOffset;
        public uint NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount;
        public uint NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime;
        public long UserTime;
        public long KernelTime;
        public NtDll.UNICODE_STRING ImageName;
        public int BasePriority;
        public IntPtr UniqueProcessID;
        public IntPtr InheritedFromUniqueProcessID;
        public uint HandleCount;
        public uint SessionID;
        public nuint UniqueProcessKey;
        public nuint PeakVirtualSize;
        public nuint VirtualSize;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivatePageCount;
        public long ReadOperationCount;
        public long WriteOperationCount;
        public long OtherOperationCount;
        public long ReadTransferCount;
        public long WriteTransferCount;
        public long OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CLIENT_ID
    {
        public IntPtr UniqueProcess;
        public IntPtr UniqueThread;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_THREAD_INFORMATION
    {
        public long KernelTime;
        public long UserTime;
        public long CreateTime;
        public uint WaitTime;
        public IntPtr StartAddress;
        public CLIENT_ID ClientID;
        public int Priority;
        public int BasePriority;
        public uint ContextSwitches;
        public uint ThreadState;
        public uint WaitReason;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_EXTENDED_THREAD_INFORMATION
    {
        public SYSTEM_THREAD_INFORMATION ThreadInformation;
        public nuint StackBase;
        public nuint StackLimit;
        public IntPtr Win32StartAddress;
        public IntPtr TEBBase;
        public nuint Reserved2;
        public nuint Reserved3;
        public nuint Reserved4;
    }

    // SystemFullProcessInformation uses this private x64 layout after the extended thread array
    [StructLayout(LayoutKind.Explicit, Size = 368)]
    private struct SYSTEM_PROCESS_INFORMATION_EXTENSION
    {
        [FieldOffset(352)]
        public uint JobObjectID;
    }
}

internal readonly record struct SystemProcessData(
    long CreationTimeTicks,
    int ParentProcessID,
    long TotalProcessorTicks,
    ulong CycleCount,
    long WorkingSetBytes,
    long PeakWorkingSetBytes,
    long PrivateWorkingSetBytes,
    long CommitSizeBytes,
    long PagedPoolBytes,
    long NonPagedPoolBytes,
    long PageFaultCount,
    int BasePriority,
    int HandleCount,
    int SessionID,
    int ThreadCount,
    int NativeEntryOffset,
    ulong IOReadOperations,
    ulong IOWriteOperations,
    ulong IOOtherOperations,
    ulong IOReadBytes,
    ulong IOWriteBytes,
    ulong IOOtherBytes,
    ulong DiskReadBytes,
    ulong DiskWriteBytes,
    bool HasDiskCounters,
    long JobObjectID);

/// <summary>Process count plus the thread and handle counts summed over every process entry.</summary>
internal readonly record struct SystemProcessTotals(
    uint ProcessCount,
    uint ThreadCount,
    uint HandleCount);

/// <summary>Process totals a sampler already took this tick, so another sampler need not walk the process list again.</summary>
internal interface IRecentProcessTotals
{
    /// <summary>Returns the latest totals when they were captured no longer than <paramref name="maxAge"/> ago.</summary>
    bool TryGetRecent(TimeSpan maxAge, out SystemProcessTotals totals);
}

/// <summary>Thread-safe holder of the latest published process totals and their capture time.</summary>
internal sealed class RecentProcessTotals(Func<long> getTimestamp) : IRecentProcessTotals
{
    private readonly Lock _gate = new();
    private SystemProcessTotals _totals;
    private long _timestamp;
    private bool _hasTotals;

    public RecentProcessTotals()
        : this(Stopwatch.GetTimestamp)
    {
    }

    public void Publish(SystemProcessTotals totals)
    {
        long timestamp = getTimestamp();
        lock (_gate)
        {
            _totals = totals;
            _timestamp = timestamp;
            _hasTotals = true;
        }
    }

    public void Clear()
    {
        lock (_gate)
            _hasTotals = false;
    }

    public bool TryGetRecent(TimeSpan maxAge, out SystemProcessTotals totals)
    {
        bool hasTotals;
        long timestamp;
        lock (_gate)
        {
            hasTotals = _hasTotals;
            timestamp = _timestamp;
            totals = _totals;
        }

        if (hasTotals && Stopwatch.GetElapsedTime(timestamp, getTimestamp()) <= maxAge) return true;

        totals = default;
        return false;
    }
}
