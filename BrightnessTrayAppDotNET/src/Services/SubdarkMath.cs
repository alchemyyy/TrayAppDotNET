namespace BrightnessTrayAppDotNET.Services;

/// <summary>
/// Arithmetic of subdark's signed brightness scale, shared by the flyout, the tray icon, hotkeys and the curve
/// runtime. 0..100 is the display's own brightness; below 0 the display stays at DDC/CI 0 and its gamma ramp dims the
/// picture by the absolute value in percent.
/// </summary>
internal static class SubdarkMath
{
    public const double Ceiling = 100.0;

    /// <summary>
    /// Lowest value a slider or curve may take: minus the display's subdark capacity when subdark applies to it,
    /// otherwise 0.
    /// </summary>
    public static int Floor(bool subdarkApplies, int capacity) => subdarkApplies && capacity > 0 ? -capacity : 0;

    /// <summary>Clamps a signed brightness to [<paramref name="floor"/>, 100]; a positive floor counts as 0.</summary>
    public static double Clamp(double value, double floor) => Math.Clamp(value, Math.Min(floor, 0.0), Ceiling);

    /// <summary>
    /// Steps a signed brightness by <paramref name="delta"/>, stopping at 0 when the step would cross it, so one wheel
    /// notch, key or hotkey press never jumps between the display's own brightness and subdark.
    /// </summary>
    public static double StepWithZeroStop(double current, double delta, double floor)
    {
        double target = current + delta;
        if ((current > 0.0 && target < 0.0) || (current < 0.0 && target > 0.0)) target = 0.0;
        return Clamp(target, floor);
    }

    /// <summary>Home key target: 0 from above it, then the floor.</summary>
    public static double HomeTarget(double current, double floor) => current > 0.0 && floor < 0.0 ? 0.0 : floor;

    /// <summary>Subdark depth in percent for a signed brightness: its distance below 0, at most capacity.</summary>
    public static int DepthOf(double value, int capacity) =>
        Math.Clamp((int)Math.Round(-value), min: 0, Math.Max(capacity, 0));

    /// <summary>
    /// Edge trigger of the brightness curve's authority over subdark: returns the mode a crossing sets, or null while
    /// the curve stays on the <paramref name="recorded"/> side, so a manual choice holds until the next crossing.
    /// <see cref="SubdarkCurveSide.Unknown"/> counts as a crossing. Moves <paramref name="recorded"/> to the curve's side.
    /// </summary>
    public static bool? CrossCurveSide(ref SubdarkCurveSide recorded, bool below)
    {
        SubdarkCurveSide side = below ? SubdarkCurveSide.Below : SubdarkCurveSide.Above;
        if (recorded == side) return null;

        recorded = side;
        return below;
    }
}
