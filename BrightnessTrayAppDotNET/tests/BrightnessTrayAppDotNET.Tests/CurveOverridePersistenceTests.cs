using BrightnessTrayAppDotNET.Models;
using BrightnessTrayAppDotNET.Services;
using BrightnessTrayAppDotNET.UI.Flyout;
using TrayAppDotNETCommon.Serialization;
using Xunit;

namespace BrightnessTrayAppDotNET.Tests;

public sealed class CurveOverridePersistenceTests
{
    private static readonly DateTime TestUtcNow = new(year: 2026, month: 8, day: 20, hour: 12, minute: 0, second: 0,
        DateTimeKind.Utc);

    [Fact]
    public void IndefiniteManualOverrideRestoresWithoutStopwatch()
    {
        CurveStopwatchEntry entry = new() { IsCurveReleased = true };

        bool shouldRestore = BrightnessFlyoutWindow.ShouldRestorePersistedCurveRelease(entry, TestUtcNow);

        Assert.True(shouldRestore);
    }

    [Fact]
    public void ActiveLegacyStopwatchRestoresManualOverride()
    {
        CurveStopwatchEntry entry = new() { IsEnabled = true, ReenableAtUtc = TestUtcNow.AddMinutes(1) };

        bool shouldRestore = BrightnessFlyoutWindow.ShouldRestorePersistedCurveRelease(entry, TestUtcNow);

        Assert.True(shouldRestore);
    }

    [Fact]
    public void ExpiredStopwatchDoesNotRestoreManualOverride()
    {
        CurveStopwatchEntry entry = new() { IsEnabled = true, IsCurveReleased = true, ReenableAtUtc = TestUtcNow };

        bool shouldRestore = BrightnessFlyoutWindow.ShouldRestorePersistedCurveRelease(entry, TestUtcNow);

        Assert.False(shouldRestore);
    }

    [Fact]
    public void RestoredCurveTransitionPreservesManualReleaseOnlyOnStartup()
    {
        SliderState restored = SliderStateMachine.OnCurveRestored(
            SliderState.CurveReleased,
            inDisabledPeriod: false);
        SliderState toggled = SliderStateMachine.OnCurveEngaged(
            SliderState.CurveReleased,
            inDisabledPeriod: false);

        Assert.Equal(SliderState.CurveReleased, restored);
        Assert.Equal(SliderState.CurveActive, toggled);
    }

    [Fact]
    public void FailedRowReengageEndsOnlyReleaseCarriedIntoFailure()
    {
        MonitorInfo released = new() { SliderState = SliderState.CurveReleased };
        MonitorInfo failedReleased = new()
        {
            Brightness = 34,
            CurveTargetBrightness = 19,
            SliderState = SliderState.CurveReleased
        };
        failedReleased.SliderState = SliderState.Failed;
        MonitorInfo failedDisabled = new() { SliderState = SliderState.Disabled };
        failedDisabled.SliderState = SliderState.Failed;

        Assert.True(failedReleased.IsFailedWhileCurveReleased);
        Assert.False(released.ReengageFailedCurveRelease(inDisabledPeriod: false));
        Assert.True(failedReleased.ReengageFailedCurveRelease(inDisabledPeriod: false));
        Assert.False(failedReleased.ReengageFailedCurveRelease(inDisabledPeriod: false));
        Assert.False(failedDisabled.ReengageFailedCurveRelease(inDisabledPeriod: false));

        Assert.Equal(SliderState.CurveReleased, released.SliderState);
        Assert.Equal(SliderState.Failed, failedReleased.SliderState);
        Assert.False(failedReleased.IsFailedWhileCurveReleased);
        // The stale pre-release curve target must not become the blind recovery probe value
        Assert.Equal(expected: 34, failedReleased.RecoveryProbeBrightness);
        Assert.Equal(
            SliderState.CurveSleeping,
            failedReleased.ResolveHardwareRecoveredSliderState(curveEngaged: true, inDisabledPeriod: true));
        Assert.Equal(
            SliderState.Disabled,
            failedDisabled.ResolveHardwareRecoveredSliderState(curveEngaged: true, inDisabledPeriod: false));
    }

