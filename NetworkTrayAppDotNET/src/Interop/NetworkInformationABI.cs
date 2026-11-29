using System.Runtime.InteropServices;
using Windows.Networking.Connectivity;
using WinRT;

namespace NetworkTrayAppDotNET.Interop;

/// <summary>
/// Reads Windows.Networking.Connectivity.NetworkInformation connection profiles through raw ABI calls. The C#/WinRT
/// ConnectionProfile and profile-list wrappers are not IDisposable and hold their native objects until they are
/// finalized, so these handles release each native reference on Dispose instead. Vtable slots follow the Windows SDK
/// winrt headers; slots 0-5 are IInspectable.
/// </summary>
internal static unsafe class NetworkInformationABI
{
    private static readonly Guid IID_INetworkInformationStatics = new("5074f851-950d-4165-9c15-365619481eea");
    private static readonly Guid IID_IConnectionProfile2 = new("e2045145-4c9f-400c-9150-7ec7d6e2888a");

    private const int VTABLE_GET_CONNECTION_PROFILES = 6;
    private const int VTABLE_GET_INTERNET_CONNECTION_PROFILE = 7;
    private const int VTABLE_VECTOR_VIEW_GET_AT = 6;
    private const int VTABLE_VECTOR_VIEW_GET_SIZE = 7;
    private const int VTABLE_GET_PROFILE_NAME = 6;
    private const int VTABLE_GET_NETWORK_CONNECTIVITY_LEVEL = 7;
    private const int VTABLE_GET_SIGNAL_BARS = 11;
    private const int VTABLE_REFERENCE_GET_VALUE = 6;

    // Cached for the process like the projection's own statics; ThisPtr resolves the pointer for the calling context
    private static readonly IObjectReference Statics =
        ActivationFactory.Get("Windows.Networking.Connectivity.NetworkInformation", IID_INetworkInformationStatics);

    /// <summary>The profile of the connection used for internet access; <c>IsNull</c> when there is none.</summary>
    public static ConnectionProfileHandle GetInternetConnectionProfile()
    {
        nint profile = GetPointer(Statics.ThisPtr, VTABLE_GET_INTERNET_CONNECTION_PROFILE);
        GC.KeepAlive(Statics);
        return new ConnectionProfileHandle(profile);
    }

    public static ConnectionProfileListHandle GetConnectionProfiles()
    {
        nint list = GetPointer(Statics.ThisPtr, VTABLE_GET_CONNECTION_PROFILES);
        GC.KeepAlive(Statics);
        return list != 0
            ? new ConnectionProfileListHandle(list)
            : throw new InvalidOperationException("GetConnectionProfiles returned no list");
    }

    // Calls a getter whose single out parameter is a pointer or handle the caller owns
    private static nint GetPointer(nint thisPtr, int slot)
    {
        nint result = 0;
        ExceptionHelpers.ThrowExceptionForHR(
            ((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)thisPtr)[slot])(thisPtr, &result));
        return result;
    }

    private static void Release(nint unknown)
    {
        if (unknown != 0) _ = Marshal.Release(unknown);
    }

    /// <summary>Owns one IConnectionProfile reference.</summary>
    internal readonly ref struct ConnectionProfileHandle(nint profile)
    {
        public bool IsNull => profile == 0;

        public string ProfileName
        {
            get
            {
                nint hstring = GetPointer(profile, VTABLE_GET_PROFILE_NAME);
                try { return MarshalString.FromAbi(hstring); }
                finally { MarshalString.DisposeAbi(hstring); }
            }
        }

        public NetworkConnectivityLevel GetNetworkConnectivityLevel()
        {
            NetworkConnectivityLevel level;
            ExceptionHelpers.ThrowExceptionForHR(
                ((delegate* unmanaged[Stdcall]<nint, NetworkConnectivityLevel*, int>)
                    (*(nint**)profile)[VTABLE_GET_NETWORK_CONNECTIVITY_LEVEL])(profile, &level));
            return level;
        }

        /// <summary>0-5 for Wi-Fi, null for other connections such as Ethernet.</summary>
        public byte? GetSignalBars()
        {
            ExceptionHelpers.ThrowExceptionForHR(Marshal.QueryInterface(profile, IID_IConnectionProfile2,
                out nint profile2));
            nint reference = 0;
            try
            {
                reference = GetPointer(profile2, VTABLE_GET_SIGNAL_BARS);
                if (reference == 0) return null;

                byte bars;
                ExceptionHelpers.ThrowExceptionForHR(
                    ((delegate* unmanaged[Stdcall]<nint, byte*, int>)
                        (*(nint**)reference)[VTABLE_REFERENCE_GET_VALUE])(reference, &bars));
                return bars;
            }
            finally
            {
                Release(reference);
                Release(profile2);
            }
        }

        public void Dispose() => Release(profile);
    }

    /// <summary>Owns one IVectorView&lt;ConnectionProfile&gt; reference.</summary>
    internal readonly ref struct ConnectionProfileListHandle(nint list)
    {
        public uint Count
        {
            get
            {
                uint size;
                ExceptionHelpers.ThrowExceptionForHR(
                    ((delegate* unmanaged[Stdcall]<nint, uint*, int>)
                        (*(nint**)list)[VTABLE_VECTOR_VIEW_GET_SIZE])(list, &size));
                return size;
            }
        }

        /// <summary>The caller disposes the returned profile.</summary>
        public ConnectionProfileHandle GetAt(uint index)
        {
            nint profile = 0;
            ExceptionHelpers.ThrowExceptionForHR(
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)
                    (*(nint**)list)[VTABLE_VECTOR_VIEW_GET_AT])(list, index, &profile));
            return profile != 0
                ? new ConnectionProfileHandle(profile)
                : throw new InvalidOperationException("GetConnectionProfiles returned a null profile");
        }

        public void Dispose() => Release(list);
    }
}
