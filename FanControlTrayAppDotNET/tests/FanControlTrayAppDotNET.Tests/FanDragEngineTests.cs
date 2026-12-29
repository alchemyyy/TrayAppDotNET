using FanControlTrayAppDotNET.Models;
using FanControlTrayAppDotNET.UI.Flyout;
using Xunit;

namespace FanControlTrayAppDotNET.Tests;

public sealed class FanDragEngineTests
{
    [Fact]
    public void RetracingACardDragUndoesEachMoveAtTheSameOverlapThreshold()
    {
        FanDragSlot[] cards = [new(0, 80), new(88, 80), new(176, 80)];
        FanDragEngine down = new(cards, 0, new Fan(), pressY: 40, groupedFanHeight: 36);
        FanDragEngine up = new(cards, 2, new Fan(), pressY: 216, groupedFanHeight: 36);

        Assert.Equal([0, 1, 1, 2, 1, 1, 0],
            new[] { 95, 98, 185, 186, 185, 98, 95 }.Select(pointer => down.Resolve(pointer).Index));
        Assert.Equal([2, 1, 1, 0, 1, 1, 2],
            new[] { 165, 150, 71, 70, 71, 150, 165 }.Select(pointer => up.Resolve(pointer).Index));
    }

    [Fact]
    public void AShortCardDoesNotCollapseATallCardOnFirstContact()
    {
        FanDragEngine drag = new([new(0, 40), new(44, 240)], 0, null, pressY: 20, groupedFanHeight: 32);

        Assert.Equal(new FanDragPlacement(0), drag.Resolve(80));
        Assert.Equal(new FanDragPlacement(1), drag.Resolve(175));
        Assert.Equal(new FanDragPlacement(0), drag.Resolve(80));
    }

