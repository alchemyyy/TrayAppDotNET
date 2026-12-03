using BrightnessTrayAppDotNET.Interop.NightLight;

namespace BrightnessTrayAppDotNET.Interop.Gamma;

/// <summary>
/// Accepts or rejects one candidate ramp. <see cref="GammaRampMath.ApplyWithBackoff{TWriter}"/> drives it with a
/// warmth strength (0-100) and a subdark depth (0-<see cref="GammaRampMath.MaxDepth"/>); the implementation builds
/// the matching ramp and hands it to the display.
/// </summary>
internal interface IGammaRampWriter
{
    bool TryWrite(int strength, int depth);
}

/// <summary>The display side of a ramp write: <c>SetDeviceGammaRamp</c> and <c>GetDeviceGammaRamp</c>.</summary>
internal interface IGammaRampDevice
{
    bool SetRamp(ushort[] ramp);
    bool TryGetRamp(ushort[] ramp);
}

/// <summary>Outcome of one <see cref="GammaRampMath.ApplyWithBackoff{TWriter}"/> run.</summary>
/// <param name="AppliedStrength">Strength now on the display, or -1 when even the identity ramp was refused.</param>
/// <param name="AppliedDepth">Depth now on the display; 0 when the write failed.</param>
/// <param name="Attempts">Ramp writes issued, including refused ones.</param>
internal readonly record struct GammaRampWriteResult(int AppliedStrength, int AppliedDepth, int Attempts)
{
    public bool Succeeded => AppliedStrength >= 0;
}

/// <summary>
/// Builds a composed ramp and writes it to <typeparamref name="TDevice"/>, then reads it back. Windows may ignore a
/// ramp while reporting success, so a readback further than <see cref="GammaRampMath.RampMatchTolerance"/> from the
/// request counts as a refusal. An accepted readback is copied to <c>expected</c>, the ramp the watchdog keeps on
/// screen; an unreadable one is accepted without an expected ramp.
/// </summary>
internal struct VerifiedRampWriter<TDevice>(TDevice device, ushort[] ramp, ushort[] readback, ushort[] expected)
    : IGammaRampWriter
    where TDevice : IGammaRampDevice
{
    /// <summary>True when <c>expected</c> holds the readback of the last accepted write.</summary>
    public bool HasExpectedRamp { get; private set; }

    public bool TryWrite(int strength, int depth)
    {
        GammaRampMath.BuildRamp(strength, depth, ramp);
        if (!device.SetRamp(ramp)) return false;

        if (!device.TryGetRamp(readback))
        {
            HasExpectedRamp = false;
            return true;
        }

        if (!GammaRampMath.ReadbackMatches(ramp, readback)) return false;

        readback.CopyTo(expected, index: 0);
        HasExpectedRamp = true;
        return true;
    }
}

/// <summary>
/// Pure math for the GDI gamma-ramp writer: warmth strength to white point, white point and subdark depth to a
/// 3x256 GDI ramp, and the bounded back-off used when Windows refuses a ramp.
/// Strength uses the same kelvin mapping as Windows Night Light (<see cref="NightLightKelvin"/>), so 0 is 6500 K.
/// Depth scales every entry by (1 - depth/100). Strength 0 at depth 0 produces the exact identity ramp.
/// </summary>
internal static class GammaRampMath
{
    public const int EntriesPerChannel = 256;
    public const int RampLength = EntriesPerChannel * 3;

    /// <summary>Deepest subdark depth a ramp can carry; 100 would black the display out.</summary>
    public const int MaxDepth = 99;

    /// <summary>
    /// Binary-search probes per axis after a refused write. ceil(log2(100)) covers the whole 0-100 strength range
    /// and the 0-<see cref="MaxDepth"/> depth range, so each search converges before the bound.
    /// </summary>
    public const int MaxBackoffProbes = 7;

    /// <summary>
    /// Largest per-entry difference for which a read-back ramp still counts as the one written. Above any driver
    /// quantization of a 16-bit ramp (8-bit truncation is at most 256), below one depth step at the top entry (655)
    /// and far below the smallest visible tint step.
    /// </summary>
    public const int RampMatchTolerance = 512;

