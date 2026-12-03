using TrayAppDotNETCommon.UI.Controls;
using Xunit;

namespace TrayAppDotNETCommon.Tests;

public sealed class FlyoutSliderTests
{
    [Theory]
    [InlineData(32.0, 4.0, 22.0)]
    [InlineData(31.0, 4.0, 18.0)]
    [InlineData(31.5, 3.5, 17.25)]
    public void CalculateCenteredTopAlignsTrackAndThumb(
        double containerHeight,
        double trackHeight,
        double thumbHeight)
    {
        double trackCenter =
            FlyoutSlider.CalculateCenteredTop(containerHeight, trackHeight) + trackHeight / 2.0;
        double thumbCenter =
            FlyoutSlider.CalculateCenteredTop(containerHeight, thumbHeight) + thumbHeight / 2.0;

        Assert.Equal(containerHeight / 2.0, trackCenter, precision: 10);
        Assert.Equal(trackCenter, thumbCenter, precision: 10);
    }

    [Theory]
    [InlineData(0.0, 1.0f, 2.0, 0.0)]
    [InlineData(100.0, 0.0f, 2.0, 0.0)]
    [InlineData(100.0, 0.5f, 2.0, 51.0)]
    [InlineData(100.0, 1.0f, 2.0, 100.0)]
    [InlineData(100.0, 1.1f, 2.0, 100.0)]
    public void CalculatePeakWidthStaysWithinVolumeExtent(
        double peakExtent,
        float peak,
        double radius,
        double expected)
    {
        double width = FlyoutSlider.CalculatePeakWidth(peakExtent, peak, radius);

        Assert.Equal(expected, width);
    }

    [Fact]
    public void AdjustByUserIsOneUserAdjustmentLikeAWheelNotch() => AvaloniaTestHost.Run(() =>
    {
        FlyoutSlider slider = new() { Value = 50 };
        List<string> events = [];
        slider.UserAdjustmentStarted += (_, _) => events.Add("started");
        slider.ValueChanged += (_, value) => events.Add($"value {value}");
        slider.UserAdjustmentCompleted += (_, _) => events.Add("completed");

        slider.AdjustByUser(5);
        slider.AdjustByUser(60);

        Assert.Equal(["started", "value 55", "completed", "started", "value 100", "completed"], events);
        Assert.False(slider.IsUserAdjusting);
    });

    [Fact]
    public void ADisabledSliderIgnoresAdjustByUser() => AvaloniaTestHost.Run(() =>
    {
        FlyoutSlider slider = new() { Value = 50, IsEnabled = false };
        bool raised = false;
        slider.UserAdjustmentStarted += (_, _) => raised = true;
        slider.ValueChanged += (_, _) => raised = true;

        slider.AdjustByUser(-5);

        Assert.False(raised);
        Assert.Equal(expected: 50d, slider.Value);
    });

    [Fact]
    public void AStepThatWouldCrossTheOriginStopsOnIt() => AvaloniaTestHost.Run(() =>
    {
        FlyoutSlider slider = new() { Minimum = -85, Maximum = 100, Origin = 0, StopAtOrigin = true, Value = 1 };

        slider.AdjustByUser(-2);
        double stoppedFromAbove = slider.Value;
        slider.AdjustByUser(-2);
        double belowOrigin = slider.Value;
        slider.AdjustByUser(5);
        double stoppedFromBelow = slider.Value;

        Assert.Equal(expected: 0d, stoppedFromAbove);
        Assert.Equal(expected: -2d, belowOrigin);
        Assert.Equal(expected: 0d, stoppedFromBelow);
    });

    [Fact]
    public void ALowerLimitHoldsTheValueWhileTheTrackStillStartsAtTheMinimum() => AvaloniaTestHost.Run(() =>
    {
        FlyoutSlider slider = new() { Minimum = -85, Maximum = 100, Origin = 0, OriginFraction = 0.3, LowerLimit = 0 };
        bool raised = false;
        slider.ValueChanged += (_, _) => raised = true;

        slider.Value = -40;
        slider.AdjustByUser(-5);

        Assert.Equal(expected: 0d, slider.Value);
        Assert.False(raised);
        Assert.Equal(expected: 0.3, slider.Normalize(0), precision: 10);
    });

    [Theory]
    [InlineData(-85.0, 0.0)]
    [InlineData(-42.5, 0.15)]
    [InlineData(0.0, 0.3)]
    [InlineData(50.0, 0.65)]
    [InlineData(100.0, 1.0)]
    public void AnOriginFractionMapsEachSideOfTheOriginLinearly(double value, double share) =>
        AvaloniaTestHost.Run(() =>
        {
            FlyoutSlider slider = new() { Minimum = -85, Maximum = 100, Origin = 0, OriginFraction = 0.3 };

            Assert.Equal(share, slider.Normalize(value), precision: 10);
            Assert.Equal(value, slider.Denormalize(share), precision: 10);
        });
}
