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
        BrightnessLevels levels = new();
        foreach (MonitorInfo monitor in monitors)
        {
            if (monitor.IsHardwareFunctional) levels.Add(monitor.Brightness);
        }

        return levels.Resolve(mode) ?? fallback;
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

/// <summary>Collects brightness values in one pass. An empty set has no sync target.</summary>
internal struct BrightnessLevels
{
    private int count;
    private double lowest;
    private double highest;
    private double sum;

    public void Add(double brightness)
    {
        if (count == 0 || brightness < lowest) lowest = brightness;
        if (count == 0 || brightness > highest) highest = brightness;
        sum += brightness;
        count++;
    }

    public readonly double? Resolve(MasterSliderMode mode) => count == 0 ? null : mode switch
    {
        MasterSliderMode.Lowest => lowest,
        MasterSliderMode.Highest => highest,
        _ => sum / count
    };
}
