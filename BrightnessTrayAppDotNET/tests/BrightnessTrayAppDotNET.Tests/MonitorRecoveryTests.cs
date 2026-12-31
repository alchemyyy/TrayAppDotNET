using System.Diagnostics;
using BrightnessTrayAppDotNET.DDCCI;
using BrightnessTrayAppDotNET.Models;
using BrightnessTrayAppDotNET.Services;
using BrightnessTrayAppDotNET.Utils;
using Xunit;

namespace BrightnessTrayAppDotNET.Tests;

public sealed class MonitorRecoveryTests
{
    [Fact]
    public async Task DisconnectedExternalMonitorLeavesLiveCollectionAndRecoveryCandidates()
    {
        const string InternalDeviceID = "DISPLAY\\INTERNAL-DISCONNECT";
        const string ExternalDeviceID = "DISPLAY\\EXTERNAL-DISCONNECT";
        DDCMonitor internalDisplay = CreateMonitor(
            InternalDeviceID, displayNumber: 1, serial: "INTERNAL-DISCONNECT");
        internalDisplay.BrightnessControlKind = MonitorBrightnessControlKind.Windows;
        internalDisplay.WindowsBrightnessInstanceName = InternalDeviceID + "_0";
        internalDisplay.WindowsBrightnessMethodPath =
            """
            \\.\root\wmi:WmiMonitorBrightnessMethods.InstanceName="DISPLAY\\INTERNAL-DISCONNECT_0"
            """;

        FakeDisplayService display = new();
        display.SetMonitors(
            internalDisplay,
            CreateMonitor(ExternalDeviceID, displayNumber: 2, serial: "EXTERNAL-DISCONNECT"));
        display.SetRead(InternalDeviceID, ok: true, current: 45, max: 100);
        display.SetRead(ExternalDeviceID, ok: true, current: 60, max: 100);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is
            [{ IsHardwareFunctional: true }, { IsHardwareFunctional: true }]);

        MonitorInfo internalMonitor = service.Monitors.Single(m => m.EDIDKey == "edid:INTERNAL-DISCONNECT");
        MonitorInfo externalMonitor = service.Monitors.Single(m => m.EDIDKey == "edid:EXTERNAL-DISCONNECT");
        Assert.True(externalMonitor.WasEverDDCCapable);

