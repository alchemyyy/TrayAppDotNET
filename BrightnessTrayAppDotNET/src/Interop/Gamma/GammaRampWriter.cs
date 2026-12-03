using BrightnessTrayAppDotNET.Interop.NightLight;

namespace BrightnessTrayAppDotNET.Interop.Gamma;

/// <summary>What <see cref="GammaRampWriter"/> knows about one display's gamma ramp.</summary>
internal enum GammaDisplayState
{
    /// <summary>No non-identity ramp written since the last display refresh.</summary>
    Unknown,

    /// <summary>The last non-identity request put a non-identity ramp on screen.</summary>
    Usable,

    /// <summary>The source runs in advanced color (HDR); the GDI ramp has no effect there, so it is skipped.</summary>
    AdvancedColor,

    /// <summary>The display refused every non-identity ramp of the last non-identity request.</summary>
    RefusesRamps
}

/// <summary>Per-display state reported by <see cref="GammaRampWriter.GetStatus"/>.</summary>
/// <param name="State">What the writer knows about the display.</param>
/// <param name="MaxAcceptedDepth">Deepest subdark depth the display accepted after refusing a deeper one, until the
/// next display refresh or warmth activation; null while no depth was refused.</param>
internal readonly record struct GammaDisplayStatus(GammaDisplayState State, int? MaxAcceptedDepth);

/// <summary>
/// The app's GDI gamma ramp, shared by the gamma Night Light backend (warmth) and subdark (depth). Writes one
/// composed 3x256 ramp per active SDR display with <c>SetDeviceGammaRamp</c>: identity x warmth channel scale x
/// (1 - depth/100), see <see cref="GammaRampMath.BuildRamp"/>. Windows knows nothing about either: warmth on/off and
/// strength are owned by <see cref="Services.NightLightProvider"/> (persisted in <see cref="AppSettings"/>), the
/// per-display depths by <see cref="Services.SubdarkService"/>; this class only puts the composed ramp on screen and
/// keeps it there. It is active while warmth is on or any display has a depth.
///
/// Rules:
/// <list type="bullet">
/// <item>Advanced color (HDR) sources are skipped and logged; the GDI ramp has no effect there.</item>
/// <item>Every accepted write is read back. Windows refuses ramps too far from identity unless
/// <c>HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ICM\GdiIcmGammaRange</c> is 256, and its heuristics may
/// also ignore a ramp while reporting success, so a readback that differs from the request counts as a refusal.
/// A refused ramp backs off depth first and warmth only when depth 0 is refused too, see
/// <see cref="GammaRampMath.ApplyWithBackoff{TWriter}"/>. The deepest accepted depth and strongest accepted warmth
/// are cached per display until the next warmth activation or display refresh, and reported through
/// <see cref="GetStatus"/>.</item>
/// <item>A watchdog compares each display's live ramp with the one written and rewrites it when something else
/// (a game, a driver, a color-management loader) replaced it.</item>
/// <item>While warmth is on, Windows Night Light is turned off on activation, on every display refresh, and
/// whenever the watchdog sees it on; the two tints would otherwise stack on the same lookup table. Depth alone
/// leaves Windows Night Light alone: it stacks fine on a dimmed ramp. A failed turn-off is not retried until Windows
/// Night Light is seen off again, so a profile where the registry write fails is not rewritten every tick. All
/// turn-off attempts are serialized, because a turn-off is a registry toggle and two concurrent ones would switch it
/// back on.</item>
/// <item>Only displays this class wrote to are restored to the identity ramp, so a calibration ramp on a display
/// that was never tinted or dimmed stays untouched. Everything is restored when the writer goes inactive; while it
/// stays active, a display whose depth drops to 0 with warmth off is restored on its own. A written display stays
/// tracked for that restore even when it drops out of the active set or display enumeration fails.</item>
/// <item>A killed process can't restore anything, so the uninstall path, the next start, and the crash watcher call
/// <see cref="RestoreIdentityOnActiveDisplays"/> when the persisted settings say a ramp may be on screen.</item>
/// </list>
/// Warmth strength and depth changes go through a latest-wins queue drained on the thread pool, which writes only
/// displays whose composed ramp changed; warmth activation and deactivation, refresh, and shutdown run synchronously
/// on the caller.
/// </summary>
internal static class GammaRampWriter
{
    private const string GdiIcmGammaRangeHint =
        @" Windows limits gamma ramps unless HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ICM\GdiIcmGammaRange"
        + " is 256.";

