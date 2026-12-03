using Microsoft.Win32;
using TrayAppDotNETCommon.Services.Install;

namespace BrightnessTrayAppDotNET.Interop.Gamma;

/// <summary>Where Windows' gamma ramp range limit stands; see <see cref="GammaRangeUnlock"/>.</summary>
internal enum GammaRangeState
{
    /// <summary>The limit applies: ramps that stray more than about half from identity are refused.</summary>
    Limited,

    /// <summary>The registry value lifts the limit for every session that signs in after it was set.</summary>
    Unlocked
}

/// <summary>
/// Windows refuses a <c>SetDeviceGammaRamp</c> ramp that strays too far from identity, which caps subdark at about
/// half of the signal, unless <c>HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ICM\GdiIcmGammaRange</c> is 256.
/// GDI reads it when the session starts, so a change takes effect after the user signs out and back in. Writing it
/// needs administrator rights, so <see cref="SetAsync"/> relaunches this executable elevated with
/// <see cref="ConfigureModeArgument"/> (see <see cref="TrayAppDotNETElevatedSettingChange"/>). Uninstalling leaves the
/// value: other dimming and color tools rely on it too.
/// </summary>
internal static class GammaRangeUnlock
{
    /// <summary>Elevated self-relaunch mode that writes ("on") or deletes ("off") the value, then exits.</summary>
    public const string ConfigureModeArgument = "--set-gamma-range";

    internal const string KeyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ICM";
    internal const string ValueName = "GdiIcmGammaRange";
    internal const int UnlockedValue = 256;

    /// <summary>Reads the registry value. Never throws; an unreadable value counts as the limit.</summary>
    public static GammaRangeState ReadState()
    {
        try
        {
            using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? icm = machine.OpenSubKey(KeyPath, writable: false);
            return StateOf(icm?.GetValue(ValueName));
        }
        catch (Exception exception)
        {
            TADNLog.Log($"GammaRangeUnlock: reading {ValueName} failed: {exception.Message}");
            return GammaRangeState.Limited;
        }
    }

    /// <summary>Windows lifts the limit only for exactly 256; any other value or type keeps it.</summary>
    internal static GammaRangeState StateOf(object? value) =>
        value is int number && number == UnlockedValue ? GammaRangeState.Unlocked : GammaRangeState.Limited;

    /// <summary>Sets or deletes the value through an elevated relaunch of this executable, which shows a UAC prompt.</summary>
    public static Task<TrayAppDotNETElevatedSettingChangeResult> SetAsync(bool unlock) =>
        TrayAppDotNETElevatedSettingChange.RunElevatedAsync(
            ConfigureModeArgument,
            unlock,
            logSource: "GammaRangeUnlock.SetAsync");

    /// <summary>Returns true when this launch is the elevated change that sets or deletes the value.</summary>
    public static bool IsElevatedConfigureLaunch(string[] arguments) =>
        TrayAppDotNETElevatedSettingChange.FindModeArgument(arguments, ConfigureModeArgument) >= 0;

    /// <summary>Writes or deletes the value in the elevated relaunch and returns the process exit code.</summary>
    public static int RunElevatedConfigure(string[] arguments)
    {
        int modeIndex = TrayAppDotNETElevatedSettingChange.FindModeArgument(arguments, ConfigureModeArgument);
        if (!TrayAppDotNETElevatedSettingChange.TryReadToggle(arguments, modeIndex, out bool unlock))
        {
            TADNLog.Log($"GammaRangeUnlock: '{ConfigureModeArgument}' needs 'on' or 'off'.");
            return TrayAppDotNETElevatedSettingChange.FailureExitCode;
        }

        try
        {
            using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey icm = machine.CreateSubKey(KeyPath, writable: true);
            if (unlock) icm.SetValue(ValueName, UnlockedValue, RegistryValueKind.DWord);
            else icm.DeleteValue(ValueName, throwOnMissingValue: false);
            return TrayAppDotNETElevatedSettingChange.SuccessExitCode;
        }
        catch (Exception exception)
        {
            TADNLog.Log($"GammaRangeUnlock: changing {ValueName} failed: {exception.Message}");
            return TrayAppDotNETElevatedSettingChange.FailureExitCode;
        }
    }
}
