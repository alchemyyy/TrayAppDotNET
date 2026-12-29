using FanControlTrayAppDotNET.Models;
using FanControlTrayAppDotNET.UI.Flyout;
using Xunit;

namespace FanControlTrayAppDotNET.Tests;

public sealed class FanFlyoutTopLevelOrderTests
{
    [Fact]
    public void MovingFanBelowProbeUsesProbeSlotAndPreservesMixedOrder()
    {
        Fan fan = new() { FansName = "Fan", DataSourceKey = "Fan" };
        using FanFlyoutCell fanCell = new(groupSettings: null, [fan]);
        ProbeCard probeCard = new() { Name = "Probe" };
        FanDragEngine drag = new([new(0, 80), new(88, 80)], 0, fan, pressY: 40, groupedFanHeight: 36);
        List<FanFlyoutWindow.FlyoutTopLevelItem> currentOrder =
        [
            FanFlyoutWindow.FlyoutTopLevelItem.FanCell(fanCell),
            FanFlyoutWindow.FlyoutTopLevelItem.Probe(probeCard)
        ];

        FanDragPlacement placement = drag.Resolve(98);
        List<FanFlyoutWindow.FlyoutTopLevelItem> moved =
            FanFlyoutWindow.MoveFanTopLevelItem(currentOrder, fan, placement.Index);

        Assert.Equal(new FanDragPlacement(1), placement);
        Assert.Collection(
            moved,
            item => Assert.Same(probeCard, item.ProbeCard),
            item => Assert.Same(fan, Assert.Single(item.CellArrangement!.Fans)));
    }

    [Fact]
    public void MovingFanIntoGroupPreservesInterleavedProbe()
    {
        Fan fan = new() { FansName = "Fan", DataSourceKey = "Fan" };
        using FanFlyoutCell fanCell = new(groupSettings: null, [fan]);
        ProbeCard probeCard = new() { Name = "Probe" };
        FanGroup group = new() { Name = "Group" };
        using FanFlyoutCell groupCell = new(group, []);
        List<FanFlyoutWindow.FlyoutTopLevelItem> currentOrder =
        [
            FanFlyoutWindow.FlyoutTopLevelItem.FanCell(fanCell),
            FanFlyoutWindow.FlyoutTopLevelItem.Probe(probeCard),
            FanFlyoutWindow.FlyoutTopLevelItem.FanCell(groupCell)
        ];

        List<FanFlyoutWindow.FlyoutTopLevelItem> moved =
            FanFlyoutWindow.MoveFanIntoGroupTopLevelItem(currentOrder, fan, groupCell, targetFanIndex: 0);

        Assert.Collection(
            moved,
            item => Assert.Same(probeCard, item.ProbeCard),
            item =>
            {
                Assert.Same(group, item.CellArrangement!.GroupSettings);
                Assert.Same(fan, Assert.Single(item.CellArrangement.Fans));
            });
    }

    [Fact]
    public void MovingGroupBelowProbeUsesProbeSlotAndPreservesMixedOrder()
    {
        FanGroup group = new() { Name = "Group" };
        using FanFlyoutCell groupCell = new(group, []);
        ProbeCard probeCard = new() { Name = "Probe" };
        FanDragEngine drag = new([new(0, 200, groupCell), new(208, 80)], 0, null, pressY: 100, groupedFanHeight: 36);
        List<FanFlyoutWindow.FlyoutTopLevelItem> currentOrder =
        [
            FanFlyoutWindow.FlyoutTopLevelItem.FanCell(groupCell),
            FanFlyoutWindow.FlyoutTopLevelItem.Probe(probeCard)
        ];

        FanDragPlacement placement = drag.Resolve(158);
        List<FanFlyoutWindow.FlyoutTopLevelItem> moved =
            FanFlyoutWindow.MoveGroupTopLevelItem(currentOrder, groupCell, placement.Index);

        Assert.Equal(new FanDragPlacement(1), placement);
        Assert.Collection(
            moved,
            item => Assert.Same(probeCard, item.ProbeCard),
            item => Assert.Same(groupCell, item.Cell));
    }
}