    [Fact]
    public void SavedOverrideResumesOnADisplayThatFailedItsFirstProbe()
    {
        // Startup adds a display that misses its first probe as Failed straight away
        MonitorInfo failedAtStart = new() { SliderState = SliderState.Failed };
        MonitorInfo live = new() { SliderState = SliderState.CurveActive };

        Assert.True(failedAtStart.ReleaseCurveAfterRecovery());
        Assert.False(failedAtStart.ReleaseCurveAfterRecovery());
        Assert.False(live.ReleaseCurveAfterRecovery());

        Assert.Equal(SliderState.Failed, failedAtStart.SliderState);
        Assert.True(failedAtStart.IsFailedWhileCurveReleased);
        Assert.Equal(
            SliderState.CurveReleased,
            failedAtStart.ResolveHardwareRecoveredSliderState(curveEngaged: true, inDisabledPeriod: false));
        Assert.Equal(SliderState.CurveActive, live.SliderState);
    }

    [Fact]
    public void ProfileExclusionResumesOnADisplayThatFailedItsFirstProbe()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"BrightnessTrayAppDotNET-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using ProfileManager profiles = new(Path.Combine(directory, "profiles.xml"));
            profiles.Profiles.Profiles[profiles.SelectedIndex].MonitorStates.Add(
                new MonitorState { EDIDKey = "edid:A", Brightness = 30, IsSliderEnabled = false });
            MonitorInfo failedAtStart = new() { EDIDKey = "edid:A", SliderState = SliderState.Failed };

            profiles.ApplyCurrentProfile([failedAtStart], includeBrightness: true);

            Assert.Equal(SliderState.Failed, failedAtStart.SliderState);
            // An excluded display keeps its exclusion over a saved override
            Assert.False(failedAtStart.ReleaseCurveAfterRecovery());
            Assert.Equal(
                SliderState.Disabled,
                failedAtStart.ResolveHardwareRecoveredSliderState(curveEngaged: true, inDisabledPeriod: false));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, true, SliderState.CurveReleased, false, true)]
    [InlineData(true, true, SliderState.CurveReleased, true, true)]
    [InlineData(true, true, SliderState.CurveActive, true, false)]
    [InlineData(true, true, SliderState.CurveActive, false, false)]
    [InlineData(false, true, SliderState.CurveReleased, true, false)]
    [InlineData(true, false, SliderState.CurveReleased, true, false)]
    public void CurveStopwatchSurvivesFailureOnlyWhileItsOverrideDoes(
        bool isCurveEnabled,
        bool isAbsoluteMode,
        SliderState sliderState,
        bool isFailed,
        bool expected)
    {
        MonitorInfo monitor = new() { SliderState = sliderState };
        if (isFailed) monitor.SliderState = SliderState.Failed;

        bool shouldKeep = BrightnessFlyoutWindow.ShouldKeepCurveStopwatch(isCurveEnabled, isAbsoluteMode, monitor);

        Assert.Equal(expected, shouldKeep);
    }

    [Fact]
    public void AppSettingsRoundTripPreservesManualOverrideWithoutStopwatch()
    {
        string settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"BrightnessTrayAppDotNET-{Guid.NewGuid():N}.xml");
        try
        {
            AppSettings settings = new();
            settings.CurveStopwatches.Add(new CurveStopwatchEntry
            {
                SliderKey = "monitor:edid:test", IsCurveReleased = true
            });
            TrayXmlSerializer.WriteFile(settingsPath, settings);

            AppSettings restored = AppSettings.ReadOrDefault<AppSettings>(settingsPath);

            CurveStopwatchEntry entry = Assert.Single(restored.CurveStopwatches);
            Assert.Equal(expected: "monitor:edid:test", entry.SliderKey);
            Assert.True(entry.IsCurveReleased);
            Assert.False(entry.IsEnabled);
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }
}
