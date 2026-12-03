using BrightnessTrayAppDotNET.Models;
using BrightnessTrayAppDotNET.UI.Flyout;
using Xunit;

namespace BrightnessTrayAppDotNET.Tests;

public sealed class TrayWheelBrightnessAdjustmentTests
{
    [Fact]
    public void ResolveCurveModeTrayWheelManualTargetsUsesCurveValuePlusDirection()
    {
        MonitorInfo masterMonitor = CreateCurveActiveMonitor(curveTarget: 60, brightness: 10);
        MonitorInfo activeMonitor = CreateCurveActiveMonitor(curveTarget: 42, brightness: 80);
        MonitorInfo releasedMonitor = new() { Brightness = 30, SliderState = SliderState.CurveReleased };
        MonitorInfo[] monitors = [activeMonitor, releasedMonitor];

        Dictionary<MonitorInfo, int>? targets = BrightnessAvaloniaApp.ResolveCurveModeTrayWheelManualTargets(
            isBrightnessCurveEnabled: true,
            isCurveAbsoluteMode: true,
            masterMonitor,
            monitors,
            delta: 10,
            NoSubdark);

        Assert.NotNull(targets);
        Assert.Equal(expected: 43, targets[activeMonitor]);
        Assert.False(targets.ContainsKey(releasedMonitor));
    }

    [Fact]
    public void ResolveCurveModeTrayWheelManualTargetsClampsDirectionTarget()
    {
        MonitorInfo masterMonitor = CreateCurveActiveMonitor(curveTarget: 60, brightness: 10);
        MonitorInfo activeMonitor = CreateCurveActiveMonitor(curveTarget: 0, brightness: 80);
        MonitorInfo[] monitors = [activeMonitor];

        Dictionary<MonitorInfo, int>? targets = BrightnessAvaloniaApp.ResolveCurveModeTrayWheelManualTargets(
            isBrightnessCurveEnabled: true,
            isCurveAbsoluteMode: true,
            masterMonitor,
            monitors,
            delta: -10,
            NoSubdark);

        Assert.NotNull(targets);
        Assert.Equal(expected: 0, targets[activeMonitor]);
    }

    [Fact]
    public void ResolveCurveModeTrayWheelManualTargetsReachesBelowZeroOnlyToTheSubdarkFloor()
    {
        MonitorInfo masterMonitor = CreateCurveActiveMonitor(curveTarget: -30, brightness: 10);
        MonitorInfo subdarkMonitor = CreateCurveActiveMonitor(curveTarget: -30, brightness: 80);
        MonitorInfo limitedMonitor = CreateCurveActiveMonitor(curveTarget: -30, brightness: 80);
        MonitorInfo[] monitors = [subdarkMonitor, limitedMonitor];

        Dictionary<MonitorInfo, int>? targets = BrightnessAvaloniaApp.ResolveCurveModeTrayWheelManualTargets(
            isBrightnessCurveEnabled: true,
            isCurveAbsoluteMode: true,
            masterMonitor,
            monitors,
            delta: -10,
            monitor => ReferenceEquals(monitor, subdarkMonitor) ? -85 : 0);

        Assert.NotNull(targets);
        Assert.Equal(expected: -31, targets[subdarkMonitor]);
        Assert.Equal(expected: 0, targets[limitedMonitor]);
    }

