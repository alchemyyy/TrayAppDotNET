using Avalonia.Controls;
using Avalonia.Input;
using TaskManagerTrayAppDotNET.UI.Performance;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

public sealed class PerformanceDeviceColumnTests
{
    [Fact]
    public void OnlyTheTopRowShowsTheReorderTip() => AvaloniaTestHost.Run(static () =>
    {
        Border cpu = new();
        Border memory = new();
        Border disk = new();
        using PerformanceDeviceColumn column = new(
            static _ => { },
            static _ => { },
            static _ => { });

        column.ReconcileRows([new("cpu", cpu), new("memory", memory), new("disk", disk)]);
        AssertReorderTipOnlyOnTopRow(column);

        // Ctrl+Up moves the row the same way a drag does
        column.Children[1].RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Up,
            KeyModifiers = KeyModifiers.Control
        });
        Assert.Equal(["memory", "cpu", "disk"], column.StableIDs);
        AssertReorderTipOnlyOnTopRow(column);

        // A reconcile that keeps every row must still take the tip off the former top row
        column.ReconcileRows([new("disk", disk), new("cpu", cpu), new("memory", memory)]);
        AssertReorderTipOnlyOnTopRow(column);
    });

    [Fact]
    public void UnchangedRowsKeepTheirHostsAndChangedRowsAreStillValidated() => AvaloniaTestHost.Run(static () =>
    {
        Border cpu = new();
        Border memory = new();
        using PerformanceDeviceColumn column = new(
            static _ => { },
            static _ => { },
            static _ => { });

        column.ReconcileRows([new("cpu", cpu), new("memory", memory)]);
        Control cpuHost = column.Children[0];
        column.ReconcileRows([new("cpu", cpu), new("memory", memory)]);

        Assert.Same(cpuHost, column.Children[0]);
        Assert.Equal(["cpu", "memory"], column.StableIDs);
        Assert.Throws<ArgumentException>(() => column.ReconcileRows([new("cpu", cpu), new("cpu", memory)]));
        Assert.Throws<ArgumentException>(() => column.ReconcileRows([new("cpu", cpu), new("memory", cpu)]));
    });

    private static void AssertReorderTipOnlyOnTopRow(PerformanceDeviceColumn column)
    {
        Assert.NotNull(ToolTip.GetTip(column.Children[0]));
        for (int rowIndex = 1; rowIndex < column.Children.Count; rowIndex++)
            Assert.Null(ToolTip.GetTip(column.Children[rowIndex]));
    }
}
