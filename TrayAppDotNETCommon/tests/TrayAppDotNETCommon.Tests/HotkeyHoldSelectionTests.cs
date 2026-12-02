using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using TrayAppDotNETCommon.Models;
using TrayAppDotNETCommon.Serialization;
using TrayAppDotNETCommon.UI;
using TrayAppDotNETCommon.UI.Controls;
using Xunit;

namespace TrayAppDotNETCommon.Tests;

public sealed class HotkeyHoldSelectionTests
{
    private static readonly string[] RowTexts = ["Alpha", "Beta", "Gamma"];

    [Theory]
    [InlineData(0, 1, 3, 1)]
    [InlineData(2, 1, 3, 0)]
    [InlineData(0, -1, 3, 2)]
    [InlineData(1, -1, 1, 0)]
    [InlineData(-1, 1, 3, 0)]
    [InlineData(5, -1, 3, 0)]
    [InlineData(0, 1, 0, -1)]
    public void LeftAndRightWrapAndAMissingSelectionStartsOver(int index, int direction, int count, int expected) =>
        Assert.Equal(expected, FlyoutWindowCommon.MoveHotkeyTargetIndex(index, direction, count));

    [Fact]
    public void DefaultOrderIncludesEveryGroupInDeclarationOrder()
    {
        List<GroupSetting> groups = HotkeyTargetGroups.CreateDefault<GroupSetting, Group>();

        Assert.Equal([Group.First, Group.Second, Group.Third], groups.Select(static setting => setting.Group));
        Assert.All(groups, static setting => Assert.True(setting.IsIncluded));
    }

    [Fact]
    public void NormalizeKeepsTheUserOrderDropsRepeatsAndUnknownGroupsAndAppendsMissingOnes()
    {
        GroupSetting unknown = new() { Group = Group.First };
        ((ITrayXmlUnknownValueHandler)unknown).OnTrayXmlUnknownValue(nameof(GroupSetting.Group), "Fourth");
        List<GroupSetting> groups =
        [
            unknown,
            new() { Group = Group.Third, IsIncluded = false },
            new() { Group = Group.First },
            new() { Group = Group.Third }
        ];

        Assert.True(HotkeyTargetGroups.Normalize<GroupSetting, Group>(groups));

        Assert.Equal(
            [(Group.Third, false), (Group.First, true), (Group.Second, true)],
            groups.Select(static setting => (setting.Group, setting.IsIncluded)));
        Assert.Equal(
            [Group.First, Group.Second],
            HotkeyTargetGroups.IncludedInOrder<GroupSetting, Group>(groups));
    }

    [Fact]
    public void NormalizeLeavesACompleteOrderAlone()
    {
        List<GroupSetting> groups = HotkeyTargetGroups.CreateDefault<GroupSetting, Group>();
        groups.Reverse();

        Assert.False(HotkeyTargetGroups.Normalize<GroupSetting, Group>(groups));
        Assert.Equal([Group.Third, Group.Second, Group.First], groups.Select(static setting => setting.Group));
    }

    [Fact]
    public void ToggleListMovesRowsAndReportsEveryChange() => AvaloniaTestHost.Run(() =>
    {
        List<(int From, int To)> moves = [];
        List<(string Key, bool IsIncluded)> inclusions = [];
        int saves = 0;
        Border card = TrayAppDotNETSettingsCards.ToggleListCard(
            "Order",
            "Description",
            [new("a", RowTexts[0], true), new("b", RowTexts[1], false), new("c", RowTexts[2], true)],
            (key, isIncluded) => inclusions.Add((key, isIncluded)),
            (from, to) => moves.Add((from, to)),
            TestPalettes.Default(),
            new CornerRadius(4),
            new CornerRadius(4),
            () => saves++);
        Window window = new() { Content = card, Width = 600, Height = 400 };

        try
        {
            window.Show();
            window.UpdateLayout();
            SettingsButton[] buttons = MoveButtons(window);
            Assert.False(buttons[0].IsEnabled);
            Assert.False(buttons[^1].IsEnabled);

            // The first row's Move down
            Click(window, buttons[1]);
            window.UpdateLayout();

            Assert.Equal([(0, 1)], moves);
            Assert.Equal(["Beta", "Alpha", "Gamma"], ShownRows(window));

            // The toggle of Beta, now the first row, still names Beta
            SettingsToggle betaToggle = window.GetVisualDescendants().OfType<SettingsToggle>().First();
            Click(window, betaToggle);

            Assert.Equal([("b", true)], inclusions);
            Assert.Equal(expected: 2, saves);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void ToggleListWithoutMovesHasNoMoveButtons() => AvaloniaTestHost.Run(() =>
    {
        Border card = TrayAppDotNETSettingsCards.ToggleListCard(
            "Devices",
            string.Empty,
            [new("a", RowTexts[0], true), new("b", RowTexts[1], true)],
            static (_, _) => { },
            moved: null,
            TestPalettes.Default(),
            new CornerRadius(4),
            new CornerRadius(4),
            static () => { });
        Window window = new() { Content = card, Width = 600, Height = 400 };

        try
        {
            window.Show();
            window.UpdateLayout();

            Assert.Empty(MoveButtons(window));
            Assert.Equal(expected: 2, window.GetVisualDescendants().OfType<SettingsToggle>().Count());
        }
        finally
        {
            window.Close();
        }
    });

    private static SettingsButton[] MoveButtons(Window window) =>
        [.. window.GetVisualDescendants().OfType<SettingsButton>()];

    private static string[] ShownRows(Window window) =>
    [
        .. window.GetVisualDescendants()
            .OfType<TextBlock>()
            .Select(static text => text.Text ?? string.Empty)
            .Where(static text => RowTexts.Contains(text))
    ];

    private static void Click(Window window, Control control)
    {
        Point? center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(center);
        window.MouseDown(center.Value, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(center.Value, MouseButton.Left, RawInputModifiers.None);
    }

    private enum Group
    {
        First,
        Second,
        Third
    }

    private sealed class GroupSetting : HotkeyTargetGroupSettingBase<Group>;
}