    // 255 * 257 = 65535: the identity ramp maps each 8-bit input to the full 16-bit output range.
    private const int IdentityStep = 257;

    /// <summary>
    /// Per-channel multipliers (0-1) for <paramref name="kelvin"/>, normalized so
    /// <see cref="NightLightKelvin.MaxKelvin"/> (6500 K) is exactly 1, 1, 1. Lower temperatures only ever reduce
    /// green and blue; red stays at 1 across the Night Light range.
    /// </summary>
    public static (double Red, double Green, double Blue) KelvinToChannelScale(int kelvin)
    {
        if (kelvin >= NightLightKelvin.MaxKelvin) return (1.0, 1.0, 1.0);

        (double red, double green, double blue) = KelvinToRgb(kelvin);
        (double whiteRed, double whiteGreen, double whiteBlue) = KelvinToRgb(NightLightKelvin.MaxKelvin);
        return (
            Math.Clamp(red / whiteRed, min: 0.0, max: 1.0),
            Math.Clamp(green / whiteGreen, min: 0.0, max: 1.0),
            Math.Clamp(blue / whiteBlue, min: 0.0, max: 1.0));
    }

    /// <summary>
    /// Blackbody white point in 0-255 per channel, using Tanner Helland's curve fit of the CIE 1964 blackbody
    /// data (valid 1000-40000 K). Input is clamped to that range.
    /// </summary>
    public static (double Red, double Green, double Blue) KelvinToRgb(int kelvin)
    {
        double t = Math.Clamp(kelvin, min: 1000, max: 40000) / 100.0;

        double red = t <= 66
            ? 255.0
            : 329.698727446 * Math.Pow(t - 60, -0.1332047592);
        double green = t <= 66
            ? 99.4708025861 * Math.Log(t) - 161.1195681661
            : 288.1221695283 * Math.Pow(t - 60, -0.0755148492);
        double blue = t >= 66
            ? 255.0
            : t <= 19
                ? 0.0
                : 138.5177312231 * Math.Log(t - 10) - 305.0447927307;

        return (
            Math.Clamp(red, min: 0.0, max: 255.0),
            Math.Clamp(green, min: 0.0, max: 255.0),
            Math.Clamp(blue, min: 0.0, max: 255.0));
    }

    /// <summary>
    /// Fills <paramref name="ramp"/> (red, green, blue; 256 entries each) for warmth <paramref name="strength"/>
    /// (clamped to 0-100) dimmed by <paramref name="depth"/> percent (clamped to 0-<see cref="MaxDepth"/>): each
    /// entry is identity x warmth channel scale x (1 - depth/100). Strength 0 at depth 0 is the identity ramp.
    /// </summary>
    public static void BuildRamp(int strength, int depth, Span<ushort> ramp)
    {
        if (ramp.Length != RampLength)
            throw new ArgumentException($"Gamma ramp must hold {RampLength} entries.", nameof(ramp));

        (double red, double green, double blue) = KelvinToChannelScale(NightLightKelvin.PercentToKelvin(strength));
        double dim = 1.0 - Math.Clamp(depth, min: 0, max: MaxDepth) / 100.0;
        FillChannel(ramp[..EntriesPerChannel], red * dim);
        FillChannel(ramp.Slice(EntriesPerChannel, EntriesPerChannel), green * dim);
        FillChannel(ramp.Slice(EntriesPerChannel * 2, EntriesPerChannel), blue * dim);
    }

    /// <summary>Largest absolute per-entry difference between two ramps of equal length.</summary>
    public static int MaxDeviation(ReadOnlySpan<ushort> left, ReadOnlySpan<ushort> right)
    {
        int max = 0;
        int length = Math.Min(left.Length, right.Length);
        for (int i = 0; i < length; i++)
            max = Math.Max(max, Math.Abs(left[i] - right[i]));
        return max;
    }

