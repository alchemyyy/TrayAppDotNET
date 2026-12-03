using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using BrightnessTrayAppDotNET.Interop.Gamma;

namespace BrightnessTrayAppDotNET.Services;

/// <summary>
/// Owns subdark: brightness below 0, shown by dimming a display's gamma ramp after DDC/CI is already at 0.
/// <list type="bullet">
/// <item>The mode (<see cref="AppSettings.SubdarkEnabled"/>) gates dimming. Turning it off suspends every depth but
/// keeps the negative slider values, so turning it back on restores them.</item>
/// <item>A row's depth is its effective value below 0: the curve target while the curve drives the row, the slider
/// otherwise. A curve preview shows a curve's depth even while the mode is off; it never changes the mode.</item>
/// <item>Each row's <see cref="MonitorInfo.SubdarkCapacity"/>, <see cref="MonitorInfo.SubdarkAvailability"/> and
/// <see cref="MonitorInfo.SubdarkAcceptedDepth"/> are projected from its display output: HDR or automatic color
/// management, or a driver that refuses ramps, leaves it no subdark.</item>
/// <item>The brightness curve switches the mode when its All displays value crosses 0, edge-triggered against
/// <see cref="AppSettings.SubdarkCurveSide"/> (<see cref="ApplyCurveSide"/>), so a manual flip holds until the next
/// crossing.</item>
/// </list>
/// UI thread only.
/// </summary>
public sealed class SubdarkService : IDisposable
{
    private readonly AppSettings _settings;
    private readonly MonitorService _monitorService;
    private readonly ObservableCollection<MonitorInfo> _monitors;
    private readonly List<MonitorInfo> _subscribed = [];
    private readonly Dictionary<string, int> _depths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _lastPushedDepths = new(StringComparer.OrdinalIgnoreCase);
    private bool _curvePreviewActive;
    private bool _pushQueued;
    private bool _availabilityQueued;
    private bool _disposed;

    public SubdarkService(AppSettings settings, MonitorService monitorService)
    {
        _settings = settings;
        _monitorService = monitorService;
        _monitors = monitorService.Monitors;
        _monitors.CollectionChanged += OnMonitorsChanged;
        _monitorService.MonitorsRefreshed += OnMonitorsRefreshed;
        _settings.Changed += OnSettingsChanged;
        GammaRampWriter.StatusChanged += OnWriterStatusChanged;
        Resubscribe();
        RefreshAvailability();
        Push();
    }

    /// <summary>Raised after the mode or any row's subdark capacity changes.</summary>
    public event Action? StateChanged;

    public bool IsEnabled => _settings.SubdarkEnabled;

    public int MaxDepth => _settings.SubdarkMaxDepth;

    /// <summary>
    /// True while the curve preview sweeps or shows another date: curve rows then show their depth even with the
    /// mode off. Set by <see cref="EnvironmentalCurveService"/> around its preview suspension.
    /// </summary>
    public bool CurvePreviewActive
    {
        get => _curvePreviewActive;
        set
        {
            if (_curvePreviewActive == value) return;
            _curvePreviewActive = value;
            QueuePush();
        }
    }

    public void SetEnabled(bool enabled, string source)
    {
        if (_disposed || _settings.SubdarkEnabled == enabled) return;

        _settings.SubdarkEnabled = enabled;
        _settings.Save();
        TADNLog.Log($"Subdark: {(enabled ? "on" : "off")} ({source})");
        Push();
        StateChanged?.Invoke();
    }

    public void Toggle(string source) => SetEnabled(!IsEnabled, source);

    /// <summary>Lowest value the user can move this row's slider to.</summary>
    public int ManualFloor(MonitorInfo row) => SubdarkMath.Floor(IsEnabled, row.SubdarkCapacity);

    /// <summary>The value a row shows on screen: below 0 only as deep as subdark dims it right now.</summary>
    public int VisibleValue(MonitorInfo row)
    {
        int value = row.EffectiveRoundedBrightness;
        return value >= 0 ? value : -DepthFor(row);
    }

