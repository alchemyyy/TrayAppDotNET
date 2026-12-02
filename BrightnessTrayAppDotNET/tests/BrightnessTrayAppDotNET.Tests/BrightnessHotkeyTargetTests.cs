using BrightnessTrayAppDotNET.Models;
using BrightnessTrayAppDotNET.Services;
using TrayAppDotNETCommon.Interop;
using TrayAppDotNETCommon.Serialization;
using Xunit;

namespace BrightnessTrayAppDotNET.Tests;

public sealed class BrightnessHotkeyTargetTests
{
    private static readonly string[] Displays = ["edid:A", "edid:B", "edid:C"];

    private static List<string> Resolve(
        BrightnessHotkeyTargetGroup[] groups,
        string[] excluded,
        Func<string, string?> resolveTarget) =>
        BrightnessHotkeyTargetOrder.Resolve(
            groups,
            "master",
            Displays,
            "nightlight",
            static display => display,
            excluded,
            resolveTarget);

    [Fact]
    public void TargetsFollowTheGroupOrderWithDisplaysInFlyoutOrder()
    {
        List<string> targets = Resolve(
            [BrightnessHotkeyTargetGroup.NightLight, BrightnessHotkeyTargetGroup.Displays,
                BrightnessHotkeyTargetGroup.Master],
            [],
            static source => source);

        Assert.Equal(["nightlight", "edid:A", "edid:B", "edid:C", "master"], targets);
    }

    [Fact]
    public void GroupsLeftOutOfTheIncludedListContributeNothing()
    {
        List<string> targets = Resolve([BrightnessHotkeyTargetGroup.Master], [], static source => source);

        Assert.Equal(["master"], targets);
    }

    [Fact]
    public void ExcludedDisplaysAreSkipped()
    {
        List<string> targets = Resolve(
            [BrightnessHotkeyTargetGroup.Displays, BrightnessHotkeyTargetGroup.NightLight],
            ["edid:B"],
            static source => source);

        Assert.Equal(["edid:A", "edid:C", "nightlight"], targets);
    }

    [Fact]
    public void RowsWithoutASelectableSliderAreSkipped()
    {
        // Master hidden, display C disabled: the resolver returns null for both
        List<string> targets = Resolve(
            [BrightnessHotkeyTargetGroup.Master, BrightnessHotkeyTargetGroup.Displays,
                BrightnessHotkeyTargetGroup.NightLight],
            [],
            static source => source is "master" or "edid:C" ? null : source);

        Assert.Equal(["edid:A", "edid:B", "nightlight"], targets);
    }

    [Fact]
    public void FreshSettingsCarryTheBrightnessControlDefaultNextToFullBright()
    {
        AppSettings settings = AppSettings.ReadOrDefault<AppSettings>(MissingPath());

        Assert.Contains(settings.Hotkeys, b => b is
        {
            Action: BrightnessHotkeyAction.BrightnessControl,
            Parameter: "",
            Modifiers: HotkeyModifiers.Win | HotkeyModifiers.Alt,
            VirtualKey: 0x43,
            Enabled: true,
            BindingID: 0,
            RemovedByUser: false
        });
        Assert.Contains(settings.Hotkeys, b => b is
        {
            Action: BrightnessHotkeyAction.FullBright, VirtualKey: 0x46, BindingID: 0
        });
    }

    [Fact]
    public void FreshSettingsIncludeEveryGroupInDeclarationOrderAndNoExcludedDisplays()
    {
        AppSettings settings = AppSettings.ReadOrDefault<AppSettings>(MissingPath());

        Assert.Equal(
            [BrightnessHotkeyTargetGroup.Master, BrightnessHotkeyTargetGroup.Displays,
                BrightnessHotkeyTargetGroup.NightLight],
            settings.HotkeyTargetGroups.Select(static g => g.Group));
        Assert.All(settings.HotkeyTargetGroups, static g => Assert.True(g.IsIncluded));
        Assert.Empty(settings.HotkeyExcludedDisplays);
    }

    [Fact]
    public void FineAndCoarseStepsDefaultToOneAndTenAndClampToTheWheelStepRange()
    {
        AppSettings settings = new();
        Assert.Equal(expected: 1, settings.FlyoutScrollWheelFineStep);
        Assert.Equal(expected: 10, settings.FlyoutScrollWheelCoarseStep);

        settings.FlyoutScrollWheelFineStep = 0;
        settings.FlyoutScrollWheelCoarseStep = 1000;
        Assert.Equal(AppSettings.FlyoutScrollWheelStepMin, settings.FlyoutScrollWheelFineStep);
        Assert.Equal(AppSettings.FlyoutScrollWheelStepMax, settings.FlyoutScrollWheelCoarseStep);
    }

    [Fact]
    public void LoadDropsUnknownAndRepeatedGroupsAndAppendsMissingOnes()
    {
        string path = Path.Combine(Path.GetTempPath(), $"brightness-hotkey-groups-{Guid.NewGuid():N}.xml");
        File.WriteAllText(path, """
            <?xml version="1.0" encoding="utf-8"?>
            <AppSettings>
              <HotkeyTargetGroups>
                <Group Group="NightLight" IsIncluded="false" />
                <Group Group="Sideways" />
                <Group Group="NightLight" />
                <Group Group="Master" />
              </HotkeyTargetGroups>
              <HotkeyExcludedDisplays>
                <Display>edid:ABC</Display>
              </HotkeyExcludedDisplays>
            </AppSettings>
            """);
        try
        {
            AppSettings settings = AppSettings.ReadOrDefault<AppSettings>(path);

            Assert.Equal(
                [(BrightnessHotkeyTargetGroup.NightLight, false), (BrightnessHotkeyTargetGroup.Master, true),
                    (BrightnessHotkeyTargetGroup.Displays, true)],
                settings.HotkeyTargetGroups.Select(static g => (g.Group, g.IsIncluded)));
            Assert.Equal(["edid:ABC"], settings.HotkeyExcludedDisplays);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void GroupOrderAndExcludedDisplaysSurviveASaveAndLoad()
    {
        AppSettings saved = new();
        saved.HotkeyTargetGroups.Reverse();
        saved.HotkeyTargetGroups[1].IsIncluded = false;
        saved.HotkeyExcludedDisplays.Add("port:DISPLAY1");

        using MemoryStream stream = new();
        TrayXmlSerializer.Write(stream, saved);
        stream.Position = 0;
        AppSettings loaded = TrayXmlSerializer.Read<AppSettings>(stream);

        Assert.Equal(
            [(BrightnessHotkeyTargetGroup.NightLight, true), (BrightnessHotkeyTargetGroup.Displays, false),
                (BrightnessHotkeyTargetGroup.Master, true)],
            loaded.HotkeyTargetGroups.Select(static g => (g.Group, g.IsIncluded)));
        Assert.Equal(["port:DISPLAY1"], loaded.HotkeyExcludedDisplays);
    }

    private static string MissingPath() =>
        Path.Combine(Path.GetTempPath(), $"brightness-missing-{Guid.NewGuid():N}.xml");
}