    private static readonly Lock _gate = new();
    private static readonly Lock _requestGate = new();
    private static readonly Lock _statusGate = new();
    private static readonly List<DisplayRampState> _displays = [];
    private static readonly ushort[] _writeRamp = new ushort[GammaRampMath.RampLength];
    private static readonly ushort[] _readbackRamp = new ushort[GammaRampMath.RampLength];
    private static readonly WaitCallback DrainCallback = static _ => DrainQueuedRequests();
    private static readonly TimerCallback WatchdogCallback = static _ => OnWatchdogTick();

    // Written under _gate; the flags are also read without it
    private static volatile bool _active;
    private static volatile bool _warmthActive;
    private static volatile bool _shutdown;
    private static int _strength;
    private static Dictionary<string, int> _depths = new(StringComparer.OrdinalIgnoreCase);
    private static Timer? _watchdogTimer;
    private static long _lastWatchdogRestoreLogTick;

    // _displays may not match the display topology: nothing enumerated yet, or a refresh came while inactive
    private static bool _displaysStale = true;

    // Bumped on every warmth activate/deactivate so a queued strength taken before an off/on cycle can't land after it
    private static int _warmthGeneration;

    private static bool _hasPendingStrength;
    private static int _pendingStrength;
    private static int _pendingGeneration;
    private static bool _hasPendingDepths;
    private static Dictionary<string, int> _pendingDepths = new(StringComparer.OrdinalIgnoreCase);
    private static bool _drainScheduled;

    // Swapped in from _pendingDepths and out to _depths by the one running drain
    private static Dictionary<string, int> _takenDepths = new(StringComparer.OrdinalIgnoreCase);

    // _statuses is read under _statusGate; _statusScratch is built under _gate and swapped in under both
    private static Dictionary<string, GammaDisplayStatus> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, GammaDisplayStatus> _statusScratch = new(StringComparer.OrdinalIgnoreCase);
    private static int _statusDirty;

    private static readonly Lock _windowsNightLightGate = new();

    // A turn-off failed during the current Windows Night Light on-period; guarded by _windowsNightLightGate
    private static bool _windowsNightLightOffFailed;

    /// <summary>
    /// Raised, on any thread and outside the writer's locks, after any display's <see cref="GetStatus"/> changed.
    /// </summary>
    public static event Action? StatusChanged;

    /// <summary>True while a warmth tint is supposed to be on screen.</summary>
    public static bool IsWarmthActive => _warmthActive;

    /// <summary>
    /// Turns warmth on at <paramref name="strength"/> (0-100): turns Windows Night Light off when it's on,
    /// enumerates displays, clears every display's refusal cache, rewrites every SDR display, and starts the
    /// watchdog.
    /// </summary>
    public static void ActivateWarmth(int strength)
    {
        ClearPendingStrength();
        EnforceWindowsNightLightOff(force: true);

        lock (_gate)
        {
            _warmthActive = true;
            _warmthGeneration++;
            _strength = Math.Clamp(strength, min: 0, max: 100);
            RefreshAndRewriteLocked();
        }

        RaiseStatusChanged();
        TADNLog.Log($"GammaRampWriter: warmth on at strength {strength}");
    }

