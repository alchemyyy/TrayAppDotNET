using BrightnessTrayAppDotNET.Models;

namespace BrightnessTrayAppDotNET.Services;

/// <summary>
/// The order the brightness control hotkey's Left and Right move through: the included groups in the user's order,
/// each with its rows in flyout order. Generic over the row source so it can be tested without a flyout.
/// </summary>
internal static class BrightnessHotkeyTargetOrder
{
    /// <summary>
    /// Resolves <paramref name="groups"/> (included only, in order) to targets. <paramref name="resolveTarget"/>
    /// returns null for a row the flyout does not show or cannot change, which is skipped; displays whose
    /// <paramref name="displayKey"/> is in <paramref name="excludedDisplays"/> are skipped too.
    /// </summary>
    public static List<TTarget> Resolve<TSource, TTarget>(
        IEnumerable<BrightnessHotkeyTargetGroup> groups,
        TSource master,
        IEnumerable<TSource> displays,
        TSource nightLight,
        Func<TSource, string> displayKey,
        ICollection<string> excludedDisplays,
        Func<TSource, TTarget?> resolveTarget)
        where TTarget : class
    {
        List<TTarget> targets = [];
        foreach (BrightnessHotkeyTargetGroup group in groups)
        {
            switch (group)
            {
                case BrightnessHotkeyTargetGroup.Master:
                    Add(master);
                    break;
                case BrightnessHotkeyTargetGroup.Displays:
                    foreach (TSource display in displays)
                    {
                        if (!excludedDisplays.Contains(displayKey(display))) Add(display);
                    }

                    break;
                case BrightnessHotkeyTargetGroup.NightLight:
                    Add(nightLight);
                    break;
            }
        }

        return targets;

        void Add(TSource source)
        {
            if (resolveTarget(source) is { } target) targets.Add(target);
        }
    }
}
