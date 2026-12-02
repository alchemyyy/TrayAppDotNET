using TrayAppDotNETCommon.Interop;
using VolumeTrayAppDotNET.Models;
using Xunit;
using VolumeHotkeyBinding = VolumeTrayAppDotNET.Models.HotkeyBinding;

namespace VolumeTrayAppDotNET.Tests;

public sealed class AppSettingsHotkeyTests
{
    [Fact]
    public void NewSettingsBindVolumeControlToWinAltV() =>
        WithSettingsFile(contents: null, settings =>
        {
            VolumeHotkeyBinding binding = Assert.Single(
                settings.Hotkeys,
                static binding => binding.Action == VolumeHotkeyAction.VolumeControl);

            Assert.Equal(HotkeyModifiers.Win | HotkeyModifiers.Alt, binding.Modifiers);
            Assert.Equal(0x56u, binding.VirtualKey);
            Assert.Equal(0, binding.BindingID);
            Assert.True(binding.Enabled);
            Assert.False(binding.RemovedByUser);
        });

    [Fact]
    public void NewSettingsIncludeEveryTargetGroupInDeclarationOrder() =>
        WithSettingsFile(contents: null, settings =>
        {
            Assert.Equal(
                Enum.GetValues<VolumeHotkeyTargetGroup>(),
                settings.HotkeyTargetGroups.Select(static setting => setting.Group));
            Assert.All(settings.HotkeyTargetGroups, static setting => Assert.True(setting.IsIncluded));
            Assert.Empty(settings.HotkeyExcludedDeviceIDs);
        });

    [Fact]
    public void LoadedTargetGroupsDropUnknownAndRepeatedGroupsAndAppendMissingOnes() =>
        WithSettingsFile(
            """
            <AppSettings>
              <HotkeyTargetGroups>
                <Group Group="Recording" IsIncluded="false" />
                <Group Group="Headphones" />
                <Group Group="DefaultPlayback" />
                <Group Group="Recording" />
              </HotkeyTargetGroups>
              <HotkeyExcludedDevices>
                <Device>{0.0.0.00000000}.{gone}</Device>
              </HotkeyExcludedDevices>
            </AppSettings>
            """,
            settings =>
            {
                Assert.Equal(
                    [
                        (VolumeHotkeyTargetGroup.Recording, false),
                        (VolumeHotkeyTargetGroup.DefaultPlayback, true),
                        (VolumeHotkeyTargetGroup.Playback, true),
                        (VolumeHotkeyTargetGroup.DefaultRecording, true)
                    ],
                    settings.HotkeyTargetGroups.Select(static s => (s.Group, s.IsIncluded)));
                Assert.Equal(["{0.0.0.00000000}.{gone}"], settings.HotkeyExcludedDeviceIDs);
            });

    [Fact]
    public void BindingsSavedUnderTheSharedActionNamesStillLoad() =>
        WithSettingsFile(
            """
            <AppSettings>
              <Hotkeys>
                <Binding Action="OpenFlyout" Modifiers="3" VirtualKey="70" />
              </Hotkeys>
            </AppSettings>
            """,
            settings =>
            {
                VolumeHotkeyBinding binding = Assert.Single(
                    settings.Hotkeys,
                    static binding => binding.Action == VolumeHotkeyAction.OpenFlyout);
                Assert.Equal(70u, binding.VirtualKey);
                Assert.Contains(settings.Hotkeys, static binding => binding.Action == VolumeHotkeyAction.VolumeControl);
            });

    private static void WithSettingsFile(string? contents, Action<AppSettings> test)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"volume-hotkey-settings-{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "settings.xml");
        try
        {
            Directory.CreateDirectory(directory);
            if (contents != null) File.WriteAllText(path, contents);
            AppSettings settings = AppSettings.LoadOrDefault(path);
            settings.Store!.Flush();
            test(settings);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