        display.SetMonitors(internalDisplay);
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 1);

        Assert.Same(internalMonitor, Assert.Single(service.Monitors));
        Assert.True(internalMonitor.IsHardwareFunctional);
        Assert.DoesNotContain(externalMonitor, service.Monitors);
        Assert.DoesNotContain(externalMonitor.ID, service.GetStuckRecoveryCandidateIDs());
        Assert.False(service.TryRecoverMonitor(externalMonitor.ID));
    }

    [Theory]
    [InlineData(SliderState.Disabled)]
    [InlineData(SliderState.CurveReleased)]
    public async Task ReconnectedMonitorRestoresManualStateAfterDisplayNumberDrifts(SliderState sliderState)
    {
        const string DeviceID = "DISPLAY\\RECONNECT-STATE";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 3, serial: "RECONNECT-STATE"));
        display.SetRead(DeviceID, ok: true, current: 50, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.DisplayNumber,
            brightnessCurveEnabled: true);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        string originalID = monitor.ID;
        monitor.SliderState = sliderState;
        monitor.Offset = 13;
        monitor.Brightness = 42;
        await WaitUntil(() => display.GetCurrentValue(DeviceID) == 42);

        display.SetMonitors();
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 0);
        Assert.DoesNotContain(originalID, service.GetStuckRecoveryCandidateIDs());

        // A fresh hardware baseline must not replace the user's slider value when the same panel returns.
        display.SetMonitors(CreateMonitor(
            DeviceID, displayNumber: 7, serial: "RECONNECT-STATE", name: @"\\.\DISPLAY7"));
        display.SetRead(DeviceID, ok: true, current: 100, max: 100);
        service.Refresh();
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true, DisplayNumber: 7 }]);

        Assert.Same(monitor, Assert.Single(service.Monitors));
        Assert.Equal(originalID, monitor.ID);
        Assert.Equal("edid:RECONNECT-STATE", monitor.EDIDKey);
        Assert.Equal(sliderState, monitor.SliderState);
        Assert.Equal(expected: 42, monitor.RoundedBrightness);
        Assert.Equal(expected: 42, monitor.LastUserBrightness);
        Assert.Equal(expected: 13, monitor.Offset);
        Assert.DoesNotContain(originalID, service.GetStuckRecoveryCandidateIDs());
    }

    [Fact]
    public async Task ReconnectedMonitorKeepsPhysicalIdentityWhenDisplayNumbersSwap()
    {
        const string InternalDeviceID = "DISPLAY\\INTERNAL-SWAP";
        const string ExternalDeviceID = "DISPLAY\\EXTERNAL-SWAP";
        DDCMonitor internalDisplay = CreateMonitor(
            InternalDeviceID, displayNumber: 1, serial: "INTERNAL-SWAP");
        FakeDisplayService display = new();
        display.SetMonitors(
            internalDisplay,
            CreateMonitor(ExternalDeviceID, displayNumber: 2, serial: "EXTERNAL-SWAP"));
        display.SetRead(InternalDeviceID, ok: true, current: 45, max: 100);
        display.SetRead(ExternalDeviceID, ok: true, current: 60, max: 100);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.DisplayNumber);
        await WaitUntil(() => service.Monitors is
            [{ IsHardwareFunctional: true }, { IsHardwareFunctional: true }]);
        MonitorInfo internalMonitor = service.Monitors.Single(m => m.EDIDKey == "edid:INTERNAL-SWAP");
        MonitorInfo externalMonitor = service.Monitors.Single(m => m.EDIDKey == "edid:EXTERNAL-SWAP");

        display.SetMonitors(internalDisplay);
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 1);

        // The returning panel's new number matches the surviving panel's stable runtime ID.
        display.SetMonitors(
            CreateMonitor(InternalDeviceID, displayNumber: 2, serial: "INTERNAL-SWAP"),
            CreateMonitor(ExternalDeviceID, displayNumber: 1, serial: "EXTERNAL-SWAP"));
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 2);

        Assert.Same(internalMonitor, service.Monitors.Single(m => m.EDIDKey == "edid:INTERNAL-SWAP"));
        Assert.Same(externalMonitor, service.Monitors.Single(m => m.EDIDKey == "edid:EXTERNAL-SWAP"));
        Assert.Equal("num:1", internalMonitor.ID);
        Assert.Equal("num:2", externalMonitor.ID);
        Assert.Equal(expected: 2, internalMonitor.DisplayNumber);
        Assert.Equal(expected: 1, externalMonitor.DisplayNumber);
        Assert.Equal(expected: 45, internalMonitor.RoundedBrightness);
        Assert.Equal(expected: 60, externalMonitor.RoundedBrightness);
    }

    [Fact]
    public async Task ReconnectedMonitorRekeysWhenAnotherDisplayUsesItsPreviousNumericID()
    {
        const string OriginalDeviceID = "DISPLAY\\ORIGINAL-NUMERIC-ID";
        const string OtherDeviceID = "DISPLAY\\OTHER-NUMERIC-ID";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(OriginalDeviceID, displayNumber: 2, serial: "ORIGINAL-NUMERIC-ID"));
        display.SetRead(OriginalDeviceID, ok: true, current: 50, max: 100);
        display.SetRead(OtherDeviceID, ok: true, current: 70, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.DisplayNumber);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo originalMonitor = service.Monitors[0];
        originalMonitor.Brightness = 41;
        await WaitUntil(() => display.GetCurrentValue(OriginalDeviceID) == 41);

        display.SetMonitors();
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 0);

        DDCMonitor otherDisplay = CreateMonitor(OtherDeviceID, displayNumber: 2, serial: "OTHER-NUMERIC-ID");
        display.SetMonitors(otherDisplay);
        service.Refresh();
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo otherMonitor = service.Monitors[0];
        Assert.NotSame(originalMonitor, otherMonitor);
        Assert.Equal("num:2", otherMonitor.ID);

        display.SetMonitors(
            otherDisplay,
            CreateMonitor(OriginalDeviceID, displayNumber: 3, serial: "ORIGINAL-NUMERIC-ID"));
        display.SetRead(OriginalDeviceID, ok: true, current: 85, max: 100);
        service.Refresh();
        await WaitUntil(() => service.Monitors is
            [{ IsHardwareFunctional: true }, { IsHardwareFunctional: true }]);

        Assert.Same(originalMonitor, service.Monitors.Single(m => m.EDIDKey == "edid:ORIGINAL-NUMERIC-ID"));
        Assert.Same(otherMonitor, service.Monitors.Single(m => m.EDIDKey == "edid:OTHER-NUMERIC-ID"));
        Assert.Equal("num:3", originalMonitor.ID);
        Assert.Equal("num:2", otherMonitor.ID);
        Assert.Equal(expected: 41, originalMonitor.RoundedBrightness);
        Assert.Equal(expected: 70, otherMonitor.RoundedBrightness);

        // Rekeying the returning row must not steal the other display's transport entry.
        originalMonitor.Brightness = 37;
        await WaitUntil(() => display.GetCurrentValue(OriginalDeviceID) == 37);
        Assert.Equal(expected: 70u, display.GetCurrentValue(OtherDeviceID));
        otherMonitor.Brightness = 65;
        await WaitUntil(() => display.GetCurrentValue(OtherDeviceID) == 65);
        Assert.Equal(expected: 37u, display.GetCurrentValue(OriginalDeviceID));
    }

    [Fact]
    public async Task DiscardedDisconnectedIntentRequestsCurrentProfileForSameMonitorAfterReconnect()
    {
        const string DeviceID = "DISPLAY\\RECONNECT-PROFILE";
        FakeDisplayService display = new();
        DDCMonitor ddc = CreateMonitor(DeviceID, displayNumber: 2, serial: "RECONNECT-PROFILE");
        display.SetMonitors(ddc);
        display.SetRead(DeviceID, ok: true, current: 50, max: 100);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo previousMonitor = service.Monitors[0];
        using (service.SuspendHardwareWrites())
            previousMonitor.Brightness = 42;
        previousMonitor.SliderState = SliderState.Disabled;

        display.SetMonitors();
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 0);

        bool preservedIntentDuringAdd = true;
        bool requestedCurrentProfileDuringAdd = false;
        int addObserved = 0;
        service.Monitors.CollectionChanged += (_, e) =>
        {
            if (e.NewItems?.Contains(previousMonitor) != true) return;
            preservedIntentDuringAdd = service.IsRestoringDisconnectedMonitor(previousMonitor);
            requestedCurrentProfileDuringAdd = service.ShouldRestoreDisconnectedMonitorProfile(previousMonitor);
            Interlocked.Exchange(ref addObserved, value: 1);
        };

        // A profile change supersedes the cached slider intent without discarding physical identity.
        service.DiscardDisconnectedMonitorIntent();
        display.SetRead(DeviceID, ok: true, current: 80, max: 100);
        display.SetMonitors(ddc);
        service.Refresh();
        await WaitUntil(() => Volatile.Read(ref addObserved) == 1);

        MonitorInfo enrolledMonitor = Assert.Single(service.Monitors);
        Assert.Same(previousMonitor, enrolledMonitor);
        Assert.False(preservedIntentDuringAdd);
        Assert.True(requestedCurrentProfileDuringAdd);
    }

    [Fact]
    public async Task TargetedRecoveryMatchesPortFormWhenDisplayNumberDriftsAndSerialIsMissing()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-A", displayNumber: 3, string.Empty));
        display.SetRead(key: "DISPLAY\\PORT-A", ok: true, current: 40, max: 100);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.DisplayNumber);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        string originalID = monitor.ID;
        Assert.Equal(expected: "num:3", originalID);
        Assert.Equal(expected: "port:DISPLAY\\PORT-A", monitor.EDIDKey);
        // Regression: a successful initial probe used to publish the functional row through Monitors.Add before
        // WasEverDDCCapable was set. A second Refresh could demote that half-published row first, making recovery
        // candidate selection nondeterministically return an empty list.
        Assert.True(monitor.WasEverDDCCapable);

        display.SetRead(key: "DISPLAY\\PORT-A", ok: false, error: "simulated read failure");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        Assert.Contains(originalID, service.GetStuckRecoveryCandidateIDs());

        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-A", displayNumber: 7, string.Empty));
        display.SetRead(key: "DISPLAY\\PORT-A", ok: true, current: 55, max: 100);

        int fullEnumerationsBeforeRecovery = display.FullEnumerationCalls;
        int DDCRecoveryEnumerationsBeforeRecovery = display.DDCRecoveryEnumerationCalls;
        bool recovered = service.TryRecoverMonitor(originalID);

        Assert.True(recovered);
        Assert.Equal(fullEnumerationsBeforeRecovery, display.FullEnumerationCalls);
        Assert.Equal(DDCRecoveryEnumerationsBeforeRecovery + 1, display.DDCRecoveryEnumerationCalls);
        Assert.True(monitor.IsHardwareFunctional);
        Assert.False(monitor.IsReadDegraded);
        Assert.Null(monitor.LastDDCError);
        Assert.Equal(originalID, monitor.ID);
        Assert.Equal(expected: 7, monitor.DisplayNumber);
        Assert.Equal(expected: 55, monitor.RoundedBrightness);
    }

    [Fact]
    public async Task TargetedRecoveryRekeysPortFallbackRowWhenEDIDAppears()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-B", displayNumber: 1, string.Empty));
        display.SetRead(key: "DISPLAY\\PORT-B", ok: true, current: 35, max: 100);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        string portFallbackID = monitor.ID;
        Assert.Equal(expected: "port:DISPLAY\\PORT-B", portFallbackID);
        Assert.Equal(expected: "port:DISPLAY\\PORT-B", monitor.EDIDKey);

        display.SetRead(key: "DISPLAY\\PORT-B", ok: false, error: "simulated read failure");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-B", displayNumber: 1, serial: "SERIAL-B"));
        display.SetRead(key: "DISPLAY\\PORT-B", ok: true, current: 70, max: 100);

        bool recovered = service.TryRecoverMonitor(portFallbackID);

        Assert.True(recovered);
        Assert.True(monitor.IsHardwareFunctional);
        Assert.Equal(expected: "edid:SERIAL-B", monitor.ID);
        Assert.Equal(expected: "edid:SERIAL-B", monitor.EDIDKey);
        Assert.Equal(expected: "SERIAL-B", monitor.EDIDSerial);
        Assert.Null(monitor.LastDDCError);
    }

    [Fact]
    public async Task ReadDegradedMonitorStaysCandidateAndFullyPromotesWhenReadsReturn()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-C", displayNumber: 2, serial: "SERIAL-C"));
        display.SetRead(key: "DISPLAY\\PORT-C", ok: true, current: 60, max: 100);
        display.ConfigureWriteReadBack(true);

        KnownDisplaysStore store = CreateStore();
        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial, knownDisplays: store);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 42;
        await WaitForConfirmedBusBrightness(store, monitor, percent: 42);

        display.ConfigureWriteReadBack(false);
        display.SetRead(key: "DISPLAY\\PORT-C", ok: false, error: "reads wedged");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        display.WriteSucceeds = true;
        int readsBeforeRecovery = display.GetVcpCalls;
        bool readDegradedResult = service.TryRecoverMonitor(monitor.ID);

        Assert.False(readDegradedResult);
        Assert.True(display.GetVcpCalls >= readsBeforeRecovery + 2);
        Assert.True(monitor.IsHardwareFunctional);
        Assert.True(monitor.IsReadDegraded);
        Assert.Equal(expected: "reads wedged", monitor.LastDDCError);
        Assert.Contains(monitor.ID, service.GetStuckRecoveryCandidateIDs());

        display.SetRead(key: "DISPLAY\\PORT-C", ok: true, current: 44, max: 100);
        bool recovered = false;
        await WaitUntil(() => recovered = service.TryRecoverMonitor(monitor.ID));

        Assert.True(recovered);
        Assert.True(monitor.IsHardwareFunctional);
        Assert.False(monitor.IsReadDegraded);
        Assert.Null(monitor.LastDDCError);
        Assert.DoesNotContain(monitor.ID, service.GetStuckRecoveryCandidateIDs());
        Assert.Equal(expected: 42, monitor.RoundedBrightness);
    }

    [Fact]
    public async Task WriteTransportProbePromotesWhenImmediatePostWriteReadRecovers()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-N", displayNumber: 14, serial: "SERIAL-N"));
        display.SetRead(key: "DISPLAY\\PORT-N", ok: true, current: 60, max: 100);
        display.ConfigureWriteReadBack(true);

        KnownDisplaysStore store = CreateStore();
        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial, knownDisplays: store);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 42;
        await WaitForConfirmedBusBrightness(store, monitor, percent: 42);

        display.SetRead(key: "DISPLAY\\PORT-N", ok: false, error: "reads wedged");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        display.SetReadFailuresBeforeSuccess(
            key: "DISPLAY\\PORT-N",
            failuresBeforeSuccess: 1,
            current: 42,
            max: 100,
            error: "first recovery read fails");
        bool recovered = service.TryRecoverMonitor(monitor.ID);

        Assert.True(recovered);
        Assert.True(monitor.IsHardwareFunctional);
        Assert.False(monitor.IsReadDegraded);
        Assert.Null(monitor.LastDDCError);
    }

    [Fact]
    public async Task ChecksumRecoveryWriteResynchronizesCurveControlledMonitor()
    {
        const string DeviceID = "DISPLAY\\HDMI-CHECKSUM";
        const int CurveTarget = 42;
        string storePath = Path.Combine(
            Path.GetTempPath(),
            path2: "BrightnessTrayAppDotNET.Tests",
            $"{Guid.NewGuid():N}.displays.json");
        KnownDisplaysStore store = new(storePath);
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 35, serial: "HDMI-CHECKSUM"));
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            brightnessCurveEnabled: true,
            knownDisplays: store);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.CurveTargetBrightness = CurveTarget;
        service.EnqueueDirectBrightness(monitor, CurveTarget);
        await WaitUntil(() => store.Find(monitor.EDIDKey)?.LastBusBrightness == CurveTarget);

        display.ConfigureWriteReadBack(false);
        display.SetRead(
            DeviceID,
            ok: false,
            error: "GetVCPFeatureAndVCPFeatureReply failed (Win32: -1071241845, 0xC026258B)");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        int writesBeforeRecovery = display.SetVcpCalls;

        // LG firmware can clear the corrupted reply queue after accepting a same-value brightness SET.
        display.ConfigureWriteReadBack(true);
        bool recovered = service.TryRecoverMonitor(monitor.ID);

        Assert.True(recovered);
        Assert.True(display.SetVcpCalls > writesBeforeRecovery);
        Assert.True(monitor.IsHardwareFunctional);
        Assert.False(monitor.IsReadDegraded);
        Assert.Equal(SliderState.CurveActive, monitor.SliderState);
        Assert.Equal((uint)CurveTarget, display.GetLastSetValueForCode(VCPConstants.Brightness));
        Assert.Null(monitor.LastDDCError);
    }

    [Fact]
    public async Task GenericCurveReadFailureDoesNotSendRecoveryWriteWhenBlindWritesAreDisabled()
    {
        const string DeviceID = "DISPLAY\\HDMI-GENERIC-FAILURE";
        string storePath = Path.Combine(
            Path.GetTempPath(),
            path2: "BrightnessTrayAppDotNET.Tests",
            $"{Guid.NewGuid():N}.displays.json");
        KnownDisplaysStore store = new(storePath);
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(
            DeviceID,
            displayNumber: 36,
            serial: "HDMI-GENERIC-FAILURE"));
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            brightnessCurveEnabled: true,
            knownDisplays: store,
            configureSettings: settings => settings.AllowBlindDDCWritesDuringDegradedState = false);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.CurveTargetBrightness = 42;
        service.EnqueueDirectBrightness(monitor, percent: 42);
        await WaitUntil(() => store.Find(monitor.EDIDKey)?.LastBusBrightness == 42);

        display.SetRead(DeviceID, ok: false, error: "generic read failure");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        int writesBeforeRecovery = display.SetVcpCalls;

        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.Equal(writesBeforeRecovery, display.SetVcpCalls);
    }

    [Fact]
    public async Task BlindWriteOptionPromotesGenericCurveFailureWithoutConfirmedBusValue()
    {
        const string DeviceID = "DISPLAY\\HDMI-BLIND-RECOVERY";
        const int CurveTarget = 37;
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(
            DeviceID,
            displayNumber: 37,
            serial: "HDMI-BLIND-RECOVERY"));
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            brightnessCurveEnabled: true,
            configureSettings: settings => settings.AllowBlindDDCWritesDuringDegradedState = true);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.CurveTargetBrightness = CurveTarget;
        display.ConfigureWriteReadBack(false);
        display.SetRead(DeviceID, ok: false, error: "generic read failure");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        int writesBeforeRecovery = display.SetVcpCalls;

        bool recovered = service.TryRecoverMonitor(monitor.ID);

        Assert.False(recovered);
        Assert.True(display.SetVcpCalls > writesBeforeRecovery);
        Assert.True(monitor.IsHardwareFunctional);
        Assert.True(monitor.IsReadDegraded);
        Assert.Equal((uint)CurveTarget, display.GetLastSetValueForCode(VCPConstants.Brightness));
    }

    [Fact]
    public async Task DisabledBlindWritesRejectBrightnessChangesWhileReadDegraded()
    {
        const string DeviceID = "DISPLAY\\HDMI-BLIND-DISABLED";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(
            DeviceID,
            displayNumber: 38,
            serial: "HDMI-BLIND-DISABLED"));
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);
        display.ConfigureWriteReadBack(true);

        KnownDisplaysStore store = CreateStore();
        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            knownDisplays: store,
            configureSettings: settings => settings.AllowBlindDDCWritesDuringDegradedState = false);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 42;
        await WaitForConfirmedBusBrightness(store, monitor, percent: 42);

        display.ConfigureWriteReadBack(false);
        display.SetRead(DeviceID, ok: false, error: "reads wedged");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.IsReadDegraded);
        int writesBeforeChange = display.SetVcpCalls;

        monitor.Brightness = 43;
        await Task.Delay(100);

        Assert.Equal(writesBeforeChange, display.SetVcpCalls);
    }

    [Fact]
    public async Task ReadDegradedTransportProbeRequiresConfirmedBusValue()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-S", displayNumber: 19, serial: "SERIAL-S"));
        display.SetRead(key: "DISPLAY\\PORT-S", ok: true, current: 60, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            configureSettings: settings => settings.AllowBlindDDCWritesDuringDegradedState = false);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        using (service.SuspendHardwareWrites())
            monitor.Brightness = 42;

        display.SetRead(key: "DISPLAY\\PORT-S", ok: false, error: "reads wedged");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        int writesBeforeRecovery = display.SetVcpCalls;

        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.Equal(writesBeforeRecovery, display.SetVcpCalls);
        Assert.False(monitor.IsReadDegraded);
    }

    [Fact]
    public async Task WindowsBrightnessMonitorIsControllableButDoesNotExposePowerControl()
    {
        FakeDisplayService display = new();
        DDCMonitor windowsMonitor = CreateMonitor(
            deviceID: "DISPLAY\\INTERNAL",
            displayNumber: 1,
            serial: "PANEL-1");
        windowsMonitor.BrightnessControlKind = MonitorBrightnessControlKind.Windows;
        windowsMonitor.WindowsBrightnessInstanceName = @"DISPLAY\TST0001\INTERNAL_0";
        windowsMonitor.WindowsBrightnessMethodPath =
            """
            \\.\root\wmi:WmiMonitorBrightnessMethods.InstanceName="DISPLAY\\TST0001\\INTERNAL_0"
            """;

        display.SetMonitors(windowsMonitor);
        display.SetRead(key: "DISPLAY\\INTERNAL", ok: true, current: 45, max: 100);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        Assert.False(monitor.SupportsPowerControl);
        Assert.Equal(expected: 45, monitor.RoundedBrightness);

        await service.SetPowerStateAsync(monitor, on: false);
        Assert.Equal(expected: 0, display.SetVcpCalls);

        monitor.Brightness = 55;
        await WaitUntil(() => display.SetVcpCalls == 1);
    }

    [Fact]
    public async Task WindowsBrightnessMonitorKeepsCanonicalIdentityAfterWake()
    {
        const string canonicalDeviceID = @"DISPLAY\AUOD298\4&13BEE726&0&UID8388688";

        FakeDisplayService display = new();
        DDCMonitor beforeSleep = CreateMonitor(
            canonicalDeviceID,
            displayNumber: 1,
            string.Empty);
        beforeSleep.BrightnessControlKind = MonitorBrightnessControlKind.Windows;
        beforeSleep.DisplayInstancePath = canonicalDeviceID;
        beforeSleep.WindowsBrightnessInstanceName = canonicalDeviceID + "_0";
        beforeSleep.WindowsBrightnessMethodPath =
            """
            \\.\root\wmi:WmiMonitorBrightnessMethods.InstanceName="DISPLAY\\AUOD298\\INTERNAL_0"
            """;

        display.SetMonitors(beforeSleep);
        display.SetRead(canonicalDeviceID, ok: true, current: 40, max: 100);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.HardwarePort);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        Assert.Equal($"port:{canonicalDeviceID}", monitor.ID);
        Assert.Equal($"port:{canonicalDeviceID}", monitor.EDIDKey);

        DDCMonitor afterWake = CreateMonitor(
            canonicalDeviceID,
            displayNumber: 7,
            string.Empty,
            name: @"\\.\DISPLAY7");
        afterWake.BrightnessControlKind = MonitorBrightnessControlKind.Windows;
        afterWake.DisplayInstancePath = canonicalDeviceID;
        afterWake.WindowsBrightnessInstanceName = canonicalDeviceID + "_0";
        afterWake.WindowsBrightnessMethodPath = beforeSleep.WindowsBrightnessMethodPath;

        display.SetMonitors(afterWake);
        display.SetRead(canonicalDeviceID, ok: true, current: 65, max: 100);

        service.Refresh();
        await WaitUntil(() =>
            service.Monitors.Count == 1
            && ReferenceEquals(service.Monitors[0], monitor)
            && monitor is { ID: $"port:{canonicalDeviceID}", DisplayNumber: 7 }
            && display.LastReadKey == canonicalDeviceID);

        Assert.Same(monitor, service.Monitors[0]);
        Assert.Equal($"port:{canonicalDeviceID}", monitor.EDIDKey);
        Assert.Equal(expected: 7, monitor.DisplayNumber);
        Assert.Equal(canonicalDeviceID, display.LastReadKey);
        Assert.True(monitor.IsHardwareFunctional);
        Assert.False(monitor.SupportsPowerControl);
    }

    [Fact]
    public async Task PowerOffReappliesWhenAcceptedWriteStillReadsAsPoweredOn()
    {
        const string DeviceID = "DISPLAY\\HDMI-POWER-RETRY";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 35, serial: "HDMI-POWER-RETRY"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(
            VCPConstants.PowerMode,
            applySuccessfulWrites: true,
            successfulWritesToDrop: 1);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 4,
            configureSettings: settings => settings.PowerOffMode = PowerOffMode.Hard);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        await service.SetPowerStateAsync(monitor, on: false);

        Assert.False(monitor.IsPoweredOn);
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.Equal(expected: 2, display.GetSetVCPFeatureCallCount(VCPConstants.PowerMode));
        Assert.Equal((uint)5, display.GetLastSetValueForCode(VCPConstants.PowerMode));
    }

    [Fact]
    public async Task PowerOffKeepsMonitorOnAfterPersistentReadableMismatch()
    {
        const string DeviceID = "DISPLAY\\HDMI-POWER-MISMATCH";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 36, serial: "HDMI-POWER-MISMATCH"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 3,
            configureSettings: settings => settings.PowerOffMode = PowerOffMode.Hard);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        await service.SetPowerStateAsync(monitor, on: false);

        Assert.True(monitor.IsPoweredOn);
        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.Equal(expected: 3, display.GetSetVCPFeatureCallCount(VCPConstants.PowerMode));
    }

    [Fact]
    public async Task PowerOffAcceptsMissingReadBackAfterTransportAcceptedWrite()
    {
        const string DeviceID = "DISPLAY\\DP-HARD-OFF";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 37, serial: "DP-HARD-OFF"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 4,
            configureSettings: settings => settings.PowerOffMode = PowerOffMode.Hard);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        await service.SetPowerStateAsync(monitor, on: false);

        Assert.False(monitor.IsPoweredOn);
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.Equal(expected: 1, display.GetSetVCPFeatureCallCount(VCPConstants.PowerMode));
    }

    [Fact]
    public async Task NewerPowerIntentPreventsStalePowerOffReapply()
    {
        const string DeviceID = "DISPLAY\\POWER-SUPERSEDE";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 38, serial: "POWER-SUPERSEDE"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(VCPConstants.PowerMode, applySuccessfulWrites: true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 4,
            validationDwellMs: 500,
            configureSettings: settings => settings.PowerOffMode = PowerOffMode.Hard);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        Task powerOff = service.SetPowerStateAsync(monitor, on: false);
        await WaitUntil(() => display.GetSetVCPFeatureCallCount(VCPConstants.PowerMode) == 1);
        Task powerOn = service.SetPowerStateAsync(monitor, on: true);
        await Task.WhenAll(powerOff, powerOn);

        Assert.True(monitor.IsPoweredOn);
        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.Equal(expected: 2, display.GetSetVCPFeatureCallCount(VCPConstants.PowerMode));
        Assert.Equal((uint)1, display.GetLastSetValueForCode(VCPConstants.PowerMode));
    }

    [Fact]
    public async Task PowerOnRefreshReplaysPreviouslyVerifiedManualTarget()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-Q", displayNumber: 17, serial: "SERIAL-Q"));
        display.SetRead(key: "DISPLAY\\PORT-Q", ok: true, current: 40, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 65;
        await WaitUntil(() => display.HasReadValue(65));

        await service.SetPowerStateAsync(monitor, on: false);
        Assert.False(monitor.IsPoweredOn);
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);
        display.SetRead(key: "DISPLAY\\PORT-Q", ok: true, current: 20, max: 100);

        await service.SetPowerStateAsync(monitor, on: true);
        Assert.True(monitor.IsPoweredOn);
        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
        await WaitUntil(
            () => display.GetCurrentValue("DISPLAY\\PORT-Q") == 65,
            timeoutMs: 5000);
    }

    /// <summary>
    /// Under an engaged curve the flyout keeps slider changes off the bus and sends a master drag through
    /// EnqueueUserBrightness. On 2026-10-27 the app had hard-powered three panels off overnight, their buttons switched
    /// them back on, and a master drag from 41 to 92 to 17 reached none of them: the power-off intent refused every
    /// write. The user's adjustment must lift that intent, as a plain slider change does; a curve write must not.
    /// </summary>
    [Fact]
    public async Task UserBrightnessUnderACurveLiftsThePowerOffIntentThatCurveWritesKeep()
    {
        const string DeviceID = "DISPLAY\\PORT-USER-AFTER-OFF";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 41, serial: "USER-AFTER-OFF"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            configureSettings: settings => settings.PowerOffMode = PowerOffMode.Hard);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        await service.SetPowerStateAsync(monitor, on: false);
        Assert.Equal(PowerOffIntent.HardOff, monitor.PowerOffIntent);

        service.EnqueueDirectBrightness(monitor, percent: 30);
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);

        using (service.SuspendHardwareWrites())
        {
            monitor.Brightness = 92;
            service.EnqueueUserBrightness(monitor, monitor.RoundedBrightness);
        }

        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.True(monitor.IsPoweredOn);
        await WaitUntil(() => display.GetCurrentValue(DeviceID) == 92, timeoutMs: 5000);
        Assert.Equal(expected: 0, display.CountSetValue(VCPConstants.Brightness, value: 30));
    }

    /// <summary>
    /// "Turn off displays" sends every panel its command at once, and the first one to finish asks recovery to watch
    /// them all. A panel whose command is still being verified can read as on (it dropped the first command), so
    /// recovery lifted its fresh intent and replayed brightness into a panel going to standby. Recovery must leave a
    /// row alone until its power command has finished.
    /// </summary>
    [Fact]
    public async Task RecoveryLeavesARowAloneWhileItsPowerOffIsStillVerifying()
    {
        const string DeviceID = "DISPLAY\\POWER-OFF-IN-FLIGHT";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 42, serial: "POWER-OFF-IN-FLIGHT"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.ConfigureWriteReadBack(true);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(
            VCPConstants.PowerMode,
            applySuccessfulWrites: true,
            successfulWritesToDrop: 1);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2,
            validationDwellMs: 1_500,
            configureSettings: settings => settings.PowerOffMode = PowerOffMode.Soft);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 65;
        await WaitUntil(() => display.HasReadValue(65), timeoutMs: 5000);
        int brightnessWritesBefore = display.GetSetVCPFeatureCallCount(VCPConstants.Brightness);

        Task powerOff = service.SetPowerStateAsync(monitor, on: false);
        await WaitUntil(() => display.GetSetVCPFeatureCallCount(VCPConstants.PowerMode) == 1);

        // The panel dropped that first command and still reports it is on
        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);

        await powerOff;
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.False(monitor.IsPoweredOn);
        Assert.Equal(brightnessWritesBefore, display.GetSetVCPFeatureCallCount(VCPConstants.Brightness));
    }

    [Fact]
    public async Task FailedPowerOffRestoresCanceledBrightnessTarget()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-T", displayNumber: 20, serial: "SERIAL-T"));
        display.SetRead(key: "DISPLAY\\PORT-T", ok: true, current: 40, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 65;
        await WaitUntil(() => display.HasReadValue(65));
        int writesBeforePowerOff = display.SetVcpCalls;

        display.ConfigureWriteFailures(1);
        await service.SetPowerStateAsync(monitor, on: false);

        Assert.True(monitor.IsPoweredOn);
        await WaitUntil(
            () => display.SetVcpCalls >= writesBeforePowerOff + 2,
            timeoutMs: 3000);
        Assert.Equal((uint)65, display.GetLastSetValueForCode(VCPConstants.Brightness));
    }

    [Fact]
    public async Task ImmediateBrightnessWriteReappliesWhenAcceptedWriteDoesNotLand()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-D", displayNumber: 4, serial: "SERIAL-D"));
        display.SetRead(key: "DISPLAY\\PORT-D", ok: true, current: 50, max: 100);
        display.ConfigureWriteReadBack(applySuccessfulWrites: true, successfulWritesToDrop: 1);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 3);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        service.EnqueueDirectBrightnessImmediate(service.Monitors[0], percent: 70);

        await WaitUntil(
            () => display.SetVcpCalls >= 2 && display.HasReadValue(70),
            timeoutMs: 3000);
        Assert.Equal((uint)70, display.GetCurrentValue("DISPLAY\\PORT-D"));
    }

    [Fact]
    public async Task CanceledImmediateBrightnessWriteDoesNotSuppressSameLaterTarget()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-E", displayNumber: 5, serial: "SERIAL-E"));
        display.SetRead(key: "DISPLAY\\PORT-E", ok: true, current: 35, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        using ManualResetEventSlim predicateCalled = new();
        service.EnqueueDirectBrightnessImmediate(service.Monitors[0], percent: 64, () =>
        {
            predicateCalled.Set();
            return false;
        });
        Assert.True(predicateCalled.Wait(1000));

        service.EnqueueDirectBrightness(service.Monitors[0], percent: 64);

        await WaitUntil(() => display.HasReadValue(64));
        Assert.Equal((uint)64, display.GetCurrentValue("DISPLAY\\PORT-E"));
    }

    [Fact]
    public async Task VetoedImmediateBrightnessWriteDoesNotSwallowSameManualTarget()
    {
        const string DeviceID = "DISPLAY\\PORT-VETO";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: DeviceID, displayNumber: 21, serial: "SERIAL-VETO"));
        display.SetRead(key: DeviceID, ok: true, current: 35, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];

        // A curve handoff targets the row's slider value, then the user takes manual control before the write runs
        int ownershipChecks = 0;
        using ManualResetEventSlim ownershipCheckReached = new();
        using ManualResetEventSlim ownershipChanged = new();
        service.EnqueueDirectBrightnessImmediate(monitor, percent: 64, () =>
        {
            if (Interlocked.Increment(ref ownershipChecks) == 1) return true;
            ownershipCheckReached.Set();
            ownershipChanged.Wait(TimeSpan.FromSeconds(5));
            return false;
        });
        Assert.True(ownershipCheckReached.Wait(1000));

        // The manual replay of the same value must still reach the panel once the curve write vetoes itself
        service.EnqueueDirectBrightness(monitor, percent: 64);
        ownershipChanged.Set();

        await WaitUntil(() => display.HasReadValue(64));
        Assert.Equal((uint)64, display.GetCurrentValue(DeviceID));
    }

    [Fact]
    public async Task NormalBrightnessWriteReappliesWhenAcceptedWriteDoesNotLand()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-F", displayNumber: 6, serial: "SERIAL-F"));
        display.SetRead(key: "DISPLAY\\PORT-F", ok: true, current: 45, max: 100);
        display.ConfigureWriteReadBack(applySuccessfulWrites: true, successfulWritesToDrop: 1);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 3);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        service.Monitors[0].Brightness = 72;

        await WaitUntil(
            () => display.SetVcpCalls >= 2 && display.HasReadValue(72),
            timeoutMs: 3000);
        Assert.Equal((uint)72, display.GetCurrentValue("DISPLAY\\PORT-F"));
    }

    [Fact]
    public async Task UnappliedTransportSuccessfulWriteDoesNotStampLastBusBrightness()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-K", displayNumber: 11, serial: "SERIAL-K"));
        display.SetRead(key: "DISPLAY\\PORT-K", ok: true, current: 45, max: 100);

        string storePath = Path.Combine(
            Path.GetTempPath(),
            path2: "BrightnessTrayAppDotNET.Tests",
            $"{Guid.NewGuid():N}.displays.json");
        KnownDisplaysStore store = new(storePath);
        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            knownDisplays: store);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        display.ConfigureWriteReadBack(applySuccessfulWrites: true, successfulWritesToDrop: 1);
        monitor.Brightness = 73;

        await WaitUntil(() => monitor.IsFailed);
        Assert.Equal("Brightness read back as 45% instead of 73% after 1 attempt", monitor.LastDDCError);
        KnownDisplayEntry? knownDisplay = store.Find(monitor.EDIDKey);
        Assert.NotNull(knownDisplay);
        Assert.Null(knownDisplay.LastBusBrightness);
    }

    [Fact]
    public async Task RefusedBrightnessWritesDemoteWithTheAttemptCount()
    {
        const string DeviceID = "DISPLAY\\PORT-REFUSED";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 55, serial: "REFUSED"));
        display.SetRead(DeviceID, ok: true, current: 45, max: 100);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial, validationAttempts: 2);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];

        display.WriteSucceeds = false;
        monitor.Brightness = 73;

        await WaitUntil(() => monitor.IsFailed);
        Assert.Equal(expected: 2, display.CountSetValue(VCPConstants.Brightness, value: 73));
        Assert.StartsWith("Brightness could not be written after 2 attempts: ", monitor.LastDDCError);
    }

    [Fact]
    public async Task MismatchedBrightnessIsSentAgainThenGivenTheVerificationDelay()
    {
        const string DeviceID = "DISPLAY\\PORT-RESEND";
        const int VerificationDelayMs = 300;
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 53, serial: "RESEND"));
        display.SetRead(DeviceID, ok: true, current: 45, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2,
            validationDwellMs: VerificationDelayMs);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];

        // The first SET is lost, as when a busy panel drops it, so its read-back sees the old value
        display.ConfigureWriteReadBack(applySuccessfulWrites: true, successfulWritesToDrop: 1);
        monitor.Brightness = 73;

        await WaitUntil(() => display.CountSetValue(VCPConstants.Brightness, value: 73) == 2);
        int readsAfterResend = display.GetVcpCalls;
        await Task.Delay(VerificationDelayMs / 2);
        Assert.Equal(readsAfterResend, display.GetVcpCalls);

        await WaitUntil(() => display.HasReadValue(73), timeoutMs: 1000);
        Assert.True(monitor.IsHardwareFunctional);
    }

    [Fact]
    public async Task FirstReadBackWaitsTheVerificationDelay()
    {
        const string DeviceID = "DISPLAY\\PORT-DELAY";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 58, serial: "DELAY"));
        display.SetRead(DeviceID, ok: true, current: 45, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            validationDwellMs: 400);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];

        int readsBefore = display.GetVcpCalls;
        monitor.Brightness = 70;
        await WaitUntil(() => display.CountSetValue(VCPConstants.Brightness, value: 70) == 1);
        await Task.Delay(200);
        Assert.Equal(readsBefore, display.GetVcpCalls);

        await WaitUntil(() => display.HasReadValue(70), timeoutMs: 1000);
    }

    [Fact]
    public async Task PowerReadBackWaitsTheVerificationDelay()
    {
        const string DeviceID = "DISPLAY\\POWER-DELAY";
        const int VerificationDelayMs = 300;
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 59, serial: "POWER-DELAY"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(VCPConstants.PowerMode, applySuccessfulWrites: true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationDwellMs: VerificationDelayMs);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];

        // Power read-backs used to wait at most 50 ms whatever the setting
        int readsBefore = display.GetVcpCalls;
        Stopwatch stopwatch = Stopwatch.StartNew();
        await service.SetPowerStateAsync(monitor, on: false);

        Assert.True(display.GetVcpCalls > readsBefore);
        Assert.True(
            stopwatch.ElapsedMilliseconds >= VerificationDelayMs - 10,
            $"Power state was read back {stopwatch.ElapsedMilliseconds} ms after the command.");
    }

    [Fact]
    public async Task AcquisitionRetryHandleRefreshPreservesResolvedBrightnessVCPCode()
    {
        const byte AlternateBrightnessCode = 0x13;
        FakeDisplayService display = new() { ResetBrightnessCodeOnRefresh = true };
        DDCMonitor monitor = CreateMonitor(
            deviceID: "DISPLAY\\PORT-L",
            displayNumber: 12,
            serial: "SERIAL-L");
        monitor.BrightnessCode = AlternateBrightnessCode;
        display.SetMonitors(monitor);
        display.SetRead(key: "DISPLAY\\PORT-L", ok: false, error: "force handle refresh");

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2);
        await WaitUntil(() => service.Monitors is [{ IsFailed: true }]);

        Assert.True(display.RefreshHandleCalls >= 1);
        Assert.True(display.AllGetVCPFeatureCodesAre(AlternateBrightnessCode));
    }

    [Fact]
    public async Task TargetedRecoveryRestoresPerMonitorBrightnessProjectionBeforePublishing()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-O", displayNumber: 15, serial: "SERIAL-O"));
        display.SetRead(key: "DISPLAY\\PORT-O", ok: true, current: 50, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            configureSettings: settings => settings.MonitorOverrides.Add(new MonitorOverrideEntry
            {
                ID = "edid:SERIAL-O", MinBrightness = 60
            }));
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        display.SetRead(key: "DISPLAY\\PORT-O", ok: false, error: "force targeted recovery");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        display.SetRead(key: "DISPLAY\\PORT-O", ok: true, current: 30, max: 100);
        Assert.True(service.TryRecoverMonitor(monitor.ID));

        service.EnqueueDirectBrightness(monitor, percent: 20);
        await WaitUntil(() => display.HasReadValue(60));
        Assert.Equal((uint)60, display.GetCurrentValue("DISPLAY\\PORT-O"));
    }

    [Fact]
    public async Task ReadDegradedTransportProbeUsesLastVerifiedProjectedBusValue()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-R", displayNumber: 18, serial: "SERIAL-R"));
        display.SetRead(key: "DISPLAY\\PORT-R", ok: true, current: 50, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            configureSettings: settings => settings.MonitorOverrides.Add(new MonitorOverrideEntry
            {
                ID = "edid:SERIAL-R", MinBrightness = 60
            }));
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 20;
        await WaitUntil(() => display.HasReadValue(60));

        display.ConfigureWriteReadBack(false);
        display.SetRead(key: "DISPLAY\\PORT-R", ok: false, error: "reads wedged");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        int writesBeforeRecovery = display.SetVcpCalls;

        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.True(display.SetVcpCalls > writesBeforeRecovery);
        Assert.Equal((uint)60, display.GetLastSetValueForCode(VCPConstants.Brightness));
    }

    [Fact]
    public async Task TopologyRefreshReplaysPreviouslyVerifiedManualTarget()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-G", displayNumber: 7, serial: "SERIAL-G"));
        display.SetRead(key: "DISPLAY\\PORT-G", ok: true, current: 40, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 65;
        await WaitUntil(() => display.HasReadValue(65));
        int writesBeforeReset = display.SetVcpCalls;

        // Simulate a GPU/topology reset that changes hardware without changing the slider target.
        display.SetRead(key: "DISPLAY\\PORT-G", ok: true, current: 20, max: 100);
        service.NotifyTopologyEvent();
        service.Refresh();

        await WaitUntil(
            () => display.SetVcpCalls > writesBeforeReset
                  && display.GetCurrentValue("DISPLAY\\PORT-G") == 65,
            timeoutMs: 5000);
    }

    [Fact]
    public async Task PublicRefreshDoesNotRunEnumerationOnCallerThread()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-P", displayNumber: 16, serial: "SERIAL-P"));
        display.SetRead(key: "DISPLAY\\PORT-P", ok: true, current: 50, max: 100);

        using ManualResetEventSlim enumerationEntered = new();
        using ManualResetEventSlim releaseEnumeration = new();
        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        display.EnumerationEnteredSignal = enumerationEntered;
        display.EnumerationReleaseSignal = releaseEnumeration;
        int enumerationsBeforeRefresh = display.EnumerationCalls;

        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            service.Refresh();
            stopwatch.Stop();

            Assert.True(
                stopwatch.ElapsedMilliseconds < 250,
                $"Refresh blocked its caller for {stopwatch.ElapsedMilliseconds} ms.");
            Assert.True(enumerationEntered.Wait(1000));
        }
        finally
        {
            releaseEnumeration.Set();
        }

        await WaitUntil(() => display.EnumerationCalls > enumerationsBeforeRefresh);
    }

    [Fact]
    public async Task ProductionStartupEnumeratesOffTheConstructingThread()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-S", displayNumber: 17, serial: "SERIAL-S"));
        display.SetRead(key: "DISPLAY\\PORT-S", ok: true, current: 50, max: 100);

        using ManualResetEventSlim enumerationEntered = new();
        using ManualResetEventSlim releaseEnumeration = new();
        display.EnumerationEnteredSignal = enumerationEntered;
        display.EnumerationReleaseSignal = releaseEnumeration;
        AppSettings settings = new()
        {
            MonitorIdentityStrategy = MonitorIdentityStrategy.EDIDSerial,
            BrightnessUpdateRateMs = 0,
            DDCOperationTimeoutMs = 0
        };
        KnownDisplaysStore store = new(Path.Combine(
            Path.GetTempPath(),
            path2: "BrightnessTrayAppDotNET.Tests",
            $"{Guid.NewGuid():N}.displays.json"));

        MonitorService service;
        try
        {
            // The enumeration (WMI attach included in production) is blocked; the constructor must still return
            service = new MonitorService(
                display,
                settings,
                store,
                new InlineMonitorServiceDispatcher(),
                enumerateInitialSnapshotOnWorker: true);

            Assert.Empty(service.Monitors);
            Assert.True(enumerationEntered.Wait(1000));
        }
        finally
        {
            releaseEnumeration.Set();
        }

        using MonitorService started = service;
        await WaitUntil(() => started.Monitors.Count == 1);
    }

    [Fact]
    public async Task TopologyReplayUsesFreshBrightnessMaximum()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-M", displayNumber: 13, serial: "SERIAL-M"));
        display.SetRead(key: "DISPLAY\\PORT-M", ok: true, current: 128, max: 255);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 80;
        await WaitUntil(() => display.GetCurrentValue("DISPLAY\\PORT-M") == 204);
        int writesBeforeReset = display.SetVcpCalls;

        display.SetRead(key: "DISPLAY\\PORT-M", ok: true, current: 20, max: 200);
        service.NotifyTopologyEvent();
        service.Refresh();

        await WaitUntil(
            () => display.SetVcpCalls > writesBeforeReset
                  && display.GetCurrentValue("DISPLAY\\PORT-M") == 160,
            timeoutMs: 5000);
    }

    [Fact]
    public async Task TopologyRefreshInvalidatesVerifiedCurveTargetForReevaluation()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-I", displayNumber: 9, serial: "SERIAL-I"));
        display.SetRead(key: "DISPLAY\\PORT-I", ok: true, current: 40, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2,
            brightnessCurveEnabled: true);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        const int curveTarget = 75;
        service.EnqueueDirectBrightness(monitor, curveTarget);
        await WaitUntil(() => display.HasReadValue(curveTarget));
        int writesBeforeReset = display.SetVcpCalls;

        // EnvironmentalCurveService reevaluates on MonitorsRefreshed. Model that subscription directly so this
        // regression test remains focused on MonitorService's acknowledgement invalidation boundary.
        service.MonitorsRefreshed += ReapplyCurveTarget;
        display.SetRead(key: "DISPLAY\\PORT-I", ok: true, current: 20, max: 100);
        service.NotifyTopologyEvent();
        service.Refresh();

        await WaitUntil(
            () => display.SetVcpCalls > writesBeforeReset
                  && display.GetCurrentValue("DISPLAY\\PORT-I") == curveTarget,
            timeoutMs: 5000);
        service.MonitorsRefreshed -= ReapplyCurveTarget;
        return;

        void ReapplyCurveTarget() => service.EnqueueDirectBrightness(monitor, curveTarget);
    }

    [Fact]
    public async Task ReadDegradedBrightnessWriteStillAttemptsReadBack()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-H", displayNumber: 8, serial: "SERIAL-H"));
        display.SetRead(key: "DISPLAY\\PORT-H", ok: true, current: 60, max: 100);
        display.ConfigureWriteReadBack(true);

        KnownDisplaysStore store = CreateStore();
        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 2,
            knownDisplays: store);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 42;
        await WaitForConfirmedBusBrightness(store, monitor, percent: 42);

        display.ConfigureWriteReadBack(false);
        display.SetRead(key: "DISPLAY\\PORT-H", ok: false, error: "reads wedged");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.IsReadDegraded);

        int readsBeforeWrite = display.GetVcpCalls;
        monitor.Brightness = 43;

        await WaitUntil(() => display.GetVcpCalls > readsBeforeWrite);
    }

    [Fact]
    public async Task ReadDegradedRowIsDemotedWhenAReplyContradictsItsAcknowledgedWrite()
    {
        const string DeviceID = "DISPLAY\\CONVERTER-CONTRADICTED";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 57, serial: "CONVERTER-CONTRADICTED"));
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            brightnessCurveEnabled: true);
        MonitorInfo monitor = await MakeCurveRowReadDegradedAsync(service, display, DeviceID);

        // The panel answers again, still at 60: the SET its converter acknowledged never reached it
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);
        service.EnqueueDirectBrightness(monitor, ContradictedCurveTarget);

        await WaitUntil(() => monitor.IsFailed);
        Assert.False(monitor.IsReadDegraded);
        Assert.Equal(
            $"Brightness read back as 60% instead of {ContradictedCurveTarget}% after 1 attempt",
            monitor.LastDDCError);
    }

    [Fact]
    public async Task AcknowledgementAloneCannotRestoreARowWhoseWritesWereContradictedUntilAWriteIsConfirmed()
    {
        const string DeviceID = "DISPLAY\\CONVERTER-LOOP";
        string storePath = Path.Combine(
            Path.GetTempPath(),
            path2: "BrightnessTrayAppDotNET.Tests",
            $"{Guid.NewGuid():N}.displays.json");
        KnownDisplaysStore store = new(storePath);
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 58, serial: "CONVERTER-LOOP"));
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            brightnessCurveEnabled: true,
            knownDisplays: store);
        MonitorInfo monitor = await MakeCurveRowReadDegradedAsync(service, display, DeviceID);
        // The last value a read-back confirmed before the acknowledged-but-unconfirmed writes began
        int? confirmedBusBrightness = store.Find(monitor.EDIDKey)?.LastBusBrightness;
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);
        service.EnqueueDirectBrightness(monitor, ContradictedCurveTarget);
        await WaitUntil(() => monitor.IsFailed);

        // Dark again: the converter acknowledges every SET and each reply is garbage. That acknowledgement no longer
        // vouches for the panel, so recovery neither sends a blind probe nor turns the row read-degraded. Its one SET
        // resends the last confirmed bus value, which resynchronizes a panel whose replies wedged into the same
        // garbage (DISPLAY2, 2026-10-29); only a reply may promote the row after it
        display.SetRead(DeviceID, ok: false, error: AdapterGarbageError);
        int writesBeforeRecovery = display.SetVcpCalls;

        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.IsFailed);
        Assert.False(monitor.IsReadDegraded);
        Assert.NotNull(confirmedBusBrightness);
        Assert.Equal(writesBeforeRecovery + 1, display.SetVcpCalls);
        Assert.Equal((uint)confirmedBusBrightness.Value, display.GetLastSetValueForCode(VCPConstants.Brightness));
        Assert.Contains(monitor.ID, service.GetStuckRecoveryCandidateIDs());
        Assert.Equal(confirmedBusBrightness, store.Find(monitor.EDIDKey)?.LastBusBrightness);

        // A reply and then a confirmed write: the panel applies what it acknowledges again
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);
        display.ConfigureWriteReadBack(true);
        Assert.True(service.TryRecoverMonitor(monitor.ID));
        await WaitUntil(() => store.Find(monitor.EDIDKey)?.LastBusBrightness == ContradictedCurveTarget);

        // So a later acknowledged-but-unreadable outage may use the best-effort state again
        display.ConfigureWriteReadBack(false);
        display.SetRead(DeviceID, ok: false, error: AdapterGarbageError);
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.IsReadDegraded);
    }

    private const int ContradictedCurveTarget = 37;
    private const string AdapterGarbageError =
        "GetVCPFeatureAndVCPFeatureReply failed (Win32: -1071241847, 0xC0262589)";

    /// <summary>
    /// Takes a curve row through the read-degraded entry the user's logs show: every read fails while the link still
    /// acknowledges the blind recovery SET.
    /// </summary>
    private static async Task<MonitorInfo> MakeCurveRowReadDegradedAsync(
        MonitorService service,
        FakeDisplayService display,
        string deviceID)
    {
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        monitor.CurveTargetBrightness = ContradictedCurveTarget;
        display.ConfigureWriteReadBack(false);
        display.SetRead(deviceID, ok: false, error: AdapterGarbageError);
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.IsReadDegraded);
        return monitor;
    }

    [Fact]
    public async Task NewerBrightnessTargetPreemptsVerificationDelay()
    {
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(deviceID: "DISPLAY\\PORT-J", displayNumber: 10, serial: "SERIAL-J"));
        display.SetRead(key: "DISPLAY\\PORT-J", ok: true, current: 50, max: 100);
        display.ConfigureWriteReadBack(applySuccessfulWrites: true, successfulWritesToDrop: 10);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 4,
            validationDwellMs: 1000);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        // The dropped SET leaves this change waiting out its one-second verification delay
        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 30;
        await WaitUntil(() => display.SetVcpCalls >= 1);

        display.ConfigureWriteReadBack(true);
        Stopwatch stopwatch = Stopwatch.StartNew();
        monitor.Brightness = 80;

        await WaitUntil(() => display.GetCurrentValue("DISPLAY\\PORT-J") == 80, timeoutMs: 1000);
        Assert.True(
            stopwatch.ElapsedMilliseconds < 750,
            $"New target waited {stopwatch.ElapsedMilliseconds} ms behind an obsolete verification delay.");
    }

    [Fact]
    public async Task RecoveryWorkerRotatesPoisonedTransportUntilMonitorRecovers()
    {
        const string DeviceID = "DISPLAY\\HDMI-RECOVERY";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 21, serial: "HDMI-RECOVERY"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1);
        using DDCRecoveryService recoveryService = new(service, retryIntervalMs: 20);
        recoveryService.Start();
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        // The stuck transport recovers once its helper is replaced, which three failures in a row trigger
        display.ConfigureRecoveryAfterTransportResets(DeviceID, resetCount: 1, current: 55, max: 100);
        service.Refresh();

        await WaitUntil(
            () => service.Monitors[0] is { IsHardwareFunctional: true, RoundedBrightness: 55 }
                  && display.GetTransportResetCount(DeviceID) >= 1,
            timeoutMs: 3000);

        Assert.False(service.Monitors[0].IsReadDegraded);
        Assert.Null(service.Monitors[0].LastDDCError);
    }

    [Fact]
    public async Task RecoveryWorkerReplaysLatestManualTargetWithoutFlyoutSubscriber()
    {
        const string DeviceID = "DISPLAY\\HDMI-REPLAY";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 22, serial: "HDMI-REPLAY"));
        display.SetRead(DeviceID, ok: true, current: 35, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1);
        using DDCRecoveryService recoveryService = new(service, retryIntervalMs: 20);
        recoveryService.Start();
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 42;
        await WaitUntil(() => display.GetCurrentValue(DeviceID) == 42);

        display.ConfigureWriteFailures(1);
        monitor.Brightness = 70;

        await WaitUntil(
            () => monitor.IsHardwareFunctional && display.GetCurrentValue(DeviceID) == 70,
            timeoutMs: 3000);

        Assert.Null(monitor.LastDDCError);
    }

    [Fact]
    public async Task ProfileRestoredPoweredOffStateDoesNotCancelDirectRecovery()
    {
        const string DeviceID = "DISPLAY\\HDMI-STALE-POWER";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 31, serial: "HDMI-STALE-POWER"));
        display.SetRead(DeviceID, ok: true, current: 35, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1);
        using DDCRecoveryService recoveryService = new(service, retryIntervalMs: 20);
        recoveryService.Start();
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        // ProfileManager restores this optimistic UI value without issuing a power command. It must not be treated
        // as authoritative runtime power-off intent when a later brightness operation demotes the row.
        monitor.IsPoweredOn = false;
        display.ConfigureWriteFailures(1);
        Stopwatch stopwatch = Stopwatch.StartNew();
        monitor.Brightness = 68;

        await WaitUntil(
            () => monitor.IsHardwareFunctional && display.GetCurrentValue(DeviceID) == 68,
            timeoutMs: 1500);

        Assert.True(
            stopwatch.ElapsedMilliseconds < 1000,
            $"Direct recovery was delayed {stopwatch.ElapsedMilliseconds} ms behind stale power state.");
        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.Null(monitor.LastDDCError);
    }

    [Fact]
    public async Task RefreshPromotionReplaysLatestManualTargetWithoutAcquisitionEvent()
    {
        const string DeviceID = "DISPLAY\\HDMI-REFRESH-REPLAY";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(
            DeviceID,
            displayNumber: 30,
            serial: "HDMI-REFRESH-REPLAY"));
        display.SetRead(DeviceID, ok: true, current: 35, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 42;
        await WaitUntil(() => display.GetCurrentValue(DeviceID) == 42);

        display.SetRead(DeviceID, ok: false, error: "temporary refresh failure");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        display.SetRead(DeviceID, ok: true, current: 20, max: 100);
        service.Refresh();

        await WaitUntil(
            () => monitor.IsHardwareFunctional && display.GetCurrentValue(DeviceID) == 42,
            timeoutMs: 3000);
    }

    [Fact]
    public async Task RefreshRecoveryReplaysFinalSleepingTargetAfterCurveReconciliation()
    {
        const string DeviceID = "DISPLAY\\HDMI-SLEEPING-REPLAY";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(
            DeviceID,
            displayNumber: 32,
            serial: "HDMI-SLEEPING-REPLAY"));
        display.SetRead(DeviceID, ok: true, current: 35, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 42;
        await WaitUntil(() => display.GetCurrentValue(DeviceID) == 42);

        bool curveEngaged = false;
        service.IsBrightnessCurveEnabledQuery = () => curveEngaged;
        service.IsInDisabledPeriodQuery = () => false;
        Action reconcileRecoveredCurveState = () =>
        {
            if (!curveEngaged || !monitor.IsHardwareFunctional) return;
            monitor.SliderState = SliderState.CurveSleeping;
        };
        service.MonitorsRefreshed += reconcileRecoveredCurveState;

        display.SetRead(DeviceID, ok: false, error: "temporary refresh failure");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        // Model an external wake after an earlier app-issued off command. A readable recovery is newer evidence than
        // the stale runtime gate, and the subscriber's final sleeping state owns the manual brightness target.
        monitor.SuppressDDCRecoveryForPowerIntent = true;
        monitor.IsPoweredOn = false;
        curveEngaged = true;
        display.SetRead(DeviceID, ok: true, current: 73, max: 100);
        service.Refresh();

        await WaitUntil(
            () => monitor.SliderState == SliderState.CurveSleeping
                  && display.GetCurrentValue(DeviceID) == 42,
            timeoutMs: 3000);
        service.MonitorsRefreshed -= reconcileRecoveredCurveState;

        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.True(monitor.IsPoweredOn);
        Assert.Equal((uint)42, display.GetLastSetValueForCode(VCPConstants.Brightness));
    }

    [Fact]
    public async Task TargetedRecoveryForcesVerifiedCurveTargetWhenRecoveryReadAlreadyMatches()
    {
        const string DeviceID = "DISPLAY\\HDMI-LYING-READ";
        const int CurveTarget = 73;
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(
            DeviceID,
            displayNumber: 33,
            serial: "HDMI-LYING-READ"));
        display.SetRead(DeviceID, ok: true, current: 35, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            brightnessCurveEnabled: true);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.CurveTargetBrightness = CurveTarget;
        service.EnqueueDirectBrightness(monitor, CurveTarget);
        await WaitUntil(() => display.GetCurrentValue(DeviceID) == CurveTarget);

        display.SetRead(DeviceID, ok: false, error: "temporary targeted failure");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        // Some firmware can return the requested VCP value while the visible panel state is stale. Recovery therefore
        // must perform a fresh SET plus read-back instead of accepting this matching GET as application evidence.
        display.SetRead(DeviceID, ok: true, CurveTarget, max: 100);
        int writesBeforeRecovery = display.SetVcpCalls;
        int readsBeforeRecovery = display.GetVcpCalls;
        Assert.True(service.TryRecoverMonitor(monitor.ID));

        await WaitUntil(
            () => display.SetVcpCalls > writesBeforeRecovery
                  && display.GetVcpCalls >= readsBeforeRecovery + 2,
            timeoutMs: 3000);
        Assert.Equal(SliderState.CurveActive, monitor.SliderState);
        Assert.Equal((uint)CurveTarget, display.GetLastSetValueForCode(VCPConstants.Brightness));
    }

    [Fact]
    public async Task DirectBrightnessIntentSupersedesRuntimePowerOffSuppression()
    {
        const string DeviceID = "DISPLAY\\HDMI-USER-WAKE";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 34, serial: "HDMI-USER-WAKE"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        await service.SetPowerStateAsync(monitor, on: false);
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);
        int writesAfterPowerOff = display.SetVcpCalls;

        // Background curve traffic cannot contradict an explicit power-off command.
        service.EnqueueDirectBrightness(monitor, percent: 71);
        Assert.Equal(writesAfterPowerOff, display.SetVcpCalls);

        // A slider/profile brightness assignment is explicit newer intent and must be allowed to recover the panel.
        monitor.Brightness = 65;
        await WaitUntil(() => display.GetCurrentValue(DeviceID) == 65, timeoutMs: 3000);

        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.True(monitor.IsPoweredOn);
    }

    [Fact]
    public async Task CandidateSnapshotFailureDoesNotStopRequestedRecovery()
    {
        const string DeviceID = "DISPLAY\\HDMI-SNAPSHOT";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 29, serial: "HDMI-SNAPSHOT"));
        display.SetRead(DeviceID, ok: true, current: 35, max: 100);
        display.ConfigureWriteReadBack(true);
        InlineMonitorServiceDispatcher dispatcher = new();

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            dispatcher: dispatcher);
        using DDCRecoveryService recoveryService = new(service, retryIntervalMs: 20);
        recoveryService.Start();
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        display.ConfigureWriteFailures(1);
        dispatcher.FailNextGenericInvoke();
        service.Monitors[0].Brightness = 68;

        await WaitUntil(
            () => service.Monitors[0].IsHardwareFunctional && display.GetCurrentValue(DeviceID) == 68,
            timeoutMs: 3000);

        Assert.Null(service.Monitors[0].LastDDCError);
    }

    [Fact]
    public async Task VerificationReadFailuresDoNotFloodHDMIWithReapplyWrites()
    {
        const string DeviceID = "DISPLAY\\HDMI-QUIET";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 23, serial: "HDMI-QUIET"));
        display.SetRead(DeviceID, ok: true, current: 45, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 3,
            validationDwellMs: 30);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        display.SetRead(DeviceID, ok: false, error: "simulated HDMI checksum failure");
        service.Monitors[0].Brightness = 70;

        await WaitUntil(() => service.Monitors[0].IsFailed);

        // Three failed read-backs in a row retire the helper once
        Assert.Equal(expected: 1, display.SetVcpCalls);
        Assert.Equal(expected: 1, display.GetTransportResetCount(DeviceID));
        Assert.Equal(
            "Brightness could not be read back after 3 attempts: simulated HDMI checksum failure",
            service.Monitors[0].LastDDCError);
    }

    [Fact]
    public async Task HDMITransportResetDoesNotRecycleHealthyDisplayPortTransport()
    {
        const string HDMIID = "DISPLAY\\HDMI-FAULT";
        const string DisplayPortID = "DISPLAY\\DP-HEALTHY";
        FakeDisplayService display = new();
        display.SetMonitors(
            CreateMonitor(HDMIID, displayNumber: 27, serial: "HDMI-FAULT"),
            CreateMonitor(DisplayPortID, displayNumber: 28, serial: "DP-HEALTHY"));
        display.SetRead(HDMIID, ok: true, current: 50, max: 100);
        display.SetRead(DisplayPortID, ok: true, current: 50, max: 100);

        // Three read attempts make the HDMI failure a streak long enough to retire its helper
        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 3);
        await WaitUntil(() => service.Monitors.Count == 2 && service.Monitors.All(m => m.IsHardwareFunctional));

        display.SetRead(HDMIID, ok: false, error: "simulated HDMI transport failure");
        service.Refresh();
        await WaitUntil(() => service.Monitors.Single(m => m.EDIDSerial == "HDMI-FAULT").IsFailed);

        Assert.True(service.Monitors.Single(m => m.EDIDSerial == "DP-HEALTHY").IsHardwareFunctional);
        Assert.Equal(expected: 1, display.GetTransportResetCount(HDMIID));
        Assert.Equal(expected: 0, display.GetTransportResetCount(DisplayPortID));
    }

    [Fact]
    public async Task TargetedRecoveryUsesRetainedDisplayInstancePathAfterHDMIIdentityDrift()
    {
        const string DisplayInstancePath = @"DISPLAY\TST0001\HDMI_INSTANCE";
        FakeDisplayService display = new();
        DDCMonitor initial = CreateMonitor(
            deviceID: "DISPLAY\\HDMI-OLD",
            displayNumber: 1,
            string.Empty);
        initial.DisplayInstancePath = DisplayInstancePath;
        display.SetMonitors(initial);
        display.SetRead(key: "DISPLAY\\HDMI-OLD", ok: true, current: 40, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.DisplayNumber,
            validationAttempts: 1);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        display.SetRead(key: "DISPLAY\\HDMI-OLD", ok: false, error: "link retraining");
        service.Refresh();
        await WaitUntil(() => service.Monitors[0].IsFailed);

        DDCMonitor retrained = CreateMonitor(
            deviceID: "DISPLAY\\HDMI-NEW",
            displayNumber: 7,
            string.Empty,
            name: @"\\.\DISPLAY7");
        retrained.DisplayInstancePath = DisplayInstancePath;
        display.SetMonitors(retrained);
        display.SetRead(key: "DISPLAY\\HDMI-NEW", ok: true, current: 65, max: 100);

        bool recovered = service.TryRecoverMonitor("num:1");

        Assert.True(recovered);
        Assert.True(service.Monitors[0].IsHardwareFunctional);
        Assert.Equal(expected: 7, service.Monitors[0].DisplayNumber);
        Assert.Equal(expected: "num:1", service.Monitors[0].ID);
    }

    [Fact]
    public async Task PerMonitorBrightnessDwellDoesNotDelayOtherDisplays()
    {
        const string HDMIID = "DISPLAY\\HDMI-SLOW";
        const string DisplayPortID = "DISPLAY\\DP-FAST";
        FakeDisplayService display = new();
        display.SetMonitors(
            CreateMonitor(HDMIID, displayNumber: 24, serial: "HDMI-SLOW"),
            CreateMonitor(DisplayPortID, displayNumber: 25, serial: "DP-FAST"));
        display.SetRead(HDMIID, ok: true, current: 50, max: 100);
        display.SetRead(DisplayPortID, ok: true, current: 50, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            configureSettings: settings =>
            {
                settings.MonitorOverrides.Add(new MonitorOverrideEntry
                {
                    ID = "edid:HDMI-SLOW", BrightnessDwellMs = 1_000
                });
                settings.MonitorOverrides.Add(new MonitorOverrideEntry { ID = "edid:DP-FAST", BrightnessDwellMs = 0 });
            });
        await WaitUntil(() => service.Monitors.Count == 2 && service.Monitors.All(m => m.IsHardwareFunctional));

        MonitorInfo HDMI = service.Monitors.Single(m => m.EDIDSerial == "HDMI-SLOW");
        MonitorInfo displayPort = service.Monitors.Single(m => m.EDIDSerial == "DP-FAST");
        HDMI.Brightness = 10;
        await WaitUntil(() => display.GetCurrentValue(HDMIID) == 10);

        HDMI.Brightness = 20;
        Stopwatch stopwatch = Stopwatch.StartNew();
        displayPort.Brightness = 30;
        await WaitUntil(() => display.GetCurrentValue(DisplayPortID) == 30, timeoutMs: 750);

        Assert.True(stopwatch.ElapsedMilliseconds < 750);
        Assert.NotEqual((uint)20, display.GetCurrentValue(HDMIID));
        await WaitUntil(() => display.GetCurrentValue(HDMIID) == 20, timeoutMs: 2500);
    }

    [Fact]
    public async Task RecoveryPreservesDisabledUserIntent()
    {
        const string DeviceID = "DISPLAY\\HDMI-DISABLED";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 26, serial: "HDMI-DISABLED"));
        display.SetRead(DeviceID, ok: true, current: 50, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.SliderState = SliderState.Disabled;
        display.SetRead(DeviceID, ok: false, error: "temporary failure");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        display.SetRead(DeviceID, ok: true, current: 55, max: 100);
        Assert.True(service.TryRecoverMonitor(monitor.ID));

        Assert.Equal(SliderState.Disabled, monitor.SliderState);
        Assert.False(monitor.IsParticipatingInMaster);
    }

    [Fact]
    public async Task RecoveryPreservesReleasedCurveIntent()
    {
        const string DeviceID = "DISPLAY\\HDMI-RELEASED";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 31, serial: "HDMI-RELEASED"));
        display.SetRead(DeviceID, ok: true, current: 50, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            brightnessCurveEnabled: true);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.SliderState = SliderState.CurveReleased;
        display.SetRead(DeviceID, ok: false, error: "temporary failure");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        display.SetRead(DeviceID, ok: true, current: 55, max: 100);
        Assert.True(service.TryRecoverMonitor(monitor.ID));

        Assert.Equal(SliderState.CurveReleased, monitor.SliderState);
        Assert.True(monitor.IsParticipatingInMaster);
    }

    [Fact]
    public async Task RecoveryResumesCurveWhenReleaseEndedWhileFailed()
    {
        const string DeviceID = "DISPLAY\\HDMI-REENGAGED";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 32, serial: "HDMI-REENGAGED"));
        display.SetRead(DeviceID, ok: true, current: 50, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            validationAttempts: 1,
            brightnessCurveEnabled: true);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.SliderState = SliderState.CurveReleased;
        display.SetRead(DeviceID, ok: false, error: "powered off");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        // The curve re-engages while the panel is still off, as auto re-engage does overnight
        List<MonitorInfo> reengaged = service.ReengageFailedCurveReleases(inDisabledPeriod: false);

        display.SetRead(DeviceID, ok: true, current: 55, max: 100);
        Assert.True(service.TryRecoverMonitor(monitor.ID));

        Assert.Same(monitor, Assert.Single(reengaged));
        Assert.Equal(SliderState.CurveActive, monitor.SliderState);
    }

    [Fact]
    public async Task ReconnectedMonitorResumesCurveWhenReleaseEndedWhileDisconnected()
    {
        const string DeviceID = "DISPLAY\\RECONNECT-REENGAGED";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 4, serial: "RECONNECT-REENGAGED"));
        display.SetRead(DeviceID, ok: true, current: 50, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            brightnessCurveEnabled: true);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        MonitorInfo monitor = service.Monitors[0];
        monitor.SliderState = SliderState.CurveReleased;
        display.SetMonitors();
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 0);

        List<MonitorInfo> reengaged = service.ReengageFailedCurveReleases(inDisabledPeriod: false);

        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 4, serial: "RECONNECT-REENGAGED"));
        service.Refresh();
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        Assert.Same(monitor, Assert.Single(reengaged));
        Assert.Same(monitor, Assert.Single(service.Monitors));
        Assert.Equal(SliderState.CurveActive, monitor.SliderState);
    }

    [Fact]
    public async Task TargetedRecoveryKeepsFailedRowOffThePanelNowHoldingItsNumber()
    {
        const string LeavingID = "DISPLAY\\SHIFT-LEAVING";
        const string SilentID = "DISPLAY\\SHIFT-SILENT";
        const string MovingID = "DISPLAY\\SHIFT-MOVING";
        FakeDisplayService display = new();
        display.SetMonitors(
            CreateMonitor(LeavingID, displayNumber: 1, serial: "SHIFT-LEAVING", name: @"\\.\DISPLAY1"),
            CreateMonitor(SilentID, displayNumber: 2, serial: "SHIFT-SILENT", name: @"\\.\DISPLAY2"),
            CreateMonitor(MovingID, displayNumber: 3, serial: "SHIFT-MOVING", name: @"\\.\DISPLAY3"));

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.DisplayNumber);
        await WaitUntil(() => service.Monitors.Count == 3 && service.Monitors.All(m => m.IsHardwareFunctional));
        MonitorInfo silent = service.Monitors.Single(m => m.EDIDSerial == "SHIFT-SILENT");

        // The silent panel stays enumerated while the first one leaves and Windows renumbers the other two
        display.SetRead(SilentID, ok: false, error: "simulated silent panel");
        display.SetMonitors(
            CreateMonitor(SilentID, displayNumber: 1, serial: "SHIFT-SILENT", name: @"\\.\DISPLAY2"),
            CreateMonitor(MovingID, displayNumber: 2, serial: "SHIFT-MOVING", name: @"\\.\DISPLAY3"));
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 2 && silent.IsFailed);

        Assert.Equal("num:2", silent.ID);
        service.TryRecoverMonitor(silent.ID);

        Assert.Equal("SHIFT-SILENT", silent.EDIDSerial);
        Assert.Single(service.Monitors, m => m.EDIDSerial == "SHIFT-MOVING");
    }

    [Fact]
    public async Task NewRowDoesNotReuseAnIDAnotherRowStillHolds()
    {
        FakeDisplayService display = new();
        display.SetMonitors(
            CreateMonitor("DISPLAY\\STICKY-KEPT", displayNumber: 1, serial: "STICKY-KEPT", name: @"\\.\DISPLAY1"),
            CreateMonitor("DISPLAY\\STICKY-LEAVING", displayNumber: 2, serial: "STICKY-LEAVING", name: @"\\.\DISPLAY2"));

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.DisplayNumber);
        await WaitUntil(() => service.Monitors.Count == 2 && service.Monitors.All(m => m.IsHardwareFunctional));
        MonitorInfo kept = service.Monitors.Single(m => m.EDIDSerial == "STICKY-KEPT");

        // One panel leaves, the kept panel is renumbered 2 and an arriving panel takes number 1, the kept row's ID
        display.SetMonitors(
            CreateMonitor("DISPLAY\\STICKY-KEPT", displayNumber: 2, serial: "STICKY-KEPT", name: @"\\.\DISPLAY1"),
            CreateMonitor("DISPLAY\\STICKY-ARRIVING", displayNumber: 1, serial: "STICKY-ARRIVING", name: @"\\.\DISPLAY3"));
        service.Refresh();
        await WaitUntil(() => service.Monitors.Any(m => m.EDIDSerial == "STICKY-ARRIVING"));

        MonitorInfo arriving = service.Monitors.Single(m => m.EDIDSerial == "STICKY-ARRIVING");
        Assert.Equal("num:1", kept.ID);
        Assert.Equal("edid:STICKY-ARRIVING", arriving.ID);
        Assert.Equal(service.Monitors.Count, service.Monitors.Select(m => m.ID).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task DemotedReadDegradedMonitorStillGetsTheChecksumResynchronizingWrite()
    {
        const string DeviceID = "DISPLAY\\ADAPTER-WEDGE";
        const string ChecksumError = "GetVCPFeatureAndVCPFeatureReply failed (Win32: -1071241845, 0xC026258B)";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 36, serial: "ADAPTER-WEDGE"));
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);
        display.ConfigureWriteReadBack(true);

        KnownDisplaysStore store = CreateStore();
        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial, knownDisplays: store);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 42;
        await WaitForConfirmedBusBrightness(store, monitor, percent: 42);

        // An adapter keeps accepting SETs for its dark panel while every read fails, so the row turns read-degraded
        display.ConfigureWriteReadBack(false);
        display.SetRead(DeviceID, ok: false, error: "simulated adapter garbage");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.IsReadDegraded);

        // The waking panel refuses a write, which demotes the row
        display.WriteSucceeds = false;
        monitor.Brightness = 44;
        await WaitUntil(() => monitor.IsFailed);
        Assert.False(monitor.IsReadDegraded);

        // An early read wedged its reply pipeline, which only an accepted SET resynchronizes
        display.WriteSucceeds = true;
        display.SetRead(DeviceID, ok: false, error: ChecksumError);
        display.ConfigureWriteReadBack(true);
        int writesBeforeRecovery = display.SetVcpCalls;

        Assert.True(service.TryRecoverMonitor(monitor.ID));
        Assert.True(display.SetVcpCalls > writesBeforeRecovery);
        Assert.True(monitor.IsHardwareFunctional);
        Assert.False(monitor.IsReadDegraded);
    }

    [Fact]
    public async Task BrightnessTargetQueuedDuringPowerOffNeverReachesThePanel()
    {
        const string DeviceID = "DISPLAY\\POWER-RACE";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 38, serial: "POWER-RACE"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(VCPConstants.PowerMode, applySuccessfulWrites: true);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        int brightnessWritesBefore = display.GetSetVCPFeatureCallCount(VCPConstants.Brightness);

        // A curve tick arrives while the power-off write is still in flight
        Task powerOff = service.SetPowerStateAsync(monitor, on: false);
        service.EnqueueDirectBrightness(monitor, percent: 30);
        await powerOff;
        await Task.Delay(200);

        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.Equal(brightnessWritesBefore, display.GetSetVCPFeatureCallCount(VCPConstants.Brightness));
    }

    [Fact]
    public async Task MonitorThatNeverAnsweredStaysARecoveryCandidateUntilItDoes()
    {
        const string DeviceID = "DISPLAY\\DARK-AT-LAUNCH";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 39, serial: "DARK-AT-LAUNCH"));
        display.SetRead(DeviceID, ok: false, error: "simulated dark panel");

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsFailed: true }]);
        MonitorInfo monitor = service.Monitors[0];

        Assert.False(monitor.WasEverDDCCapable);
        Assert.Contains(monitor.ID, service.GetStuckRecoveryCandidateIDs());

        display.SetRead(DeviceID, ok: true, current: 35, max: 100);

        Assert.True(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.IsHardwareFunctional);
        Assert.DoesNotContain(monitor.ID, service.GetStuckRecoveryCandidateIDs());
    }

    [Fact]
    public async Task RefusedPowerOnLetsRecoveryReachThePanel()
    {
        const string DeviceID = "DISPLAY\\HARD-OFF-WAKE";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 40, serial: "HARD-OFF-WAKE"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(VCPConstants.PowerMode, applySuccessfulWrites: true);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        await service.SetPowerStateAsync(monitor, on: false);
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);

        // A hard-off panel answers nothing, so the power-on command is refused
        display.WriteSucceeds = false;
        await service.SetPowerStateAsync(monitor, on: true);

        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
    }

    [Fact]
    public async Task ChecksumResyncOfReadDegradedRowResendsItsNewestValue()
    {
        const string DeviceID = "DISPLAY\\RESYNC-NEWEST";
        const string ChecksumError = "GetVCPFeatureAndVCPFeatureReply failed (Win32: -1071241845, 0xC026258B)";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 43, serial: "RESYNC-NEWEST"));
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 40;
        await WaitUntil(() => display.HasReadValue(40));

        display.ConfigureWriteReadBack(false);
        display.SetRead(DeviceID, ok: false, error: "simulated adapter garbage");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        service.TryRecoverMonitor(monitor.ID);
        Assert.True(monitor.IsReadDegraded);

        // Blind writes keep reaching the read-degraded row; 80 is accepted but cannot be confirmed
        monitor.Brightness = 80;
        await WaitUntil(() => display.GetLastSetValueForCode(VCPConstants.Brightness) == 80);
        await Task.Delay(200);

        display.SetRead(DeviceID, ok: false, error: ChecksumError);
        display.ConfigureWriteReadBack(true);

        Assert.True(service.TryRecoverMonitor(monitor.ID));
        Assert.Equal((uint)80, display.GetLastSetValueForCode(VCPConstants.Brightness));
    }

    [Fact]
    public async Task RecoveryRequestWakesASleepingWorkerAtOnce()
    {
        const string DeviceID = "DISPLAY\\WAKE-WORKER";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 44, serial: "WAKE-WORKER"));
        display.SetRead(DeviceID, ok: false, error: "simulated dark panel");

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsFailed: true }]);
        using DDCRecoveryService recoveryService = new(service, retryIntervalMs: 60_000);
        recoveryService.Start();
        await WaitUntil(() => display.DDCRecoveryEnumerationCalls >= 1);
        await Task.Delay(100);
        int probesBeforeRequest = display.DDCRecoveryEnumerationCalls;

        service.RequestRecoveryOfUnavailableMonitors();

        await WaitUntil(() => display.DDCRecoveryEnumerationCalls > probesBeforeRequest, timeoutMs: 1000);
    }

    [Fact]
    public async Task SilentPanelRetiresItsHelperOnceItsFailuresPersist()
    {
        const string DeviceID = "DISPLAY\\SILENT-STREAK";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 41, serial: "SILENT-STREAK"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            configureSettings: settings => settings.AllowBlindDDCWritesDuringDegradedState = false);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        display.SetRead(DeviceID, ok: false, error: "simulated dark panel");
        service.Refresh();
        await WaitUntil(() => service.Monitors[0].IsFailed);
        for (int attempt = 0; attempt < 10; attempt++) service.TryRecoverMonitor(service.Monitors[0].ID);

        Assert.Equal(expected: 1, display.GetTransportResetCount(DeviceID));
    }

    [Fact]
    public async Task IsolatedFailedReadsKeepTheHelper()
    {
        const string DeviceID = "DISPLAY\\GARBLED-READ";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 52, serial: "GARBLED-READ"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial, validationAttempts: 4);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);

        // An LG garbles a reply now and then; a later attempt reads cleanly
        int readsBefore = display.GetVcpCalls;
        display.SetReadFailuresBeforeSuccess(DeviceID, failuresBeforeSuccess: 2, current: 40, max: 100, error: "garbled");
        service.Refresh();
        await WaitUntil(() => display.GetVcpCalls >= readsBefore + 3);

        Assert.True(service.Monitors[0].IsHardwareFunctional);
        Assert.Equal(expected: 0, display.GetTransportResetCount(DeviceID));
    }

    [Fact]
    public async Task PowerOnForAnUnavailableRowLiftsItsPowerOffIntent()
    {
        const string DeviceID = "DISPLAY\\OFF-THEN-FAILED";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 46, serial: "OFF-THEN-FAILED"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(VCPConstants.PowerMode, applySuccessfulWrites: true);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        await service.SetPowerStateAsync(monitor, on: false);

        // The dark panel fails the next Refresh probe, which drops the row's entry
        display.SetRead(DeviceID, ok: false, error: "simulated dark panel");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);

        List<string> requested = [];
        service.DDCRecoveryRequested += requested.Add;
        await service.SetPowerStateAsync(monitor, on: true);

        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.Contains(monitor.ID, requested);
        Assert.Contains(monitor.ID, service.GetStuckRecoveryCandidateIDs());
    }

    [Fact]
    public async Task RowPoweredOffByTheAppRecoversWithReadsOnlyOnceItsButtonWakesIt()
    {
        const string DeviceID = "DISPLAY\\OFF-BUTTON-ON";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 60, serial: "OFF-BUTTON-ON"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(VCPConstants.PowerMode, applySuccessfulWrites: true);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            configureSettings: settings => settings.PowerOffMode = PowerOffMode.Hard);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        await service.SetPowerStateAsync(monitor, on: false);

        // The dark panel fails a Refresh probe, as the user's adapter panels did while their buttons booted them
        display.SetRead(DeviceID, ok: false, error: "simulated adapter garbage");
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: false, current: 0, max: 0, error: "simulated adapter garbage");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.Contains(monitor.ID, service.GetStuckRecoveryCandidateIDs());

        int writesWhileDark = display.SetVcpCalls;
        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.Equal(writesWhileDark, display.SetVcpCalls);

        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);

        Assert.True(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.IsHardwareFunctional);
        Assert.True(monitor.IsPoweredOn);
        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
    }

    [Fact]
    public async Task PanelAnsweringWhileAsleepKeepsTheAppPowerOffIntent()
    {
        const string DeviceID = "DISPLAY\\OFF-ANSWERS";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 61, serial: "OFF-ANSWERS"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(VCPConstants.PowerMode, applySuccessfulWrites: true);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        await service.SetPowerStateAsync(monitor, on: false);

        display.SetRead(DeviceID, ok: false, error: "simulated missed reply");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);

        // The sleeping panel answers brightness reads again, but its power mode still reads as off
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        int writesBefore = display.SetVcpCalls;

        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.IsFailed);
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.Equal(writesBefore, display.SetVcpCalls);
    }

    [Fact]
    public async Task AnsweringPanelTheAppPoweredOffTakesItsTargetAgainOnceItReportsOn()
    {
        const string DeviceID = "DISPLAY\\OFF-REPROBED";
        FakeDisplayService display = new();
        display.SetMonitors(CreateMonitor(DeviceID, displayNumber: 62, serial: "OFF-REPROBED"));
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(VCPConstants.PowerMode, applySuccessfulWrites: true);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(
            display,
            MonitorIdentityStrategy.EDIDSerial,
            configureSettings: settings => settings.PowerOffMode = PowerOffMode.Hard);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 65;
        await WaitUntil(() => display.HasReadValue(65));
        await service.SetPowerStateAsync(monitor, on: false);

        // A Refresh while the panel still reports itself off leaves the intent in place
        int refreshes = 0;
        service.MonitorsRefreshed += () => Interlocked.Increment(ref refreshes);
        service.Refresh();
        await WaitUntil(() => Volatile.Read(ref refreshes) == 1);
        Assert.True(monitor.SuppressDDCRecoveryForPowerIntent);

        // Its own button switches it on at the brightness it kept, without the app hearing of it
        display.SetRead(DeviceID, ok: true, current: 20, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        service.Refresh();

        await WaitUntil(() => display.GetCurrentValue(DeviceID) == 65, timeoutMs: 3000);
        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.True(monitor.IsPoweredOn);
    }

    [Fact]
    public async Task RowKeyedByItsAdapterNameKeepsItsStateWhenTheMonitorDeviceAttaches()
    {
        const string AdapterName = @"\\.\DISPLAY1";
        const string AttachedDeviceID = @"MONITOR\TST0001\{4d36e96e-e325-11ce-bfc1-08002be10318}\0001";
        FakeDisplayService display = new();

        // Device attach lag: EnumDisplayDevices has no active monitor for the source yet, so no devnode or EDID
        display.SetMonitors(CreateMonitor(AdapterName, displayNumber: 48, serial: string.Empty, AdapterName));
        display.SetRead(AdapterName, ok: true, current: 40, max: 100);
        display.ConfigureWriteReadBack(true);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        Assert.Equal("port:" + AdapterName, monitor.EDIDKey);
        monitor.Brightness = 65;
        await WaitUntil(() => display.HasReadValue(65));

        display.SetRead(AttachedDeviceID, ok: true, current: 65, max: 100);
        display.SetMonitors(CreateMonitor(AttachedDeviceID, displayNumber: 48, serial: "ATTACHED", AdapterName));
        service.Refresh();
        await WaitUntil(() => monitor.EDIDKey == "edid:ATTACHED");

        Assert.Same(monitor, Assert.Single(service.Monitors));
        Assert.Equal("edid:ATTACHED", monitor.ID);
        Assert.True(monitor.IsHardwareFunctional);
        Assert.Equal(expected: 65, monitor.RoundedBrightness);
    }

    [Fact]
    public async Task PoweredOffRowThatEnumeratesAgainDropsItsPowerOffIntent()
    {
        const string DeviceID = "DISPLAY\\OFF-UNPLUGGED";
        FakeDisplayService display = new();
        DDCMonitor panel = CreateMonitor(DeviceID, displayNumber: 49, serial: "OFF-UNPLUGGED");
        display.SetMonitors(panel);
        display.SetRead(DeviceID, ok: true, current: 40, max: 100);
        display.SetFeatureRead(DeviceID, VCPConstants.PowerMode, ok: true, current: 1, max: 5);
        display.ConfigureFeatureWriteReadBack(VCPConstants.PowerMode, applySuccessfulWrites: true);

        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        await service.SetPowerStateAsync(monitor, on: false);

        // The panel drops off the bus while off, then its button brings it back with a wedged reply pipeline
        display.SetMonitors();
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 0);
        display.SetRead(DeviceID, ok: false, error: "simulated checksum wedge");
        display.SetMonitors(panel);
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 1);

        Assert.False(monitor.SuppressDDCRecoveryForPowerIntent);
        Assert.Contains(monitor.ID, service.GetStuckRecoveryCandidateIDs());
    }

    [Fact]
    public async Task ReadDegradedRowThatDropsOffComesBackFailedNotDegraded()
    {
        const string DeviceID = "DISPLAY\\DEGRADED-UNPLUGGED";
        FakeDisplayService display = new();
        DDCMonitor panel = CreateMonitor(DeviceID, displayNumber: 51, serial: "DEGRADED-UNPLUGGED");
        display.SetMonitors(panel);
        display.SetRead(DeviceID, ok: true, current: 60, max: 100);
        display.ConfigureWriteReadBack(true);

        KnownDisplaysStore store = CreateStore();
        using MonitorService service = CreateService(display, MonitorIdentityStrategy.EDIDSerial, knownDisplays: store);
        await WaitUntil(() => service.Monitors is [{ IsHardwareFunctional: true }]);
        MonitorInfo monitor = service.Monitors[0];
        monitor.Brightness = 42;
        await WaitForConfirmedBusBrightness(store, monitor, percent: 42);

        // Writes still land while every read fails, so recovery leaves the row read-degraded
        display.ConfigureWriteReadBack(false);
        display.SetRead(DeviceID, ok: false, error: "simulated adapter garbage");
        service.Refresh();
        await WaitUntil(() => monitor.IsFailed);
        Assert.False(service.TryRecoverMonitor(monitor.ID));
        Assert.True(monitor.IsReadDegraded);

        display.SetMonitors();
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 0);
        display.SetMonitors(panel);
        service.Refresh();
        await WaitUntil(() => service.Monitors.Count == 1);

        // A retained read-degraded flag would send recovery down the branch that never probes the write transport
        Assert.True(monitor.IsFailed);
        Assert.False(monitor.IsReadDegraded);
    }

    private static MonitorService CreateService(
        FakeDisplayService display,
        MonitorIdentityStrategy strategy,
        int validationAttempts = 1,
        bool brightnessCurveEnabled = false,
        int validationDwellMs = 0,
        KnownDisplaysStore? knownDisplays = null,
        Action<AppSettings>? configureSettings = null,
        InlineMonitorServiceDispatcher? dispatcher = null)
    {
        AppSettings settings = new()
        {
            MonitorIdentityStrategy = strategy,
            ValidationAttempts = validationAttempts,
            ValidationDwellMs = validationDwellMs,
            BrightnessUpdateRateMs = 0,
            DDCOperationTimeoutMs = 0,
            EnvironmentalBrightnessCurveEnabled = brightnessCurveEnabled
        };
        configureSettings?.Invoke(settings);

        KnownDisplaysStore store = knownDisplays ?? CreateStore();
        return new MonitorService(display, settings, store, dispatcher ?? new InlineMonitorServiceDispatcher());
    }

    private static KnownDisplaysStore CreateStore() =>
        new(Path.Combine(
            Path.GetTempPath(),
            path2: "BrightnessTrayAppDotNET.Tests",
            $"{Guid.NewGuid():N}.displays.json"));

    /// <summary>
    /// Waits until the write loop's verify read confirmed <paramref name="percent"/> and stamped it as the last bus
    /// value. The fake reports the written value at once, before that verify read runs, so waiting for the fake's
    /// value alone lets a test wedge reads first: the verify read then fails, nothing is confirmed, and read-degraded
    /// recovery (which needs a confirmed bus value) never happens.
    /// </summary>
    private static Task WaitForConfirmedBusBrightness(KnownDisplaysStore store, MonitorInfo monitor, int percent) =>
        WaitUntil(() => store.Find(monitor.EDIDKey)?.LastBusBrightness == percent);

    private static DDCMonitor CreateMonitor(
        string deviceID,
        int displayNumber,
        string serial,
        string name = @"\\.\DISPLAY1")
    {
        return new DDCMonitor
        {
            Handle = displayNumber,
            HDC = displayNumber + 100,
            Name = name,
            DeviceID = deviceID,
            DisplayNumber = displayNumber,
            EDIDSerial = serial,
            FriendlyName = $"Test Display {displayNumber}",
            EDIDManufacturerID = string.IsNullOrEmpty(serial) ? string.Empty : "TST",
            EDIDProductCode = string.IsNullOrEmpty(serial) ? string.Empty : "0001",
            X = displayNumber * 100,
            Y = 0
        };
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 2000)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("Condition was not reached before timeout.");

            await Task.Delay(10);
        }
    }

    private sealed class InlineMonitorServiceDispatcher : IMonitorServiceDispatcher
    {
        private int _failNextGenericInvoke;

        public void FailNextGenericInvoke() => Interlocked.Exchange(ref _failNextGenericInvoke, value: 1);

        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public void Invoke(Action action) => action();

        public T Invoke<T>(Func<T> action)
        {
            if (Interlocked.Exchange(ref _failNextGenericInvoke, value: 0) == 1)
                throw new InvalidOperationException("simulated dispatcher snapshot failure");

            return action();
        }
    }

    internal sealed class FakeDisplayService : IDisplayService
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, VcpRead> _reads = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Key, byte Code), VcpRead> _featureReads = [];
        private readonly Dictionary<string, int> _readFailuresRemaining = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _readFailureErrors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _transportResetCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _transportResetsUntilRecovery = new(StringComparer.Ordinal);
        private readonly Dictionary<string, VcpRead> _readsAfterTransportRecovery = new(StringComparer.Ordinal);
        private readonly HashSet<byte> _featureWriteReadBackCodes = [];
        private readonly Dictionary<byte, int> _successfulFeatureWritesToDrop = [];
        private readonly List<uint> _readValues = [];
        private readonly List<byte> _getVCPFeatureCodes = [];
        private readonly List<(byte Code, uint Value)> _setVCPFeatureCalls = [];
        private List<DDCMonitor> _monitors = [];
        private int _refreshHandleCalls;
        private int _enumerationCalls;
        private int _fullEnumerationCalls;
        private int _DDCRecoveryEnumerationCalls;
        private int _setVcpCalls;
        private int _getVcpCalls;
        private int _writesToFail;
        private int _successfulWritesToDrop;
        private bool _applySuccessfulWritesToReadBack;

        public bool EnumerationSucceeds { get; set; } = true;
        public bool WriteSucceeds { get; set; } = true;
        public bool ResetBrightnessCodeOnRefresh { get; set; }
        public ManualResetEventSlim? EnumerationEnteredSignal { get; set; }
        public ManualResetEventSlim? EnumerationReleaseSignal { get; set; }
        public int RefreshHandleCalls => Volatile.Read(ref _refreshHandleCalls);
        public int EnumerationCalls => Volatile.Read(ref _enumerationCalls);
        public int FullEnumerationCalls => Volatile.Read(ref _fullEnumerationCalls);
        public int DDCRecoveryEnumerationCalls => Volatile.Read(ref _DDCRecoveryEnumerationCalls);
        public int SetVcpCalls => Volatile.Read(ref _setVcpCalls);
        public int GetVcpCalls => Volatile.Read(ref _getVcpCalls);
        public string LastReadKey { get; private set; } = string.Empty;
        public int OperationTimeoutMs { get; set; }

        public void ConfigureWriteReadBack(bool applySuccessfulWrites, int successfulWritesToDrop = 0)
        {
            lock (_gate)
            {
                _applySuccessfulWritesToReadBack = applySuccessfulWrites;
                _successfulWritesToDrop = Math.Max(val1: 0, successfulWritesToDrop);
            }
        }

        public void ConfigureFeatureWriteReadBack(
            byte code,
            bool applySuccessfulWrites,
            int successfulWritesToDrop = 0)
        {
            lock (_gate)
            {
                if (applySuccessfulWrites)
                    _featureWriteReadBackCodes.Add(code);
                else
                    _featureWriteReadBackCodes.Remove(code);

                _successfulFeatureWritesToDrop[code] = Math.Max(val1: 0, successfulWritesToDrop);
            }
        }

        public void ConfigureWriteFailures(int writesToFail)
        {
            lock (_gate)
                _writesToFail = Math.Max(val1: 0, writesToFail);
        }

        public void ConfigureRecoveryAfterTransportResets(
            string key,
            int resetCount,
            uint current,
            uint max)
        {
            lock (_gate)
            {
                _reads[key] = new VcpRead(Ok: false, Current: 0, Max: 0, Error: "simulated poisoned transport");
                _transportResetsUntilRecovery[key] = Math.Max(val1: 1, resetCount);
                _readsAfterTransportRecovery[key] = new VcpRead(Ok: true, current, max, Error: null);
            }
        }

        public int GetTransportResetCount(string key)
        {
            lock (_gate)
                return _transportResetCounts.GetValueOrDefault(key, defaultValue: 0);
        }

        public bool HasReadValue(uint value)
        {
            lock (_gate)
                return _readValues.Contains(value);
        }

        public uint GetCurrentValue(string key)
        {
            lock (_gate)
                return _reads.TryGetValue(key, out VcpRead read) ? read.Current : 0;
        }

        public bool AllGetVCPFeatureCodesAre(byte code)
        {
            lock (_gate)
                return _getVCPFeatureCodes.Count > 0 && _getVCPFeatureCodes.All(readCode => readCode == code);
        }

        public uint GetLastSetValueForCode(byte code)
        {
            lock (_gate)
                return _setVCPFeatureCalls.Last(call => call.Code == code).Value;
        }

        public int GetSetVCPFeatureCallCount(byte code)
        {
            lock (_gate)
                return _setVCPFeatureCalls.Count(call => call.Code == code);
        }

        public int CountSetValue(byte code, uint value)
        {
            lock (_gate)
                return _setVCPFeatureCalls.Count(call => call.Code == code && call.Value == value);
        }

        public void SetMonitors(params DDCMonitor[] monitors)
        {
            lock (_gate)
                _monitors = monitors.Select(Clone).ToList();
        }

        public void SetRead(string key, bool ok, uint current = 50, uint max = 100, string? error = null)
        {
            lock (_gate)
            {
                _reads[key] = new VcpRead(ok, current, max, error);
                _readFailuresRemaining.Remove(key);
                _readFailureErrors.Remove(key);
            }
        }

        public void SetFeatureRead(
            string key,
            byte code,
            bool ok,
            uint current,
            uint max,
            string? error = null)
        {
            lock (_gate)
                _featureReads[(key, code)] = new VcpRead(ok, current, max, error);
        }

        public void SetReadFailuresBeforeSuccess(
            string key,
            int failuresBeforeSuccess,
            uint current,
            uint max,
            string? error)
        {
            lock (_gate)
            {
                _reads[key] = new VcpRead(Ok: true, current, max, Error: null);
                _readFailuresRemaining[key] = Math.Max(val1: 0, failuresBeforeSuccess);
                _readFailureErrors[key] = error;
            }
        }

        public bool TryGetMonitors(out IReadOnlyList<DDCMonitor> monitors, out string? error) =>
            TryGetMonitorsCore(isDDCRecovery: false, out monitors, out error);

        public bool TryGetDDCRecoveryMonitors(out IReadOnlyList<DDCMonitor> monitors, out string? error) =>
            TryGetMonitorsCore(isDDCRecovery: true, out monitors, out error);

        private bool TryGetMonitorsCore(
            bool isDDCRecovery,
            out IReadOnlyList<DDCMonitor> monitors,
            out string? error)
        {
            EnumerationEnteredSignal?.Set();
            EnumerationReleaseSignal?.Wait();

            Interlocked.Increment(ref _enumerationCalls);
            if (isDDCRecovery)
                Interlocked.Increment(ref _DDCRecoveryEnumerationCalls);
            else
                Interlocked.Increment(ref _fullEnumerationCalls);

            lock (_gate)
            {
                if (!EnumerationSucceeds)
                {
                    monitors = [];
                    error = "simulated enumeration failure";
                    return false;
                }

                monitors = _monitors.Select(Clone).ToList();
                error = null;
                return true;
            }
        }

        public bool TryGetVCPFeature(
            DDCMonitor monitor,
            byte code,
            out uint currentValue,
            out uint maxValue,
            out string? error,
            CancellationToken ct = default)
        {
            lock (_gate)
            {
                _getVcpCalls++;
                _getVCPFeatureCodes.Add(code);
                string key = KeyFor(monitor);
                LastReadKey = key;
                bool hasFeatureRead = _featureReads.TryGetValue((key, code), out VcpRead featureRead);
                if (code != monitor.BrightnessCode && !hasFeatureRead)
                {
                    currentValue = 0;
                    maxValue = 0;
                    error = "feature read not configured";
                    return false;
                }

                VcpRead read = hasFeatureRead
                    ? featureRead
                    : _reads.TryGetValue(key, out VcpRead configured)
                        ? configured
                        : new VcpRead(Ok: true, Current: 50, Max: 100, Error: null);

                if (!hasFeatureRead
                    && _readFailuresRemaining.TryGetValue(key, out int failuresRemaining)
                    && failuresRemaining > 0)
                {
                    _readFailuresRemaining[key] = failuresRemaining - 1;
                    currentValue = read.Current;
                    maxValue = read.Max;
                    error = _readFailureErrors.GetValueOrDefault(key, defaultValue: "simulated sequenced read failure");
                    return false;
                }

                currentValue = read.Current;
                maxValue = read.Max;
                error = read.Error;
                if (read.Ok) _readValues.Add(read.Current);
                return read.Ok;
            }
        }

        public bool TrySetVCPFeature(
            DDCMonitor monitor,
            byte code,
            uint value,
            out string? error,
            CancellationToken ct = default)
        {
            lock (_gate)
            {
                _setVcpCalls++;
                _setVCPFeatureCalls.Add((code, value));
                if (_writesToFail > 0)
                {
                    _writesToFail--;
                    error = "simulated write failure";
                    return false;
                }

                if (!WriteSucceeds)
                {
                    error = "simulated write failure";
                    return false;
                }

                if (_applySuccessfulWritesToReadBack && code == monitor.BrightnessCode)
                {
                    if (_successfulWritesToDrop > 0)
                        _successfulWritesToDrop--;
                    else
                    {
                        string key = KeyFor(monitor);
                        uint maximum = _reads.TryGetValue(key, out VcpRead currentRead) && currentRead.Max > 0
                            ? currentRead.Max
                            : 100;
                        _reads[key] = new VcpRead(Ok: true, value, maximum, Error: null);
                    }
                }

                if (_featureWriteReadBackCodes.Contains(code))
                {
                    int writesToDrop = _successfulFeatureWritesToDrop.GetValueOrDefault(code, defaultValue: 0);
                    if (writesToDrop > 0)
                        _successfulFeatureWritesToDrop[code] = writesToDrop - 1;
                    else
                    {
                        string key = KeyFor(monitor);
                        uint maximum = _featureReads.TryGetValue((key, code), out VcpRead currentRead)
                                       && currentRead.Max > 0
                            ? currentRead.Max
                            : byte.MaxValue;
                        _featureReads[(key, code)] = new VcpRead(Ok: true, value, maximum, Error: null);
                    }
                }

                error = null;
                return true;
            }
        }

        public void ResetDDCTransport(DDCMonitor monitor)
        {
            lock (_gate)
            {
                string key = KeyFor(monitor);
                _transportResetCounts[key] = GetTransportResetCountUnderLock(key) + 1;
                if (!_transportResetsUntilRecovery.TryGetValue(key, out int remaining)) return;

                remaining--;
                if (remaining > 0)
                {
                    _transportResetsUntilRecovery[key] = remaining;
                    return;
                }

                _transportResetsUntilRecovery.Remove(key);
                if (_readsAfterTransportRecovery.Remove(key, out VcpRead recoveredRead))
                    _reads[key] = recoveredRead;
            }
        }

        public void RetireDDCTransport(DDCMonitor monitor)
        {
        }

        public bool RefreshHandle(DDCMonitor monitor)
        {
            lock (_gate)
            {
                _refreshHandleCalls++;
                DDCMonitor? live = _monitors.FirstOrDefault(m =>
                    (!string.IsNullOrEmpty(monitor.DeviceID)
                     && string.Equals(m.DeviceID, monitor.DeviceID, StringComparison.Ordinal))
                    || (!string.IsNullOrEmpty(monitor.EDIDSerial)
                        && string.Equals(m.EDIDSerial, monitor.EDIDSerial, StringComparison.Ordinal))
                    || string.Equals(m.Name, monitor.Name, StringComparison.Ordinal));

                if (live == null) return false;

                CopyInto(live, monitor);
                if (ResetBrightnessCodeOnRefresh)
                    monitor.BrightnessCode = VCPConstants.Brightness;
                return true;
            }
        }

        private static string KeyFor(DDCMonitor monitor)
        {
            if (!string.IsNullOrEmpty(monitor.DeviceID)) return monitor.DeviceID;
            if (!string.IsNullOrEmpty(monitor.EDIDSerial)) return monitor.EDIDSerial;
            return monitor.Name;
        }

        private int GetTransportResetCountUnderLock(string key) =>
            _transportResetCounts.GetValueOrDefault(key, defaultValue: 0);

        private static DDCMonitor Clone(DDCMonitor source)
        {
            DDCMonitor clone = new();
            CopyInto(source, clone);
            return clone;
        }

        private static void CopyInto(DDCMonitor source, DDCMonitor target)
        {
            target.Handle = source.Handle;
            target.HDC = source.HDC;
            target.Name = source.Name;
            target.DeviceID = source.DeviceID;
            target.DisplayInstancePath = source.DisplayInstancePath;
            target.DisplayNumber = source.DisplayNumber;
            target.EDIDSerial = source.EDIDSerial;
            target.FriendlyName = source.FriendlyName;
            target.EDIDManufacturerID = source.EDIDManufacturerID;
            target.EDIDProductCode = source.EDIDProductCode;
            target.X = source.X;
            target.Y = source.Y;
            target.BrightnessCode = source.BrightnessCode;
            target.ProfileModelName = source.ProfileModelName;
            target.PowerOffCommands = source.PowerOffCommands;
            target.ProfileQuirks = source.ProfileQuirks;
            target.BrightnessControlKind = source.BrightnessControlKind;
            target.WindowsBrightnessInstanceName = source.WindowsBrightnessInstanceName;
            target.WindowsBrightnessMethodPath = source.WindowsBrightnessMethodPath;
        }

        private readonly record struct VcpRead(bool Ok, uint Current, uint Max, string? Error);
    }
}
