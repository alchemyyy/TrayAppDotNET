using System.Runtime.InteropServices;
using TaskManagerTrayAppDotNET.Interop;

namespace TaskManagerTrayAppDotNET.Services;

internal readonly record struct ProcessWindowGroupingFacts(
    ProcessIndependentWindowState IndependentWindowState,
    string? ApplicationUserModelID,
    bool IsApplicationUserModelIDAmbiguous);

/// <summary>Captures qualifying top-level windows once per semantic process snapshot.</summary>
// Per-process facts and their AppUserModelID strings are kept between captures and reused while unchanged
internal sealed class ProcessWindowGroupingFactsCollector
{
    // IPropertyStore::GetValue in the interface's vtable
    private const int PropertyStoreGetValueSlot = 5;

    private readonly User32.EnumWindowsProc _enumerateWindowCallback;
    private readonly Dictionary<int, MutableProcessWindowFacts> _factsByProcessID = new(256);
    private readonly List<int> _staleProcessIDs = [];
    private long _generation;
    private int _capturedProcessCount;
    private bool _captureSucceeded;
    private bool _callbackFailureLogged;

    public ProcessWindowGroupingFactsCollector() => _enumerateWindowCallback = OnEnumerateWindow;

    /// <summary>Replaces all prior window facts with one complete desktop enumeration.</summary>
    public void Capture()
    {
        _generation++;
        _capturedProcessCount = 0;
        _captureSucceeded = User32.EnumWindows(_enumerateWindowCallback, IntPtr.Zero);
        RemoveStaleFacts();
    }

    public ProcessWindowGroupingFacts GetFacts(int processID)
    {
        if (!_captureSucceeded)
        {
            return new ProcessWindowGroupingFacts(
                ProcessIndependentWindowState.Unknown,
                ApplicationUserModelID: null,
                IsApplicationUserModelIDAmbiguous: false);
        }

        if (!_factsByProcessID.TryGetValue(processID, out MutableProcessWindowFacts? facts)
            || facts.Generation != _generation)
        {
            return new ProcessWindowGroupingFacts(
                ProcessIndependentWindowState.None,
                ApplicationUserModelID: null,
                IsApplicationUserModelIDAmbiguous: false);
        }

        ProcessIndependentWindowState windowState = facts.HasQualifyingWindow
            ? ProcessIndependentWindowState.Qualifying
            : facts.HadClassificationFailure
                ? ProcessIndependentWindowState.Unknown
                : ProcessIndependentWindowState.None;
        return new ProcessWindowGroupingFacts(
            windowState,
            facts.IsApplicationUserModelIDAmbiguous ? null : facts.ApplicationUserModelID,
            facts.IsApplicationUserModelIDAmbiguous);
    }

    private bool OnEnumerateWindow(IntPtr windowHandle, IntPtr parameter)
    {
        _ = parameter;
        // An exception must never unwind into user32: under Native AOT that terminates the process
        try
        {
            CollectWindow(windowHandle);
        }
        catch (Exception exception)
        {
            if (!_callbackFailureLogged)
            {
                _callbackFailureLogged = true;
                TADNLog.Log($"ProcessWindowGroupingFactsCollector: window enumeration callback failed: {exception}");
            }
        }

        return true;
    }

    private void CollectWindow(IntPtr windowHandle)
    {
        TopLevelWindowClass qualification = TopLevelWindowClassifier.Classify(windowHandle);
        if (qualification == TopLevelWindowClass.NotQualifying) return;

        // A ghost window belongs to dwm.exe; charge the hung window it covers, as the Status column does
        IntPtr hungWindowHandle = User32.HungWindowFromGhostWindow(windowHandle);
        IntPtr processWindowHandle = hungWindowHandle != IntPtr.Zero ? hungWindowHandle : windowHandle;
        _ = User32.GetWindowThreadProcessId(processWindowHandle, out uint nativeProcessID);
        if (nativeProcessID > int.MaxValue) return;
        int processID = (int)nativeProcessID;

        if (!_factsByProcessID.TryGetValue(processID, out MutableProcessWindowFacts? facts))
        {
            facts = new MutableProcessWindowFacts();
            _factsByProcessID.Add(processID, facts);
        }

        if (facts.Generation != _generation)
        {
            facts.Reset(_generation);
            _capturedProcessCount++;
        }

        if (qualification == TopLevelWindowClass.Unknown)
        {
            facts.HadClassificationFailure = true;
            return;
        }

        facts.HasQualifyingWindow = true;
        AddWindowApplicationUserModelID(windowHandle, facts);
    }