    /// <summary>True when a read-back ramp is the requested one within <see cref="RampMatchTolerance"/>.</summary>
    public static bool ReadbackMatches(ReadOnlySpan<ushort> requested, ReadOnlySpan<ushort> readBack) =>
        MaxDeviation(requested, readBack) <= RampMatchTolerance;

    /// <summary>
    /// Writes <paramref name="requestedStrength"/> and <paramref name="requestedDepth"/>, each capped at what this
    /// display accepted earlier (<paramref name="maxAcceptedStrength"/>, 100 when unknown;
    /// <paramref name="maxAcceptedDepth"/>, <see cref="MaxDepth"/> when unknown). When the writer refuses, depth backs
    /// off first: a binary search for the deepest accepted depth at the requested strength, then depth 0. Only when
    /// depth 0 is refused too does strength back off the same way at depth 0. Each search takes at most
    /// <see cref="MaxBackoffProbes"/> probes and leaves the accepted ramp applied. When nothing but identity is
    /// accepted, writes the identity ramp so a stale stronger ramp can't stay on screen.
    /// </summary>
    public static GammaRampWriteResult ApplyWithBackoff<TWriter>(
        int requestedStrength,
        int maxAcceptedStrength,
        int requestedDepth,
        int maxAcceptedDepth,
        ref TWriter writer)
        where TWriter : IGammaRampWriter
    {
        int strength = Math.Min(
            Math.Clamp(requestedStrength, min: 0, max: 100),
            Math.Clamp(maxAcceptedStrength, min: 0, max: 100));
        int depth = Math.Min(
            Math.Clamp(requestedDepth, min: 0, max: MaxDepth),
            Math.Clamp(maxAcceptedDepth, min: 0, max: MaxDepth));

        int attempts = 1;
        if (writer.TryWrite(strength, depth)) return new GammaRampWriteResult(strength, depth, attempts);

        if (depth > 0)
        {
            int acceptedDepth = ProbeBelow(depth, depthAxis: true, strength, ref writer, ref attempts);
            if (acceptedDepth > 0) return new GammaRampWriteResult(strength, acceptedDepth, attempts);

            attempts++;
            if (writer.TryWrite(strength, depth: 0))
                return new GammaRampWriteResult(strength, AppliedDepth: 0, attempts);
        }

        if (strength == 0) return new GammaRampWriteResult(AppliedStrength: -1, AppliedDepth: 0, attempts);

        int acceptedStrength = ProbeBelow(strength, depthAxis: false, fixedValue: 0, ref writer, ref attempts);
        if (acceptedStrength > 0) return new GammaRampWriteResult(acceptedStrength, AppliedDepth: 0, attempts);

        attempts++;
        return writer.TryWrite(strength: 0, depth: 0)
            ? new GammaRampWriteResult(AppliedStrength: 0, AppliedDepth: 0, attempts)
            : new GammaRampWriteResult(AppliedStrength: -1, AppliedDepth: 0, attempts);
    }

    // Binary-searches (0, refused) on one axis, the other held at fixedValue, for the largest value the writer
    // accepts. Returns 0 when no probe above 0 was accepted. A refused write leaves the previous ramp in place and
    // accepted probes only grow, so the returned value is what's on screen.
    private static int ProbeBelow<TWriter>(
        int refused,
        bool depthAxis,
        int fixedValue,
        ref TWriter writer,
        ref int attempts)
        where TWriter : IGammaRampWriter
    {
        int accepted = 0;
        for (int probe = 0; probe < MaxBackoffProbes && refused - accepted > 1; probe++)
        {
            int candidate = accepted + (refused - accepted) / 2;
            attempts++;
            bool written = depthAxis
                ? writer.TryWrite(fixedValue, candidate)
                : writer.TryWrite(candidate, fixedValue);
            if (written)
                accepted = candidate;
            else
                refused = candidate;
        }

        return accepted;
    }

    private static void FillChannel(Span<ushort> channel, double scale)
    {
        for (int i = 0; i < channel.Length; i++)
            channel[i] = (ushort)Math.Round(i * IdentityStep * scale);
    }
}