    /// <summary>Lowest value a curve may drive this row to.</summary>
    public static int CurveFloor(MonitorInfo row, bool allowSubdark) =>
        SubdarkMath.Floor(allowSubdark, row.SubdarkCapacity);

    /// <summary>
    /// Forgets which side of 0 the curve was on, so the next evaluation with authority sets the mode to match the
    /// curve. Called when the brightness curve turns on, when the active profile starts allowing subdark, on a profile
    /// switch and on a switch between absolute and offset mode.
    /// </summary>
    public void ResetCurveSide()
    {
        if (_settings.SubdarkCurveSide == SubdarkCurveSide.Unknown) return;
        _settings.SubdarkCurveSide = SubdarkCurveSide.Unknown;
        _settings.Save();
    }

    /// <summary>
    /// Records the side of 0 the curve's All displays value is on. A change from the recorded side (or from
    /// <see cref="SubdarkCurveSide.Unknown"/>) is a crossing and sets the mode to match; the same side changes
    /// nothing, so a manual flip holds until the next crossing.
    /// </summary>
    public void ApplyCurveSide(bool below)
    {
        if (_disposed) return;

        SubdarkCurveSide recorded = _settings.SubdarkCurveSide;
        if (SubdarkMath.CrossCurveSide(ref recorded, below) is not { } enabled) return;

        _settings.SubdarkCurveSide = recorded;
        if (_settings.SubdarkEnabled == enabled)
        {
            _settings.Save();
            return;
        }

        SetEnabled(enabled, enabled ? "brightness curve went below 0" : "brightness curve came back to 0");
    }

    /// <summary>Re-reads every display's HDR state and the writer's refusals, after a display change.</summary>
    public void Refresh()
    {
        if (_disposed) return;
        RefreshAvailability();
        Push();
    }

    private void Resubscribe()
    {
        foreach (MonitorInfo monitor in _subscribed) monitor.PropertyChanged -= OnMonitorPropertyChanged;
        _subscribed.Clear();
        foreach (MonitorInfo monitor in _monitors)
        {
            monitor.PropertyChanged += OnMonitorPropertyChanged;
            _subscribed.Add(monitor);
        }
    }

