using TrayAppDotNETCommon.Interop;
using TrayAppDotNETCommon.Services;
using Xunit;

namespace TrayAppDotNETCommon.Tests;

public sealed class HotkeyHoldInputTests
{
    private const uint WinAlt = HotkeyModifiers.Win | HotkeyModifiers.Alt;
    private const uint VirtualKeyV = 0x56;
    private const uint VirtualKeyD = 0x44;

    private readonly HashSet<int> _keysDown = [];

    [Theory]
    [InlineData(User32.VK_UP, 1)]
    [InlineData(User32.VK_DOWN, -1)]
    public void ArrowsTakeTheStandardStep(int key, int amount) =>
        Assert.Equal(
            new HotkeyHoldDecision(HotkeyHoldAction.Adjust, amount, HotkeyHoldStep.Standard),
            Create().OnKey((uint)key, isPressed: true));

    [Theory]
    [InlineData(User32.VK_PRIOR, 1)]
    [InlineData(User32.VK_NEXT, -1)]
    public void PageKeysTakeTheCoarseStepWhateverTheModifiers(int key, int amount)
    {
        _keysDown.Add(User32.VK_SHIFT);

        Assert.Equal(
            new HotkeyHoldDecision(HotkeyHoldAction.Adjust, amount, HotkeyHoldStep.Coarse),
            Create().OnKey((uint)key, isPressed: true));
    }

    [Theory]
    [InlineData(User32.VK_LEFT, -1)]
    [InlineData(User32.VK_RIGHT, 1)]
    public void LeftAndRightMoveTheSelection(int key, int direction) =>
        Assert.Equal(
            new HotkeyHoldDecision(HotkeyHoldAction.MoveSelection, direction),
            Create().OnKey((uint)key, isPressed: true));

    [Theory]
    [InlineData(User32.VK_SHIFT, HotkeyHoldStep.Fine)]
    [InlineData(User32.VK_CONTROL, HotkeyHoldStep.Coarse)]
    public void ShiftAndCtrlChooseTheStepOfArrowsTheWheelAndTheTouchpad(int modifierKey, HotkeyHoldStep expected)
    {
        _keysDown.Add(modifierKey);
        HotkeyHoldInput input = Create();

        Assert.Equal(expected, input.OnKey(User32.VK_DOWN, isPressed: true).Step);
        Assert.Equal(expected, input.OnWheel(User32.WHEEL_DELTA).Step);
        Assert.Equal(expected, input.OnTouchpadScroll(-2).Step);
    }

    [Fact]
    public void AModifierTheCombinationHoldsDoesNotChooseTheStep()
    {
        _keysDown.Add(User32.VK_SHIFT);
        _keysDown.Add(User32.VK_CONTROL);
        HotkeyHoldInput input = Create(HotkeyModifiers.Control | HotkeyModifiers.Shift);

        Assert.Equal(HotkeyHoldStep.Standard, input.OnKey(User32.VK_UP, isPressed: true).Step);
    }

    [Fact]
    public void ReleasingTheHeldKeyEndsTheSession() =>
        Assert.Equal(HotkeyHoldDecision.End, Create().OnKey(VirtualKeyV, isPressed: false));

    [Fact]
    public void ReleasingAModifierEndsTheSessionOnceNeitherSideHoldsIt()
    {
        HotkeyHoldInput input = Create();
        _keysDown.Add(User32.VK_RWIN);

        Assert.Equal(HotkeyHoldDecision.PassThrough, input.OnKey(User32.VK_LWIN, isPressed: false));

        _keysDown.Clear();
        Assert.Equal(HotkeyHoldDecision.End, input.OnKey(User32.VK_LWIN, isPressed: false));
        Assert.Equal(HotkeyHoldDecision.End, input.OnKey(User32.VK_RMENU, isPressed: false));
    }

    [Fact]
    public void ReleasingAModifierOutsideTheCombinationKeepsTheSession() =>
        Assert.Equal(HotkeyHoldDecision.PassThrough, Create().OnKey(User32.VK_LSHIFT, isPressed: false));

    [Fact]
    public void OnlyReleasesOfTakenPressesAreTaken()
    {
        HotkeyHoldInput input = Create();
        input.OnKey(User32.VK_UP, isPressed: true);

        Assert.Equal(HotkeyHoldDecision.Swallow, input.OnKey(User32.VK_UP, isPressed: false));

        // Pressed before the session began, so the foreground window saw the press and gets the release
        Assert.Equal(HotkeyHoldDecision.PassThrough, input.OnKey(User32.VK_UP, isPressed: false));
        Assert.Equal(HotkeyHoldDecision.PassThrough, input.OnKey(User32.VK_LEFT, isPressed: false));
    }

    [Fact]
    public void RepeatsOfTheHeldKeyAreTakenAndOtherKeysPass()
    {
        HotkeyHoldInput input = Create();

        Assert.Equal(HotkeyHoldDecision.Swallow, input.OnKey(VirtualKeyV, isPressed: true));
        Assert.Equal(HotkeyHoldDecision.PassThrough, input.OnKey(VirtualKeyD, isPressed: true));
    }

    [Fact]
    public void WheelStepsAreWholeNotchesAndFractionsAddUp()
    {
        HotkeyHoldInput input = Create();

        Assert.Equal(new HotkeyHoldDecision(HotkeyHoldAction.Adjust, 2), input.OnWheel(2 * User32.WHEEL_DELTA));
        Assert.Equal(HotkeyHoldDecision.Swallow, input.OnWheel(User32.WHEEL_DELTA / 2));
        Assert.Equal(new HotkeyHoldDecision(HotkeyHoldAction.Adjust, 1), input.OnWheel(User32.WHEEL_DELTA / 2));
        Assert.Equal(new HotkeyHoldDecision(HotkeyHoldAction.Adjust, -1), input.OnWheel(-User32.WHEEL_DELTA));
    }

    [Fact]
    public void ModifiersAreHeldWhileEveryOneIsDownOnEitherSide()
    {
        HotkeyHoldInput input = Create();
        Assert.False(input.AreModifiersHeld());

        _keysDown.Add(User32.VK_RWIN);
        Assert.False(input.AreModifiersHeld());

        _keysDown.Add(User32.VK_MENU);
        Assert.True(input.AreModifiersHeld());
    }

    private HotkeyHoldInput Create(uint modifiers = WinAlt) => new(modifiers, VirtualKeyV, _keysDown.Contains);
}
