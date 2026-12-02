using VolumeTrayAppDotNET.Audio;
using VolumeTrayAppDotNET.Interop;
using VolumeTrayAppDotNET.Models;
using Xunit;

namespace VolumeTrayAppDotNET.Tests;

public sealed class VolumeHotkeyTargetOrderingTests
{
    private static readonly VolumeHotkeyTargetGroup[] DefaultGroups =
    [
        VolumeHotkeyTargetGroup.DefaultPlayback,
        VolumeHotkeyTargetGroup.Playback,
        VolumeHotkeyTargetGroup.DefaultRecording,
        VolumeHotkeyTargetGroup.Recording
    ];

    // The state-grouped flyout, top to bottom: recording above playback, each flow's default nearest the taskbar
    private static readonly TestDevice[] StateGroupedVisual =
    [
        new("mic-usb", EDataFlow.eCapture, IsDefault: false),
        new("mic-default", EDataFlow.eCapture, IsDefault: true),
        new("hdmi", EDataFlow.eRender, IsDefault: false),
        new("headset", EDataFlow.eRender, IsDefault: false),
        new("speakers", EDataFlow.eRender, IsDefault: true)
    ];

    [Fact]
    public void StateGroupedReadsGroupsInOrderFromTheTaskbarOut() =>
        Assert.Equal(
            ["speakers", "headset", "hdmi", "mic-default", "mic-usb"],
            Order(StateGroupedVisual, DefaultGroups, FlyoutDeviceSortOrder.StateGrouped));

    [Fact]
    public void WindowsEnumerationKeepsTheVisualOrderWithinAGroup() =>
        Assert.Equal(
            ["speakers", "hdmi", "headset", "mic-default", "mic-usb"],
            Order(StateGroupedVisual, DefaultGroups, FlyoutDeviceSortOrder.WindowsEnumeration));

    [Fact]
    public void GroupsFollowTheUserOrderAndSkipLeftOutGroups() =>
        Assert.Equal(
            ["mic-default", "speakers", "mic-usb"],
            Order(
                StateGroupedVisual,
                [
                    VolumeHotkeyTargetGroup.DefaultRecording,
                    VolumeHotkeyTargetGroup.DefaultPlayback,
                    VolumeHotkeyTargetGroup.Recording
                ],
                FlyoutDeviceSortOrder.StateGrouped));

    [Fact]
    public void ExcludedIDsAreSkippedIgnoringCase() =>
        Assert.Equal(
            ["speakers", "hdmi", "mic-default"],
            Order(StateGroupedVisual, DefaultGroups, FlyoutDeviceSortOrder.StateGrouped, ["HEADSET", "mic-usb"]));

    [Fact]
    public void InactiveDevicesAreSkipped()
    {
        TestDevice[] visual =
        [
            new("unplugged", EDataFlow.eRender, IsDefault: false, IsActive: false),
            new("speakers", EDataFlow.eRender, IsDefault: true),
            new("disabled-mic", EDataFlow.eCapture, IsDefault: true, IsActive: false)
        ];

        Assert.Equal(["speakers"], Order(visual, DefaultGroups, FlyoutDeviceSortOrder.StateGrouped));
    }

    [Fact]
    public void NothingToSelectYieldsAnEmptyList()
    {
        Assert.Empty(Order([], DefaultGroups, FlyoutDeviceSortOrder.StateGrouped));
        Assert.Empty(Order(StateGroupedVisual, [], FlyoutDeviceSortOrder.StateGrouped));
    }

    private static List<string> Order(
        IReadOnlyList<TestDevice> visual,
        IReadOnlyList<VolumeHotkeyTargetGroup> groups,
        FlyoutDeviceSortOrder sortOrder,
        IReadOnlyCollection<string>? excluded = null) =>
    [
        .. VolumeHotkeyTargetOrdering.Order(
                visual,
                groups,
                sortOrder,
                excluded ?? [],
                static device => device.ID,
                static device => device.IsActive,
                static device => device.DataFlow,
                static device => device.IsDefault)
            .Select(static device => device.ID)
    ];

    private sealed record TestDevice(string ID, EDataFlow DataFlow, bool IsDefault, bool IsActive = true);
}
