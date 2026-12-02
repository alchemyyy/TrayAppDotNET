using TrayAppDotNETCommon.Interop;
using TrayAppDotNETCommon.Models;
using TrayAppDotNETCommon.Services;
using Xunit;

namespace TrayAppDotNETCommon.Tests;

public sealed class GlobalHotkeyServiceTests
{
    // Combinations no app or Windows binds: Ctrl+Alt+Shift+Win with F22 and F23, and Ctrl+Alt+Win with them
    private const uint AllModifiers =
        HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Win;

    private const uint AllModifiersButShift = AllModifiers & ~HotkeyModifiers.Shift;

    private const uint VirtualKeyF22 = 0x85;
    private const uint VirtualKeyF23 = 0x86;

    [Fact]
    public void SecondBindingOfOneCombinationReportsTheBindingThatKeepsIt() => AvaloniaTestHost.Run(() =>
    {
        using GlobalHotkeyService<HotkeyAction, HotkeyBinding> service = Create();
        HotkeyBinding first = Binding(HotkeyAction.OpenFlyout, VirtualKeyF22);
        HotkeyBinding second = Binding(HotkeyAction.OpenSettings, VirtualKeyF22);

        HotkeyApplyResult<HotkeyBinding> result = service.Apply([first, second]);

        Assert.Same(first, Assert.Single(result.Registered));
        HotkeyRegistrationFailure<HotkeyBinding> failure = result.Failed[second];
        Assert.Equal(HotkeyRegistrationError.DuplicateInApp, failure.Error);
        Assert.Same(first, failure.ConflictingBinding);
        Assert.Same(result, service.LastResult);
    });

    [Fact]
    public void ApplyKeepsRegistrationsOfUnchangedCombinations() => AvaloniaTestHost.Run(() =>
    {
        using GlobalHotkeyService<HotkeyAction, HotkeyBinding> service = Create();
        HotkeyBinding kept = Binding(HotkeyAction.OpenFlyout, VirtualKeyF22);
        HotkeyBinding changed = Binding(HotkeyAction.OpenSettings, VirtualKeyF23);
        service.Apply([kept, changed]);
        int? keptID = service.RegistrationIDOf(kept);
        Assert.NotNull(keptID);

        changed.Enabled = false;
        service.Apply([kept, changed]);

        Assert.Equal(keptID, service.RegistrationIDOf(kept));
        Assert.Null(service.RegistrationIDOf(changed));
    });

    [Fact]
    public void IDsStartOverOnceNothingIsRegistered() => AvaloniaTestHost.Run(() =>
    {
        using GlobalHotkeyService<HotkeyAction, HotkeyBinding> service = Create();
        HotkeyBinding binding = Binding(HotkeyAction.OpenFlyout, VirtualKeyF22);
        service.Apply([binding]);
        int? firstID = service.RegistrationIDOf(binding);

        service.Apply([]);
        service.Apply([binding]);

        Assert.Equal(firstID, service.RegistrationIDOf(binding));
    });

    [Fact]
    public void InvalidBindingsAreReportedWithoutRegistering() => AvaloniaTestHost.Run(() =>
    {
        using GlobalHotkeyService<HotkeyAction, HotkeyBinding> service = Create();
        HotkeyBinding reserved = new()
        {
            Action = HotkeyAction.OpenFlyout,
            Modifiers = HotkeyModifiers.Control,
            VirtualKey = HotkeyVirtualKeys.DebuggerReserved
        };

        HotkeyApplyResult<HotkeyBinding> result = service.Apply([reserved]);

        Assert.Empty(result.Registered);
        Assert.Equal(HotkeyRegistrationError.ReservedKey, result.Failed[reserved].Error);
    });

