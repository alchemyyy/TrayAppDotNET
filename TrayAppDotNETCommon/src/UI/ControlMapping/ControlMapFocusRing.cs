using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace TrayAppDotNETCommon.UI.ControlMapping;

/// <summary>
/// The control map's keyboard focus ring, drawn around a control that does not hold focus, such as the slider a held
/// hotkey adjusts in a flyout that is not activated. One instance draws one ring: showing it on another control moves
/// it. The ring goes away with its control's visual tree, and comes back if the control is attached again.
/// </summary>
public sealed class ControlMapFocusRing
{
    private Control? _ring;

    /// <summary>The control the ring surrounds, or null while it is hidden.</summary>
    public Control? Target { get; private set; }

    public void Show(Control target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (ReferenceEquals(Target, target) && _ring != null && ReferenceEquals(AdornerLayer.GetAdorner(target), _ring))
            return;

        Hide();
        Control ring = ControlMapNavigator.CreateFocusAdorner(target);
        AdornerLayer.SetAdorner(target, ring);
        Target = target;
        _ring = ring;
    }

    public void Hide()
    {
        if (Target is { } target && _ring != null && ReferenceEquals(AdornerLayer.GetAdorner(target), _ring))
            AdornerLayer.SetAdorner(target, null);

        Target = null;
        _ring = null;
    }
}
