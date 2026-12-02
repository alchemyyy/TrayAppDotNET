using TrayAppDotNETCommon.Models;

namespace VolumeTrayAppDotNET.Models;

/// <summary>
/// Volume's hotkey actions. The names are persisted, so the first two match the shared action names older settings
/// files hold.
/// </summary>
public enum VolumeHotkeyAction
{
    OpenSettings,
    OpenFlyout,
    VolumeControl
}

/// <summary>
/// One persisted Volume hotkey binding; the attributes come from <see cref="HotkeyBindingBase{TAction}"/>. Every
/// Volume action has a fixed target, so <see cref="HotkeyBindingBase{TAction}.Parameter"/> stays empty.
/// </summary>
public sealed class HotkeyBinding : HotkeyBindingBase<VolumeHotkeyAction>;

/// <summary>
/// The device groups the <see cref="VolumeHotkeyAction.VolumeControl"/> hold selects between. Declaration order is the
/// default order; the names are persisted.
/// </summary>
public enum VolumeHotkeyTargetGroup
{
    DefaultPlayback,
    Playback,
    DefaultRecording,
    Recording
}

/// <summary>One persisted entry of <see cref="AppSettings.HotkeyTargetGroups"/>.</summary>
public sealed class VolumeHotkeyTargetGroupSetting : HotkeyTargetGroupSettingBase<VolumeHotkeyTargetGroup>;