    private static void AddWindowApplicationUserModelID(IntPtr windowHandle, MutableProcessWindowFacts facts)
    {
        Guid interfaceID = PropertyStore.InterfaceID;
        int result = NativeMethods.SHGetPropertyStoreForWindow(
            windowHandle,
            ref interfaceID,
            out IntPtr propertyStore);
        if (result < 0 || propertyStore == IntPtr.Zero) return;

        try
        {
            AddApplicationUserModelID(propertyStore, facts);
        }
        finally
        {
            PropertyStore.Release(propertyStore);
        }
    }

    /// <summary>Compares the VT_LPWSTR value in place, so an unchanged ID is not copied into a new string.</summary>
    private static unsafe void AddApplicationUserModelID(IntPtr propertyStore, MutableProcessWindowFacts facts)
    {
        void** virtualTable = *(void***)propertyStore;
        delegate* unmanaged[Stdcall]<IntPtr, PROPERTYKEY*, PROPVARIANT*, int> getValue =
            (delegate* unmanaged[Stdcall]<IntPtr, PROPERTYKEY*, PROPVARIANT*, int>)virtualTable[
                PropertyStoreGetValueSlot];
        PROPERTYKEY key = PropertyStore.AppUserModelIDKey;
        PROPVARIANT value = default;
        try
        {
            if (getValue(propertyStore, &key, &value) < 0
                || value.vt != PROPVARIANT.VT_LPWSTR
                || value.p1 == IntPtr.Zero)
                return;

            facts.AddApplicationUserModelID(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)value.p1));
        }
        finally
        {
            _ = PropertyStore.PropVariantClear(ref value);
        }
    }

    private void RemoveStaleFacts()
    {
        if (_factsByProcessID.Count == _capturedProcessCount) return;

        _staleProcessIDs.Clear();
        foreach (KeyValuePair<int, MutableProcessWindowFacts> pair in _factsByProcessID)
        {
            if (pair.Value.Generation != _generation)
                _staleProcessIDs.Add(pair.Key);
        }

        for (int staleIndex = 0; staleIndex < _staleProcessIDs.Count; staleIndex++)
            _factsByProcessID.Remove(_staleProcessIDs[staleIndex]);
    }

    private sealed class MutableProcessWindowFacts
    {
        private string? _previousApplicationUserModelID;

        public long Generation;
        public string? ApplicationUserModelID;
        public bool IsApplicationUserModelIDAmbiguous;
        public bool HasQualifyingWindow;
        public bool HadClassificationFailure;

        public void Reset(long generation)
        {
            Generation = generation;
            if (ApplicationUserModelID != null) _previousApplicationUserModelID = ApplicationUserModelID;
            ApplicationUserModelID = null;
            IsApplicationUserModelIDAmbiguous = false;
            HasQualifyingWindow = false;
            HadClassificationFailure = false;
        }

        /// <summary>Keeps the first ID; a second, case-insensitively different ID makes the process ambiguous.</summary>
        public void AddApplicationUserModelID(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty) return;

            if (ApplicationUserModelID == null)
            {
                ApplicationUserModelID = _previousApplicationUserModelID != null
                                         && value.SequenceEqual(_previousApplicationUserModelID)
                    ? _previousApplicationUserModelID
                    : value.ToString();
                return;
            }

            if (!value.Equals(ApplicationUserModelID, StringComparison.OrdinalIgnoreCase))
                IsApplicationUserModelIDAmbiguous = true;
        }
    }

    private static class NativeMethods
    {
        [DllImport("shell32.dll")]
        public static extern int SHGetPropertyStoreForWindow(
            IntPtr windowHandle,
            ref Guid interfaceID,
            out IntPtr propertyStore);
    }
}
