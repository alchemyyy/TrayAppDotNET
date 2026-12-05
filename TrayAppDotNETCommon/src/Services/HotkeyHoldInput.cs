using TrayAppDotNETCommon.Interop;
using TrayAppDotNETCommon.UI.Controls;

namespace TrayAppDotNETCommon.Services;

internal enum HotkeyHoldAction
{
    /// <summary>The event reaches the foreground window as usual.</summary>
    PassThrough,

    /// <summary>The session takes the event and does nothing with it.</summary>
    Swallow,

    /// <summary>The session takes the event and steps its target by <see cref="HotkeyHoldDecision.Amount"/>.</summary>
    Adjust,

    /// <summary>
    /// The session takes the event and moves its selection by <see cref="HotkeyHoldDecision.Amount"/>.
    /// </summary>
    MoveSelection,

    /// <summary>The combination was released: the event passes through and the session ends.</summary>
    End
}

internal readonly record struct HotkeyHoldDecision(
    HotkeyHoldAction Action,
    int Amount = 0,
    HotkeyHoldStep Step = HotkeyHoldStep.Standard)
{
    public static readonly HotkeyHoldDecision PassThrough = new(HotkeyHoldAction.PassThrough);
    public static readonly HotkeyHoldDecision Swallow = new(HotkeyHoldAction.Swallow);
    public static readonly HotkeyHoldDecision End = new(HotkeyHoldAction.End);

    public bool SwallowsEvent => Action is HotkeyHoldAction.Swallow or HotkeyHoldAction.Adjust
        or HotkeyHoldAction.MoveSelection;
}

/// <summary>
/// What each key and wheel event means while a hotkey is held, apart from the hooks that deliver them. Used on the
/// hook thread only. <paramref name="isKeyDown"/> reports whether Windows sees a virtual key down right now.
/// </summary>
internal sealed class HotkeyHoldInput(uint modifiers, uint virtualKey, Func<int, bool> isKeyDown)
{
    // Keys whose press the session took; their release is taken too, so the foreground window sees neither
    private readonly HashSet<uint> _takenKeys = [];
    private WheelStepAccumulator _wheelSteps;

    public HotkeyHoldDecision OnKey(uint key, bool isPressed)
    {
        if (!isPressed)
        {
            if (key == virtualKey || ReleasesModifier(key)) return HotkeyHoldDecision.End;

            return _takenKeys.Remove(key) ? HotkeyHoldDecision.Swallow : HotkeyHoldDecision.PassThrough;
        }

        // Repeats of the held key would otherwise reach the foreground window
        if (key == virtualKey) return HotkeyHoldDecision.Swallow;

        HotkeyHoldDecision decision = key switch
        {
            User32.VK_UP => Adjust(amount: 1, StepFromModifiers()),
            User32.VK_DOWN => Adjust(amount: -1, StepFromModifiers()),
            User32.VK_PRIOR => Adjust(amount: 1, HotkeyHoldStep.Coarse),
            User32.VK_NEXT => Adjust(amount: -1, HotkeyHoldStep.Coarse),
            User32.VK_LEFT => new HotkeyHoldDecision(HotkeyHoldAction.MoveSelection, Amount: -1),
            User32.VK_RIGHT => new HotkeyHoldDecision(HotkeyHoldAction.MoveSelection, Amount: 1),
            _ => HotkeyHoldDecision.PassThrough
        };
        if (decision.SwallowsEvent) _takenKeys.Add(key);
        return decision;
    }

    /// <summary>Takes a vertical wheel event; whole notches, positive away from the user, step the target.</summary>
    public HotkeyHoldDecision OnWheel(int delta)
    {
        int steps = _wheelSteps.Add(delta / (double)User32.WHEEL_DELTA);
        return steps == 0 ? HotkeyHoldDecision.Swallow : Adjust(steps, StepFromModifiers());
    }

    /// <summary>
    /// Takes whole precision touchpad scroll steps, positive for fingers moving up; each steps the target like a wheel
    /// notch. Raw input only observes touchpad scrolling, so the foreground window still sees it.
    /// </summary>
    public HotkeyHoldDecision OnTouchpadScroll(int steps) =>
        steps == 0 ? HotkeyHoldDecision.PassThrough : Adjust(steps, StepFromModifiers());

    /// <summary>Whether Windows reports every modifier of the combination down, on either side.</summary>
    public bool AreModifiersHeld() =>
        (!Holds(HotkeyModifiers.Win) || isKeyDown(User32.VK_LWIN) || isKeyDown(User32.VK_RWIN))
        && (!Holds(HotkeyModifiers.Alt) || isKeyDown(User32.VK_MENU))
        && (!Holds(HotkeyModifiers.Control) || isKeyDown(User32.VK_CONTROL))
        && (!Holds(HotkeyModifiers.Shift) || isKeyDown(User32.VK_SHIFT));

    private static HotkeyHoldDecision Adjust(int amount, HotkeyHoldStep step) =>
        new(HotkeyHoldAction.Adjust, amount, step);

    // A modifier the combination holds itself cannot choose the step
    private HotkeyHoldStep StepFromModifiers()
    {
        if (!Holds(HotkeyModifiers.Shift) && isKeyDown(User32.VK_SHIFT)) return HotkeyHoldStep.Fine;

        return !Holds(HotkeyModifiers.Control) && isKeyDown(User32.VK_CONTROL)
            ? HotkeyHoldStep.Coarse
            : HotkeyHoldStep.Standard;
    }

    // Releasing one side of a modifier the other side still holds keeps the combination held
    private bool ReleasesModifier(uint key)
    {
        (uint modifier, int otherSide) = key switch
        {
            User32.VK_LWIN => (HotkeyModifiers.Win, User32.VK_RWIN),
            User32.VK_RWIN => (HotkeyModifiers.Win, User32.VK_LWIN),
            User32.VK_LMENU => (HotkeyModifiers.Alt, User32.VK_RMENU),
            User32.VK_RMENU => (HotkeyModifiers.Alt, User32.VK_LMENU),
            User32.VK_MENU => (HotkeyModifiers.Alt, 0),
            User32.VK_LCONTROL => (HotkeyModifiers.Control, User32.VK_RCONTROL),
            User32.VK_RCONTROL => (HotkeyModifiers.Control, User32.VK_LCONTROL),
            User32.VK_CONTROL => (HotkeyModifiers.Control, 0),
            User32.VK_LSHIFT => (HotkeyModifiers.Shift, User32.VK_RSHIFT),
            User32.VK_RSHIFT => (HotkeyModifiers.Shift, User32.VK_LSHIFT),
            User32.VK_SHIFT => (HotkeyModifiers.Shift, 0),
            _ => (0u, 0)
        };
        return Holds(modifier) && (otherSide == 0 || !isKeyDown(otherSide));
    }

    private bool Holds(uint modifier) => modifier != 0 && (modifiers & modifier) != 0;
}
