using Avalonia;
using Avalonia.Media;
using TaskManagerTrayAppDotNET.UI.Performance;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

public sealed class PerformanceGraphRenderingTests
{
    [Fact]
    public void UnderfillColorDarkensComponentsAndAppliesOpacity()
    {
        Color lineColor = Color.FromArgb(byte.MaxValue, r: 10, g: 40, b: 100);

        Color underfillColor = PerformanceGraphRendering.CreateUnderfillColor(
            lineColor,
            opacity: 0.16,
            darkenAmount: 20);

        Assert.Equal((byte)41, underfillColor.A);
        Assert.Equal((byte)0, underfillColor.R);
        Assert.Equal((byte)20, underfillColor.G);
        Assert.Equal((byte)80, underfillColor.B);
    }

    [Fact]
    public void UnderfillOpacityScalesTheLineAlpha()
    {
        Color lineColor = Color.FromArgb(a: 128, r: 100, g: 110, b: 120);

        Color underfillColor = PerformanceGraphRendering.CreateUnderfillColor(
            lineColor,
            opacity: 0.5,
            darkenAmount: 0);

        Assert.Equal((byte)64, underfillColor.A);
        Assert.Equal(lineColor.R, underfillColor.R);
        Assert.Equal(lineColor.G, underfillColor.G);
        Assert.Equal(lineColor.B, underfillColor.B);
    }

    [Fact]
    public void TraceStartingBeforeTheGraphIsInterpolatedOntoItsLeftEdge() =>
        Assert.Equal(
            new Point(x: 0, y: 30),
            PerformanceGraphRendering.ClipToLeftEdge(new Point(x: -10, y: 20), new Point(x: 30, y: 60)));

    [Fact]
    public void TraceStartingInsideTheGraphIsUnchanged() =>
        Assert.Equal(
            new Point(x: 5, y: 20),
            PerformanceGraphRendering.ClipToLeftEdge(new Point(x: 5, y: 20), new Point(x: 30, y: 60)));
}