    [Fact]
    public void HeldBindingAlsoRegistersItsCombinationWithShift() => AvaloniaTestHost.Run(() =>
    {
        using GlobalHotkeyService<HotkeyAction, HotkeyBinding> service = CreateWithHeldFlyout();
        HotkeyBinding held = Binding(HotkeyAction.OpenFlyout, VirtualKeyF22, AllModifiersButShift);
        HotkeyBinding pressed = Binding(HotkeyAction.OpenSettings, VirtualKeyF23, AllModifiersButShift);

        HotkeyApplyResult<HotkeyBinding> result = service.Apply([held, pressed]);

        Assert.Equal([held, pressed], result.Registered);
        Assert.Empty(result.Failed);
        Assert.Same(held, service.RegisteredBindingOf(AllModifiers, VirtualKeyF22));
        Assert.Null(service.RegisteredBindingOf(AllModifiers, VirtualKeyF23));
    });

    [Fact]
    public void ShiftVariantOfAHeldBindingYieldsToABindingOfItsOwn() => AvaloniaTestHost.Run(() =>
    {
        using GlobalHotkeyService<HotkeyAction, HotkeyBinding> service = CreateWithHeldFlyout();
        HotkeyBinding held = Binding(HotkeyAction.OpenFlyout, VirtualKeyF22, AllModifiersButShift);
        HotkeyBinding withShift = Binding(HotkeyAction.OpenSettings, VirtualKeyF22);

        HotkeyApplyResult<HotkeyBinding> result = service.Apply([held, withShift]);

        Assert.Equal([held, withShift], result.Registered);
        Assert.Same(withShift, service.RegisteredBindingOf(AllModifiers, VirtualKeyF22));
    });

    [Fact]
    public void ShiftVariantGoesAwayWithItsBinding() => AvaloniaTestHost.Run(() =>
    {
        using GlobalHotkeyService<HotkeyAction, HotkeyBinding> service = CreateWithHeldFlyout();
        HotkeyBinding held = Binding(HotkeyAction.OpenFlyout, VirtualKeyF22, AllModifiersButShift);
        service.Apply([held]);

        held.Enabled = false;
        service.Apply([held]);

        Assert.Null(service.RegisteredBindingOf(AllModifiersButShift, VirtualKeyF22));
        Assert.Null(service.RegisteredBindingOf(AllModifiers, VirtualKeyF22));
    });

    [Fact]
    public void HeldBindingAnotherOwnerHoldsGetsNoShiftVariant() => AvaloniaTestHost.Run(() =>
    {
        using GlobalHotkeyService<HotkeyAction, HotkeyBinding> owner = Create();
        using GlobalHotkeyService<HotkeyAction, HotkeyBinding> service = CreateWithHeldFlyout();
        owner.Apply([Binding(HotkeyAction.OpenSettings, VirtualKeyF22, AllModifiersButShift)]);
        HotkeyBinding held = Binding(HotkeyAction.OpenFlyout, VirtualKeyF22, AllModifiersButShift);

        HotkeyApplyResult<HotkeyBinding> result = service.Apply([held]);

        Assert.Equal(HotkeyRegistrationError.InUseByAnotherApp, result.Failed[held].Error);
        Assert.Null(service.RegisteredBindingOf(AllModifiers, VirtualKeyF22));
    });

    private static GlobalHotkeyService<HotkeyAction, HotkeyBinding> Create()
    {
        GlobalHotkeyService<HotkeyAction, HotkeyBinding> service = new("TrayAppDotNETCommon.Tests.Hotkeys");
        service.Initialize();
        return service;
    }

    private static GlobalHotkeyService<HotkeyAction, HotkeyBinding> CreateWithHeldFlyout()
    {
        GlobalHotkeyService<HotkeyAction, HotkeyBinding> service = new(
            "TrayAppDotNETCommon.Tests.Hotkeys",
            static action => action == HotkeyAction.OpenFlyout);
        service.Initialize();
        return service;
    }

    private static HotkeyBinding Binding(HotkeyAction action, uint virtualKey, uint modifiers = AllModifiers) => new()
    {
        Action = action,
        Modifiers = modifiers,
        VirtualKey = virtualKey
    };
}
