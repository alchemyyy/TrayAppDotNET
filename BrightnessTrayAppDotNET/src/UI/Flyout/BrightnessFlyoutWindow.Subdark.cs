using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using TrayAppDotNETCommon.UI.ControlMapping;
using TrayAppDotNETCommon.UI;
using TrayAppDotNETCommon.UI.Controls;
using BrightnessAppTheme = BrightnessTrayAppDotNET.Visuals.AppTheme;

namespace BrightnessTrayAppDotNET.UI.Flyout;

public sealed partial class BrightnessFlyoutWindow
{
    // Share of a brightness slider's track below 0 while subdark is on; the display's own 0..100 keeps the rest
    private const double SubdarkTrackShare = 0.3;

    private static readonly IReadOnlyList<double> SubdarkZeroTick = [0.0];

    private static SubdarkService? Subdark => AppServices.Subdark;

    private static bool IsSubdarkOn => Subdark?.IsEnabled == true;

    // Windows' gamma limit stays unmarked unless asked for: past it the slider moves without dimming
    private bool ShowsSubdarkLimit => _settings?.ShowSubdarkLimit == true;

    private void SubscribeSubdark()
    {
        if (Subdark is not { } subdark) return;

        subdark.StateChanged += OnSubdarkStateChanged;
        _externalResources.Add(() => subdark.StateChanged -= OnSubdarkStateChanged);
    }

    // Slider ranges, ticks and the footer button all follow the mode and each display's capacity
    private void OnSubdarkStateChanged()
    {
        if (!IsWindowAlive) return;
        QueueRebuild();
    }

    private static void ToggleSubdark() => Subdark?.Toggle("flyout button");

    /// <summary>
    /// Rows whose display answers no DDC/CI but takes gamma ramps: while subdark is on their slider covers only the
    /// range below 0, which the gamma ramp provides on its own.
    /// </summary>
    private static bool IsSubdarkOnlyRow(MonitorInfo monitor) =>
        monitor is { IsFailed: true, IsMaster: false, IsNightLight: false, SubdarkCapacity: > 0 } && IsSubdarkOn;

    /// <summary>Lowest value the user can move this row to now.</summary>
    private int SliderFloor(MonitorInfo monitor)
    {
        if (monitor.IsNightLight || !IsSubdarkOn) return 0;
        if (!monitor.IsMaster) return -monitor.SubdarkCapacity;

        int floor = 0;
        foreach (MonitorInfo row in Monitors)
        {
            if (row.IsParticipatingInMaster) floor = Math.Min(floor, -row.SubdarkCapacity);
        }

        return floor;
    }

    private static int SliderCeiling(MonitorInfo monitor) => IsSubdarkOnlyRow(monitor) ? 0 : 100;

    /// <summary>
    /// Where brightness tracks start: below 0 on every brightness row once any display can go subdark, so 0 lines up
    /// across rows and a display that cannot go lower shows that part of its track faded.
    /// </summary>
    private int SliderTrackMinimum(MonitorInfo monitor)
    {
        if (monitor.IsNightLight || !IsSubdarkOn) return 0;

        int minimum = 0;
        foreach (MonitorInfo row in Monitors) minimum = Math.Min(minimum, -row.SubdarkCapacity);
        return minimum;
    }

    /// <summary>
    /// Lowest value the label shows: a negative value only dims while subdark is on (or a curve preview runs), so
    /// otherwise the display is at 0 whatever the row stores.
    /// </summary>
    private int ValueFloor(MonitorInfo monitor)
    {
        if (monitor.IsNightLight) return 0;
        if (IsSubdarkOn) return SliderFloor(monitor);
        return Subdark?.CurvePreviewActive == true && monitor.IsCurveDriven ? -monitor.SubdarkCapacity : 0;
    }

    private void ConfigureSliderRange(FlyoutSlider slider, MonitorInfo monitor, FlyoutControlPalette palette)
    {
        bool isLight = BrightnessAppTheme.ResolveIsLight(_settings, _theme);
        Color subdarkTrack = _theme.ResolveSubdarkSliderTrack(_settings, isLight);
        Color subdarkProgress = _theme.ResolveSubdarkSliderProgress(_settings, isLight);

        if (IsSubdarkOnlyRow(monitor))
        {
            // The whole track is the gamma range: full at 0, emptying toward the deepest dimming
            slider.Minimum = -monitor.SubdarkCapacity;
            slider.Maximum = 0;
            slider.LowerLimit = null;
            slider.Origin = null;
            slider.OriginFraction = null;
            slider.TrackColor = subdarkTrack;
            slider.ProgressColor = subdarkProgress;
            slider.TickValues = null;
            return;
        }

        int trackMinimum = SliderTrackMinimum(monitor);
        int floor = SliderFloor(monitor);
        slider.Minimum = trackMinimum;
        slider.Maximum = 100;
        slider.LowerLimit = floor > trackMinimum ? floor : null;
        slider.Origin = 0;
        slider.OriginFraction = trackMinimum < 0 ? SubdarkTrackShare : null;
        slider.StopAtOrigin = !monitor.IsNightLight;
        slider.BelowOriginTrackColor = subdarkTrack;
        slider.BelowOriginProgressColor = subdarkProgress;
        slider.TickColor = palette.SecondaryForeground;
        slider.TickValues = trackMinimum >= 0
            ? null
            : monitor is { IsMaster: false, SubdarkAcceptedDepth: > 0 } && ShowsSubdarkLimit
                ? [-monitor.SubdarkAcceptedDepth, 0.0]
                : SubdarkZeroTick;
        if (SubdarkSliderTooltip(monitor) is { } tooltip) TrayAppDotNETToolTip.SetTip(slider, tooltip);
    }

    /// <summary>
    /// Why this row cannot dim as deep as the others while subdark is on, or null. Windows' gamma limit only with
    /// <see cref="AppSettings.ShowSubdarkLimit"/>, which also draws its tick.
    /// </summary>
    private string? SubdarkSliderTooltip(MonitorInfo monitor)
    {
        if (!IsSubdarkOn || monitor.IsMaster || monitor.IsNightLight) return null;

        return monitor.SubdarkAvailability switch
        {
            SubdarkAvailability.NoDisplayOutput => L(nameof(AppStrings.Flyout_Subdark_Unavailable_NoDisplayOutput)),
            SubdarkAvailability.AdvancedColor => L(nameof(AppStrings.Flyout_Subdark_Unavailable_AdvancedColor)),
            SubdarkAvailability.RefusesRamps => L(nameof(AppStrings.Flyout_Subdark_Unavailable_RefusesRamps)),
            _ => monitor.SubdarkAcceptedDepth > 0 && ShowsSubdarkLimit
                ? string.Format(
                    CultureInfo.CurrentCulture,
                    L(nameof(AppStrings.Flyout_Subdark_Limited_Format)),
                    monitor.SubdarkAcceptedDepth)
                : null
        };
    }

    private Border BuildSubdarkFooterButton(FlyoutControlPalette palette) =>
        BuildFooterIconButton(
                GlyphCatalog.SUBDARK,
                palette,
                ToggleSubdark,
                L(nameof(AppStrings.Flyout_Subdark)),
                opacity: IsSubdarkOn ? 1.0 : 0.4)
            .MapTo(ControlMap.Flyout.Footer.Actions.Subdark);
}
