namespace BrightnessTrayAppDotNET.Services;

internal static class BrightnessSliderMath
{
    private const double MinimumPercent = 0.0;
    private const double MaximumPercent = 100.0;

    /// <summary>
    /// Rounds a manual brightness value onto the integer percentage grid used by DDC writes.
    /// </summary>
    public static double RoundManualPercent(double value)
    {
        if (!double.IsFinite(value)) return MinimumPercent;
        return Math.Round(value);
    }

    /// <summary>
    /// Clamps a brightness value to the flyout slider range, which reaches down to <paramref name="floor"/>: below 0
    /// for a row that can go subdark, 0 otherwise.
    /// </summary>
    public static double ClampPercent(double value, double floor)
    {
        if (!double.IsFinite(value)) return MinimumPercent;
        return Math.Clamp(value, Math.Min(floor, MinimumPercent), MaximumPercent);
    }

    /// <summary>
    /// Converts user slider input to the canonical manual brightness value on a range down to
    /// <paramref name="floor"/>.
    /// </summary>
    public static double NormalizeManualPercent(double value, double floor) =>
        ClampPercent(RoundManualPercent(value), floor);

    /// <summary>
    /// Computes the master slider value from the current hardware-functional rows.
    /// </summary>
    public static double ComputeMasterPercent(
        IEnumerable<MonitorInfo> monitors,
        MasterSliderMode mode,
        double fallback)
    {
        int count = 0;
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        double sum = 0.0;
        foreach (MonitorInfo monitor in monitors)
        {
            if (!monitor.IsHardwareFunctional) continue;
            double brightness = monitor.Brightness;
            count++;
            min = Math.Min(min, brightness);
            max = Math.Max(max, brightness);
            sum += brightness;
        }

        if (count == 0) return fallback;

        return mode switch
        {
            MasterSliderMode.Lowest => min,
            MasterSliderMode.Highest => max,
            _ => sum / count
        };
    }

    /// <summary>
    /// Recomputes the master and curve-owned monitors' master-relative offsets as the initial asynchronous
    /// monitor set is published. Manual overrides remain isolated from both the baseline and offset rebasing.
    /// This prevents the first row from inheriting an offset against a persisted master fallback before the
    /// remaining profile-restored rows have arrived.
    /// </summary>
    public static double RebaseInitialEnrollmentOffsets(
        IEnumerable<MonitorInfo> monitors,
        MasterSliderMode mode,
        double fallback,
        bool preserveMasterSliderOffsets)
    {
        List<MonitorInfo> enrolledMonitors = [.. monitors];
        List<MonitorInfo> baselineMonitors = [];
        foreach (MonitorInfo monitor in enrolledMonitors)
        {
            if (monitor.IsCurveReleased) continue;
            baselineMonitors.Add(monitor);
        }

        double masterBrightness = ComputeMasterPercent(baselineMonitors, mode, fallback);

        foreach (MonitorInfo monitor in baselineMonitors)
        {
            double source = preserveMasterSliderOffsets ? monitor.VirtualBrightness : monitor.LastUserBrightness;
            monitor.Offset = source - masterBrightness;
        }

        return masterBrightness;
    }
}
