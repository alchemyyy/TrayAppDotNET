using BrightnessTrayAppDotNET.Models;
using BrightnessTrayAppDotNET.Services;
using BrightnessTrayAppDotNET.Visuals;
using Xunit;

namespace BrightnessTrayAppDotNET.Tests;

public sealed class SubdarkMathTests
{
    [Theory]
    [InlineData(1.0, -2.0, -85.0, 0.0)]
    [InlineData(0.0, -2.0, -85.0, -2.0)]
    [InlineData(-1.0, 2.0, -85.0, 0.0)]
    [InlineData(-84.0, -2.0, -85.0, -85.0)]
    [InlineData(3.0, -10.0, 0.0, 0.0)]
    [InlineData(99.0, 2.0, -85.0, 100.0)]
    public void AStepStopsAtZeroAndStaysInTheRange(double current, double delta, double floor, double expected)
    {
        Assert.Equal(expected, SubdarkMath.StepWithZeroStop(current, delta, floor));
    }

    [Theory]
    [InlineData(40.0, -85.0, 0.0)]
    [InlineData(0.0, -85.0, -85.0)]
    [InlineData(-30.0, -85.0, -85.0)]
    [InlineData(40.0, 0.0, 0.0)]
    public void HomeGoesToZeroBeforeTheFloor(double current, double floor, double expected)
    {
        Assert.Equal(expected, SubdarkMath.HomeTarget(current, floor));
    }

    [Theory]
    [InlineData(25.0, 85, 0)]
    [InlineData(-30.4, 85, 30)]
    [InlineData(-90.0, 85, 85)]
    [InlineData(-30.0, 0, 0)]
    public void DepthIsTheDistanceBelowZeroUpToTheCapacity(double value, int capacity, int expected)
    {
        Assert.Equal(expected, SubdarkMath.DepthOf(value, capacity));
    }

    [Fact]
    public void ACurveSwitchesSubdarkOnlyWhenItCrossesZero()
    {
        SubdarkCurveSide recorded = SubdarkCurveSide.Unknown;

        bool? first = SubdarkMath.CrossCurveSide(ref recorded, below: true);
        // The user turns subdark off at night: the curve, still below 0, leaves it off
        bool? sameSide = SubdarkMath.CrossCurveSide(ref recorded, below: true);
        bool? morning = SubdarkMath.CrossCurveSide(ref recorded, below: false);
        bool? evening = SubdarkMath.CrossCurveSide(ref recorded, below: true);

        Assert.True(first);
        Assert.Null(sameSide);
        Assert.False(morning);
        Assert.True(evening);
        Assert.Equal(SubdarkCurveSide.Below, recorded);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(50)]
    [InlineData(85)]
    [InlineData(95)]
    public void TheMoonKeepsTheLitShareTheDepthLeaves(int depth)
    {
        double litFraction = 1.0 - depth / 100.0;

        double offset = BrightnessTrayIcon.MoonShadowOffsetPercent(litFraction);
        double centerDistanceInDiameters = offset / 100.0 * Math.Sqrt(2.0);

        Assert.Equal(litFraction, BrightnessTrayIcon.MoonLitFraction(centerDistanceInDiameters), precision: 6);
    }

    [Fact]
    public void ADeeperSubdarkLeavesASmallerMoon()
    {
        double shallow = BrightnessTrayIcon.MoonShadowOffsetPercent(0.9);
        double deep = BrightnessTrayIcon.MoonShadowOffsetPercent(0.15);

        Assert.True(deep < shallow);
        Assert.Equal(expected: 0.0, BrightnessTrayIcon.MoonLitFraction(0.0), precision: 10);
        Assert.Equal(expected: 1.0, BrightnessTrayIcon.MoonLitFraction(1.0), precision: 10);
    }
}
