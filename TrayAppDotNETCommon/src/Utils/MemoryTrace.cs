using System.Runtime.InteropServices;

namespace TrayAppDotNETCommon.Utils;

/// <summary>
/// Opt-in memory log for measuring an app's footprint: with the environment variable
/// <see cref="EnvironmentVariable"/> set to a number of seconds, every that many seconds the app log gets one line with
/// the private working set (the Memory column of Task Manager), the commit charge, the GC heap (size, committed,
/// fragmented), the bytes allocated since the last line and the collection counts. The watcher passes the variable
/// on to the monitored app.
/// </summary>
public static class MemoryTrace
{
    public const string EnvironmentVariable = "TRAYAPPDOTNET_MEMORY_TRACE_SECONDS";

    private const double Megabyte = 1024 * 1024;
    private static Timer? _timer;
    private static long _lastAllocated;

    /// <summary>Starts the log when the environment variable asks for it; does nothing otherwise.</summary>
    public static void StartIfRequested()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(EnvironmentVariable), out int seconds) || seconds < 1)
            return;

        TimeSpan period = TimeSpan.FromSeconds(seconds);
        _lastAllocated = GC.GetTotalAllocatedBytes();
        _timer = new Timer(static _ => LogLine(), state: null, period, period);
        TADNLog.Log($"MemoryTrace: every {seconds} s; GC configuration: "
                    + string.Join(", ", GC.GetConfigurationVariables().Select(static pair => $"{pair.Key}={pair.Value}")));
    }

    private static void LogLine()
    {
        try
        {
            GCMemoryInfo gc = GC.GetGCMemoryInfo();
            long allocated = GC.GetTotalAllocatedBytes();
            long allocatedSince = allocated - Interlocked.Exchange(ref _lastAllocated, allocated);
            PROCESS_MEMORY_COUNTERS_EX2 counters = new() { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX2>() };
            bool haveCounters = K32GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.cb);
            TADNLog.Log(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"MemoryTrace: privateWS={(haveCounters ? counters.PrivateWorkingSetSize / Megabyte : -1):F1}MB "
                + $"commit={(haveCounters ? counters.PrivateUsage / Megabyte : -1):F1}MB "
                + $"gcHeap={gc.HeapSizeBytes / Megabyte:F1}MB gcCommitted={gc.TotalCommittedBytes / Megabyte:F1}MB "
                + $"gcFragmented={gc.FragmentedBytes / Megabyte:F1}MB allocated={allocatedSince / Megabyte:F1}MB "
                + $"gen0={GC.CollectionCount(0)} gen1={GC.CollectionCount(1)} gen2={GC.CollectionCount(2)}"));
        }
        catch (Exception ex)
        {
            TADNLog.Log($"MemoryTrace: {ex.Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
        public nuint PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(
        IntPtr process,
        ref PROCESS_MEMORY_COUNTERS_EX2 counters,
        uint size);
}