    /// <summary>
    /// Queues a warmth strength change. Latest value wins; the write runs on the thread pool so slider drags never
    /// wait on the driver. No-op while warmth is off.
    /// </summary>
    public static void QueueWarmth(int strength)
    {
        bool schedule;
        lock (_requestGate)
        {
            _pendingStrength = Math.Clamp(strength, min: 0, max: 100);
            _pendingGeneration = Volatile.Read(ref _warmthGeneration);
            _hasPendingStrength = true;
            schedule = ScheduleDrainLocked();
        }

        if (schedule) ThreadPool.UnsafeQueueUserWorkItem(DrainCallback, state: null);
    }

    /// <summary>
    /// Turns warmth off. Displays with a depth keep their dimmed ramp without the tint; when no depth is left, the
    /// watchdog stops and every display this class wrote gets the identity ramp back. Safe to call when already off.
    /// </summary>
    public static void DeactivateWarmth()
    {
        ClearPendingStrength();
        bool wasActive;
        lock (_gate)
        {
            wasActive = _warmthActive;
            _warmthActive = false;
            _warmthGeneration++;
            ReconcileLocked();
        }

        RaiseStatusChanged();
        if (wasActive) TADNLog.Log("GammaRampWriter: warmth off");
    }

    /// <summary>
    /// Replaces the subdark depths: percent (clamped to 0-<see cref="GammaRampMath.MaxDepth"/>) by GDI device name
    /// (<c>\\.\DISPLAYn</c>, case-insensitive). A missing display has depth 0; names that are not active displays are
    /// ignored. The map is copied. Latest call wins; the writes run on the thread pool so slider drags never wait on
    /// the driver. Ignored after <see cref="Shutdown"/>.
    /// </summary>
    public static void SetSubdarkDepths(IReadOnlyDictionary<string, int> depthsByDeviceName)
    {
        if (_shutdown) return;

        bool schedule;
        lock (_requestGate)
        {
            _pendingDepths.Clear();
            foreach ((string deviceName, int depth) in depthsByDeviceName)
            {
                int clamped = Math.Clamp(depth, min: 0, max: GammaRampMath.MaxDepth);
                if (clamped == 0 || string.IsNullOrEmpty(deviceName)) continue;
                if (_pendingDepths.TryGetValue(deviceName, out int existing) && existing >= clamped) continue;
                _pendingDepths[deviceName] = clamped;
            }

            _hasPendingDepths = true;
            schedule = ScheduleDrainLocked();
        }

        if (schedule) ThreadPool.UnsafeQueueUserWorkItem(DrainCallback, state: null);
    }

    /// <summary>
    /// What the writer knows about <paramref name="deviceName"/>'s ramp. Thread-safe; never waits on a ramp write.
    /// </summary>
    public static GammaDisplayStatus GetStatus(string deviceName)
    {
        lock (_statusGate)
            return _statuses.TryGetValue(deviceName, out GammaDisplayStatus status) ? status : default;
    }

    /// <summary>
    /// Display topology changed (also covers resume and session unlock, any of which can reset the ramp or add a
    /// display). While active: re-enumerates displays, clears the refusal caches, and rewrites the current
    /// composition. While inactive: only forgets the refusal caches and statuses; displays are enumerated again on
    /// the next activation.
    /// </summary>
    public static void Refresh()
    {
        if (_warmthActive) EnforceWindowsNightLightOff(force: true);

        lock (_gate)
        {
            if (_active)
            {
                RefreshAndRewriteLocked();
            }
            else
            {
                _displaysStale = true;
                foreach (DisplayRampState display in _displays) display.ResetRefusalCache();
                PublishStatusesLocked();
            }
        }

        RaiseStatusChanged();
    }

