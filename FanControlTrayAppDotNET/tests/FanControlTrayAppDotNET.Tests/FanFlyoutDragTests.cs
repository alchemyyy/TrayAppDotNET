using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FanControlTrayAppDotNET.Models;
using FanControlTrayAppDotNET.Services;
using FanControlTrayAppDotNET.UI.Flyout;
using Xunit;

namespace FanControlTrayAppDotNET.Tests;

public sealed class FanFlyoutDragTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 8)]
    [InlineData(true, 48)]
    public void ReversingIntoAndOutOfAGroupMovesOneGapWithoutChangingTheOrder(bool fromBelow, int spacing)
    {
        FanGroup group = FanGroup.CreateUnregistered("Radiators");
        group.DisplayOrder = 1;
        Fan first = CreateFan("First", 0, group);
        Fan second = CreateFan("Second", 1, group);
        Fan source = CreateFan("Source", fromBelow ? 2 : 0);
        ProbeCard probe = new() { Name = "Probe", DisplayOrder = fromBelow ? 0 : 2 };
        AppSettings settings = new()
        {
            Fans = [source, first, second], FanGroups = [group], ProbeCards = [probe], FlyoutCardSpacing = spacing
        };
        WithFlyout(settings, window =>
        {
            Border card = Card(window, source);
            Border destination = Card(window, group);
            StackPanel stack = (StackPanel)card.Parent!;
            Grid firstRow = Row(destination, first);
            Grid secondRow = Row(destination, second);
            double full = card.Bounds.Height + spacing;
            double compact = firstRow.Bounds.Height + spacing;
            double stackHeight = stack.Bounds.Height;
            double groupHeight = destination.Bounds.Height;
            double originalTop = card.Bounds.Y;
            double groupTop = destination.Bounds.Y;
            Point start = Grab(card, window);
            Point between = secondRow.TranslatePoint(new Point(80, -spacing / 2.0), window)!.Value;
            PixelPoint origin = window.Position;
            int changes = 0;
            settings.Changed += () => changes++;

            window.MouseDown(start, MouseButton.Left);
            Move(window, origin, start + new Point(0, 2));
            Assert.True(card.IsVisible);
            for (int pass = 0; pass < 3; pass++)
            {
                // The first move can skip the entire header. Reverse by a pixel, then retrace to the press.
                foreach (int offset in new[] { 0, 1, 0, -1, 0 })
                {
                    Move(window, origin, between + new Point(0, offset));
                    Assert.False(card.IsVisible);
                    Assert.Equal(origin.X, window.Position.X);
                    Assert.Equal(stackHeight - full + compact, stack.Bounds.Height);
                    Assert.Equal(groupHeight + compact, destination.Bounds.Height);
                    Assert.Equal(2 * compact, secondRow.Bounds.Y - firstRow.Bounds.Y);
                    Assert.Null(source.Group);
                }

                Move(window, origin, start);
                Assert.Equal(stackHeight, stack.Bounds.Height);
                Assert.Equal(groupHeight, destination.Bounds.Height);
                Assert.Equal(compact, secondRow.Bounds.Y - firstRow.Bounds.Y);
                Assert.Equal(groupTop, destination.Bounds.Y);
            }

            window.MouseUp(Local(window, origin, start), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(card.IsEffectivelyVisible);
            Assert.Equal(originalTop, card.Bounds.Y);
            Assert.Equal(origin, window.Position);
            Assert.Equal(0, changes);

            window.MouseDown(start, MouseButton.Left);
            Move(window, origin, between);
            Assert.False(card.IsVisible);
            Assert.Equal(2 * compact, secondRow.Bounds.Y - firstRow.Bounds.Y);
            window.MouseUp(Local(window, origin, between), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(group.Name, source.Group);
            Border committed = Card(window, group);
            Assert.Equal(groupHeight + compact, committed.Bounds.Height);
            Assert.Equal([first, source, second], ((FanFlyoutCell)committed.Tag!).Fans);
        });
    }

    [Fact]
    public void DraggingBetweenGroupsThenToTheRootCollapsesTheSourceRowAndCommitsThePreview()
    {
        FanGroup left = FanGroup.CreateUnregistered("Intake");
        FanGroup right = FanGroup.CreateUnregistered("Exhaust");
        right.DisplayOrder = 2;
        Fan source = CreateFan("Source", 0, left);
        Fan sibling = CreateFan("Sibling", 1, left);
        Fan target = CreateFan("Target", 0, right);
        Fan standalone = CreateFan("Standalone", 3);
        ProbeCard probe = new() { Name = "Probe", DisplayOrder = 1 };
        AppSettings settings = new()
        {
            Fans = [source, sibling, target, standalone], FanGroups = [left, right], ProbeCards = [probe], FlyoutCardSpacing = 6
        };
        WithFlyout(settings, window =>
        {
            Border first = Card(window, left);
            Border second = Card(window, right);
            Border last = Card(window, standalone);
            Border probeCard = Card(window, probe);
            Grid row = Row(first, source);
            Grid remaining = Row(first, sibling);
            StackPanel stack = (StackPanel)first.Parent!;
            double firstHeight = first.Bounds.Height;
            double secondHeight = second.Bounds.Height;
            double stackHeight = stack.Bounds.Height;
            double sourceTop = row.Bounds.Y;
            double compact = row.Bounds.Height + row.Margin.Bottom;
            double full = last.Bounds.Height + last.Margin.Bottom;
            Point inside = Grab(Row(second, target), window);
            Point afterProbe = probeCard.TranslatePoint(new Point(80, probeCard.Bounds.Height), window)!.Value;
            PixelPoint origin = window.Position;

            window.MouseDown(Grab(row, window), MouseButton.Left);
            Move(window, origin, inside);
            Assert.Equal(firstHeight - compact, first.Bounds.Height);
            Assert.Equal(sourceTop, remaining.Bounds.Y);
            Assert.Equal(secondHeight + compact, second.Bounds.Height);
            Assert.Equal(stackHeight, stack.Bounds.Height);
            Assert.Equal(left.Name, source.Group);

            Move(window, origin, afterProbe);
            Assert.Equal(firstHeight - compact, first.Bounds.Height);
            Assert.Equal(secondHeight, second.Bounds.Height);
            Assert.Equal(stackHeight - compact + full, stack.Bounds.Height);
            double gapTop = probeCard.Bounds.Bottom + probeCard.Margin.Bottom;
            Assert.Equal(gapTop + full, second.Bounds.Y);
            window.MouseUp(Local(window, origin, afterProbe), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Null(source.Group);
            Assert.Equal(2, source.FlyoutDisplayOrder);
            Assert.Equal(gapTop, Card(window, source).Bounds.Y);
            Assert.Equal(gapTop + full, Card(window, right).Bounds.Y);
        });
    }

    [Fact]
    public void ReorderingInsideAGroupLeavesItsHeightFixedAndRestoresTheOriginalRowOnCaptureLoss()
    {
        FanGroup group = FanGroup.CreateUnregistered("Fans");
        Fan source = CreateFan("First", 0, group);
        Fan other = CreateFan("Second", 1, group);
        AppSettings settings = new() { Fans = [source, other], FanGroups = [group] };
        WithFlyout(settings, window =>
        {
            Border card = Card(window, group);
            Grid first = Row(card, source);
            Grid second = Row(card, other);
            double height = card.Bounds.Height;
            double firstTop = first.Bounds.Y;
            double secondTop = second.Bounds.Y;
            Point start = Grab(first, window);
            Point end = Grab(second, window);
            PixelPoint origin = window.Position;
            IPointer? pointer = null;
            window.AddHandler(InputElement.PointerPressedEvent, (_, args) => pointer = args.Pointer,
                Avalonia.Interactivity.RoutingStrategies.Tunnel);

            window.MouseDown(start, MouseButton.Left);
            Move(window, origin, end);
            Assert.Equal(height, card.Bounds.Height);
            Assert.Equal(firstTop, second.Bounds.Y);
            Move(window, origin, start);
            Assert.Equal(secondTop, second.Bounds.Y);
            Move(window, origin, end);
            pointer!.Capture(null);
            window.MouseUp(end, MouseButton.Left);
            window.UpdateLayout();
            Assert.True(first.IsVisible);
            Assert.Equal(firstTop, first.Bounds.Y);
            Assert.Equal(secondTop, second.Bounds.Y);
            Assert.Equal(0, source.FlyoutDisplayOrder);

            window.MouseDown(start, MouseButton.Left);
            Move(window, origin, end);
            window.MouseUp(end, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, source.FlyoutDisplayOrder);
            Assert.Equal(0, other.FlyoutDisplayOrder);
        });
    }

    [Fact]
    public void ProbeCrossingAGroupReturnsAtTheSamePointerPositionAndDropsAsAWholeCard()
    {
        FanGroup group = FanGroup.CreateUnregistered("Fans");
        group.DisplayOrder = 1;
        ProbeCard probe = new() { Name = "Probe", DisplayOrder = 0 };
        AppSettings settings = new() { Fans = [CreateFan("Fan", 0, group)], FanGroups = [group], ProbeCards = [probe] };
        WithFlyout(settings, window =>
        {
            Border source = Card(window, probe);
            Border destination = Card(window, group);
            PixelPoint origin = window.Position;
            double top = destination.Bounds.Y;
            Point start = Grab(source, window);
            Point end = destination.TranslatePoint(new Point(80, destination.Bounds.Height - 1), window)!.Value;
            window.MouseDown(start, MouseButton.Left);
            Move(window, origin, end);
            Assert.Equal(0, destination.Bounds.Y);
            Move(window, origin, start);
            Assert.Equal(top, destination.Bounds.Y);
            Move(window, origin, end);
            window.MouseUp(end, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, group.DisplayOrder);
            Assert.Equal(1, probe.DisplayOrder);
        });
    }

    private static Point Local(Window window, PixelPoint origin, Point original) =>
        original + new Point((origin.X - window.Position.X) / window.RenderScaling, (origin.Y - window.Position.Y) / window.RenderScaling);

    private static void Move(Window window, PixelPoint origin, Point point)
    {
        window.MouseMove(Local(window, origin, point));
        window.UpdateLayout();
    }

    private static Point Grab(Control source, Window window) =>
        source.TranslatePoint(new Point(source is Border ? 3 : 80, source.Bounds.Height / 2), window)!.Value;

    private static Fan CreateFan(string name, int order, FanGroup? group = null) =>
        new() { FansName = name, DataSourceKey = name, FlyoutDisplayOrder = order, Group = group?.Name };

    private static Grid Row(Border group, Fan fan) =>
        ((StackPanel)group.Child!).Children.OfType<Grid>().Single(row => ReferenceEquals(row.Tag, fan));

    private static Border Card(Window window, object model) => window.GetVisualDescendants().OfType<Border>().Single(card =>
        card.Tag is FanFlyoutCell cell
            ? cell.HasGroupHeader ? ReferenceEquals(cell.GroupSettings, model) : ReferenceEquals(cell.Fans[0], model)
            : ReferenceEquals(card.Tag, model));

    private static void WithFlyout(AppSettings settings, Action<FanFlyoutWindow> test) =>
        AvaloniaTestHost.RunWithFluentTheme(() =>
        {
            Dictionary<string, FanGroup> groups = new(FanGroup.FanGroups);
            using LHMService service = new(Dispatcher.UIThread);
            foreach (Fan fan in settings.Fans) service.Fans.Add(fan);
            FanFlyoutWindow window = new(service, settings, static _ => { });
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                window.PositionNearTray();
                test(window);
            }
            finally
            {
                window.Close();
                FanGroup.FanGroups.Clear();
                foreach ((string name, FanGroup group) in groups) FanGroup.FanGroups.Add(name, group);
            }
        }, TimeSpan.FromSeconds(30));
}
