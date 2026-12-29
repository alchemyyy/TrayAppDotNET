using System.Runtime.InteropServices;

namespace TrayAppDotNETCommon.Interop;

/// <summary>ntdll.dll interop shared by every app: system and process information queries.</summary>
public static unsafe class NtDll
{
    private const int ProcessBasicInformation = 0;
    public const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    /// <summary>PROCESSINFOCLASS ProcessCommandLineInformation: needs only PROCESS_QUERY_LIMITED_INFORMATION.</summary>
    public const int ProcessCommandLineInformation = 60;

    /// <summary>
    /// One signature for every information class: callers pass a pointer to their own buffer or structure and
    /// read the required length only when they need it (pass null otherwise).
    /// </summary>
    [DllImport("ntdll.dll")]
    public static extern int NtQuerySystemInformation(
        int systemInformationClass,
        void* systemInformation,
        uint systemInformationLength,
        uint* returnLength);

    [DllImport("ntdll.dll")]
    public static extern int NtQuerySystemInformationEx(
        int systemInformationClass,
        void* inputBuffer,
        uint inputBufferLength,
        void* systemInformation,
        uint systemInformationLength,
        uint* returnLength);

    [DllImport("ntdll.dll")]
    public static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        void* processInformation,
        int processInformationLength,
        int* returnLength);

    /// <summary>Reads the kernel creator PID, or -1 when the process cannot be queried.</summary>
    public static int ReadParentProcessID(IntPtr processHandle)
    {
        PROCESS_BASIC_INFORMATION information;
        int status = NtQueryInformationProcess(
            processHandle,
            ProcessBasicInformation,
            &information,
            sizeof(PROCESS_BASIC_INFORMATION),
            returnLength: null);
        if (status < 0) return -1;

        long parentProcessID = information.InheritedFromUniqueProcessID.ToInt64();
        return parentProcessID is >= 0 and <= int.MaxValue ? (int)parentProcessID : -1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2A;
        public IntPtr Reserved2B;
        public IntPtr UniqueProcessID;
        public IntPtr InheritedFromUniqueProcessID;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }
}