    /// <summary>
    /// Takes warmth and every depth off screen for good: drops queued requests, stops and releases the watchdog,
    /// restores the identity ramp on every display this class wrote, and ignores later depth requests. Used on app
    /// exit; safe to call more than once.
    /// </summary>
    public static void Shutdown()
    {
        _shutdown = true;
        lock (_requestGate)
        {
            _hasPendingStrength = false;
            _hasPendingDepths = false;
        }

        Timer? timer;
        bool wasActive;
        lock (_gate)
        {
            wasActive = _active;
            _active = false;
            _warmthActive = false;
            _warmthGeneration++;
            _depths.Clear();
            timer = _watchdogTimer;
            _watchdogTimer = null;
            timer?.Change(Timeout.Infinite, Timeout.Infinite);
            RestoreIdentityLocked();
        }

        timer?.Dispose();
        if (wasActive) TADNLog.Log("GammaRampWriter: shut down, identity ramps restored");
    }

    /// <summary>
    /// Restores the identity ramp on every active SDR display, whoever tinted or dimmed it. Used by the uninstall
    /// path (which runs in its own process after the installer killed every instance), the next start, and the crash
    /// watcher, none of which could restore a dead instance's ramps. Callers decide from the persisted settings that
    /// a ramp may be on screen, see <see cref="ShouldRestoreAfterForcedStop"/>, so displays of users who never used
    /// the gamma tint or subdark keep their calibration ramps.
    /// </summary>
    public static void RestoreIdentityOnActiveDisplays()
    {
        List<GammaRampDisplay>? displays = GammaRampNative.EnumerateActiveDisplays();
        if (displays == null)
        {
            TADNLog.Log("GammaRampWriter: identity restore skipped, display enumeration failed");
            return;
        }

        lock (_gate)
        {
            foreach (GammaRampDisplay display in displays)
            {
                if (display.IsAdvancedColor) continue;
                WriteIdentityLocked(new DisplayRampState(display.DeviceName) { HasWritten = true });
            }
        }

        TADNLog.Log($"GammaRampWriter: restored identity ramps on {displays.Count} display(s)");
    }

    /// <summary>
    /// True when persisted settings say a ramp was on: the gamma tint, or a subdark ramp (its marker), so a killed
    /// instance may have left it on screen.
    /// </summary>
    internal static bool ShouldRestoreAfterForcedStop(
        NightLightFallbackMode mode,
        bool gammaRampEnabled,
        bool subdarkRampsApplied) =>
        (mode == NightLightFallbackMode.GammaRamp && gammaRampEnabled) || subdarkRampsApplied;

    /// <summary>
    /// Whether to try turning Windows Night Light off: it's on, and either the caller forces it (activation,
    /// display refresh) or no turn-off has failed during the current on-period.
    /// </summary>
    internal static bool ShouldTurnOffWindowsNightLight(bool windowsNightLightOn, bool offFailed, bool force) =>
        windowsNightLightOn && (force || !offFailed);

    /// <summary>
    /// Next value of the failure latch. Only a failed attempt latches; a successful one leaves the next check free
    /// to act if Windows Night Light comes straight back on. Seeing it off clears the latch.
    /// </summary>
    internal static bool NextWindowsNightLightOffFailed(
        bool windowsNightLightOn,
        bool attempted,
        bool turnedOff,
        bool offFailed) =>
        windowsNightLightOn && (attempted ? !turnedOff : offFailed);

    /// <summary>
    /// Folds a display enumeration into the tracked states. A failed (null) or empty enumeration changes nothing,
    /// so written displays are never forgotten. Enumerated displays are marked present with their refusal cache
    /// reset; a written display missing from the set stays tracked as absent so deactivation still restores it.
    /// Returns false when the enumeration was not usable.
    /// </summary>
    internal static bool MergeDisplays(List<DisplayRampState> displays, IReadOnlyList<GammaRampDisplay>? enumerated)
    {
        if (enumerated is not { Count: > 0 }) return false;

        List<DisplayRampState> previous = [.. displays];
        displays.Clear();

        foreach (GammaRampDisplay display in enumerated)
        {
            DisplayRampState state =
                FindState(previous, display.DeviceName) ?? new DisplayRampState(display.DeviceName);
            state.IsPresent = true;
            state.IsAdvancedColor = display.IsAdvancedColor;
            state.ResetRefusalCache();
            displays.Add(state);
        }

        foreach (DisplayRampState state in previous)
        {
            if (!state.HasWritten || FindState(displays, state.DeviceName) != null) continue;

            state.IsPresent = false;
            state.HasExpectedRamp = false;
            state.HasTarget = false;
            displays.Add(state);
        }

        return true;
    }

