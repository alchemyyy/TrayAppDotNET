using Avalonia.Controls;
using TrayAppDotNETCommon.UI.Settings;
using VolumeTrayAppDotNET.Audio;
using VolumeTrayAppDotNET.Interop;
using VolumeHotkeyBinding = VolumeTrayAppDotNET.Models.HotkeyBinding;

namespace VolumeTrayAppDotNET.UI.Settings;

public sealed partial class VolumeSettingsWindow
{
    private StackPanel BuildHotkeysPage() => BuildHotkeysPage(
        _settings,
        static () => AppServices.HotkeyService,
        [
            new TrayAppDotNETHotkeyRow<VolumeHotkeyAction>
            {
                Action = VolumeHotkeyAction.VolumeControl,
                Title = L(nameof(AppStrings.Settings_Hotkeys_VolumeControl_Title)),
                Description = L(nameof(AppStrings.Settings_Hotkeys_VolumeControl_Description)),
                SearchKeywords = [L(nameof(AppStrings.Settings_Hotkeys_VolumeControl_SearchKeywords))]
            },
            new TrayAppDotNETHotkeyRow<VolumeHotkeyAction>
            {
                Action = VolumeHotkeyAction.OpenFlyout,
                Title = L(nameof(CommonStrings.Settings_Hotkeys_OpenFlyout_Title)),
                Description = L(nameof(AppStrings.Settings_Hotkeys_OpenFlyout_Description)),
                SearchKeywords = [L(nameof(AppStrings.Settings_Hotkeys_OpenFlyout_SearchKeywords))]
            },
            new TrayAppDotNETHotkeyRow<VolumeHotkeyAction>
            {
                Action = VolumeHotkeyAction.OpenSettings,
                Title = L(nameof(CommonStrings.Settings_Hotkeys_OpenSettings_Title)),
                Description = L(nameof(CommonStrings.Settings_Hotkeys_OpenSettings_Description)),
                SearchKeywords = [L(nameof(AppStrings.Settings_Hotkeys_OpenSettings_SearchKeywords))]
            }
        ],
        AddVolumeControlSelectionCards);

    private void AddVolumeControlSelectionCards(
        StackPanel stack,
        TrayAppDotNETHotkeysSection<VolumeHotkeyAction, VolumeHotkeyBinding> section)
    {
        SettingsPalette p = Palette;
        stack.Children.Add(TrayAppDotNETSettingsUI.SubsectionHeader(
            L(nameof(AppStrings.Settings_Hotkeys_VolumeControlSelection_Header)),
            p));
        stack.Children.Add(BoolCard(
            L(nameof(CommonStrings.Settings_Hotkeys_HoldShowsFlyout_Title)),
            L(nameof(CommonStrings.Settings_Hotkeys_HoldShowsFlyout_Description)),
            _settings.HotkeyHoldShowsFlyout,
            v => _settings.HotkeyHoldShowsFlyout = v,
            p,
            searchKeywords: [L(nameof(CommonStrings.Settings_Hotkeys_HoldShowsFlyout_SearchKeywords))],
            node: ControlMap.Settings.HotkeysPage.Hotkeys.HoldShowsFlyout));
        stack.Children.Add(ToggleListCard(
            L(nameof(AppStrings.Settings_Hotkeys_VolumeControlOrder_Title)),
            L(nameof(AppStrings.Settings_Hotkeys_VolumeControlOrder_Description)),
            [.. _settings.HotkeyTargetGroups.Select(static setting => new TrayAppDotNETToggleListItem(
                setting.Group.ToString(),
                TargetGroupText(setting.Group),
                setting.IsIncluded))],
            SetTargetGroupIncluded,
            MoveTargetGroup,
            p,
            [L(nameof(AppStrings.Settings_Hotkeys_VolumeControlOrder_SearchKeywords))],
            ControlMap.Settings.HotkeysPage.Hotkeys.HoldTargetOrder.ID));

        if (AppServices.AudioManager is not { } audioManager) return;

        stack.Children.Add(ToggleListCard(
            L(nameof(AppStrings.Settings_Hotkeys_VolumeControlDevices_Title)),
            L(nameof(AppStrings.Settings_Hotkeys_VolumeControlDevices_Description)),
            [.. audioManager.Devices
                .Where(static device => device.IsActive)
                .OrderBy(static device => device.DataFlow == EDataFlow.eCapture)
                .Select(device => new TrayAppDotNETToggleListItem(
                    device.Id,
                    DeviceText(device),
                    !_settings.HotkeyExcludedDeviceIDs.Contains(device.Id, StringComparer.OrdinalIgnoreCase)))],
            SetDeviceIncluded,
            moved: null,
            p,
            [L(nameof(AppStrings.Settings_Hotkeys_VolumeControlDevices_SearchKeywords))],
            ControlMap.Settings.HotkeysPage.Hotkeys.HoldTargetDevices.ID));
    }

    private void SetTargetGroupIncluded(string key, bool included)
    {
        if (!Enum.TryParse(key, out VolumeHotkeyTargetGroup group)) return;

        _settings.HotkeyTargetGroups =
        [
            .. _settings.HotkeyTargetGroups.Select(setting => setting.Group == group
                ? new VolumeHotkeyTargetGroupSetting { Group = group, IsIncluded = included }
                : setting)
        ];
    }

    private void MoveTargetGroup(int oldIndex, int newIndex)
    {
        List<VolumeHotkeyTargetGroupSetting> groups = [.. _settings.HotkeyTargetGroups];
        if ((uint)oldIndex >= (uint)groups.Count || (uint)newIndex >= (uint)groups.Count) return;

        (groups[oldIndex], groups[newIndex]) = (groups[newIndex], groups[oldIndex]);
        _settings.HotkeyTargetGroups = groups;
    }

    // IDs of devices that are not listed now stay as they are
    private void SetDeviceIncluded(string deviceID, bool included)
    {
        List<string> excluded =
        [
            .. _settings.HotkeyExcludedDeviceIDs.Where(id =>
                !string.Equals(id, deviceID, StringComparison.OrdinalIgnoreCase))
        ];
        if (!included) excluded.Add(deviceID);
        _settings.HotkeyExcludedDeviceIDs = excluded;
    }

    private static string TargetGroupText(VolumeHotkeyTargetGroup group) => L(group switch
    {
        VolumeHotkeyTargetGroup.DefaultPlayback => nameof(AppStrings.Settings_Hotkeys_VolumeGroup_DefaultPlayback),
        VolumeHotkeyTargetGroup.Playback => nameof(AppStrings.Settings_Hotkeys_VolumeGroup_Playback),
        VolumeHotkeyTargetGroup.DefaultRecording => nameof(AppStrings.Settings_Hotkeys_VolumeGroup_DefaultRecording),
        _ => nameof(AppStrings.Settings_Hotkeys_VolumeGroup_Recording)
    });

    private static string DeviceText(AudioDevice device) => string.Format(
        L(nameof(AppStrings.Settings_Hotkeys_VolumeControlDevice_Format)),
        device.FriendlyName,
        L(device.IsCaptureDevice
            ? nameof(AppStrings.Settings_Common_Recording)
            : nameof(AppStrings.Settings_Common_Playback)));
}
