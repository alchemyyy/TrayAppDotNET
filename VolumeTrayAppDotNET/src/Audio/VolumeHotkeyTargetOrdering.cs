using VolumeTrayAppDotNET.Interop;

namespace VolumeTrayAppDotNET.Audio;

/// <summary>
/// Orders the devices the Volume control hold selects between: the included groups in the user's order, and within a
/// group the flyout's priority order. <see cref="FlyoutDeviceSortOrder.StateGrouped"/> lays the flyout out bottom-up
/// (see <see cref="FlyoutDeviceOrdering"/>), so its priority order is the visual list reversed and the default device,
/// nearest the taskbar, comes first; <see cref="FlyoutDeviceSortOrder.WindowsEnumeration"/> reads top to bottom.
/// Inactive devices and excluded endpoint IDs never take part.
/// </summary>
internal static class VolumeHotkeyTargetOrdering
{
    internal static List<TDevice> Order<TDevice>(
        IReadOnlyList<TDevice> visualOrder,
        IReadOnlyList<VolumeHotkeyTargetGroup> includedGroups,
        FlyoutDeviceSortOrder sortOrder,
        IReadOnlyCollection<string> excludedIDs,
        Func<TDevice, string> idSelector,
        Func<TDevice, bool> isActiveSelector,
        Func<TDevice, EDataFlow> dataFlowSelector,
        Func<TDevice, bool> isDefaultSelector)
    {
        List<TDevice> ordered = [];
        if (visualOrder.Count == 0 || includedGroups.Count == 0) return ordered;

        bool reversed = sortOrder == FlyoutDeviceSortOrder.StateGrouped;
        foreach (VolumeHotkeyTargetGroup group in includedGroups)
        {
            for (int index = 0; index < visualOrder.Count; index++)
            {
                TDevice device = visualOrder[reversed ? visualOrder.Count - 1 - index : index];
                if (Classify(dataFlowSelector(device), isDefaultSelector(device)) != group) continue;
                if (!isActiveSelector(device)) continue;
                if (excludedIDs.Contains(idSelector(device), StringComparer.OrdinalIgnoreCase)) continue;

                ordered.Add(device);
            }
        }

        return ordered;
    }

    internal static VolumeHotkeyTargetGroup Classify(EDataFlow dataFlow, bool isDefault) =>
        dataFlow == EDataFlow.eCapture
            ? isDefault ? VolumeHotkeyTargetGroup.DefaultRecording : VolumeHotkeyTargetGroup.Recording
            : isDefault ? VolumeHotkeyTargetGroup.DefaultPlayback : VolumeHotkeyTargetGroup.Playback;
}