    private static DisplayRampState? FindState(List<DisplayRampState> states, string deviceName)
    {
        foreach (DisplayRampState state in states)
        {
            if (string.Equals(state.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                return state;
        }

        return null;
    }

    private static bool ScheduleDrainLocked()
    {
        bool schedule = !_drainScheduled;
        _drainScheduled = true;
        return schedule;
    }

    private static void ClearPendingStrength()
    {
        lock (_requestGate)
            _hasPendingStrength = false;
    }

    private static void DrainQueuedRequests()
    {
        while (true)
        {
            bool hasStrength;
            int strength;
            int generation;
            bool hasDepths;
            lock (_requestGate)
            {
                if (!_hasPendingStrength && !_hasPendingDepths)
                {
                    _drainScheduled = false;
                    return;
                }

                hasStrength = _hasPendingStrength;
                strength = _pendingStrength;
                generation = _pendingGeneration;
                _hasPendingStrength = false;
                hasDepths = _hasPendingDepths;
                _hasPendingDepths = false;
                if (hasDepths) (_pendingDepths, _takenDepths) = (_takenDepths, _pendingDepths);
            }

            try
            {
                lock (_gate)
                {
                    bool changed = false;
                    if (hasStrength && _warmthActive && generation == _warmthGeneration)
                    {
                        _strength = strength;
                        changed = true;
                    }

                    if (hasDepths && !_shutdown)
                    {
                        (_depths, _takenDepths) = (_takenDepths, _depths);
                        changed = true;
                    }

                    if (changed) ReconcileLocked();
                }

                RaiseStatusChanged();
            }
            catch (Exception ex)
            {
                TADNLog.Log($"GammaRampWriter.DrainQueuedRequests: {ex}");
            }
        }
    }

    private static void OnWatchdogTick()
    {
        try
        {
            if (!_active) return;

            if (_warmthActive) EnforceWindowsNightLightOff(force: false);

            int restored = 0;
            string? lastRestoredDevice = null;
            lock (_gate)
            {
                if (!_active) return;

                foreach (DisplayRampState display in _displays)
                {
                    if (!display.IsPresent || display.IsAdvancedColor) continue;
                    if (!display.HasExpectedRamp || !display.HasTarget) continue;
                    if (!HasDriftedFromExpected(display)) continue;

                    WriteDisplayLocked(display, display.TargetStrength, display.TargetDepth);
                    restored++;
                    lastRestoredDevice = display.DeviceName;
                }

                PublishStatusesLocked();
            }

            RaiseStatusChanged();

            long now = Environment.TickCount64;
            if (restored > 0
                && now - _lastWatchdogRestoreLogTick >= TimeConstants.NightLightGammaRampWatchdogLogIntervalMs)
            {
                _lastWatchdogRestoreLogTick = now;
                TADNLog.Log(
                    $"GammaRampWriter: watchdog rewrote {restored} display ramp(s) reset by other software"
                    + $" (last: {lastRestoredDevice})");
            }
        }
        catch (Exception ex)
        {
            TADNLog.Log($"GammaRampWriter.OnWatchdogTick: {ex}");
        }
    }

    // True when the display's live ramp no longer matches what was written. An unreadable ramp counts as unchanged.
    private static bool HasDriftedFromExpected(DisplayRampState display)
    {
        IntPtr hdc = GammaRampNative.OpenDisplayDC(display.DeviceName);
        if (hdc == IntPtr.Zero) return false;

        try
        {
            if (!GammaRampNative.GetDeviceGammaRamp(hdc, _readbackRamp)) return false;
            return !GammaRampMath.ReadbackMatches(display.ExpectedRamp, _readbackRamp);
        }
        finally
        {
            GammaRampNative.CloseDisplayDC(hdc);
        }
    }

    private static void EnforceWindowsNightLightOff(bool force)
    {
        try
        {
            // SetEnabled(false) is a toggle when it sees Night Light on; the UI-thread refresh and the watchdog
            // must not both toggle, or the second flip turns Windows Night Light back on
            lock (_windowsNightLightGate)
            {
                bool windowsOn = NightLightRegistry.IsEnabled();
                bool attempt = ShouldTurnOffWindowsNightLight(windowsOn, _windowsNightLightOffFailed, force);
                bool turnedOff = false;
                if (attempt)
                {
                    NightLightRegistry.CancelPendingResend();
                    NightLightSettingsHandler.CancelPendingResend();
                    turnedOff = NightLightRegistry.SetEnabled(false);
                    TADNLog.Log(turnedOff
                        ? "GammaRampWriter: turned Windows Night Light off to avoid a double tint"
                        : "GammaRampWriter: Windows Night Light is on and could not be turned off;"
                          + " tints will stack");
                }

                _windowsNightLightOffFailed =
                    NextWindowsNightLightOffFailed(windowsOn, attempt, turnedOff, _windowsNightLightOffFailed);
            }
        }
        catch (Exception ex)
        {
            TADNLog.Log($"GammaRampWriter.EnforceWindowsNightLightOff: {ex.Message}");
        }
    }

    private static void ArmWatchdogLocked()
    {
        _watchdogTimer ??= new Timer(WatchdogCallback, state: null, Timeout.Infinite, Timeout.Infinite);
        _watchdogTimer.Change(
            TimeConstants.NightLightGammaRampWatchdogIntervalMs,
            TimeConstants.NightLightGammaRampWatchdogIntervalMs);
    }

    // Re-enumerates (clearing the refusal caches) and writes every display again, even when its target is unchanged
    private static void RefreshAndRewriteLocked()
    {
        RefreshDisplaysLocked();
        foreach (DisplayRampState display in _displays) display.HasTarget = false;
        ReconcileLocked();
    }

    // Brings the screen in line with the requested warmth and depths: activates or deactivates the writer, and
    // writes every display whose composed target changed.
    private static void ReconcileLocked()
    {
        if (!_active && _displaysStale && _depths.Count > 0) RefreshDisplaysLocked();

        if (_warmthActive || HasDepthOnDisplayLocked())
        {
            if (!_active)
            {
                _active = true;
                ArmWatchdogLocked();
                TADNLog.Log("GammaRampWriter: active");
            }

            ApplyLocked();
        }
        else if (_active)
        {
            _active = false;
            _watchdogTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            RestoreIdentityLocked();
            TADNLog.Log("GammaRampWriter: inactive, identity ramps restored");
        }

        PublishStatusesLocked();
    }

    private static bool HasDepthOnDisplayLocked()
    {
        if (_depths.Count == 0) return false;

        foreach (DisplayRampState display in _displays)
        {
            if (display.IsPresent && !display.IsAdvancedColor && DepthOfLocked(display) > 0) return true;
        }

        return false;
    }

    private static int DepthOfLocked(DisplayRampState display) =>
        _depths.TryGetValue(display.DeviceName, out int depth) ? depth : 0;

    private static void RefreshDisplaysLocked()
    {
        List<GammaRampDisplay>? enumerated = GammaRampNative.EnumerateActiveDisplays();
        if (!MergeDisplays(_displays, enumerated))
        {
            TADNLog.Log(
                $"GammaRampWriter: display enumeration {(enumerated == null ? "failed" : "found no displays")};"
                + $" keeping {_displays.Count} known display(s)");
            return;
        }

        _displaysStale = false;
        foreach (DisplayRampState state in _displays)
        {
            if (!state.IsPresent || !state.IsAdvancedColor) continue;

            TADNLog.Log($"GammaRampWriter: skipping {state.DeviceName}, it runs in HDR (advanced color)");
            // Put identity back on a display that went HDR while written, so no ramp waits for its return to SDR
            if (state.HasWritten) WriteIdentityLocked(state);
        }
    }

    private static void ApplyLocked()
    {
        int strength = _warmthActive ? _strength : 0;
        foreach (DisplayRampState display in _displays)
        {
            if (!display.IsPresent || display.IsAdvancedColor) continue;

            int depth = DepthOfLocked(display);
            if (display.HasTarget && display.TargetStrength == strength && display.TargetDepth == depth) continue;

            display.HasTarget = true;
            display.TargetStrength = strength;
            display.TargetDepth = depth;

            if (!_warmthActive && depth == 0)
            {
                if (display.HasWritten) WriteIdentityLocked(display);
                continue;
            }

            WriteDisplayLocked(display, strength, depth);
        }
    }

    private static void WriteDisplayLocked(DisplayRampState display, int strength, int depth)
    {
        IntPtr hdc = GammaRampNative.OpenDisplayDC(display.DeviceName);
        if (hdc == IntPtr.Zero)
        {
            TADNLog.Log($"GammaRampWriter: CreateDC failed for {display.DeviceName}");
            return;
        }

        try
        {
            int requestedStrength = Math.Min(strength, display.MaxAcceptedStrength);
            int requestedDepth = Math.Min(depth, display.MaxAcceptedDepth);
            VerifiedRampWriter<DisplayDevice> writer =
                new(new DisplayDevice(hdc), _writeRamp, _readbackRamp, display.ExpectedRamp);
            GammaRampWriteResult result = GammaRampMath.ApplyWithBackoff(
                strength,
                display.MaxAcceptedStrength,
                depth,
                display.MaxAcceptedDepth,
                ref writer);
            display.HasWritten = true;

            if (!result.Succeeded)
            {
                display.HasExpectedRamp = false;
                display.Status = GammaDisplayState.RefusesRamps;
                if (!display.LoggedRefusal)
                {
                    display.LoggedRefusal = true;
                    TADNLog.Log(
                        $"GammaRampWriter: {display.DeviceName} refused every ramp, including identity"
                        + $" ({result.Attempts} attempts)");
                }

                return;
            }

            if (result.AppliedDepth < requestedDepth)
            {
                display.MaxAcceptedDepth = result.AppliedDepth;
                TADNLog.Log(
                    $"GammaRampWriter: {display.DeviceName} refused depth {requestedDepth} at strength "
                    + $"{requestedStrength}; deepest accepted is {result.AppliedDepth} ({result.Attempts} attempts)."
                    + GdiIcmGammaRangeHint);
            }

            if (result.AppliedStrength < requestedStrength)
            {
                display.MaxAcceptedStrength = result.AppliedStrength;
                TADNLog.Log(
                    $"GammaRampWriter: {display.DeviceName} refused strength {requestedStrength}; strongest accepted"
                    + $" is {result.AppliedStrength} ({result.Attempts} attempts)." + GdiIcmGammaRangeHint);
            }

            display.HasExpectedRamp = writer.HasExpectedRamp;
            if (result.AppliedStrength > 0 || result.AppliedDepth > 0)
                display.Status = GammaDisplayState.Usable;
            else if (requestedStrength > 0 || requestedDepth > 0)
                display.Status = GammaDisplayState.RefusesRamps;
        }
        finally
        {
            GammaRampNative.CloseDisplayDC(hdc);
        }
    }

    private static void RestoreIdentityLocked()
    {
        foreach (DisplayRampState display in _displays)
        {
            display.HasTarget = false;
            if (display.HasWritten) WriteIdentityLocked(display);
        }
    }

    private static void WriteIdentityLocked(DisplayRampState display)
    {
        display.HasExpectedRamp = false;
        IntPtr hdc = GammaRampNative.OpenDisplayDC(display.DeviceName);
        if (hdc == IntPtr.Zero)
        {
            TADNLog.Log($"GammaRampWriter: CreateDC failed restoring {display.DeviceName}");
            return;
        }

        try
        {
            GammaRampMath.BuildRamp(strength: 0, depth: 0, _writeRamp);
            if (GammaRampNative.SetDeviceGammaRamp(hdc, _writeRamp))
                display.HasWritten = false;
            else
                TADNLog.Log($"GammaRampWriter: {display.DeviceName} refused the identity ramp");
        }
        finally
        {
            GammaRampNative.CloseDisplayDC(hdc);
        }
    }

    // Copies every present display's status for GetStatus; nothing is known while the display list is stale.
    // Marks StatusChanged due only when the published set actually changed.
    private static void PublishStatusesLocked()
    {
        _statusScratch.Clear();
        if (!_displaysStale)
        {
            foreach (DisplayRampState display in _displays)
            {
                if (!display.IsPresent) continue;

                GammaDisplayStatus status = display.CurrentStatus;
                if (status != default) _statusScratch[display.DeviceName] = status;
            }
        }

        lock (_statusGate)
        {
            if (SameStatuses(_statusScratch, _statuses)) return;
            (_statuses, _statusScratch) = (_statusScratch, _statuses);
        }

        Volatile.Write(ref _statusDirty, 1);
    }

    private static bool SameStatuses(
        Dictionary<string, GammaDisplayStatus> left,
        Dictionary<string, GammaDisplayStatus> right)
    {
        if (left.Count != right.Count) return false;
        foreach ((string deviceName, GammaDisplayStatus status) in left)
        {
            if (!right.TryGetValue(deviceName, out GammaDisplayStatus other) || other != status) return false;
        }

        return true;
    }

    private static void RaiseStatusChanged()
    {
        if (Interlocked.Exchange(ref _statusDirty, 0) != 0) StatusChanged?.Invoke();
    }

    private readonly struct DisplayDevice(IntPtr hdc) : IGammaRampDevice
    {
        public bool SetRamp(ushort[] ramp) => GammaRampNative.SetDeviceGammaRamp(hdc, ramp);
        public bool TryGetRamp(ushort[] ramp) => GammaRampNative.GetDeviceGammaRamp(hdc, ramp);
    }

    internal sealed class DisplayRampState(string deviceName)
    {
        public string DeviceName { get; } = deviceName;
        public ushort[] ExpectedRamp { get; } = new ushort[GammaRampMath.RampLength];
        public bool IsAdvancedColor { get; set; }

        // Strongest strength and deepest depth this display accepted since the last refresh; the full range until a
        // refusal says otherwise
        public int MaxAcceptedStrength { get; set; } = 100;
        public int MaxAcceptedDepth { get; set; } = GammaRampMath.MaxDepth;

        public GammaDisplayState Status { get; set; }

        // Warmth and depth last requested for this display; false makes the next apply write it whatever the target
        public bool HasTarget { get; set; }
        public int TargetStrength { get; set; }
        public int TargetDepth { get; set; }

        // This class changed the display's ramp and hasn't put identity back yet
        public bool HasWritten { get; set; }
        public bool HasExpectedRamp { get; set; }
        public bool LoggedRefusal { get; set; }

        // In the latest usable enumeration. A written display that left it is kept, absent, for identity restore.
        public bool IsPresent { get; set; } = true;

        public GammaDisplayStatus CurrentStatus =>
            new(
                Status,
                Status != GammaDisplayState.AdvancedColor && MaxAcceptedDepth < GammaRampMath.MaxDepth
                    ? (int?)MaxAcceptedDepth
                    : null);

        // Forgets what refusals taught and forces the next apply to write
        public void ResetRefusalCache()
        {
            MaxAcceptedStrength = 100;
            MaxAcceptedDepth = GammaRampMath.MaxDepth;
            LoggedRefusal = false;
            HasTarget = false;
            Status = IsAdvancedColor ? GammaDisplayState.AdvancedColor : GammaDisplayState.Unknown;
        }
    }
}
