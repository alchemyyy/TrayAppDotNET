namespace TaskManagerTrayAppDotNET.UI.Tray;

/// <summary>Maps a sample's time fraction across the tray graph window, 0 oldest and 1 newest, to its horizontal position.</summary>
internal delegate double MarqueeSamplePlacementFunction(double timeFraction);

/// <summary>Builds recency-weighted horizontal sample positions for the tray graph.</summary>
internal static class TaskManagerTrayGraphSampler
{
    /// <summary>Places samples with the default quadratic, which gives the newest samples the most width.</summary>
    internal static double DefaultSamplePlacement(double timeFraction)
    {
        double clampedFraction = Math.Clamp(timeFraction, min: 0, max: 1);
        return clampedFraction * clampedFraction;
    }

    /// <summary>
    /// Evaluates a caller-specified placement function for every displayed sample's time fraction into
    /// <paramref name="samplePositions"/>, which holds one position per time fraction.
    /// </summary>
    internal static void CreateSamplePositions(
        ReadOnlySpan<double> timeFractions,
        Span<double> samplePositions,
        MarqueeSamplePlacementFunction? placementFunction = null)
    {
        MarqueeSamplePlacementFunction effectivePlacementFunction =
            placementFunction ?? DefaultSamplePlacement;
        for (int sampleIndex = 0; sampleIndex < timeFractions.Length; sampleIndex++)
        {
            double samplePosition = effectivePlacementFunction(timeFractions[sampleIndex]);
            if (!double.IsFinite(samplePosition) || samplePosition is < 0 or > 1)
            {
                throw new InvalidOperationException(
                    "The marquee sample placement function must return a normalized value from 0 to 1.");
            }

            if (sampleIndex > 0 && samplePosition < samplePositions[sampleIndex - 1])
            {
                throw new InvalidOperationException(
                    "The marquee sample placement function must not move a newer sample left of an older one.");
            }

            samplePositions[sampleIndex] = samplePosition;
        }
    }
}