    private void OnMonitorsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        Resubscribe();
        QueueAvailability();
    }

    private void OnMonitorsRefreshed()
    {
        if (_disposed) return;
        QueueAvailability();
    }

    private void OnSettingsChanged()
    {
        if (_disposed) return;
        QueueAvailability();
    }

    private void OnWriterStatusChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) QueueAvailability();
        else Dispatcher.UIThread.Post(QueueAvailability);
    }

    private void OnMonitorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MonitorInfo.EffectiveRoundedBrightness)
            or nameof(MonitorInfo.RoundedBrightness)
            or nameof(MonitorInfo.CurveTargetBrightness)
            or nameof(MonitorInfo.SliderState)
            or nameof(MonitorInfo.SubdarkCapacity))
            QueuePush();
    }

    private void QueueAvailability()
    {
        if (_disposed || _availabilityQueued) return;
        _availabilityQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _availabilityQueued = false;
            if (_disposed) return;
            RefreshAvailability();
            Push();
        });
    }

    private void QueuePush()
    {
        if (_disposed || _pushQueued) return;
        _pushQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _pushQueued = false;
            if (!_disposed) Push();
        });
    }

    private void RefreshAvailability()
    {
        List<GammaRampDisplay>? displays = GammaRampNative.EnumerateActiveDisplays();
        bool changed = false;
        foreach (MonitorInfo row in _monitors) changed |= Project(row, displays);
        if (changed) StateChanged?.Invoke();
    }

    private bool Project(MonitorInfo row, List<GammaRampDisplay>? displays)
    {
        SubdarkAvailability availability;
        int accepted = 0;
        if (row.GdiDeviceName.Length == 0 || (displays != null && !ContainsDisplay(displays, row.GdiDeviceName)))
        {
            availability = SubdarkAvailability.NoDisplayOutput;
        }
        else
        {
            GammaDisplayStatus status = GammaRampWriter.GetStatus(row.GdiDeviceName);
            // A display that took no depth at all refuses subdark even when it takes the Night Light tint
            availability = IsAdvancedColor(displays, row.GdiDeviceName) || status.State == GammaDisplayState.AdvancedColor
                ? SubdarkAvailability.AdvancedColor
                : status.State == GammaDisplayState.RefusesRamps || status.MaxAcceptedDepth == 0
                    ? SubdarkAvailability.RefusesRamps
                    : SubdarkAvailability.Available;
            accepted = status.MaxAcceptedDepth ?? 0;
        }

        int capacity = availability == SubdarkAvailability.Available ? _settings.SubdarkMaxDepth : 0;
        int acceptedDepth = capacity > 0 && accepted > 0 && accepted < capacity ? accepted : 0;
        bool changed = row.SubdarkAvailability != availability
                       || row.SubdarkCapacity != capacity
                       || row.SubdarkAcceptedDepth != acceptedDepth;
        row.SubdarkAvailability = availability;
        row.SubdarkCapacity = capacity;
        row.SubdarkAcceptedDepth = acceptedDepth;
        return changed;
    }

    private static bool ContainsDisplay(List<GammaRampDisplay> displays, string deviceName)
    {
        foreach (GammaRampDisplay display in displays)
        {
            if (string.Equals(display.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool IsAdvancedColor(List<GammaRampDisplay>? displays, string deviceName)
    {
        if (displays == null) return false;
        foreach (GammaRampDisplay display in displays)
        {
            if (string.Equals(display.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                return display.IsAdvancedColor;
        }

        return false;
    }

    /// <summary>Depth this row asks its display for now, in percent.</summary>
    private int DepthFor(MonitorInfo row)
    {
        if (row.SubdarkCapacity <= 0) return 0;

        bool curveDriven = row is { SliderState: SliderState.CurveActive, HasCurveTargetBrightness: true };
        if (!IsEnabled && !(_curvePreviewActive && curveDriven)) return 0;
        return SubdarkMath.DepthOf(row.EffectiveRoundedBrightness, row.SubdarkCapacity);
    }

    private void Push()
    {
        if (_disposed) return;

        _depths.Clear();
        foreach (MonitorInfo row in _monitors)
        {
            int depth = DepthFor(row);
            if (depth <= 0) continue;

            // Mirrored outputs share one ramp; the deepest request wins so a drag always shows
            if (!_depths.TryGetValue(row.GdiDeviceName, out int existing) || depth > existing)
                _depths[row.GdiDeviceName] = depth;
        }

        if (SameDepths(_depths, _lastPushedDepths)) return;

        _lastPushedDepths.Clear();
        foreach ((string deviceName, int depth) in _depths) _lastPushedDepths[deviceName] = depth;

        // Persisted before the first dim ramp goes out, so a crash before a clean exit still leaves the marker that
        // makes the next start, the uninstaller and the crash watcher restore the displays
        if (_depths.Count > 0 && !_settings.SubdarkRampsApplied)
        {
            _settings.SubdarkRampsApplied = true;
            _settings.Save();
        }

        GammaRampWriter.SetSubdarkDepths(_depths);
    }

    private static bool SameDepths(Dictionary<string, int> left, Dictionary<string, int> right)
    {
        if (left.Count != right.Count) return false;
        foreach ((string deviceName, int depth) in left)
        {
            if (!right.TryGetValue(deviceName, out int other) || other != depth) return false;
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _monitors.CollectionChanged -= OnMonitorsChanged;
        _monitorService.MonitorsRefreshed -= OnMonitorsRefreshed;
        _settings.Changed -= OnSettingsChanged;
        GammaRampWriter.StatusChanged -= OnWriterStatusChanged;
        foreach (MonitorInfo monitor in _subscribed) monitor.PropertyChanged -= OnMonitorPropertyChanged;
        _subscribed.Clear();
    }
}
