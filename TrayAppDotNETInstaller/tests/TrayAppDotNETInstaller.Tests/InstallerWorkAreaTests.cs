using System.Windows;
using TrayAppDotNETInstaller.UI;
using Xunit;

namespace TrayAppDotNETInstaller.Tests;

public sealed class InstallerWorkAreaTests
{
    [Theory]
    [InlineData(1, 48, 984)]
    [InlineData(1.25, 60, 768)]
    [InlineData(1.5, 72, 624)]
    [InlineData(2, 96, 444)]
    public void FullHDWindowLeavesRoomAboveTheTaskbar(double scale, int taskbarPixels, double expectedHeight)
    {
        Rect workArea = new(0, 0, 1920, 1080 - taskbarPixels);
        Rect bounds = InstallerWorkArea.CalculateBounds(workArea, scale, scale, inset: 24);

        Assert.Equal(expectedHeight, bounds.Height);
        Assert.Equal(workArea.Bottom - 24 * scale, bounds.Bottom * scale);
    }

    [Fact]
    public void ProgressGrowthMovesOnlyTheOverflowingEdgeBackIntoView()
    {
        Rect bounds = new(24, 24, 1488, 768);
        Point position = new(360, 72);
        Assert.Equal(position, InstallerWorkArea.FitPosition(bounds, position, new Size(560, 672)));

        Point moved = InstallerWorkArea.FitPosition(bounds, position, new Size(560, 750));
        Assert.Equal(new Point(360, 42), moved);
    }

    [Fact]
    public void SecondaryMonitorPreservesItsNegativeOriginAndTopTaskbar()
    {
        Rect pixels = new(-1920, 60, 1920, 1020);
        Rect bounds = InstallerWorkArea.CalculateBounds(pixels, scaleX: 1.25, scaleY: 1.25, inset: 24);
        Size size = new(560, 700);

        Assert.Equal(new Point(-1512, 72), InstallerWorkArea.FitPosition(bounds, new Point(-1600, 0), size));
        Assert.Equal(new Point(-584, 140), InstallerWorkArea.FitPosition(bounds, new Point(-400, 220), size));
    }
}