    [Fact]
    public void GroupHeaderCompactRowsAndHalfRowAppendZoneHaveSeparateTargets()
    {
        using FanFlyoutCell group = new(FanGroup.CreateUnregistered("Group"), [new Fan(), new Fan()]);
        FanDragSlot[] slots =
        [
            new(0, 80),
            new(88, 200, group, 124) { Rows = [new(130, 32), new(166, 32)] },
            new(296, 80)
        ];
        FanDragEngine drag = new(slots, 0, new Fan(), pressY: 40, groupedFanHeight: 36);

        Assert.Equal(new FanDragPlacement(0), drag.Resolve(70));
        Assert.Equal(new FanDragPlacement(0, group), drag.Resolve(71));
        Assert.Equal(new FanDragPlacement(0, group), drag.Resolve(110));
        Assert.Equal(new FanDragPlacement(1, group), drag.Resolve(132));
        Assert.Equal(new FanDragPlacement(1, group), drag.Resolve(150));
        Assert.Equal(new FanDragPlacement(2, group), drag.Resolve(170));
        Assert.Equal(new FanDragPlacement(2, group), drag.Resolve(304));
        Assert.Equal(new FanDragPlacement(1), drag.Resolve(308));
        Assert.Equal(new FanDragPlacement(2), drag.Resolve(360));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 40)]
    [InlineData(0, 79)]
    [InlineData(3, 1)]
    [InlineData(3, 40)]
    [InlineData(3, 79)]
    public void AdjacentGroupsKeepEveryInsertionReachableFromEitherSide(int source, double grab)
    {
        using FanFlyoutCell first = new(FanGroup.CreateUnregistered("First"), [new Fan(), new Fan()]);
        using FanFlyoutCell second = new(FanGroup.CreateUnregistered("Second"), [new Fan()]);
        FanDragSlot[] slots =
        [
            new(0, 80),
            new(80, 136, first, 118) { Rows = [new(146, 32), new(178, 32)] },
            new(216, 104, second, 254) { Rows = [new(282, 32)] },
            new(320, 80)
        ];
        double press = slots[source].Top + grab;
        FanDragEngine drag = new(slots, source, new Fan(), press, groupedFanHeight: 32);
        Assert.Equal(new FanDragPlacement(source), drag.Resolve(press));
        Assert.Equal(new FanDragPlacement(source), drag.Resolve(press + 4));
        Assert.Equal(new FanDragPlacement(source), drag.Resolve(press - 4));

        FanDragPlacement[] expected = source == 0
            ? [new(0), new(0, first), new(1, first), new(2, first), new(1), new(0, second), new(1, second), new(2), new(3)]
            : [new(0), new(1), new(0, first), new(1, first), new(2, first), new(2), new(0, second), new(1, second), new(3)];
        AssertTraversal(drag, expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ReorderingInAGroupSkipsOnlyTheSourceAndCanLeaveAtEitherEnd(int source)
    {
        Fan[] fans = [new(), new(), new()];
        using FanFlyoutCell group = new(FanGroup.CreateUnregistered("Group"), fans);
        FanDragSlot card = new(0, 174, group, 38) { Rows = [new(66, 32), new(102, 32), new(138, 32)] };
        double press = card.Rows[source].Top + 16;
        FanDragEngine drag = new([card], 0, fans[source], press, groupedFanHeight: 32);

        Assert.Equal(new FanDragPlacement(source, group), drag.Resolve(press));
        AssertTraversal(drag, [new(0), new(0, group), new(1, group), new(2, group), new(1)]);
    }

    [Fact]
    public void EmptyAndCollapsedGroupsOfferOneInsertionAtTheEnd()
    {
        using FanFlyoutCell empty = new(FanGroup.CreateUnregistered("Empty"), []);
        using FanFlyoutCell collapsed = new(FanGroup.CreateUnregistered("Collapsed"), [new Fan(), new Fan()]);
        collapsed.GroupSettings!.IsCollapsed = true;
        FanDragSlot[] slots = [new(0, 80), new(88, 70, empty, 126), new(166, 70, collapsed, 204)];
        FanDragEngine drag = new(slots, 0, new Fan(), pressY: 40, groupedFanHeight: 32);

        AssertTraversal(drag, [new(0), new(0, empty), new(1), new(2, collapsed), new(2)]);
    }

    [Fact]
    public void GroupsAndProbesPassOtherGroupsAsWholeCards()
    {
        using FanFlyoutCell group = new(FanGroup.CreateUnregistered("Group"), [new Fan()]);
        FanDragSlot[] slots = [new(0, 80), new(88, 120, group, 126) { Rows = [new(154, 32)] }, new(216, 80)];
        FanDragEngine drag = new(slots, 0, null, pressY: 40, groupedFanHeight: 32);

        AssertTraversal(drag, [new(0), new(1), new(2)]);
    }

    [Fact]
    public void MovingIntoAGroupAndBackOutPreservesEveryFanExactlyOnce()
    {
        Fan moved = new();
        Fan first = new();
        Fan second = new();
        using FanFlyoutCell source = new(null, [moved]);
        using FanFlyoutCell group = new(FanGroup.CreateUnregistered("Group"), [first, second]);
        List<FanFlyoutWindow.FlyoutTopLevelItem> order =
        [
            FanFlyoutWindow.FlyoutTopLevelItem.FanCell(source),
            FanFlyoutWindow.FlyoutTopLevelItem.FanCell(group)
        ];

        order = FanFlyoutWindow.MoveFanIntoGroupTopLevelItem(order, moved, group, 1);
        Assert.Equal([first, moved, second], Assert.Single(order).CellArrangement!.Fans);
        order = FanFlyoutWindow.MoveFanTopLevelItem(order, moved, 1);
        Assert.Collection(order,
            item => Assert.Equal([first, second], item.CellArrangement!.Fans),
            item => Assert.Same(moved, Assert.Single(item.CellArrangement!.Fans)));
    }

    private static void AssertTraversal(FanDragEngine drag, FanDragPlacement[] expected)
    {
        List<FanDragPlacement> changes = [];
        for (int pointer = -20; pointer <= 420; pointer++)
        {
            FanDragPlacement placement = drag.Resolve(pointer);
            if (changes.Count == 0 || changes[^1] != placement) changes.Add(placement);
        }

        Assert.Equal(expected, changes);
        changes.Clear();
        for (int pointer = 420; pointer >= -20; pointer--)
        {
            FanDragPlacement placement = drag.Resolve(pointer);
            if (changes.Count == 0 || changes[^1] != placement) changes.Add(placement);
        }

        Assert.Equal(expected.Reverse(), changes);
    }
}