    [Fact]
    public void ResolveCurveModeTrayWheelManualTargetsReturnsNullOutsideCurveRelease()
    {
        MonitorInfo masterMonitor = CreateCurveActiveMonitor(curveTarget: 60, brightness: 10);
        MonitorInfo activeMonitor = CreateCurveActiveMonitor(curveTarget: 42, brightness: 80);
        MonitorInfo[] monitors = [activeMonitor];

        Dictionary<MonitorInfo, int>? disabledCurveTargets =
            BrightnessAvaloniaApp.ResolveCurveModeTrayWheelManualTargets(
                isBrightnessCurveEnabled: false,
                isCurveAbsoluteMode: true,
                masterMonitor,
                monitors,
                delta: 10,
                NoSubdark);
        Dictionary<MonitorInfo, int>? offsetModeTargets =
            BrightnessAvaloniaApp.ResolveCurveModeTrayWheelManualTargets(
                isBrightnessCurveEnabled: true,
                isCurveAbsoluteMode: false,
                masterMonitor,
                monitors,
                delta: 10,
                NoSubdark);

        masterMonitor.SliderState = SliderState.CurveReleased;
        Dictionary<MonitorInfo, int>? releasedMasterTargets =
            BrightnessAvaloniaApp.ResolveCurveModeTrayWheelManualTargets(
                isBrightnessCurveEnabled: true,
                isCurveAbsoluteMode: true,
                masterMonitor,
                monitors,
                delta: 10,
                NoSubdark);

        Assert.Null(disabledCurveTargets);
        Assert.Null(offsetModeTargets);
        Assert.Null(releasedMasterTargets);
    }

    [Theory]
    [InlineData(false, false, false, true, true)]
    [InlineData(true, true, false, true, true)]
    [InlineData(true, false, true, true, true)]
    [InlineData(true, false, false, true, false)]
    [InlineData(false, false, false, false, false)]
    public void ManualNightLightStrengthWritesOnlyWhenUserOwnsHardware(
        bool isCurveEnabled,
        bool isInDisabledPeriod,
        bool isCurveReleased,
        bool isNightLightActive,
        bool expected)
    {
        bool shouldApply = BrightnessFlyoutWindow.ShouldApplyManualNightLightStrength(
            isCurveEnabled,
            isInDisabledPeriod,
            isCurveReleased,
            isNightLightActive);

        Assert.Equal(expected, shouldApply);
    }

    [Fact]
    public void ResolveNightLightTooltipStrengthUsesLiveCurveTarget()
    {
        MonitorInfo nightLightMonitor = CreateCurveActiveMonitor(curveTarget: 0, brightness: 73);

        int zeroStrength = BrightnessAvaloniaApp.ResolveNightLightTooltipStrength(
            nightLightMonitor,
            providerStrength: 73,
            invertNightLightSlider: false);

        nightLightMonitor.CurveTargetBrightness = 1;
        int onePercentStrength = BrightnessAvaloniaApp.ResolveNightLightTooltipStrength(
            nightLightMonitor,
            providerStrength: 0,
            invertNightLightSlider: false);

        Assert.Equal(expected: 0, zeroStrength);
        Assert.Equal(expected: 1, onePercentStrength);
    }

    [Fact]
    public void ResolveNightLightTooltipStrengthMapsInvertedCurveTargetToBackendStrength()
    {
        MonitorInfo nightLightMonitor = CreateCurveActiveMonitor(curveTarget: 99, brightness: 25);

        int strength = BrightnessAvaloniaApp.ResolveNightLightTooltipStrength(
            nightLightMonitor,
            providerStrength: 75,
            invertNightLightSlider: true);

        Assert.Equal(expected: 1, strength);
    }

    [Fact]
    public void ResolveNightLightTooltipStrengthUsesProviderWithoutFlyout()
    {
        int strength = BrightnessAvaloniaApp.ResolveNightLightTooltipStrength(
            nightLightMonitor: null,
            providerStrength: 42,
            invertNightLightSlider: true);

        Assert.Equal(expected: 42, strength);
    }

    /// <summary>
    /// Creates a monitor whose effective value is driven by a curve target.
    /// </summary>
    private static MonitorInfo CreateCurveActiveMonitor(double curveTarget, double brightness)
    {
        MonitorInfo monitor = new()
        {
            Brightness = brightness, SliderState = SliderState.CurveActive, CurveTargetBrightness = curveTarget
        };
        return monitor;
    }

    private static int NoSubdark(MonitorInfo monitor) => 0;
}
