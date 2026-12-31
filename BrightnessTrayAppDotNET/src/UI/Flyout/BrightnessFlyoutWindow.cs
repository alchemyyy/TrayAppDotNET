#if DEBUG
using GlyphCatalogHotReload = TrayAppDotNETCommon.Visuals.GlyphCatalogHotReload;
#endif
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BrightnessTrayAppDotNET.Interop.NightLight;
using TrayAppDotNETCommon.Localization;
using TrayAppDotNETCommon.Services;
using TrayAppDotNETCommon.UI;
using TrayAppDotNETCommon.UI.ControlMapping;
using TrayAppDotNETCommon.UI.Controls;
using TrayAppDotNETCommon.UI.Controls.Curves;
using TrayAppDotNETCommon.UI.Models;
using TrayAppDotNETCommon.UI.WarmWindows;
using TrayAppDotNETCommon.Utils;
using BrightnessAppTheme = BrightnessTrayAppDotNET.Visuals.AppTheme;
using Glyph = TrayAppDotNETCommon.Visuals.Glyph;
using GlyphApplicator = TrayAppDotNETCommon.Visuals.GlyphApplicator;

namespace BrightnessTrayAppDotNET.UI.Flyout;

public sealed partial class BrightnessFlyoutWindow : FlyoutWindowCommon, INotifyPropertyChanged,
    ITrayAppDotNETWarmResourceOwner
{
    private static readonly FontFamily FlyoutFont = new("Segoe UI");

    // Digit N selects profile N; index 0 is the 1 key
    private static readonly ControlMapNodeID[] ProfileNumberCommands =
    [
        ControlMap.Flyout.SelectProfile1,
        ControlMap.Flyout.SelectProfile2,
        ControlMap.Flyout.SelectProfile3,
        ControlMap.Flyout.SelectProfile4,
        ControlMap.Flyout.SelectProfile5,
        ControlMap.Flyout.SelectProfile6,
        ControlMap.Flyout.SelectProfile7,
        ControlMap.Flyout.SelectProfile8,
        ControlMap.Flyout.SelectProfile9
    ];

    private static readonly FlyoutRowNodes MonitorRowNodes = new(
        ControlMap.Flyout.Displays.Monitor.ID,
        ControlMap.Flyout.Displays.Monitor.Enabled,
        ControlMap.Flyout.Displays.Monitor.StopwatchMinutes,
        ControlMap.Flyout.Displays.Monitor.Stopwatch,
        ControlMap.Flyout.Displays.Monitor.CurveMode,
        ControlMap.Flyout.Displays.Monitor.Brightness);

    private static readonly FlyoutRowNodes MasterRowNodes = new(
        Row: null,
        ControlMap.Flyout.Displays.Master.Sync,
        ControlMap.Flyout.Displays.Master.StopwatchMinutes,
        ControlMap.Flyout.Displays.Master.Stopwatch,
        ControlMap.Flyout.Displays.Master.CurveMode,
        ControlMap.Flyout.Displays.Master.Brightness);

    private static readonly FlyoutRowNodes NightLightRowNodes = new(
        Row: null,
        ControlMap.Flyout.Displays.NightLight.Enabled,
        ControlMap.Flyout.Displays.NightLight.StopwatchMinutes,
        ControlMap.Flyout.Displays.NightLight.Stopwatch,
        ControlMap.Flyout.Displays.NightLight.CurveMode,
        ControlMap.Flyout.Displays.NightLight.Strength);

    private readonly BrightnessFlyoutSession _session;
    private readonly UIResourceScope _externalResources = new(nameof(BrightnessFlyoutWindow) + ".External");
    private readonly HashSet<MonitorInfo> _subscribedMonitors = [];
    private readonly HashSet<MonitorInfo> _deferredManualCurveOverrideResync = [];
    private readonly AnimationGenerationTracker _previewSweepFrames = new();

    private Dictionary<MonitorInfo, ProfilePreviewRowVisuals> _profilePreviewRows = [];
    private FlyoutVisualState? _visualState;

    private FlyoutUndockButtonController? _undockButtonController;
    private ScrollViewer? _scrollViewer;
    private TrayAppDotNETConfirmOverlay? _confirmOverlay;
    private FlyoutAxamlProperties? _layout;
    private DispatcherTimer? _previewSweepTimer;
    private Stopwatch? _previewSweepStopwatch;
    private DispatcherTimer? _curveStopwatchTimer;
    private bool _suppressPropagation;
    private bool _masterSliderGesturePrepared;
    private bool _suspendMasterCurveModeSync;
    private bool _hasUnsavedChanges;
    private bool _isUpdateButtonVisible;
    private EnvironmentalCurve? _previewSweepCurveOverride;
    private EnvironmentalCurve? _previewSweepDisabledPeriodOverride;
    private EnvironmentalCurve? _previewDateCurveOverride;
    private EnvironmentalCurve? _previewDateDisabledPeriodOverride;
    private bool _previewDateHardwareActive;
    private bool _previewDateSuspendedCurveService;
    private bool _previewSweepSuspendedCurveService;
    private double _previewSweepStartFraction;
    private int _previewedProfileIndex = -1;

    private ProfileManager _profileManager => _session.ProfileManager;
    private BrightnessAppTheme _theme => _session.Theme;
    private AppSettings? _settings => _session.Settings;
    private MonitorService _monitorService => _session.MonitorService;
    private EnvironmentalCurveService _curveService => _session.CurveService;

    private bool IsWindowAlive => !IsWindowClosed && !WindowResources.CancellationToken.IsCancellationRequested;

    private bool _isBrightnessCurveEnabled
    {
        get => _session.IsBrightnessCurveEnabled;
        set => _session.IsBrightnessCurveEnabled = value;
    }

    private bool _isNightLightCurveEnabled
    {
        get => _session.IsNightLightCurveEnabled;
        set => _session.IsNightLightCurveEnabled = value;
    }

    private bool _isInCurveDisabledPeriod
    {
        get => _session.IsInDisabledPeriod;
        set => _session.IsInDisabledPeriod = value;
    }

    private bool _isNightLightActive
    {
        get => _session.IsNightLightActive;
        set => _session.IsNightLightActive = value;
    }

    private bool _awaitingInitialAsyncMonitorEnrollment
    {
        get => _session.AwaitingInitialAsyncMonitorEnrollment;
        set => _session.AwaitingInitialAsyncMonitorEnrollment = value;
    }

    // The App owns the shared ProfileManager and its tray wiring; the flyout never creates a second one
    public BrightnessFlyoutWindow()
        : this(
            AppServices.ProfileManager ?? throw new InvalidOperationException("ProfileManager is required."),
            AppServices.Theme ?? BrightnessAppTheme.Default,
            AppServices.MonitorService ?? throw new InvalidOperationException("MonitorService is required."))
    {
    }

    internal BrightnessFlyoutWindow(ProfileManager profileManager, BrightnessAppTheme theme,
        MonitorService monitorService)
        : base(ControlMap.Flyout.Close)
    {
        WindowResources.Own(_externalResources);
        _externalResources.Add(UnsubscribeAllMonitors);
        _session = new BrightnessFlyoutSession(
            profileManager,
            theme,
            monitorService,
            AppServices.Settings,
            L(nameof(AppStrings.Flyout_MasterRowName)),
            L(nameof(AppStrings.Flyout_NightLightRowName)),
            inDisabled => IsInCurveDisabledPeriod = inDisabled,
            AutoEngageBrightnessCurveManualOverride);

        try
        {
            InitializeComponent();

#if DEBUG
            GlyphCatalogHotReload.ResourcesReloaded += OnGlyphCatalogResourcesReloaded;
            _externalResources.Add(() =>
                GlyphCatalogHotReload.ResourcesReloaded -= OnGlyphCatalogResourcesReloaded);
#endif

            _profileManager.EnsureProfileCount(Math.Max(val1: 1, _theme.ProfileButtons.ButtonCount));
            RestoreInitialProfileState();
            RestorePersistedCurveReleaseStates();
            if (Monitors.Count > 0)
                RebaseInitialMonitorEnrollment();
            else
                CaptureOffsetsFromMaster();

            MasterMonitor.PropertyChanged += OnMonitorPropertyChanged;
            _externalResources.Add(() => MasterMonitor.PropertyChanged -= OnMonitorPropertyChanged);
            foreach (MonitorInfo monitor in Monitors)
                SubscribeMonitor(monitor);
            NightLightMonitor.PropertyChanged += OnNightLightPropertyChanged;
            _externalResources.Add(() => NightLightMonitor.PropertyChanged -= OnNightLightPropertyChanged);
            Monitors.CollectionChanged += OnMonitorsCollectionChanged;
            _externalResources.Add(() => Monitors.CollectionChanged -= OnMonitorsCollectionChanged);
            _monitorService.MonitorsRefreshed += OnInitialMonitorEnrollmentRefreshed;
            _externalResources.Add(() => _monitorService.MonitorsRefreshed -= OnInitialMonitorEnrollmentRefreshed);
            _profileManager.SelectedProfileChanged += OnSelectedProfileChanged;
            _externalResources.Add(() => _profileManager.SelectedProfileChanged -= OnSelectedProfileChanged);
            _profileManager.UnsavedChangesStatusChanged += UpdateSaveButtonState;
            _externalResources.Add(() => _profileManager.UnsavedChangesStatusChanged -= UpdateSaveButtonState);
            _profileManager.ProfilesListChanged += OnProfilesListChanged;
            _externalResources.Add(() => _profileManager.ProfilesListChanged -= OnProfilesListChanged);
            if (_settings != null)
            {
                _settings.Changed += OnSettingsChanged;
                _externalResources.Add(() => _settings.Changed -= OnSettingsChanged);
            }

            SubscribeSubdark();

            UpdateCheckService? updateCheckService = AppServices.UpdateCheckService;
            if (updateCheckService != null)
            {
                updateCheckService.StateChanged += NotifyUpdateStateChanged;
                _externalResources.Add(() => updateCheckService.StateChanged -= NotifyUpdateStateChanged);
            }

            BuildProfileButtonItems();

            AppSettings dockingSettings = _settings
                                          ?? throw new InvalidOperationException(
                                              "Brightness flyout docking requires settings.");
            InitializeDocking(dockingSettings);

            CheckAndUpdateUnsavedChanges();
            if (_isBrightnessCurveEnabled || _isNightLightCurveEnabled)
                OnCurveToggleStateChanged(true);
            RestoreCurveStopwatchesFromSettings();

            this.MapTo(ControlMap.Flyout.ID);
            InitializeComponentState();
            NotifyUpdateStateChanged();
        }
        catch
        {
            UIContentGeneration? failedGeneration = ActiveContentGeneration;
            RunCloseCleanup(nameof(DisposeContentGeneration), () =>
            {
                try { DisposeContentGeneration(); }
                finally { failedGeneration?.Dispose(); }
            });
            RunCloseCleanup(nameof(UIResourceScope.Dispose), _externalResources.Dispose);
            RunCloseCleanup(operation: "WindowResources.Dispose", WindowResources.Dispose);
            RunCloseCleanup(nameof(BrightnessFlyoutSession.Dispose), _session.Dispose);
            throw;
        }
    }

    /// <summary>Refreshes AXAML-backed layout and root geometry after initialization or hot reload.</summary>
    private void InitializeComponentState()
    {
        _layout = AxamlFlyout;
        SetFixedFlyoutWidth(Layout.WindowWidth);

        RebuildNow();
    }

#if DEBUG
    private void OnGlyphCatalogResourcesReloaded()
    {
        if (!IsWindowAlive) return;

        QueueRebuild();
    }
#endif

    private FlyoutAxamlProperties Layout =>
        _layout ?? throw new InvalidOperationException("Brightness flyout layout resources have not been loaded.");

    public new event PropertyChangedEventHandler? PropertyChanged;
    public event Action? BrightnessUpdated;
    public event Action? SettingsRequested;
    public event Action<bool>? PreviewSweepStateChanged;
    public event Action<double>? PreviewSweepProgress;

    // Exactly one generation stays warm; hidden structural changes only mark it stale for the next show
    void ITrayAppDotNETWarmResourceOwner.TrimHiddenWarmResources()
    {
    }

    void ITrayAppDotNETWarmResourceOwner.DisposeWarmResources() => DisposeWarmResources();

    public ObservableCollection<MonitorInfo> Monitors => _session.Monitors;
    public ObservableCollection<MonitorInfo> AllItems => _session.AllItems;
    public ObservableCollection<ProfileButtonItem> ProfileButtons { get; } = [];
    public MonitorInfo MasterMonitor => _session.MasterMonitor;
    public MonitorInfo NightLightMonitor => _session.NightLightMonitor;

    public bool BrightnessChanged { get; private set; }
    public int SelectedProfileIndex => _profileManager.SelectedIndex;
    public bool HasUnsavedChanges => _hasUnsavedChanges;
    public bool IsNightLightActive => _isNightLightActive;
    public bool IsCurveAbsoluteMode => _settings?.EnvironmentalOffsetMode != true;
    public bool IsUpdateButtonVisible => _isUpdateButtonVisible;

    public bool IsInCurveDisabledPeriod
    {
        get => _isInCurveDisabledPeriod;
        private set
        {
            if (_isInCurveDisabledPeriod == value) return;
            _isInCurveDisabledPeriod = value;
            OnPropertyChanged();
            RebuildNow();
        }
    }

    public bool IsBrightnessCurveEnabled
    {
        get => _isBrightnessCurveEnabled;
        private set
        {
            if (_isBrightnessCurveEnabled == value) return;
            bool wasOn = _isBrightnessCurveEnabled;
            _isBrightnessCurveEnabled = value;
            if (_settings != null)
            {
                _settings.EnvironmentalBrightnessCurveEnabled = value;
                _settings.Save();
            }

            OnPropertyChanged();
            OnCurveToggleStateChanged();
            if (wasOn && !value) ResyncBrightnessHardwareToSliders(userAdjustment: false);
            RebuildNow();
        }
    }

    public bool IsNightLightCurveEnabled
    {
        get => _isNightLightCurveEnabled;
        private set
        {
            if (_isNightLightCurveEnabled == value) return;
            bool wasOn = _isNightLightCurveEnabled;
            _isNightLightCurveEnabled = value;
            if (_settings != null)
            {
                _settings.EnvironmentalNightLightCurveEnabled = value;
                _settings.Save();
            }

            OnPropertyChanged();
            OnCurveToggleStateChanged();
            if (wasOn && !value) ResyncNightLightHardwareToSlider();
            RebuildNow();
        }
    }

    protected override void OnHiding()
    {
        // Typed stopwatch minutes apply as on Enter, so hiding the flyout never drops them
        if (_visualState is { } visualState)
        {
            foreach (SettingsNumberBox box in visualState.CurveStopwatchBoxes)
                box.CommitTextEdit();
        }

        ClearProfilePreview();
        CancelPreviewSweep();
        _confirmOverlay?.Cancel();
    }

    protected override void OnRevealing()
    {
        AppServices.DisplayEventManager?.RunSingleGatedScan();
        QueueNightLightLeakWarning();
    }

    public bool HasFocus() => IsActive;

    private void DisposeWarmResources() => DisposeContentGeneration();

    public void NotifyUpdateStateChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!IsWindowAlive) return;
        bool toggleOn = _settings?.ShowUpdateButtonInFlyout ?? true;
        bool available = AppServices.UpdateCheckService?.AvailableUpdate != null;
        _isUpdateButtonVisible = toggleOn && available;
        OnPropertyChanged(nameof(IsUpdateButtonVisible));
        QueueRebuild();
    });

    public void RequestUpdatePrompt()
    {
        if (AppServices.UpdateCheckService?.AvailableUpdate == null) return;
        ShowUpdateConfirmation();
    }

    public void SelectProfileByIndex(int index) => SelectProfileApplyingMode(index);

    public void ToggleNightLight() => ToggleNightLightState();

    /// <summary>
    /// Synchronizes flyout state after the provider confirms a night-light enabled-state transition.
    /// </summary>
    internal void NotifyNightLightEnabledStateChanged()
    {
        if (!IsWindowAlive) return;

        bool isNightLightActive = NightLightProvider.IsSupported() && NightLightProvider.IsEnabled();
        if (isNightLightActive)
            SyncNightLightSliderFromProvider();
        if (_isNightLightActive == isNightLightActive) return;

        _isNightLightActive = isNightLightActive;
        OnPropertyChanged(nameof(IsNightLightActive));
        RebuildNow();
    }

    internal void SyncAllIndividualsToMaster()
    {
        double target = Math.Round(MasterMonitor.Brightness);
        _suppressPropagation = true;
        try
        {
            foreach (MonitorInfo monitor in Monitors)
            {
                if (!monitor.IsParticipatingInMaster) continue;
                monitor.Brightness = Math.Max(target, SliderFloor(monitor));
            }
        }
        finally
        {
            _suppressPropagation = false;
        }

        CaptureOffsetsFromMaster();
        ApplyBrightnessCurveImmediatelyIfActive();
        CheckAndUpdateUnsavedChanges();
        BrightnessUpdated?.Invoke();
        RebuildNow();
    }

    internal void SyncAllToHighestIndividual()
    {
        double target = double.NegativeInfinity;
        bool any = false;
        foreach (MonitorInfo monitor in Monitors)
        {
            if (!monitor.IsParticipatingInMaster) continue;
            any = true;
            if (monitor.Brightness > target) target = monitor.Brightness;
        }

        if (!any) return;

        target = Math.Round(target);
        _suppressPropagation = true;
        try
        {
            MasterMonitor.Brightness = target;
            foreach (MonitorInfo monitor in Monitors)
            {
                if (!monitor.IsParticipatingInMaster) continue;
                monitor.Brightness = Math.Max(target, SliderFloor(monitor));
            }
        }
        finally
        {
            _suppressPropagation = false;
        }

        CaptureOffsetsFromMaster();
        ApplyBrightnessCurveImmediatelyIfActive();
        CheckAndUpdateUnsavedChanges();
        BrightnessUpdated?.Invoke();
        RebuildNow();
    }

    public void NotifyUserBrightnessAdjustment(bool replayCurrentSliderValue = true) =>
        DisengageCurveForUserAdjustment(MasterMonitor, replayCurrentSliderValue);

    public void NotifyUserNightLightAdjustment(bool replayCurrentSliderValue = true) =>
        DisengageCurveForUserAdjustment(NightLightMonitor, replayCurrentSliderValue);

    public void CompleteUserBrightnessAdjustment() => FlushDeferredManualCurveOverrideResync(MasterMonitor);

    public void CompleteUserNightLightAdjustment() => FlushDeferredManualCurveOverrideResync(NightLightMonitor);

    /// <summary>
    /// Applies a user-requested night-light slider delta through the same path as direct slider input.
    /// </summary>
    public void AdjustNightLightBrightness(int delta)
    {
        if (!NightLightProvider.IsSupported()) return;

        NotifyUserNightLightAdjustment(false);
        try
        {
            ApplyNightLightSliderValue(slider: null, NightLightMonitor.Brightness + delta);
        }
        finally
        {
            CompleteUserNightLightAdjustment();
        }
    }

    public void RequestCurveReevaluation() => _curveService.RequestEvaluation();

    /// <summary>
    /// Applies a date-preview curve at the current time until cleared.
    /// </summary>
    public void ApplyPreviewDateCurve(EnvironmentalCurve previewCurve, EnvironmentalCurve disabledPeriodCurve)
    {
        if (!IsBrightnessCurveEnabled && !IsNightLightCurveEnabled) return;

        _previewDateCurveOverride = previewCurve;
        _previewDateDisabledPeriodOverride = disabledPeriodCurve;
        _previewDateHardwareActive = true;
        if (!_previewDateSuspendedCurveService)
        {
            _curveService.Suspend();
            _previewDateSuspendedCurveService = true;
        }

        if (_previewSweepTimer != null)
        {
            _previewSweepCurveOverride = previewCurve;
            _previewSweepDisabledPeriodOverride = disabledPeriodCurve;
        }
        else
            ApplyPreviewDateCurveAtCurrentTime();
    }

    /// <summary>
    /// Clears any active date-preview curve and reapplies the live environmental curves.
    /// </summary>
    public void ClearPreviewDateCurve()
    {
        if (!_previewDateHardwareActive && !_previewDateSuspendedCurveService) return;

        if (_previewSweepTimer != null)
            CancelPreviewSweep();

        _previewDateCurveOverride = null;
        _previewDateDisabledPeriodOverride = null;
        _previewDateHardwareActive = false;
        if (_previewDateSuspendedCurveService)
        {
            _previewDateSuspendedCurveService = false;
            _curveService.Resume();
        }
        else
            _curveService.RequestEvaluation();
    }

    public void TogglePreviewSweep()
        => TogglePreviewSweep(previewCurve: null, disabledPeriodCurve: null);

    /// <summary>
    /// Toggles the 24-hour preview sweep, optionally sampling a caller-supplied preview curve.
    /// </summary>
    public void TogglePreviewSweep(EnvironmentalCurve? previewCurve, EnvironmentalCurve? disabledPeriodCurve)
    {
        if (_previewSweepTimer != null)
        {
            CancelPreviewSweep();
            return;
        }

        if (!IsBrightnessCurveEnabled && !IsNightLightCurveEnabled) return;
        RunPreviewSweep(previewCurve, disabledPeriodCurve);
    }

    public void CancelPreviewSweep()
    {
        if (_previewSweepTimer == null) return;
        FinishPreviewSweep();
    }

    private void RestoreInitialProfileState()
    {
        bool applyOnStartup = _settings?.ApplyBrightnessOnStartup == true;
        bool applyProfileBrightness = applyOnStartup && !_isBrightnessCurveEnabled;
        bool applyProfileNightLight = applyOnStartup && !_isNightLightCurveEnabled;
        SyncSettingsToSelectedProfileMode();
        _profileManager.ApplyCurrentProfile(Monitors, applyProfileBrightness);

        if (applyProfileNightLight
            && _profileManager.SelectedIndex >= 0
            && _profileManager.SelectedIndex < _profileManager.Profiles.Profiles.Count)
        {
            int strength = _profileManager.Profiles.Profiles[_profileManager.SelectedIndex].NightLight;
            NightLightMonitor.Brightness = FlipIfNightLightInverted(strength);
            if (NightLightProvider.IsSupported()) NightLightProvider.SetStrength(strength);
        }

        if (!_isBrightnessCurveEnabled && !_isNightLightCurveEnabled) return;

        using (_monitorService.SuspendHardwareWrites())
        {
            if (_isBrightnessCurveEnabled)
                _profileManager.ApplyCurrentProfile(Monitors, includeBrightness: true);

            if (_isNightLightCurveEnabled
                && _profileManager.SelectedIndex >= 0
                && _profileManager.SelectedIndex < _profileManager.Profiles.Profiles.Count)
            {
                int strength = _profileManager.Profiles.Profiles[_profileManager.SelectedIndex].NightLight;
                NightLightMonitor.Brightness = FlipIfNightLightInverted(strength);
            }
        }
    }

    // Rebuilds wait while a slider gesture or a stopwatch minutes edit owns the content
    protected override bool IsContentInteractionActive =>
        IsAnySliderGestureActive() || IsCurveStopwatchTextEditPending();

    /// <summary>Builds the visual tree before replacing the existing content.</summary>
    protected override void RebuildContent()
    {
        if (_layout == null) return;

        UIResourceScope candidateResources = new(
            nameof(BrightnessFlyoutWindow) + ".Content",
            exception => TADNLog.Log(
                $"BrightnessFlyoutWindow content cleanup failed: {exception.GetType().Name}: {exception.Message}"));
        FlyoutVisualState candidate = new();
        candidateResources.Add(() => ReleaseVisualState(candidate));

        try
        {
            bool isLight = BrightnessAppTheme.ResolveIsLight(_settings, _theme);
            SettingsPalette settingsPalette = AppSettingsPalette.CreateForFlyout(_theme, _settings, isLight);
            FlyoutControlPalette palette = CreateFlyoutPalette(_theme, _settings, settingsPalette, isLight);
            bool rounded = _settings?.EnableRoundedCorners ?? true;

            Grid rootGrid = new();
            ControlNames.Assign(rootGrid, parentName: "FlyoutContent");
            rootGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            rootGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

            ScrollViewer rows = BuildRows(palette, candidate, candidateResources);
            ControlNames.Assign(rows, parentName: "DisplayRows");
            Grid.SetRow(rows, value: 0);
            rootGrid.Children.Add(rows);

            Border footer = BuildFooter(palette, rounded, candidateResources);
            ControlNames.Assign(footer, parentName: "FlyoutFooter");
            Grid.SetRow(footer, value: 1);
            rootGrid.Children.Add(footer);

            AddFloatingButtons(rootGrid, palette, candidate, candidateResources);

            candidate.ConfirmOverlay = candidateResources.Own(new TrayAppDotNETConfirmOverlay(
                new TrayAppDotNETConfirmOverlayOptions
                {
                    Palette = settingsPalette,
                    Backdrop = _theme.FlyoutOverlayBackdrop.For(isLight),
                    EnableRoundedCorners = rounded,
                    Node = ControlMap.Flyout.ConfirmOverlay.ID
                }));
            ControlNames.Assign(candidate.ConfirmOverlay, parentName: "ConfirmationOverlay");
            Grid.SetRowSpan(candidate.ConfirmOverlay, value: 2);
            rootGrid.Children.Add(candidate.ConfirmOverlay);

            candidate.RootCard = new FlyoutFrame(
                rootGrid,
                _theme.ResolveBackground(_settings, isLight),
                _theme.Border.For(isLight),
                rounded,
                contentPadding: Layout.RootInnerPadding);
            ControlNames.Assign(candidate.RootCard, parentName: "FlyoutFrame");
            AttachWindowDrag(candidate.RootCard, candidateResources);
            MapProfileNumberCommands(candidate.RootCard);

            ControlNames.AssignLogicalSubtree(candidate.RootCard, nameof(BrightnessFlyoutWindow));

            UIContentGeneration replacement = new(
                nameof(BrightnessFlyoutWindow),
                candidate.RootCard,
                candidateResources,
                logError: exception => TADNLog.Log(
                    $"BrightnessFlyoutWindow root release failed: {exception.GetType().Name}: {exception.Message}"));
            PublishAndCommitVisualState(candidate, replacement);
        }
        catch
        {
            candidateResources.Dispose();
            throw;
        }
    }

    private void PublishAndCommitVisualState(FlyoutVisualState candidate, UIContentGeneration replacement)
    {
        FlyoutVisualState? previous = _visualState;
        try
        {
            ApplyVisualState(candidate);
            CommitContentGeneration(replacement);
        }
        catch
        {
            if (!ReferenceEquals(ActiveContentGeneration, replacement))
            {
                replacement.Dispose();
                ApplyVisualState(previous);
            }

            throw;
        }
    }

    private void ApplyVisualState(FlyoutVisualState? candidate)
    {
        _profilePreviewRows = candidate?.ProfilePreviewRows ?? [];
        _undockButtonController = candidate?.UndockButtonController;
        _scrollViewer = candidate?.ScrollViewer;
        _confirmOverlay = candidate?.ConfirmOverlay;
        _visualState = candidate;
    }

    private void ReleaseVisualState(FlyoutVisualState candidate)
    {
        if (!ReferenceEquals(_visualState, candidate)) return;

        ApplyVisualState(null);
    }

    private ScrollViewer BuildRows(
        FlyoutControlPalette palette,
        FlyoutVisualState candidate,
        UIResourceScope resources)
    {
        StackPanel rows = new() { Spacing = 0, Margin = Layout.RowsMargin };

        if ((_settings?.ShowIndividualSliders ?? true) && Monitors.Count > 0)
        {
            foreach (MonitorInfo monitor in Monitors)
                rows.Children.Add(BuildRow(monitor, palette, candidate, resources));
        }
        else if (Monitors.Count == 0)
        {
            TextBlock empty = TrayAppDotNETFlyoutUI.Text(L(nameof(AppStrings.Flyout_NoDisplays)), palette,
                Layout.EmptyStateFontSize, color: palette.SecondaryForeground);
            ControlNames.Assign(empty, parentName: "EmptyState");
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            rows.Children.Add(new Border { Padding = Layout.EmptyStatePadding, Child = empty });
        }

        if (_settings?.ShowMasterSlider ?? true)
            rows.Children.Add(BuildRow(MasterMonitor, palette, candidate, resources));

        if (_settings?.ShowNightLightSlider ?? true)
            rows.Children.Add(BuildRow(NightLightMonitor, palette, candidate, resources));

        candidate.ScrollViewer = new ScrollViewer
        {
            Content = new Border { Padding = Layout.RowsContentPadding, Child = rows },
            Margin = Layout.RowsViewportMargin,
            Focusable = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        return candidate.ScrollViewer;
    }

    private Border BuildRow(
        MonitorInfo monitor,
        FlyoutControlPalette palette,
        FlyoutVisualState candidate,
        UIResourceScope resources)
    {
        bool isIndividualMonitor = monitor is { IsMaster: false, IsNightLight: false };
        bool monitorPowerButtonsEnabled = _settings?.ShowFlyoutMonitorPowerButtons ?? false;
        bool showMonitorPowerButton =
            isIndividualMonitor
            && monitor.SupportsPowerControl
            && monitorPowerButtonsEnabled;
        bool placeStopwatchInPowerButtonArea = isIndividualMonitor && !monitorPowerButtonsEnabled;
        // Preserve the power-button slot while its setting is enabled, including for unsupported monitors
        double actionColumnMinimumWidth = monitor.IsCurveStopwatchVisible
                                          && isIndividualMonitor
                                          && monitorPowerButtonsEnabled
            ? Layout.RowActionButtonSize
              + Layout.RowPowerButtonMargin.Left
              + Layout.RowPowerButtonMargin.Right
            : 0.0;
        Grid grid = new()
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto) { MinWidth = actionColumnMinimumWidth }
            },
            RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto) }
        };
        FlyoutRowNodes nodes = monitor switch
        {
            { IsMaster: true } => MasterRowNodes,
            { IsNightLight: true } => NightLightRowNodes,
            _ => MonitorRowNodes
        };

        Border icon = BuildRowIconButton(monitor, palette).MapTo(nodes.Icon);
        Grid.SetColumn(icon, value: 0);
        grid.Children.Add(icon);

        TextBlock title = TrayAppDotNETFlyoutUI.Text(RowTitle(monitor), palette, Layout.RowTitleFontSize);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(title, value: 1);
        grid.Children.Add(title);

        if (monitor.IsCurveStopwatchVisible)
        {
            Thickness stopwatchMargin = Layout.RowStopwatchMargin;
            if (isIndividualMonitor)
            {
                stopwatchMargin = (placeStopwatchInPowerButtonArea, showMonitorPowerButton) switch
                {
                    (true, _) => Layout.RowStopwatchPowerAreaMargin,
                    (_, true) => Layout.RowMonitorStopwatchMargin,
                    _ => Layout.RowMonitorStopwatchWithoutPowerMargin
                };
            }

            StackPanel stopwatch = new()
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = stopwatchMargin
            };
            if (monitor.IsCurveStopwatchEnabled)
            {
                stopwatch.Children.Add(BuildCurveStopwatchNumberBox(monitor, candidate, resources)
                    .MapTo(nodes.StopwatchMinutes));
            }
            stopwatch.Children.Add(BuildCurveStopwatchButton(monitor, palette).MapTo(nodes.Stopwatch));
            TrayAppDotNETToolTip.SetTip(stopwatch, monitor.CurveStopwatchToolTip);
            Grid.SetColumn(stopwatch, placeStopwatchInPowerButtonArea ? 3 : 2);
            grid.Children.Add(stopwatch);
        }

        if (monitor.IsMaster || monitor.IsNightLight)
        {
            Border curve = BuildCurveIconButton(
                palette,
                () => ToggleCurveForRow(monitor),
                Layout.RowActionButtonSize,
                Layout.RowActionButtonSize,
                Layout.RowCurveIconSize,
                Layout.RowCurveButtonMargin,
                monitor.IsNightLight
                    ? L(nameof(AppStrings.Flyout_NightLightCurve))
                    : L(nameof(AppStrings.Flyout_BrightnessCurve)));
            curve.MapTo(monitor.IsNightLight
                ? ControlMap.Flyout.Displays.NightLight.Curve
                : ControlMap.Flyout.Displays.Master.Curve);
            curve.Opacity = RowCurveEnabled(monitor) ? 1.0 : 0.4;
            Grid.SetColumn(curve, value: 3);
            grid.Children.Add(curve);
        }

        if (showMonitorPowerButton)
        {
            Border power = TrayAppDotNETFlyoutUI.IconButtonCore(
                TrayAppDotNETFlyoutUI.IconText(GlyphCatalog.POWER.Text, palette, Layout.RowPowerButtonFontSize),
                palette,
                _ => _monitorService.SetPowerStateAsync(monitor, !monitor.IsPoweredOn)
                    .ForgetLogged("BrightnessFlyoutWindow.SetPowerState"),
                Layout.RowActionButtonSize,
                Layout.RowActionButtonSize,
                monitor.IsHardwareFunctional
                && (!monitor.IsReadDegraded
                    || _settings?.AllowBlindDDCWritesDuringDegradedState == true),
                Layout.RowPowerButtonMargin,
                L(nameof(AppStrings.Flyout_TurnOffDisplay))).MapTo(ControlMap.Flyout.Displays.Monitor.Power);
            Grid.SetColumn(power, value: 3);
            grid.Children.Add(power);
        }

        bool showCurveModeButton =
            ShouldShowCurveModeButton(RowCurveEnabled(monitor), monitor.SliderState);
        Border? curveModeButton = showCurveModeButton
            ? BuildCurveModeButton(monitor, palette).MapTo(nodes.CurveMode)
            : null;

        Grid sliderRow = new()
        {
            Height = Layout.SliderRowHeight,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = showCurveModeButton ? Layout.CurveModeSliderMargin : Layout.ZeroThickness,
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) }
        };

        FlyoutSlider slider = CreateSlider(monitor, palette, resources).MapTo(nodes.Slider);
        Grid.SetColumn(slider, value: 0);
        sliderRow.Children.Add(slider);

        TextBlock value = TrayAppDotNETFlyoutUI.Text(ValueText(monitor), palette, Layout.SliderValueFontSize);
        value.MinWidth = Layout.SliderValueMinWidth;
        value.Margin = Layout.SliderValueMargin;
        value.HorizontalAlignment = HorizontalAlignment.Right;
        value.VerticalAlignment = VerticalAlignment.Center;
        value.TextAlignment = TextAlignment.Right;
        Grid.SetColumn(value, value: 1);
        sliderRow.Children.Add(value);

        Grid.SetRow(sliderRow, value: 1);
        Grid.SetColumn(sliderRow, value: 0);
        Grid.SetColumnSpan(sliderRow, value: 4);
        grid.Children.Add(sliderRow);

        Control rowContent = grid;
        Thickness rowMargin = Layout.RowMargin;
        if (curveModeButton != null)
        {
            // Extend the row into the root padding so the complete button surface starts 4 px from the flyout edge
            Grid curveModeRow = new();
            grid.Margin = Layout.CurveModeContentMargin;
            curveModeButton.HorizontalAlignment = HorizontalAlignment.Left;
            curveModeButton.VerticalAlignment = VerticalAlignment.Bottom;
            curveModeRow.Children.Add(grid);
            curveModeRow.Children.Add(curveModeButton);
            rowContent = curveModeRow;
            rowMargin = Layout.CurveModeRowMargin;
        }

        Border row = new()
        {
            Background = Brushes.Transparent, Margin = rowMargin, Child = rowContent, Opacity = RowOpacity(monitor)
        };
        row.MapTo(nodes.Row);
        string rowParentName = monitor.IsMaster
            ? "MasterBrightnessRow"
            : monitor.IsNightLight
                ? "NightLightRow"
                : "MonitorBrightnessRow";
        ControlNames.Assign(row, rowParentName);
        candidate.ProfilePreviewRows[monitor] = new ProfilePreviewRowVisuals(slider, row, value, curveModeButton);
        return row;
    }

    private Border BuildFooter(FlyoutControlPalette palette, bool rounded, UIResourceScope resources)
    {
        Grid grid = new()
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            }
        };

        StackPanel profiles = new()
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center
        };
        profiles.MapTo(ControlMap.Flyout.Footer.Profiles.ID);
        foreach (ProfileButtonItem item in ProfileButtons)
        {
            Border profileButton = BuildProfileFooterButton(item, palette, resources);
            profiles.Children.Add(profileButton.MapTo(ControlMap.Flyout.Footer.Profiles.Profile));
        }

        if (_settings?.AutosaveProfiles == false)
        {
            Border saveButton = BuildSaveProfileButton(palette);
            profiles.Children.Add(saveButton.MapTo(ControlMap.Flyout.Footer.Profiles.SaveProfile));
        }

        Grid.SetColumn(profiles, value: 0);
        grid.Children.Add(profiles);

        StackPanel actions = new()
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center
        };
        actions.MapTo(ControlMap.Flyout.Footer.Actions.ID);
        if (_settings?.ShowEnvironmentalCurvesButton ?? true)
        {
            Border curvesButton = BuildCurveIconButton(palette, ToggleEnvironmentalCurves,
                Layout.FooterCurveIconButtonWidth, Layout.FooterCurveIconButtonHeight, Layout.FooterCurveIconSize,
                tooltip: L(nameof(AppStrings.Flyout_EnvironmentalCurves)),
                opacity: IsBrightnessCurveEnabled || IsNightLightCurveEnabled ? 1.0 : 0.4);
            actions.Children.Add(curvesButton.MapTo(ControlMap.Flyout.Footer.Actions.EnvironmentalCurves));
        }

        if (_settings?.ShowSubdarkButton ?? true) actions.Children.Add(BuildSubdarkFooterButton(palette));

        if ((_settings?.ShowFlyoutFooterPowerButton ?? false)
            && Monitors.Any(static m => m.SupportsPowerControl))
        {
            Border powerButton = BuildFooterIconButton(_theme.GlyphPower, palette, PowerOffFooterTargets,
                L(nameof(AppStrings.Flyout_TurnOffAllDisplays)));
            actions.Children.Add(powerButton.MapTo(ControlMap.Flyout.Footer.Actions.PowerOffAllDisplays));
        }

        if (_settings?.ShowFlyoutDisplaySettingsButton ?? true)
        {
            Border displaySettingsButton = BuildFooterIconButton(
                new Glyph(_theme.GlyphDisplaySettings, GlyphCatalog.DISPLAY_SETTINGS.Font),
                palette,
                OpenDisplaySettings,
                L(nameof(AppStrings.Flyout_DisplaySettings)));
            actions.Children.Add(displaySettingsButton.MapTo(ControlMap.Flyout.Footer.Actions.OpenDisplaySettings));
        }

        Border settingsButton = BuildFooterIconButton(
            new Glyph(_theme.GlyphSettings, GlyphCatalog.SETTINGS.Font),
            palette,
            OpensWindow(() => SettingsRequested?.Invoke()),
            L(nameof(CommonStrings.Flyout_Settings_Tooltip))).MapTo(ControlMap.Flyout.Footer.Actions.OpenSettings);
        ControlNames.Assign(settingsButton, parentName: "SettingsButton");
        actions.Children.Add(settingsButton);
        Grid.SetColumn(actions, value: 2);
        grid.Children.Add(actions);

        return new Border
        {
            Background =
                TrayAppDotNETFlyoutUI.Brush(_theme.ResolveFooterBackground(_settings,
                    BrightnessAppTheme.ResolveIsLight(_settings, _theme))),
            CornerRadius = rounded ? Layout.FooterCornerRadius : Layout.ZeroCornerRadius,
            Padding = FooterPadding(),
            Margin = Layout.FooterMargin,
            Child = grid
        };
    }

    private Thickness FooterPadding()
    {
        int optionalButtons = ((_settings?.ShowEnvironmentalCurvesButton ?? true) ? 1 : 0)
                              + ((_settings?.ShowSubdarkButton ?? true) ? 1 : 0)
                              + ((_settings?.ShowFlyoutFooterPowerButton ?? false)
                                 && Monitors.Any(static m => m.SupportsPowerControl)
                                  ? 1
                                  : 0)
                              + ((_settings?.ShowFlyoutDisplaySettingsButton ?? true) ? 1 : 0)
                              + (_settings?.AutosaveProfiles == false ? 1 : 0);
        return optionalButtons >= 4 ? Layout.FooterPaddingCrowded : Layout.FooterPaddingNormal;
    }

    private Border BuildProfileFooterButton(
        ProfileButtonItem item,
        FlyoutControlPalette palette,
        UIResourceScope resources)
    {
        Grid content = new() { IsHitTestVisible = false };
        TextBlock label = TrayAppDotNETFlyoutUI.Text(item.Glyph, palette, Layout.ProfileGlyphFontSize, FontWeight.Bold);
        label.FontFamily = FlyoutFont;
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.VerticalAlignment = VerticalAlignment.Center;
        TrayAppDotNETFlyoutUI.ApplyGlyphTextRendering(label);
        content.Children.Add(label);
        if (item.IsSelected)
        {
            Border indicator = new()
            {
                Width = Layout.ProfileSelectionIndicatorWidth,
                Height = Layout.ProfileSelectionIndicatorHeight,
                CornerRadius = Layout.ProfileSelectionIndicatorCornerRadius,
                Background = TrayAppDotNETFlyoutUI.Brush(palette.Foreground),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = Layout.ProfileSelectionIndicatorMargin
            };
            content.Children.Add(indicator);
        }

        Border button = TrayAppDotNETFlyoutUI.IconButtonCore(content, palette,
            _ => SelectProfileApplyingMode(item.Index), Layout.ProfileButtonWidth, Layout.ProfileButtonHeight,
            tooltip: ProfileTooltip(item.Index));
        AttachProfilePreviewHandlers(button, item.Index, resources);
        return button;
    }

    private Border BuildSaveProfileButton(FlyoutControlPalette palette)
    {
        Grid content = new();
        TextBlock glyph = TrayAppDotNETFlyoutUI.IconText(
            _theme.GlyphProfileSave,
            palette,
            Layout.SaveProfileGlyphFontSize,
            GlyphCatalog.SEGOE_FLUENT_ICONS,
            FontWeight.Normal);
        glyph.Opacity = HasUnsavedChanges ? 1.0 : 0.4;
        content.Children.Add(glyph);

        Border button = TrayAppDotNETFlyoutUI.IconButtonCore(content, palette, _ => SaveCurrentProfile(),
            Layout.ProfileButtonWidth, Layout.ProfileButtonHeight,
            tooltip: L(nameof(AppStrings.Flyout_SaveProfile)));
        return button;
    }

    private Border BuildRowIconButton(MonitorInfo monitor, FlyoutControlPalette palette)
    {
        Control content = monitor.IsNightLight
            ? new NightLightBulbGlyphIcon
            {
                Width = Layout.NightLightIconSize,
                Height = Layout.NightLightIconSize,
                IconColor = palette.IconForeground
            }
            : TrayAppDotNETFlyoutUI.IconText(
                RowGlyph(monitor),
                palette,
                monitor.IsMaster ? Layout.MasterIconFontSize : Layout.MonitorIconFontSize,
                GlyphCatalog.SEGOE_FLUENT_ICONS,
                FontWeight.Normal);

        return TrayAppDotNETFlyoutUI.IconButtonCore(
            content,
            palette,
            _ => OnMonitorIconClick(monitor),
            Layout.RowIconButtonWidth,
            Layout.RowIconButtonHeight,
            !monitor.IsNightLight || NightLightProvider.IsSupported(),
            Layout.RowIconMargin,
            RowIconTooltip(monitor));
    }

    private SettingsNumberBox BuildCurveStopwatchNumberBox(
        MonitorInfo monitor,
        FlyoutVisualState candidate,
        UIResourceScope resources)
    {
        bool isLight = BrightnessAppTheme.ResolveIsLight(_settings, _theme);
        SettingsNumberBox number =
            resources.Own(new SettingsNumberBox(
                AppSettingsPalette.CreateForFlyout(_theme, _settings, isLight), monitor.CurveStopwatchMinutes, min: 1, max: 1440,
                Layout.StopwatchBoxWidth, suffix: "m")
            {
                Height = Layout.StopwatchBoxHeight,
                VerticalAlignment = VerticalAlignment.Center,
                Step = 5,
                WheelStep = 5,
                LargeStep = 30,
                ExtraLargeStep = 60,
                HandleMouseWheelWhenMouseOver = true
            });
        number.ValueChanged += (_, e) =>
        {
            int value = e.NewValue.HasValue
                ? (int)Math.Round(e.NewValue.Value)
                : monitor.CurveStopwatchMinutes;
            SetCurveStopwatchMinutes(monitor, value);
        };
        // Rebuilds held back while the box has focus run once Enter, Tab, a click elsewhere or a hide ends the edit
        number.EditingTextChanged += (_, _) =>
        {
            if (!number.IsEditingText) FlushPendingRebuild();
        };
        candidate.CurveStopwatchBoxes.Add(number);
        return number;
    }

    private Border BuildCurveStopwatchButton(MonitorInfo monitor, FlyoutControlPalette palette)
    {
        Border button = TrayAppDotNETFlyoutUI.IconButtonCore(
            TrayAppDotNETFlyoutUI.IconText(
                GlyphCatalog.STOPWATCH.Text,
                palette,
                Layout.StopwatchButtonFontSize,
                TrayAppDotNETCommon.Visuals.TADNFontResolver.ResolveFontFamilyName(GlyphCatalog.STOPWATCH.Font)),
            palette,
            _ => ToggleCurveStopwatch(monitor),
            Layout.StopwatchButtonWidth,
            Layout.StopwatchButtonHeight,
            margin: Layout.StopwatchButtonMargin,
            tooltip: monitor.CurveStopwatchToolTip);
        button.Opacity = monitor.IsCurveStopwatchEnabled ? 1.0 : 0.4;
        return button;
    }

    private Border BuildCurveModeButton(MonitorInfo monitor, FlyoutControlPalette palette)
    {
        Glyph glyph = CurveModeGlyph(monitor);
        Border button = TrayAppDotNETFlyoutUI.IconButtonCore(
            TrayAppDotNETFlyoutUI.IconText(
                glyph.Text,
                palette,
                Layout.ModeButtonFontSize,
                TrayAppDotNETCommon.Visuals.TADNFontResolver.ResolveFontFamilyName(glyph.Font)),
            palette,
            _ => ToggleCurveModeForRow(monitor),
            Layout.ModeButtonWidth,
            Layout.ModeButtonHeight,
            CanEditSlider(monitor),
            Layout.ModeButtonMargin,
            CurveModeTooltip(monitor));
        ApplyCurveModeButtonVisual(monitor, button);
        return button;
    }

    private Border BuildFooterIconButton(
        string glyph,
        FlyoutControlPalette palette,
        Action click,
        string tooltip,
        double opacity = 1.0)
    {
        Border button = TrayAppDotNETFlyoutUI.IconButtonCore(
            TrayAppDotNETFlyoutUI.IconText(glyph, palette, Layout.FooterIconButtonFontSize),
            palette,
            _ => click(),
            Layout.FooterIconButtonWidth,
            Layout.FooterIconButtonHeight,
            tooltip: tooltip);
        button.Opacity = opacity;
        return button;
    }

    private Border BuildFooterIconButton(
        Glyph glyph,
        FlyoutControlPalette palette,
        Action click,
        string tooltip,
        double opacity = 1.0)
    {
        TextBlock glyphText = new()
        {
            Text = glyph.Text,
            FontFamily = FlyoutFont,
            FontSize = Layout.FooterIconButtonFontSize,
            FontWeight = FontWeight.Normal,
            Foreground = TrayAppDotNETFlyoutUI.Brush(palette.IconForeground),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            ClipToBounds = false,
            IsHitTestVisible = false,
            LineHeight = Math.Ceiling(
                Layout.FooterIconButtonFontSize + Layout.FooterIconGlyphLineHeightPadding)
        };
        GlyphApplicator.ApplyTo(glyphText, glyph);
        Border button = TrayAppDotNETFlyoutUI.IconButtonCore(
            glyphText,
            palette,
            _ => click(),
            Layout.FooterIconButtonWidth,
            Layout.FooterIconButtonHeight,
            tooltip: tooltip);
        button.Opacity = opacity;
        return button;
    }

    private Border BuildCurveIconButton(
        FlyoutControlPalette palette,
        Action click,
        double width,
        double height,
        double iconSize,
        Thickness? margin = null,
        string? tooltip = null,
        double opacity = 1.0)
    {
        Border button = TrayAppDotNETFlyoutUI.IconButtonCore(
            BuildCurveIconContent(palette, iconSize, IsInCurveDisabledPeriod && width <= Layout.RowActionButtonSize),
            palette,
            _ => click(),
            width,
            height,
            margin: margin,
            tooltip: tooltip);
        button.Opacity = opacity;
        return button;
    }

    private Control BuildCurveIconContent(FlyoutControlPalette palette, double size, bool disabledPeriod)
    {
        if (disabledPeriod)
        {
            TextBlock disabled = TrayAppDotNETFlyoutUI.IconText(
                GlyphCatalog.CRESCENT_MOON.Text,
                palette,
                Layout.CurveDisabledGlyphFontSize,
                GlyphCatalog.SEGOE_MDL2_ASSETS);
            disabled.Width = Layout.CurveDisabledGlyphSize;
            disabled.Height = Layout.CurveDisabledGlyphSize;
            return disabled;
        }

        return new EnvironmentalCurveGlyphIcon { Width = size, Height = size, IconColor = palette.IconForeground };
    }

    private void AddFloatingButtons(
        Grid rootGrid,
        FlyoutControlPalette palette,
        FlyoutVisualState candidate,
        UIResourceScope resources)
    {
        if (IsUpdateButtonVisible)
        {
            Border update = TrayAppDotNETFlyoutUI.TextButton(
                L(nameof(CommonStrings.Flyout_Update_ButtonText)),
                palette,
                ShowUpdateConfirmation,
                Layout.UpdateButtonFontSize, Layout.UpdateButtonPadding).MapTo(ControlMap.Flyout.Update);
            update.Width = Layout.UpdateButtonWidth;
            update.Height = Layout.UpdateButtonHeight;
            update.HorizontalAlignment = HorizontalAlignment.Right;
            update.VerticalAlignment = VerticalAlignment.Top;
            update.Margin = Layout.UpdateButtonMargin;
            TrayAppDotNETToolTip.SetTip(update, L(nameof(CommonStrings.Flyout_Update_Tooltip)));
            ControlNames.Assign(update, parentName: "UpdateButton");
            Grid.SetRow(update, value: 0);
            rootGrid.Children.Add(update);
        }

        candidate.UndockButton = BuildUndockButton(palette, candidate, resources);
        ControlNames.Assign(candidate.UndockButton, parentName: "UndockButton");
        candidate.UndockButton.HorizontalAlignment = HorizontalAlignment.Right;
        candidate.UndockButton.VerticalAlignment = VerticalAlignment.Top;
        candidate.UndockButton.Margin = Layout.UndockButtonMargin;
        Grid.SetRow(candidate.UndockButton, value: 0);
        rootGrid.Children.Add(candidate.UndockButton);
    }

    private FlyoutSlider CreateSlider(
        MonitorInfo monitor,
        FlyoutControlPalette palette,
        UIResourceScope resources)
    {
        bool isLight = BrightnessAppTheme.ResolveIsLight(_settings, _theme);
        bool curveDrivenWithTarget = monitor is
            { SliderState: SliderState.CurveActive, HasCurveTargetBrightness: true };
        FlyoutSlider slider = new()
        {
            TrackColor = palette.SliderTrack,
            ProgressColor = monitor.IsNightLight
                ? _theme.ResolveEnvironmentalNightLightCurve(_settings, isLight)
                : palette.SliderProgress,
            ThumbColor = palette.SliderThumb,
            IndicatorColor = monitor.IsNightLight
                ? _theme.ResolveEnvironmentalNightLightCurve(_settings, isLight)
                : _theme.ResolveEnvironmentalBrightnessCurve(_settings, isLight),
            MeterPeakColor = palette.SliderProgress,
            MeterPeakStereoColor = palette.SliderProgress,
            ProgressValueOverride = curveDrivenWithTarget ? monitor.CurveTargetBrightness : null,
            ProgressOverrideColor = curveDrivenWithTarget ? palette.SliderProgress : null,
            HitTestVerticalPadding = Layout.SliderHitTestVerticalPadding,
            WheelStep = _settings?.FlyoutScrollWheelStep ?? 2,
            CoarseWheelStep = _settings?.FlyoutScrollWheelCoarseStep ?? 10,
            KeyboardStep = 1,
            LargeKeyboardStep = 10,
            IsEnabled = CanEditSlider(monitor),
            Thumb = ResolveSliderThumbOption(),
            PreviewValue = monitor.ShowPreview ? monitor.PreviewBrightness : null,
            IndicatorValue = ShouldShowCurveIndicator(monitor) ? monitor.CurveTargetBrightness : null,
            IndicatorOpacity = monitor.IsCurveSleeping ? 0.45 : 1.0,
            ThumbOpacity = curveDrivenWithTarget && IsCurveAbsoluteMode ? 0.4 : 1.0
        };
        ConfigureSliderRange(slider, monitor, palette);
        slider.Value = monitor.Brightness;
        resources.Own(slider);
        if (!monitor.IsMaster && !monitor.IsNightLight)
        {
            // Intercept before FlyoutSlider captures the pointer and writes the clicked position
            slider.AddHandler(PointerPressedEvent, (_, args) => OnSliderSyncPressed(slider, monitor, args),
                RoutingStrategies.Tunnel);
        }

        slider.UserAdjustmentStarted += (_, _) => BeginSliderGesture(monitor);
        slider.UserAdjustmentCompleted += (_, _) => CompleteSliderGesture(monitor);
        slider.DoubleTapped += (_, e) =>
        {
            if (!monitor.IsCurveReleased) return;

            ReengageCurveReleasedMonitor(monitor);
            if (monitor.IsMaster) ReengageIndividualBrightnessCurveOverridesFromMaster();
            UpdateCurveStopwatchVisibility(monitor);
            _curveService.Evaluate(true);
            RebuildNow();
            e.Handled = true;
        };
        slider.ValueChanged += (_, value) => OnSliderValueChanged(slider, monitor, value);
        return slider;
    }

    private Border BuildUndockButton(
        FlyoutControlPalette palette,
        FlyoutVisualState candidate,
        UIResourceScope resources)
    {
        FlyoutUndockButtonController controller = resources.Own(
            new FlyoutUndockButtonController(new FlyoutUndockButtonOptions
            {
                Width = Layout.UndockButtonWidth,
                Height = Layout.UndockButtonHeight,
                FontSize = Layout.UndockButtonFontSize,
                FontWeight = FontWeight.Normal,
                IsVisible = _settings?.AllowFlyoutUndock ?? true,
                Owner = this,
                Docking = Docking,
                Palette = palette,
                DraggingChanged = SetUndockButtonDragging,
                InteractionCompleted = _ => FlushPendingRebuild(),
                DragThreshold = Layout.DragThreshold,
                CornerRadius = Rounded(Layout.UndockButtonCornerRadius)
            }));
        TextOptions.SetTextRenderingMode(controller.Glyph, TextRenderingMode.Unspecified);
        TextOptions.SetTextHintingMode(controller.Glyph, TextHintingMode.Unspecified);
        TextOptions.SetBaselinePixelAlignment(controller.Glyph, BaselinePixelAlignment.Unspecified);
        candidate.UndockButtonController = controller;
        return controller.Button.MapTo(ControlMap.Flyout.Undock);
    }

    private void ShowUpdateConfirmation() => ShowInstallUpdatePrompt(() =>
    {
        UpdateCheckService? service = AppServices.UpdateCheckService;
        UpdateInfo? info = service?.AvailableUpdate;
        if (service == null || info == null) return null;

        bool isLight = BrightnessAppTheme.ResolveIsLight(_settings, _theme);
        return new TrayAppDotNETUpdatePromptOptions
        {
            Owner = this,
            Service = service,
            UpdateInfo = info,
            Palette = AppSettingsPalette.CreateForFlyout(_theme, _settings, isLight),
            OwnerBackdrop = _theme.FlyoutOverlayBackdrop.For(isLight),
            EnableRoundedCorners = _settings?.EnableRoundedCorners == true,
            L = L,
            Log = static message => TADNLog.Log(message),
            FlushLog = static () => TADNLog.Flush(),
            Shutdown = TrayAppDotNETAppLifetime.Exit,
            Node = ControlMap.UpdateConfirmation.ID
        };
    });

    /// <summary>
    /// Shows the in-flyout confirmation and runs <paramref name="onConfirmed"/> once it is confirmed. A null
    /// <paramref name="cancelText"/> shows a single-button message; a newer confirmation replaces the current one.
    /// </summary>
    private void ShowConfirmOverlay(
        string title,
        string message,
        string okText,
        string? cancelText,
        Action? onConfirmed = null)
    {
        if (_confirmOverlay is not { } overlay) return;

        ConfirmAsync(overlay, title, message, okText, cancelText, onConfirmed)
            .ForgetLogged("BrightnessFlyoutWindow.ShowConfirmOverlay");
    }

    private static async Task ConfirmAsync(
        TrayAppDotNETConfirmOverlay overlay,
        string title,
        string message,
        string okText,
        string? cancelText,
        Action? onConfirmed)
    {
        if (await overlay.ShowAsync(title, message, okText, cancelText)) onConfirmed?.Invoke();
    }

    private void OnSliderSyncPressed(FlyoutSlider slider, MonitorInfo monitor, PointerPressedEventArgs args)
    {
        if (_settings is not { } settings || settings.FlyoutSliderSyncGesture == SliderSyncGesture.Disabled
            || !slider.IsEffectivelyEnabled || args.Pointer.Type != PointerType.Mouse) return;

        SliderSyncGesture gesture = (args.GetCurrentPoint(slider).Properties.PointerUpdateKind, args.KeyModifiers) switch
        {
            (PointerUpdateKind.LeftButtonPressed, KeyModifiers.Control) => SliderSyncGesture.ControlLeftClick,
            (PointerUpdateKind.LeftButtonPressed, KeyModifiers.Alt) => SliderSyncGesture.AltLeftClick,
            (PointerUpdateKind.LeftButtonPressed, KeyModifiers.Shift) => SliderSyncGesture.ShiftLeftClick,
            (PointerUpdateKind.RightButtonPressed, KeyModifiers.Control) => SliderSyncGesture.ControlRightClick,
            (PointerUpdateKind.RightButtonPressed, KeyModifiers.Alt) => SliderSyncGesture.AltRightClick,
            (PointerUpdateKind.RightButtonPressed, KeyModifiers.Shift) => SliderSyncGesture.ShiftRightClick,
            _ => SliderSyncGesture.Disabled
        };
        if (gesture != settings.FlyoutSliderSyncGesture) return;

        args.Handled = true;
        args.PreventGestureRecognition();
        if (slider.IsUserAdjusting) return;
        slider.Focus();

        BrightnessLevels peers = new();
        foreach (MonitorInfo other in Monitors)
        {
            if (ReferenceEquals(other, monitor) || !CanEditSlider(other)) continue;
            peers.Add(SliderSyncValue(other));
        }

        if (peers.Resolve(settings.FlyoutSliderSyncMode) is not double target
            || Math.Round(target) == SliderSyncValue(monitor)) return;

        BeginSliderGesture(monitor);
        try { ApplyMonitorSliderValue(slider, monitor, target); }
        finally { CompleteSliderGesture(monitor); }
    }

    // In offset mode the curve adds its offset to the slider value. Copying the result would add it twice.
    private double SliderSyncValue(MonitorInfo monitor) =>
        !IsCurveAbsoluteMode && monitor.SliderState == SliderState.CurveActive
            ? monitor.LastUserBrightness
            : DisplayBrightness(monitor);

    private void OnSliderValueChanged(FlyoutSlider slider, MonitorInfo monitor, double value)
    {
        if (monitor.IsNightLight)
        {
            ApplyNightLightSliderValue(slider, value);
            return;
        }

        ApplyMonitorSliderValue(slider, monitor, value);
        FlushDeferredManualCurveOverrideResync(monitor);
    }

    private double ApplyMonitorSliderValue(FlyoutSlider? slider, MonitorInfo monitor, double value)
    {
        BrightnessChanged = true;
        BrightnessUpdated?.Invoke();

        double target = Math.Min(
            BrightnessSliderMath.NormalizeManualPercent(value, SliderFloor(monitor)),
            SliderCeiling(monitor));
        if (slider != null && Math.Abs(slider.Value - target) >= 0.001)
            slider.Value = target;

        bool shouldWriteModel = Math.Abs(monitor.Brightness - target) >= 0.001
                                || Math.Abs(monitor.LastUserBrightness - target) >= 0.001;
        if (shouldWriteModel)
            monitor.Brightness = target;

        if (monitor.IsMaster && _masterSliderGesturePrepared && shouldWriteModel)
            ApplyMasterToEnabledMonitors();

        return target;
    }

    private void ApplyBrightnessCurveImmediatelyIfActive()
    {
        if (!IsBrightnessCurveEnabled) return;
        _curveService.Evaluate(true);
    }

    private void ApplyNightLightSliderValue(FlyoutSlider? slider, double value)
    {
        double target = ApplyMonitorSliderValue(slider, NightLightMonitor, value);
        ApplyManualNightLightStrength(target);
        FlushDeferredManualCurveOverrideResync(NightLightMonitor);
    }

    private void ApplyManualNightLightStrength(double sliderTarget)
    {
        if (!NightLightProvider.IsSupported()) return;
        bool isNightLightActive = _isNightLightActive && NightLightProvider.IsEnabled();
        if (!ShouldApplyManualNightLightStrength(
                IsNightLightCurveEnabled,
                _isInCurveDisabledPeriod,
                NightLightMonitor.IsCurveReleased,
                isNightLightActive))
            return;

        int nightLightTarget = FlipIfNightLightInverted((int)sliderTarget);
        NightLightProvider.SetStrength(nightLightTarget);
    }

    internal static bool ShouldApplyManualNightLightStrength(
        bool isNightLightCurveEnabled,
        bool isInCurveDisabledPeriod,
        bool isNightLightCurveReleased,
        bool isNightLightActive)
    {
        if (!isNightLightActive) return false;
        if (!isNightLightCurveEnabled) return true;
        if (isInCurveDisabledPeriod) return true;
        return isNightLightCurveReleased;
    }

    private void BeginSliderGesture(MonitorInfo monitor)
    {
        monitor.IsDragging = true;
        DisengageCurveForUserAdjustment(monitor, replayCurrentSliderValue: false);
        if (monitor.IsMaster) BeginMasterSliderGesture();
    }

    private void CompleteSliderGesture(MonitorInfo monitor)
    {
        monitor.IsDragging = false;
        if (monitor.IsMaster) _masterSliderGesturePrepared = false;
        FlushDeferredManualCurveOverrideResync(monitor);
        CheckAndUpdateUnsavedChanges();

        // A rebuild asked for during the gesture waited for it; otherwise the rows only need fresh values
        if (!IsRebuildPending)
        {
            RefreshSliderRowVisuals();
            return;
        }

        FlushPendingRebuild();
    }

    private void BeginMasterSliderGesture()
    {
        if (_masterSliderGesturePrepared) return;
        CanonicalizeMonitorBaselinesForMasterGesture();
        CaptureOffsetsFromMaster();
        _masterSliderGesturePrepared = true;
    }

    private void CanonicalizeMonitorBaselinesForMasterGesture()
    {
        bool preserve = _settings?.PreserveMasterSliderOffsets == true;
        bool suspendForCurve = IsBrightnessCurveEnabled
                               && (_isInCurveDisabledPeriod || MasterMonitor.IsCurveReleased);
        IDisposable? hardwareWriteSuspension = suspendForCurve ? _monitorService.SuspendHardwareWrites() : null;
        bool wasSuppressingPropagation = _suppressPropagation;
        _suppressPropagation = true;
        try
        {
            foreach (MonitorInfo monitor in Monitors)
            {
                if (!monitor.IsParticipatingInMaster || IsCurveHeldUnderManualMaster(monitor)) continue;

                double source = preserve ? monitor.VirtualBrightness : monitor.LastUserBrightness;
                double roundedSource = BrightnessSliderMath.RoundManualPercent(source);
                double sliderBrightness = BrightnessSliderMath.ClampPercent(roundedSource, SliderFloor(monitor));

                monitor.Brightness = sliderBrightness;
                monitor.LastUserBrightness = sliderBrightness;
                monitor.VirtualBrightness = preserve ? roundedSource : sliderBrightness;
                UpdateVisibleMonitorSliderValue(monitor, sliderBrightness);
            }

            double masterBrightness =
                BrightnessSliderMath.ClampPercent(ComputeMasterFromEnabledIndividuals(), SliderFloor(MasterMonitor));
            MasterMonitor.Brightness = masterBrightness;
            MasterMonitor.LastUserBrightness = masterBrightness;
            MasterMonitor.VirtualBrightness = masterBrightness;
            UpdateVisibleMonitorSliderValue(MasterMonitor, masterBrightness);
        }
        finally
        {
            hardwareWriteSuspension?.Dispose();
            _suppressPropagation = wasSuppressingPropagation;
        }
    }

    private void OnMonitorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsWindowAlive) return;
        if (e.PropertyName == nameof(MonitorInfo.EffectiveRoundedBrightness))
        {
            BrightnessUpdated?.Invoke();
            RefreshSliderRowVisuals();
        }

        if (e.PropertyName is nameof(MonitorInfo.CurveTargetBrightness)
            or nameof(MonitorInfo.HasCurveTargetBrightness))
        {
            RefreshSliderRowVisuals();
            return;
        }

        if (e.PropertyName is not (nameof(MonitorInfo.Brightness)
            or nameof(MonitorInfo.IsPoweredOn)
            or nameof(MonitorInfo.SliderState)))
            return;

        if (e.PropertyName == nameof(MonitorInfo.Brightness)
            && !_suppressPropagation
            && (!IsBrightnessCurveEnabled || _isInCurveDisabledPeriod || !IsCurveAbsoluteMode ||
                MasterMonitor.IsCurveReleased))
        {
            _suppressPropagation = true;
            try
            {
                if (ReferenceEquals(sender, MasterMonitor))
                {
                    if (!MasterMonitor.IsDragging)
                        ApplyMasterToEnabledMonitors();
                }
                else
                    UpdateMasterFromEnabledIndividuals();
            }
            finally
            {
                _suppressPropagation = false;
            }
        }

        if (e.PropertyName == nameof(MonitorInfo.SliderState)
            && sender is MonitorInfo stateChanged)
        {
            if (!ReferenceEquals(sender, MasterMonitor))
            {
                if (!_suppressPropagation)
                {
                    _suppressPropagation = true;
                    // A row failing, recovering, or changing curve mode changes which rows the master shows, not intent
                    try { UpdateMasterFromEnabledIndividuals(isUserIntent: false); }
                    finally { _suppressPropagation = false; }
                }

                SyncMasterCurveModeFromIndividuals();
            }

            UpdateCurveStopwatchVisibility(stateChanged);
        }

        if (e.PropertyName == nameof(MonitorInfo.Brightness)
            && IsBrightnessCurveEnabled
            && !IsCurveAbsoluteMode
            && !_isInCurveDisabledPeriod)
            _curveService.RequestEvaluation();

        CheckAndUpdateUnsavedChanges();
        RefreshOrRebuildForMonitorChange(e.PropertyName);
    }

    private void OnNightLightPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsWindowAlive) return;
        if (e.PropertyName == nameof(MonitorInfo.EffectiveRoundedBrightness))
        {
            BrightnessUpdated?.Invoke();
            RefreshSliderRowVisuals();
            return;
        }

        if (e.PropertyName is nameof(MonitorInfo.CurveTargetBrightness)
            or nameof(MonitorInfo.HasCurveTargetBrightness))
        {
            RefreshSliderRowVisuals();
            return;
        }

        if (e.PropertyName == nameof(MonitorInfo.SliderState))
        {
            UpdateCurveStopwatchVisibility(NightLightMonitor);
            RefreshOrRebuildForMonitorChange(e.PropertyName);
            return;
        }

        if (e.PropertyName != nameof(MonitorInfo.Brightness)) return;

        if (IsNightLightCurveEnabled && !IsCurveAbsoluteMode && !_isInCurveDisabledPeriod)
            _curveService.RequestEvaluation();

        CheckAndUpdateUnsavedChanges();
        RefreshSliderRowVisuals();
    }

    private void OnMonitorsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!IsWindowAlive) return;
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                if (e.NewItems != null)
                {
                    foreach (MonitorInfo monitor in e.NewItems.OfType<MonitorInfo>())
                        AttachMonitor(monitor);
                }

                break;

            case NotifyCollectionChangedAction.Remove:
                if (e.OldItems != null)
                {
                    foreach (MonitorInfo monitor in e.OldItems.OfType<MonitorInfo>())
                        DetachMonitor(monitor);
                }

                break;

            case NotifyCollectionChangedAction.Replace:
                if (e.OldItems != null)
                {
                    foreach (MonitorInfo monitor in e.OldItems.OfType<MonitorInfo>())
                        DetachMonitor(monitor);
                }

                if (e.NewItems != null)
                {
                    foreach (MonitorInfo monitor in e.NewItems.OfType<MonitorInfo>())
                        AttachMonitor(monitor);
                }

                break;

            case NotifyCollectionChangedAction.Move:
                if (e is { OldStartingIndex: >= 0, NewStartingIndex: >= 0 }
                    && e.OldStartingIndex != e.NewStartingIndex)
                {
                    int masterIndex = AllItems.IndexOf(MasterMonitor);
                    if (masterIndex < 0) masterIndex = AllItems.Count;
                    if (e.OldStartingIndex < masterIndex && e.NewStartingIndex < masterIndex)
                        AllItems.Move(e.OldStartingIndex, e.NewStartingIndex);
                }

                break;

            case NotifyCollectionChangedAction.Reset:
                foreach (MonitorInfo monitor in MasterMonitor.Dependents.ToList())
                    DetachMonitor(monitor);
                foreach (MonitorInfo monitor in Monitors)
                    AttachMonitor(monitor);
                break;
        }

        CheckAndUpdateUnsavedChanges();
        BrightnessUpdated?.Invoke();
        QueueRebuild();
    }

    private void OnInitialMonitorEnrollmentRefreshed()
    {
        if (!IsWindowAlive) return;
        if (!_awaitingInitialAsyncMonitorEnrollment || Monitors.Count == 0) return;
        _awaitingInitialAsyncMonitorEnrollment = false;
        _suppressPropagation = true;
        try
        {
            RebaseInitialMonitorEnrollment();
        }
        finally
        {
            _suppressPropagation = false;
        }
    }

    private void AttachMonitor(MonitorInfo monitor)
    {
        if (MasterMonitor.Dependents.Contains(monitor)) return;

        MasterMonitor.Dependents.Add(monitor);
        int masterIndex = AllItems.IndexOf(MasterMonitor);
        if (masterIndex < 0) AllItems.Add(monitor);
        else AllItems.Insert(masterIndex, monitor);

        SubscribeMonitor(monitor);
        _suppressPropagation = true;
        try
        {
            bool restoringDisconnected = _monitorService.IsRestoringDisconnectedMonitor(monitor);
            bool restoreBrightnessProfile = _isBrightnessCurveEnabled || _settings?.ApplyBrightnessOnStartup == true
                || _monitorService.ShouldRestoreDisconnectedMonitorProfile(monitor);
            if (restoreBrightnessProfile && !restoringDisconnected)
            {
                IDisposable? hardwareWriteSuspension = _isBrightnessCurveEnabled
                    ? _monitorService.SuspendHardwareWrites()
                    : null;
                try
                {
                    _profileManager.ApplyCurrentProfile([monitor], includeBrightness: true);
                    RestorePersistedCurveReleaseState(monitor);
                }
                finally { hardwareWriteSuspension?.Dispose(); }
            }

            if (_awaitingInitialAsyncMonitorEnrollment)
            {
                // MonitorService publishes cold-start rows one at a time before MonitorsRefreshed. Rebase the
                // complete partial set after each profile restore so the curve subscriber never observes the first
                // row offset against persisted LastMasterBrightness.
                RebaseInitialMonitorEnrollment();
            }
            else
            {
                if (!restoringDisconnected)
                    InitializeOffsetFromMaster(monitor);
                UpdateMasterFromEnabledIndividuals(isUserIntent: false);
            }
        }
        finally
        {
            _suppressPropagation = false;
        }

        // A stopwatch that ran out while the display was away still ends its manual override
        if (RestoreCurveStopwatchForMonitor(monitor, saveExpired: true)) ReengageAfterCurveStopwatch(monitor);
        UpdateCurveStopwatchVisibility(monitor);
        StartCurveStopwatchTimerIfNeeded();
    }

    private void DetachMonitor(MonitorInfo monitor)
    {
        _deferredManualCurveOverrideResync.Remove(monitor);
        UnsubscribeMonitor(monitor);
        MasterMonitor.Dependents.Remove(monitor);
        AllItems.Remove(monitor);
        _suppressPropagation = true;
        try { UpdateMasterFromEnabledIndividuals(isUserIntent: false); }
        finally { _suppressPropagation = false; }
    }

    private void SubscribeMonitor(MonitorInfo monitor)
    {
        if (!_subscribedMonitors.Add(monitor)) return;
        monitor.PropertyChanged += OnMonitorPropertyChanged;
    }

    private void UnsubscribeMonitor(MonitorInfo monitor)
    {
        if (!_subscribedMonitors.Remove(monitor)) return;
        monitor.PropertyChanged -= OnMonitorPropertyChanged;
    }

    private void UnsubscribeAllMonitors()
    {
        foreach (MonitorInfo monitor in _subscribedMonitors.ToArray())
            monitor.PropertyChanged -= OnMonitorPropertyChanged;
        _subscribedMonitors.Clear();
    }

    private void OnSelectedProfileChanged(int newIndex)
    {
        if (!IsWindowAlive) return;
        _monitorService.DiscardDisconnectedMonitorIntent();
        foreach (ProfileButtonItem item in ProfileButtons)
            item.IsSelected = item.Index == newIndex;
        ClearPreviewDateCurve();
        ClearProfilePreview();
        CheckAndUpdateUnsavedChanges();
        _curveService.Evaluate(true);
        QueueRebuild();
    }

    private void OnProfilesListChanged()
    {
        if (!IsWindowAlive) return;
        _monitorService.DiscardDisconnectedMonitorIntent();
        ClearPreviewDateCurve();
        BuildProfileButtonItems();
        QueueRebuild();
    }

    private void UpdateSaveButtonState(bool hasUnsavedChanges)
    {
        if (!IsWindowAlive) return;
        if (_hasUnsavedChanges == hasUnsavedChanges) return;
        _hasUnsavedChanges = hasUnsavedChanges;
        OnPropertyChanged(nameof(HasUnsavedChanges));
        QueueRebuild();
    }

    private void CheckAndUpdateUnsavedChanges()
    {
        MasterSliderMode mode = CurrentMasterSliderMode;
        int nightlight = FlipIfNightLightInverted(NightLightMonitor.RoundedBrightness);
        bool isAnySliderDragging = IsAnySliderGestureActive();
        if (CanAutosaveProfile(_settings?.AutosaveProfiles == true, isAnySliderDragging)
            && _profileManager.HasPendingChanges(Monitors, mode, nightlight))
            _profileManager.SaveCurrentState(Monitors, mode, nightlight);

        _profileManager.CheckForUnsavedChanges(Monitors, mode, nightlight);
    }

    internal static bool CanAutosaveProfile(bool autosaveEnabled, bool isAnySliderDragging) =>
        autosaveEnabled && !isAnySliderDragging;

    private void SelectProfileApplyingMode(int index)
    {
        if (index < 0 || index >= _profileManager.Profiles.Profiles.Count) return;
        if (IsAnySliderGestureActive())
        {
            TADNLog.Log($"BrightnessFlyoutWindow.SelectProfileApplyingMode({index}) skipped: drag in progress");
            return;
        }

        if (_settings != null)
        {
            MasterSliderMode profileMode = _profileManager.Profiles.Profiles[index].MasterSliderMode;
            if (_settings.MasterSliderMode != profileMode)
            {
                _settings.MasterSliderMode = profileMode;
                _settings.Save();
            }
        }

        IDisposable? hardwareWriteSuspension = IsBrightnessCurveEnabled
            ? _monitorService.SuspendHardwareWrites()
            : null;
        try
        {
            using (NightLightMonitor.SuspendNotifications())
            {
                _profileManager.SelectProfile(
                    index,
                    Monitors,
                    strength => NightLightMonitor.Brightness = FlipIfNightLightInverted(strength));
            }

            SynchronizePersistedCurveReleaseStates();
            UpdateMasterFromEnabledIndividuals();
        }
        finally
        {
            hardwareWriteSuspension?.Dispose();
        }

        QueueRebuild();
    }

    private void SaveCurrentProfile()
    {
        _profileManager.SaveCurrentState(
            Monitors,
            CurrentMasterSliderMode,
            FlipIfNightLightInverted(NightLightMonitor.RoundedBrightness));
        CheckAndUpdateUnsavedChanges();
        RebuildNow();
    }

    private void ShowProfilePreview(int profileIndex)
    {
        if (profileIndex < 0 || profileIndex >= _profileManager.Profiles.Profiles.Count) return;
        if (profileIndex == _profileManager.SelectedIndex)
        {
            ClearProfilePreview();
            return;
        }

        if (_previewedProfileIndex == profileIndex) return;

        BrightnessProfile profile = _profileManager.Profiles.Profiles[profileIndex];
        _previewedProfileIndex = profileIndex;
        MasterMonitor.PreviewBrightness = ComputeMasterPreviewForProfile(profile);
        MasterMonitor.PreviewEnablementDiffers = false;
        MasterMonitor.ShowPreview = true;

        foreach (MonitorInfo monitor in Monitors)
        {
            MonitorState? state = ProfileManager.FindStateForMonitor(profile.MonitorStates, monitor);
            if (state == null)
            {
                monitor.ShowPreview = false;
                monitor.PreviewEnablementDiffers = false;
                continue;
            }

            monitor.PreviewBrightness = state.Brightness;
            monitor.PreviewEnablementDiffers = state.IsSliderEnabled != (monitor.SliderState != SliderState.Disabled);
            monitor.ShowPreview = true;
        }

        RefreshProfilePreviewVisuals();
    }

    private void ClearProfilePreview()
    {
        if (_previewedProfileIndex < 0) return;
        _previewedProfileIndex = -1;
        MasterMonitor.ShowPreview = false;
        MasterMonitor.PreviewEnablementDiffers = false;
        foreach (MonitorInfo monitor in Monitors)
        {
            monitor.ShowPreview = false;
            monitor.PreviewEnablementDiffers = false;
        }

        RefreshProfilePreviewVisuals();
    }

    private void AttachProfilePreviewHandlers(Border button, int profileIndex, UIResourceScope resources)
    {
        EventHandler<PointerEventArgs> entered = (_, _) => ShowProfilePreview(profileIndex);
        EventHandler<PointerEventArgs> exited = (_, _) => ClearProfilePreviewFromButton(profileIndex, button);
        button.PointerEntered += entered;
        resources.Add(() => button.PointerEntered -= entered);
        button.PointerExited += exited;
        resources.Add(() => button.PointerExited -= exited);
    }

    private void ClearProfilePreviewFromButton(int profileIndex, Border button)
    {
        if (_previewedProfileIndex != profileIndex) return;
        if (button.IsPointerOver) return;

        ClearProfilePreview();
    }

    private void RefreshProfilePreviewVisuals()
        => RefreshSliderRowVisuals();

    private void RefreshOrRebuildForMonitorChange(string? propertyName)
    {
        if (propertyName == nameof(MonitorInfo.Brightness))
        {
            RefreshSliderRowVisuals();
            return;
        }

        if (propertyName == nameof(MonitorInfo.SliderState) && IsAnySliderGestureActive())
        {
            QueueRebuild();
            RefreshSliderRowVisuals();
            return;
        }

        RebuildNow();
    }

    private bool IsAnySliderGestureActive()
    {
        if (MasterMonitor.IsDragging || NightLightMonitor.IsDragging) return true;
        ObservableCollection<MonitorInfo> monitors = Monitors;
        for (int i = 0; i < monitors.Count; i++)
        {
            if (monitors[i].IsDragging) return true;
        }

        return false;
    }

    /// <summary>
    /// A rebuild replaces the curve stopwatch minutes box, and its focus loss would commit the partly typed
    /// minutes, so rebuilds wait while the active flyout holds an uncommitted stopwatch edit.
    /// </summary>
    private bool IsCurveStopwatchTextEditPending() =>
        HasPendingCurveStopwatchTextEdit(IsActive, _visualState?.CurveStopwatchBoxes ?? []);

    internal static bool HasPendingCurveStopwatchTextEdit(
        bool isWindowActive,
        IEnumerable<SettingsNumberBox> curveStopwatchBoxes) =>
        isWindowActive && curveStopwatchBoxes.Any(box => box.IsEditingText);

    private void RefreshSliderRowVisuals()
    {
        if (_profilePreviewRows.Count == 0) return;

        bool isLight = BrightnessAppTheme.ResolveIsLight(_settings, _theme);
        SettingsPalette settingsPalette = AppSettingsPalette.CreateForFlyout(_theme, _settings, isLight);
        FlyoutControlPalette palette = CreateFlyoutPalette(_theme, _settings, settingsPalette, isLight);

        foreach ((MonitorInfo monitor, ProfilePreviewRowVisuals visuals) in _profilePreviewRows)
        {
            bool curveDrivenWithTarget = monitor is
                { SliderState: SliderState.CurveActive, HasCurveTargetBrightness: true };

            if (!monitor.IsDragging)
                visuals.Slider.Value = monitor.Brightness;
            visuals.Slider.ProgressColor = monitor.IsNightLight
                ? _theme.ResolveEnvironmentalNightLightCurve(_settings, isLight)
                : IsSubdarkOnlyRow(monitor)
                    ? _theme.ResolveSubdarkSliderProgress(_settings, isLight)
                    : palette.SliderProgress;
            visuals.Slider.IndicatorColor = monitor.IsNightLight
                ? _theme.ResolveEnvironmentalNightLightCurve(_settings, isLight)
                : _theme.ResolveEnvironmentalBrightnessCurve(_settings, isLight);
            visuals.Slider.ProgressValueOverride = curveDrivenWithTarget ? monitor.CurveTargetBrightness : null;
            visuals.Slider.ProgressOverrideColor = curveDrivenWithTarget ? palette.SliderProgress : null;
            visuals.Slider.PreviewValue = monitor.ShowPreview ? monitor.PreviewBrightness : null;
            visuals.Slider.IndicatorValue = ShouldShowCurveIndicator(monitor) ? monitor.CurveTargetBrightness : null;
            visuals.Slider.IndicatorOpacity = monitor.IsCurveSleeping ? 0.45 : 1.0;
            visuals.Slider.ThumbOpacity = curveDrivenWithTarget && IsCurveAbsoluteMode ? 0.4 : 1.0;
            visuals.Slider.IsEnabled = CanEditSlider(monitor);
            visuals.Value.Text = ValueText(monitor);
            visuals.Row.Opacity = RowOpacity(monitor);
            ApplyCurveModeButtonVisual(monitor, visuals.CurveModeButton);
        }
    }

    private double ComputeMasterPreviewForProfile(BrightnessProfile profile)
    {
        BrightnessLevels levels = new();
        foreach (MonitorInfo monitor in Monitors)
        {
            if (!monitor.IsHardwareFunctional) continue;
            MonitorState? state = ProfileManager.FindStateForMonitor(profile.MonitorStates, monitor);
            levels.Add(state?.Brightness ?? monitor.RoundedBrightness);
        }

        return levels.Resolve(profile.MasterSliderMode) ?? MasterMonitor.Brightness;
    }

    private void ApplyMasterToEnabledMonitors()
    {
        bool suspendForCurve = IsBrightnessCurveEnabled
                               && (_isInCurveDisabledPeriod || MasterMonitor.IsCurveReleased);
        IDisposable? hardwareWriteSuspension = suspendForCurve ? _monitorService.SuspendHardwareWrites() : null;
        bool wasSuppressingPropagation = _suppressPropagation;
        _suppressPropagation = true;
        double masterBrightness = MasterMonitor.Brightness;
        try
        {
            foreach (MonitorInfo monitor in Monitors)
            {
                if (!monitor.IsParticipatingInMaster || IsCurveHeldUnderManualMaster(monitor)) continue;
                double unclamped = masterBrightness + monitor.Offset;
                double clamped = BrightnessSliderMath.ClampPercent(unclamped, SliderFloor(monitor));
                monitor.Brightness = clamped;
                monitor.VirtualBrightness = unclamped;
                UpdateVisibleMonitorSliderValue(monitor, clamped);
                if (suspendForCurve)
                    _monitorService.EnqueueUserBrightness(monitor, monitor.RoundedBrightness);
            }
        }
        finally
        {
            hardwareWriteSuspension?.Dispose();
            _suppressPropagation = wasSuppressingPropagation;
        }
    }

    private void UpdateVisibleMonitorSliderValue(MonitorInfo monitor, double value)
    {
        if (!_profilePreviewRows.TryGetValue(monitor, out ProfilePreviewRowVisuals? visuals)) return;

        if (Math.Abs(visuals.Slider.Value - value) < 0.001) return;
        visuals.Slider.Value = value;
    }

    /// <summary>
    /// Recomputes the master row from the individual rows.
    /// </summary>
    /// <param name="isUserIntent">
    /// False when monitors failed, recovered, attached, or detached. Availability is not brightness intent,
    /// so the master's manual value and the curve auto re-engage target stay where the user left them.
    /// </param>
    private void UpdateMasterFromEnabledIndividuals(bool isUserIntent = true)
    {
        double next = ComputeMasterFromEnabledIndividuals();
        bool wasSuppressingPropagation = _suppressPropagation;
        _suppressPropagation = true;
        try
        {
            if (isUserIntent) MasterMonitor.Brightness = next;
            else MasterMonitor.SyncBrightnessFromIndividuals(next);
            UpdateVisibleMonitorSliderValue(MasterMonitor, next);
        }
        finally
        {
            _suppressPropagation = wasSuppressingPropagation;
        }
    }

    /// <summary>
    /// Aggregates the rows the master moves. While the master is in manual mode, rows the curve still drives are left
    /// out, so the master shows the manual rows it controls rather than the curve rows' parked slider values.
    /// </summary>
    private double ComputeMasterFromEnabledIndividuals() =>
        BrightnessSliderMath.ComputeMasterPercent(
            Monitors.Where(monitor => !IsCurveHeldUnderManualMaster(monitor)),
            CurrentMasterSliderMode,
            MasterMonitor.Brightness);

    private void RebaseInitialMonitorEnrollment()
    {
        double masterBrightness = BrightnessSliderMath.RebaseInitialEnrollmentOffsets(
            Monitors,
            CurrentMasterSliderMode,
            MasterMonitor.Brightness,
            _settings?.PreserveMasterSliderOffsets == true);
        MasterMonitor.Brightness = masterBrightness;
        UpdateVisibleMonitorSliderValue(MasterMonitor, masterBrightness);
    }

    private void CaptureOffsetsFromMaster(bool skipManualOverrides = false)
    {
        bool preserve = _settings?.PreserveMasterSliderOffsets == true;
        foreach (MonitorInfo monitor in Monitors)
        {
            if (skipManualOverrides && monitor.IsCurveReleased) continue;
            // A curve-driven row keeps the offset it follows the curve by; the manual master does not move it
            if (IsCurveHeldUnderManualMaster(monitor)) continue;
            double source = preserve ? monitor.VirtualBrightness : monitor.LastUserBrightness;
            monitor.Offset = source - MasterMonitor.LastUserBrightness;
        }
    }

    private void InitializeOffsetFromMaster(MonitorInfo monitor)
    {
        bool preserve = _settings?.PreserveMasterSliderOffsets == true;
        double source = preserve ? monitor.VirtualBrightness : monitor.LastUserBrightness;
        monitor.Offset = source - MasterMonitor.LastUserBrightness;
    }

    private MasterSliderMode CurrentMasterSliderMode =>
        _settings?.MasterSliderMode ?? MasterSliderMode.Average;

    private void SyncSettingsToSelectedProfileMode()
    {
        if (_settings == null) return;
        int index = _profileManager.SelectedIndex;
        if (index < 0 || index >= _profileManager.Profiles.Profiles.Count) return;

        MasterSliderMode profileMode = _profileManager.Profiles.Profiles[index].MasterSliderMode;
        if (_settings.MasterSliderMode == profileMode) return;

        _settings.MasterSliderMode = profileMode;
        _settings.Save();
    }

    private void OnSettingsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!IsWindowAlive) return;
        // A settings save is not brightness intent; only a master slider mode change moves the master value
        if (ComputeMasterFromEnabledIndividuals() != MasterMonitor.Brightness) UpdateMasterFromEnabledIndividuals();
        int providerStrength = NightLightProvider.IsSupported() ? NightLightProvider.GetStrength() : 0;
        int displayValue = FlipIfNightLightInverted(providerStrength);
        if (NightLightMonitor.RoundedBrightness != displayValue) NightLightMonitor.Brightness = displayValue;
        _isNightLightActive = NightLightProvider.IsSupported() && NightLightProvider.IsEnabled();

        Docking.RedockIfUndockingDisabled();
        UpdateAllCurveStopwatchVisibility(true);
        _curveService.Start();
        _curveService.Evaluate();
        QueueRebuild();
    });

    private void OnMonitorIconClick(MonitorInfo monitor)
    {
        if (monitor.IsNightLight)
        {
            ToggleNightLightState();
            return;
        }

        bool canAttemptFailedHardPowerOff = monitor is
        {
            IsMaster: false,
            WasEverDDCCapable: true,
            SupportsPowerControl: true,
            IsFailed: true
        };
        bool canAttemptDegradedHardPowerOff = monitor is
        {
            IsMaster: false,
            WasEverDDCCapable: true,
            SupportsPowerControl: true,
            IsReadDegraded: true
        } && _settings?.AllowBlindDDCWritesDuringDegradedState == true;
        if ((canAttemptFailedHardPowerOff || canAttemptDegradedHardPowerOff) && IsControlDown())
        {
            if (_settings is { HasAcknowledgedHardPowerOffWarning: false })
            {
                ShowConfirmOverlay(
                    L(nameof(AppStrings.Flyout_HardPowerOff_Title)),
                    L(nameof(AppStrings.Flyout_HardPowerOff_WarningText)),
                    L(nameof(AppStrings.Flyout_HardPowerOff_Confirm)),
                    L(nameof(AppStrings.Flyout_HardPowerOff_Abort)),
                    () =>
                    {
                        if (_settings != null)
                        {
                            _settings.HasAcknowledgedHardPowerOffWarning = true;
                            _settings.Save();
                        }

                        RunHardPowerOff(monitor);
                    });
                return;
            }

            RunHardPowerOff(monitor);
            return;
        }

        if (monitor.IsMaster)
        {
            if (IsControlDown()) SyncAllToHighestIndividual();
            else SyncAllIndividualsToMaster();
            return;
        }

        SliderState previous = monitor.SliderState;
        monitor.SliderState = previous == SliderState.Disabled
            ? SliderStateMachine.OnUserToggleOn(previous, IsBrightnessCurveEnabled, _isInCurveDisabledPeriod)
            : SliderStateMachine.OnUserToggleOff(previous);

        if (previous == SliderState.Disabled && monitor.IsCurveDriven)
            _curveService.Evaluate(true);
    }

    private void ToggleNightLightState()
    {
        if (!NightLightProvider.IsSupported()) return;

        bool wasEnabled = NightLightProvider.IsEnabled();
        int? enableStrength = wasEnabled ? null : _curveService.GetNightLightCurveStrengthForEnable();
        NightLightProvider.SetEnabled(
            !wasEnabled,
            enableStrength,
            !enableStrength.HasValue);
        _isNightLightActive = NightLightProvider.IsEnabled();
        if (_isNightLightActive)
            SyncNightLightSliderFromProvider();
        OnPropertyChanged(nameof(IsNightLightActive));
        if (_isNightLightActive && enableStrength.HasValue)
            _curveService.Evaluate(true);
        RebuildNow();
    }

    private void RunHardPowerOff(MonitorInfo monitor)
    {
        if (!IsWindowAlive) return;
        string EDIDSerial = monitor.EDIDSerial;
        string? lastDDCError = monitor.LastDDCError;
        MonitorService monitorService = _monitorService;
        WeakReference<BrightnessFlyoutWindow> windowReference = new(this);
        CancellationToken cancellationToken = WindowResources.CancellationToken;
        ShowConfirmOverlay(
            L(nameof(AppStrings.Flyout_HardPowerOff_Title)),
            L(nameof(AppStrings.Flyout_HardPowerOff_InProgress)),
            L(nameof(AppStrings.Common_OK)),
            cancelText: null);

        Task.Run(() =>
        {
            if (cancellationToken.IsCancellationRequested) return;
            bool ok;
            string? error;
            try
            {
                ok = monitorService.TryHardPowerOffByEDIDSerial(EDIDSerial, out error);
            }
            catch (Exception ex)
            {
                TADNLog.Log($"BrightnessFlyoutWindow.RunHardPowerOff: {ex.Message}");
                ok = false;
                error = ex.Message;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (cancellationToken.IsCancellationRequested ||
                    !windowReference.TryGetTarget(out BrightnessFlyoutWindow? window) ||
                    !window.IsWindowAlive)
                    return;
                string message = ok
                    ? L(nameof(AppStrings.Flyout_HardPowerOff_Success))
                    : string.Format(
                        CultureInfo.CurrentCulture,
                        L(nameof(AppStrings.Flyout_HardPowerOff_FailedFormat)),
                        !string.IsNullOrWhiteSpace(error)
                            ? error
                            : lastDDCError ?? L(nameof(AppStrings.Flyout_HardPowerOff_NoResponseDetail)));
                window.ShowConfirmOverlay(
                    L(nameof(AppStrings.Flyout_HardPowerOff_Title)),
                    message,
                    L(nameof(AppStrings.Common_OK)),
                    cancelText: null);
            });
        }).ForgetLogged("BrightnessFlyoutWindow.RunHardPowerOff");
    }

    private void ToggleCurveForRow(MonitorInfo monitor)
    {
        if (monitor.IsMaster) IsBrightnessCurveEnabled = !IsBrightnessCurveEnabled;
        else if (monitor.IsNightLight) IsNightLightCurveEnabled = !IsNightLightCurveEnabled;
    }

    private void ToggleCurveModeForRow(MonitorInfo monitor)
    {
        if (!ShouldShowCurveModeButton(RowCurveEnabled(monitor), monitor.SliderState)) return;

        switch (monitor.SliderState)
        {
            case SliderState.CurveReleased:
                ReengageCurveReleasedMonitor(monitor);
                if (monitor.IsMaster) ReengageIndividualBrightnessCurveOverridesFromMaster();
                UpdateCurveStopwatchVisibility(monitor);
                _curveService.Evaluate(true);
                RebuildNow();
                break;
            case SliderState.CurveActive:
            case SliderState.CurveSleeping:
                ReleaseCurveControlForManualOverride(monitor, replayCurrentSliderValue: true);
                break;
        }
    }

    private void ToggleEnvironmentalCurves()
    {
        bool target = !(IsBrightnessCurveEnabled || IsNightLightCurveEnabled);
        IsBrightnessCurveEnabled = target;
        IsNightLightCurveEnabled = target;
    }

    private void PowerOffFooterTargets()
    {
        bool onlyEnabled = _settings?.FooterPowerButtonOnlyEnabledMonitors ?? false;
        foreach (MonitorInfo monitor in Monitors)
        {
            if (onlyEnabled && !monitor.IsParticipatingInMaster) continue;
            if (!monitor.SupportsPowerControl) continue;
            _monitorService.SetPowerStateAsync(monitor, on: false)
                .ForgetLogged("BrightnessFlyoutWindow.PowerOffFooterTargets");
        }
    }

    private static void OpenDisplaySettings()
    {
        if (!ExplorerProcessLauncher.TryShellExecute(
                "ms-settings:display",
                arguments: null,
                workingDirectory: null,
                verb: null,
                out _,
                out string errorMessage))
            TADNLog.Log($"BrightnessFlyoutWindow.OpenDisplaySettings: {errorMessage}");
    }

    private void DisengageCurveForUserAdjustment(MonitorInfo monitor, bool replayCurrentSliderValue = true)
    {
        if (_isInCurveDisabledPeriod) return;
        if (!IsCurveAbsoluteMode) return;

        ReleaseCurveControlForManualOverride(monitor, replayCurrentSliderValue);
    }

    private void ReleaseCurveControlForManualOverride(MonitorInfo monitor, bool replayCurrentSliderValue)
    {
        if ((monitor.IsMaster && IsBrightnessCurveEnabled) || (monitor.IsNightLight && IsNightLightCurveEnabled))
        {
            SliderState previous = monitor.SliderState;
            monitor.SliderState = SliderStateMachine.OnUserRelease(monitor.SliderState);
            UpdateCurveStopwatchVisibility(monitor);
            if (monitor.IsMaster
                && monitor.SliderState == SliderState.CurveReleased
                && previous != SliderState.CurveReleased)
                ReleaseIndividualBrightnessCurveOverridesWithMaster();
            _curveService.Evaluate();
            if (monitor.SliderState == SliderState.CurveReleased && previous != SliderState.CurveReleased)
                HandleManualCurveOverrideRelease(monitor, replayCurrentSliderValue);
            return;
        }

        if (monitor is { IsMaster: false, IsNightLight: false } && IsBrightnessCurveEnabled)
        {
            SliderState previous = monitor.SliderState;
            monitor.SliderState = SliderStateMachine.OnUserRelease(monitor.SliderState);
            UpdateCurveStopwatchVisibility(monitor);
            if (monitor.SliderState == SliderState.CurveReleased && previous != SliderState.CurveReleased)
                HandleManualCurveOverrideRelease(monitor, replayCurrentSliderValue);
        }
    }

    /// <summary>
    /// Puts every curve-driven display row under the master's manual override, as its own manual click would, so
    /// each row shows the manual state even when its slider already matches the curve value and nothing visibly moves.
    /// A row handed back to the curve afterwards follows the curve while the others stay manual. Re-engaging the master
    /// reverses this through <see cref="ReengageIndividualBrightnessCurveOverridesFromMaster"/>.
    /// </summary>
    private void ReleaseIndividualBrightnessCurveOverridesWithMaster()
    {
        foreach (MonitorInfo monitor in ReleaseCurveDrivenRows(Monitors))
        {
            PersistCurveReleaseState(monitor, released: true);
            UpdateCurveStopwatchVisibility(monitor);
        }
    }

    /// <summary>
    /// Releases each curve-driven row (CurveActive or CurveSleeping) regardless of its slider or curve value.
    /// Returns the rows that entered CurveReleased; disabled, failed, manual, and already released rows are untouched.
    /// </summary>
    internal static List<MonitorInfo> ReleaseCurveDrivenRows(IEnumerable<MonitorInfo> rows)
    {
        List<MonitorInfo> released = [];
        foreach (MonitorInfo row in rows)
        {
            if (!row.IsCurveDriven) continue;
            row.SliderState = SliderStateMachine.OnUserRelease(row.SliderState);
            released.Add(row);
        }

        return released;
    }

    private void HandleManualCurveOverrideRelease(MonitorInfo monitor, bool replayCurrentSliderValue)
    {
        PersistCurveReleaseState(monitor, released: true);
        if (replayCurrentSliderValue)
        {
            _deferredManualCurveOverrideResync.Remove(monitor);
            ResyncManualCurveOverrideToSlider(monitor);
            return;
        }

        _deferredManualCurveOverrideResync.Add(monitor);
    }

    private void FlushDeferredManualCurveOverrideResync(MonitorInfo monitor)
    {
        if (!_deferredManualCurveOverrideResync.Remove(monitor)) return;
        if (!monitor.IsCurveReleased) return;

        ResyncManualCurveOverrideToSlider(monitor);
    }

    private void ResyncManualCurveOverrideToSlider(MonitorInfo monitor)
    {
        if (monitor.IsMaster)
            ResyncBrightnessHardwareToSliders(userAdjustment: true);
        else if (monitor.IsNightLight)
            ResyncNightLightHardwareToSlider();
        else
            _monitorService.EnqueueUserBrightness(monitor, monitor.RoundedBrightness);

        BrightnessUpdated?.Invoke();
    }

    private void OnCurveToggleStateChanged(bool preserveManualOverrides = false)
    {
        if (IsBrightnessCurveEnabled) _curveService.EngageBrightnessCurveStates(preserveManualOverrides);
        if (IsNightLightCurveEnabled) _curveService.EngageNightLightCurveStates(preserveManualOverrides);
        if (!IsBrightnessCurveEnabled) _curveService.DisengageBrightnessCurveStates();
        if (!IsNightLightCurveEnabled) _curveService.DisengageNightLightCurveStates();
        if (IsBrightnessCurveEnabled && !preserveManualOverrides) ReengageFailedCurveReleases();
        if (!preserveManualOverrides) SynchronizePersistedCurveReleaseStates();
        if (IsBrightnessCurveEnabled)
        {
            CaptureOffsetsFromMaster(preserveManualOverrides);
            SyncMasterCurveModeFromIndividuals();
        }
        UpdateAllCurveStopwatchVisibility(true);
        if (_previewDateHardwareActive)
        {
            if (!IsBrightnessCurveEnabled && !IsNightLightCurveEnabled)
                ClearPreviewDateCurve();
            else
                ApplyPreviewDateCurveAtCurrentTime();
            return;
        }

        _curveService.Start();
        _curveService.Evaluate(IsBrightnessCurveEnabled || IsNightLightCurveEnabled);
    }

    /// <summary>
    /// Sends each master-participating row's slider value to its display. <paramref name="userAdjustment"/> marks a
    /// brightness the user just chose, which lifts an earlier power-off intent; turning the curve off or restoring a
    /// manual override does not, so it leaves a panel the app powered off alone.
    /// </summary>
    private void ResyncBrightnessHardwareToSliders(bool userAdjustment)
    {
        foreach (MonitorInfo monitor in Monitors)
        {
            if (!monitor.IsParticipatingInMaster || IsCurveHeldUnderManualMaster(monitor)) continue;

            if (userAdjustment)
                _monitorService.EnqueueUserBrightness(monitor, monitor.RoundedBrightness);
            else
                _monitorService.EnqueueDirectBrightness(monitor, monitor.RoundedBrightness);
        }
    }

    private void ResyncNightLightHardwareToSlider()
    {
        if (!NightLightProvider.IsSupported() || !NightLightProvider.IsEnabled()) return;
        NightLightProvider.SetStrength(FlipIfNightLightInverted(NightLightMonitor.RoundedBrightness));
    }

    private int FlipIfNightLightInverted(int value) =>
        _settings?.InvertNightLightSlider ?? false ? 100 - value : value;

    private void SyncNightLightSliderFromProvider()
    {
        int displayValue = FlipIfNightLightInverted(NightLightProvider.GetStrength());
        if (NightLightMonitor.RoundedBrightness != displayValue)
            NightLightMonitor.Brightness = displayValue;
    }

    private void RunPreviewSweep(EnvironmentalCurve? previewCurve, EnvironmentalCurve? disabledPeriodCurve)
    {
        if (!IsWindowAlive) return;
        _previewSweepCurveOverride = previewCurve ?? _previewDateCurveOverride;
        _previewSweepDisabledPeriodOverride = disabledPeriodCurve ?? _previewDateDisabledPeriodOverride;
        _previewSweepSuspendedCurveService = !_previewDateHardwareActive;
        if (_previewSweepSuspendedCurveService)
            _curveService.Suspend();
        _previewSweepStartFraction = MonotonicCurveSampler.CurrentDayFraction();
        _previewSweepStopwatch = Stopwatch.StartNew();
        int rateMs = Math.Max(TimeConstants.BrightnessUpdateRateMinMs,
            _settings?.BrightnessUpdateRateMs ?? TimeConstants.BrightnessUpdateRateDefaultMs);
        DispatcherTimer previewTimer =
            new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(rateMs) };
        previewTimer.Tick += PreviewSweepHardwareTick;
        _previewSweepTimer = previewTimer;
        long animationGeneration = _previewSweepFrames.Start();
        RaisePreviewSweepStateChanged(true);
        if (!ReferenceEquals(_previewSweepTimer, previewTimer) || !IsWindowAlive) return;
        QueuePreviewSweepAnimationFrame(animationGeneration);
        try
        {
            previewTimer.Start();
            PreviewSweepHardwareTick(sender: null, EventArgs.Empty);
        }
        catch
        {
            if (ReferenceEquals(_previewSweepTimer, previewTimer)) FinishPreviewSweep();
            throw;
        }
    }

    private void QueuePreviewSweepAnimationFrame(long generation)
    {
        if (!IsWindowAlive || _previewSweepStopwatch == null || !_previewSweepFrames.TryQueue(generation)) return;
        RequestAnimationFrame(timestamp => OnPreviewSweepAnimationFrame(timestamp, generation));
    }

    private void OnPreviewSweepAnimationFrame(TimeSpan _, long generation)
    {
        if (!IsWindowAlive || !_previewSweepFrames.TryConsume(generation) || _previewSweepStopwatch == null) return;
        double s = _previewSweepStopwatch.Elapsed.TotalMilliseconds /
                   TimeConstants.BrightnessFlyoutPreviewSweepDurationMs;
        if (s > 1.0) s = 1.0;
        RaisePreviewSweepProgress(WrapSweepFraction(s));
        if (s < 1.0)
            QueuePreviewSweepAnimationFrame(generation);
    }

    private void PreviewSweepHardwareTick(object? sender, EventArgs e)
    {
        // A stopped timer can still have a queued tick; ignore ticks from a superseded sweep
        if (sender != null && !ReferenceEquals(sender, _previewSweepTimer)) return;
        if (!IsWindowAlive || _previewSweepStopwatch == null) return;
        double s = _previewSweepStopwatch.Elapsed.TotalMilliseconds /
                   TimeConstants.BrightnessFlyoutPreviewSweepDurationMs;
        bool finished = s >= 1.0;
        if (finished) s = 1.0;
        double t = WrapSweepFraction(s);
        bool applied = _previewSweepCurveOverride != null && _previewSweepDisabledPeriodOverride != null
            ? _curveService.ApplyAt(t, _previewSweepCurveOverride, _previewSweepDisabledPeriodOverride)
            : _curveService.ApplyAt(t);
        if (!applied)
        {
            FinishPreviewSweep();
            return;
        }

        if (finished) FinishPreviewSweep();
    }

    private double WrapSweepFraction(double s)
    {
        double t = (_previewSweepStartFraction + s) % 1.0;
        if (t < 0.0) t += 1.0;
        return t;
    }

    private void FinishPreviewSweep()
    {
        DispatcherTimer? previewTimer = _previewSweepTimer;
        _previewSweepTimer = null;
        if (previewTimer != null)
        {
            try { previewTimer.Stop(); }
            catch (Exception exception)
            {
                TADNLog.Log($"BrightnessFlyoutWindow preview timer stop failed: {exception.Message}");
            }

            previewTimer.Tick -= PreviewSweepHardwareTick;
        }

        _previewSweepStopwatch = null;
        _previewSweepCurveOverride = null;
        _previewSweepDisabledPeriodOverride = null;
        _previewSweepFrames.Invalidate();
        bool resumeLiveCurveService = _previewSweepSuspendedCurveService;
        _previewSweepSuspendedCurveService = false;
        try
        {
            if (resumeLiveCurveService)
                _curveService.Resume();
            else if (_previewDateHardwareActive)
                ApplyPreviewDateCurveAtCurrentTime();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"BrightnessFlyoutWindow.FinishPreviewSweep restore failed: {exception.Message}");
        }

        RaisePreviewSweepStateChanged(false);
    }

    private void RaisePreviewSweepStateChanged(bool isRunning)
    {
        try { PreviewSweepStateChanged?.Invoke(isRunning); }
        catch (Exception exception)
        {
            TADNLog.Log($"BrightnessFlyoutWindow preview state subscriber failed: {exception.Message}");
        }
    }

    private void RaisePreviewSweepProgress(double progress)
    {
        try { PreviewSweepProgress?.Invoke(progress); }
        catch (Exception exception)
        {
            TADNLog.Log($"BrightnessFlyoutWindow preview progress subscriber failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Applies the active date-preview curve at the current local time.
    /// </summary>
    private void ApplyPreviewDateCurveAtCurrentTime()
    {
        if (_previewDateCurveOverride == null || _previewDateDisabledPeriodOverride == null) return;

        double t = MonotonicCurveSampler.CurrentDayFraction();
        if (!_curveService.ApplyAt(t, _previewDateCurveOverride, _previewDateDisabledPeriodOverride))
            ClearPreviewDateCurve();
    }

    private void BuildProfileButtonItems()
    {
        ProfileButtons.Clear();
        int buttonCount = Math.Max(val1: 1, _theme.ProfileButtons.ButtonCount);
        int selectedIndex = _profileManager.SelectedIndex;
        for (int i = 0; i < buttonCount; i++)
        {
            ProfileButtons.Add(new ProfileButtonItem
            {
                Index = i,
                Glyph = _theme.ProfileButtons.GetGlyph(i, _profileManager.GetCustomGlyph(i)),
                IsSelected = i == selectedIndex
            });
        }
    }

    private const string MasterCurveStopwatchKey = "master";
    private const string NightLightCurveStopwatchKey = "nightlight";

    private static string CurveStopwatchKeyFor(MonitorInfo monitor)
    {
        if (monitor.IsMaster) return MasterCurveStopwatchKey;
        if (monitor.IsNightLight) return NightLightCurveStopwatchKey;
        string key = !string.IsNullOrWhiteSpace(monitor.EDIDKey) ? monitor.EDIDKey : monitor.ID;
        return $"monitor:{key}";
    }

    private CurveStopwatchEntry? FindCurveStopwatchEntry(MonitorInfo monitor)
    {
        if (_settings == null) return null;
        string key = CurveStopwatchKeyFor(monitor);
        return _settings.CurveStopwatches.FirstOrDefault(e =>
            string.Equals(e.SliderKey, key, StringComparison.Ordinal));
    }

    private CurveStopwatchEntry? GetOrCreateCurveStopwatchEntry(MonitorInfo monitor)
    {
        if (_settings == null) return null;
        string key = CurveStopwatchKeyFor(monitor);
        CurveStopwatchEntry? entry =
            _settings.CurveStopwatches.FirstOrDefault(e => string.Equals(e.SliderKey, key, StringComparison.Ordinal));
        if (entry != null) return entry;

        entry = new CurveStopwatchEntry { SliderKey = key, Minutes = TimeConstants.CurveStopwatchDefaultMinutes };
        _settings.CurveStopwatches.Add(entry);
        return entry;
    }

    private void RestorePersistedCurveReleaseStates()
    {
        RestorePersistedCurveReleaseState(MasterMonitor);
        foreach (MonitorInfo monitor in Monitors)
            RestorePersistedCurveReleaseState(monitor);
        RestorePersistedCurveReleaseState(NightLightMonitor);
    }

    private void RestorePersistedCurveReleaseState(MonitorInfo monitor)
    {
        if (!IsCurveAbsoluteMode || !IsCurveEnabledForStopwatch(monitor)) return;

        CurveStopwatchEntry? entry = FindCurveStopwatchEntry(monitor);
        if (!ShouldRestorePersistedCurveRelease(entry, DateTime.UtcNow)) return;

        if (!ApplyPersistedCurveRelease(monitor)) return;

        TADNLog.Log(
            $"BrightnessFlyoutWindow: restored manual curve override '{CurveStopwatchKeyFor(monitor)}'"
            + (monitor.IsFailed ? " for after hardware recovery" : ""));
    }

    /// <summary>Puts a saved manual curve override back on <paramref name="monitor"/>.</summary>
    /// <returns>True when the row carries the override, live or for after hardware recovery.</returns>
    private bool ApplyPersistedCurveRelease(MonitorInfo monitor)
    {
        // A display whose first probe failed takes its override back when it answers
        if (monitor.ReleaseCurveAfterRecovery()) return true;

        SliderState engaged = SliderStateMachine.OnCurveEngaged(monitor.SliderState, _isInCurveDisabledPeriod);
        monitor.SliderState = SliderStateMachine.OnUserRelease(engaged);
        return monitor.IsCurveReleased || monitor.IsFailedWhileCurveReleased;
    }

    internal static bool ShouldRestorePersistedCurveRelease(CurveStopwatchEntry? entry, DateTime utcNow)
    {
        if (entry == null) return false;
        if (!entry.IsEnabled) return entry.IsCurveReleased;
        return entry.ReenableAtUtc > utcNow;
    }

    private void PersistCurveReleaseState(MonitorInfo monitor, bool released)
    {
        if (!SetPersistedCurveReleaseState(monitor, released)) return;
        TADNLog.Log(
            $"BrightnessFlyoutWindow: persisted manual curve override '{CurveStopwatchKeyFor(monitor)}'={released}");
        _settings?.Save();
    }

    private bool SetPersistedCurveReleaseState(MonitorInfo monitor, bool released)
    {
        CurveStopwatchEntry? entry = released
            ? GetOrCreateCurveStopwatchEntry(monitor)
            : FindCurveStopwatchEntry(monitor);
        if (entry == null || entry.IsCurveReleased == released) return false;
        entry.IsCurveReleased = released;
        return true;
    }

    private void SynchronizePersistedCurveReleaseStates()
    {
        bool changed = SetPersistedCurveReleaseState(MasterMonitor, MasterMonitor.IsCurveReleased);
        foreach (MonitorInfo monitor in Monitors)
            changed |= SetPersistedCurveReleaseState(
                monitor,
                monitor.IsCurveReleased || monitor.IsFailedWhileCurveReleased);
        changed |= SetPersistedCurveReleaseState(NightLightMonitor, NightLightMonitor.IsCurveReleased);
        if (changed) _settings?.Save();
    }

    private void RestoreCurveStopwatchesFromSettings()
    {
        RestoreCurveStopwatchForMonitor(MasterMonitor, saveExpired: true);
        foreach (MonitorInfo monitor in Monitors)
            RestoreCurveStopwatchForMonitor(monitor, saveExpired: true);
        RestoreCurveStopwatchForMonitor(NightLightMonitor, saveExpired: true);

        UpdateAllCurveStopwatchVisibility(true);
        ResyncCurveStopwatchManualOverridesToSliders();
        _curveService.Evaluate(true);
        ProcessCurveStopwatchDeadlines();
        StartCurveStopwatchTimerIfNeeded();
    }

    private void ResyncCurveStopwatchManualOverridesToSliders()
    {
        if (MasterMonitor.IsCurveReleased && IsBrightnessCurveEnabled)
            ResyncBrightnessHardwareToSliders(userAdjustment: false);
        else
        {
            foreach (MonitorInfo monitor in Monitors)
            {
                if (monitor.SliderState == SliderState.CurveReleased)
                    _monitorService.EnqueueDirectBrightness(monitor, monitor.RoundedBrightness);
            }
        }

        if (NightLightMonitor.IsCurveReleased && IsNightLightCurveEnabled)
            ResyncNightLightHardwareToSlider();
    }

    /// <summary>
    /// Arms a row's curve stopwatch from its persisted entry, or retires the entry when its deadline has passed.
    /// </summary>
    /// <returns>True when the persisted stopwatch had already run out.</returns>
    private bool RestoreCurveStopwatchForMonitor(MonitorInfo monitor, bool saveExpired)
    {
        CurveStopwatchEntry? entry = FindCurveStopwatchEntry(monitor);
        monitor.CurveStopwatchMinutes = Math.Max(val1: 1, entry?.Minutes ?? TimeConstants.CurveStopwatchDefaultMinutes);
        if (entry is not { IsEnabled: true })
        {
            monitor.IsCurveStopwatchEnabled = false;
            return false;
        }

        if (entry.ReenableAtUtc <= DateTime.UtcNow)
        {
            monitor.IsCurveStopwatchEnabled = false;
            if (saveExpired)
            {
                entry.IsEnabled = false;
                entry.IsCurveReleased = false;
                entry.EngagedAtUtc = default;
                entry.ReenableAtUtc = default;
                _settings?.Save();
            }

            return true;
        }

        if (IsCurveEnabledForStopwatch(monitor)) ApplyPersistedCurveRelease(monitor);

        if (!entry.IsCurveReleased)
        {
            entry.IsCurveReleased = true;
            _settings?.Save();
        }

        monitor.CurveStopwatchEngagedAtUtc = entry.EngagedAtUtc;
        monitor.CurveStopwatchReenableAtUtc = entry.ReenableAtUtc;
        monitor.IsCurveStopwatchEnabled = true;
        return false;
    }

    private bool IsCurveEnabledForStopwatch(MonitorInfo monitor) =>
        monitor.IsNightLight ? IsNightLightCurveEnabled : IsBrightnessCurveEnabled;

    private bool IsManualCurveOverride(MonitorInfo monitor) =>
        IsCurveEnabledForStopwatch(monitor)
        && IsCurveAbsoluteMode
        && monitor.SliderState == SliderState.CurveReleased;

    /// <summary>
    /// Whether a row's curve stopwatch stays armed. A Failed row keeps a hidden stopwatch while it carries a manual
    /// override, so the override still ends on schedule when the display is off or unreachable at the deadline.
    /// </summary>
    internal static bool ShouldKeepCurveStopwatch(bool isCurveEnabled, bool isAbsoluteMode, MonitorInfo monitor) =>
        isCurveEnabled
        && isAbsoluteMode
        && (monitor.SliderState == SliderState.CurveReleased || monitor.IsFailedWhileCurveReleased);

    private void UpdateAllCurveStopwatchVisibility(bool saveIfDisabled)
    {
        UpdateCurveStopwatchVisibility(MasterMonitor, saveIfDisabled);
        foreach (MonitorInfo monitor in Monitors)
            UpdateCurveStopwatchVisibility(monitor, saveIfDisabled);
        UpdateCurveStopwatchVisibility(NightLightMonitor, saveIfDisabled);
    }

    private void UpdateCurveStopwatchVisibility(MonitorInfo monitor, bool saveIfDisabled = true)
    {
        monitor.IsCurveStopwatchVisible = IsManualCurveOverride(monitor);

        if (!monitor.IsCurveStopwatchEnabled) return;
        if (ShouldKeepCurveStopwatch(IsCurveEnabledForStopwatch(monitor), IsCurveAbsoluteMode, monitor)) return;

        monitor.IsCurveStopwatchEnabled = false;
        monitor.CurveStopwatchEngagedAtUtc = default;
        monitor.CurveStopwatchReenableAtUtc = default;
        if (saveIfDisabled) PersistCurveStopwatch(monitor, enabled: false);
        StartCurveStopwatchTimerIfNeeded();
    }

    private void PersistCurveStopwatch(MonitorInfo monitor, bool enabled)
    {
        CurveStopwatchEntry? entry = GetOrCreateCurveStopwatchEntry(monitor);
        if (entry == null) return;
        entry.Minutes = monitor.CurveStopwatchMinutes;
        entry.IsEnabled = enabled;
        entry.EngagedAtUtc = enabled ? monitor.CurveStopwatchEngagedAtUtc : default;
        entry.ReenableAtUtc = enabled ? monitor.CurveStopwatchReenableAtUtc : default;
        _settings?.Save();
    }

    private void StartCurveStopwatchTimerIfNeeded()
    {
        bool anyEnabled = AllItems.Any(m => m.IsCurveStopwatchEnabled);
        if (!anyEnabled)
        {
            StopCurveStopwatchTimer();
            return;
        }

        if (_curveStopwatchTimer == null)
        {
            DispatcherTimer curveStopwatchTimer =
                new(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(TimeConstants.CurveStopwatchRefreshIntervalMs)
                };
            curveStopwatchTimer.Tick += OnCurveStopwatchTimerTick;
            _curveStopwatchTimer = curveStopwatchTimer;
        }

        if (_curveStopwatchTimer.IsEnabled) return;
        try { _curveStopwatchTimer.Start(); }
        catch
        {
            StopCurveStopwatchTimer();
            throw;
        }
    }

    private void StopCurveStopwatchTimer()
    {
        DispatcherTimer? curveStopwatchTimer = _curveStopwatchTimer;
        _curveStopwatchTimer = null;
        if (curveStopwatchTimer == null) return;
        try { curveStopwatchTimer.Stop(); }
        catch (Exception exception)
        {
            TADNLog.Log($"BrightnessFlyoutWindow curve stopwatch timer stop failed: {exception.Message}");
        }

        curveStopwatchTimer.Tick -= OnCurveStopwatchTimerTick;
    }

    private void OnCurveStopwatchTimerTick(object? sender, EventArgs e)
    {
        // Do not let a queued tick from a stopped timer act on its replacement
        if (!ReferenceEquals(sender, _curveStopwatchTimer)) return;
        ProcessCurveStopwatchDeadlines();
    }

    private void ProcessCurveStopwatchDeadlines()
    {
        bool anyEnabled = false;
        foreach (MonitorInfo monitor in AllItems)
        {
            if (!monitor.IsCurveStopwatchEnabled) continue;
            if (monitor.CurveStopwatchReenableAtUtc <= DateTime.UtcNow)
            {
                ExpireCurveStopwatch(monitor);
                continue;
            }

            monitor.RefreshCurveStopwatchToolTip();
            anyEnabled = true;
        }

        if (!anyEnabled) StopCurveStopwatchTimer();
    }

    private bool IsMasterStopwatchBlockingReengage() =>
        MasterMonitor is { IsCurveStopwatchEnabled: true, SliderState: SliderState.CurveReleased };

    private void ExpireCurveStopwatch(MonitorInfo monitor)
    {
        monitor.IsCurveStopwatchEnabled = false;
        monitor.CurveStopwatchEngagedAtUtc = default;
        monitor.CurveStopwatchReenableAtUtc = default;
        PersistCurveStopwatch(monitor, enabled: false);
        ReengageAfterCurveStopwatch(monitor);
        UpdateCurveStopwatchVisibility(monitor, saveIfDisabled: false);
        _curveService.Evaluate(true);
    }

    /// <summary>
    /// Ends the manual override a curve stopwatch was timing.
    /// An individual row stays released while the master's own stopwatch still holds the master released.
    /// </summary>
    private void ReengageAfterCurveStopwatch(MonitorInfo monitor)
    {
        if (monitor.IsMaster)
        {
            ReengageCurveReleasedMonitor(monitor);
            ReengageIndividualBrightnessCurveOverridesFromMaster();
        }
        else if (monitor.IsNightLight || !IsMasterStopwatchBlockingReengage())
            ReengageCurveReleasedMonitor(monitor);
    }

    private void ReengageIndividualBrightnessCurveOverridesFromMaster()
    {
        CaptureOffsetsFromMaster();
        // The master has already re-engaged; rows still manual mid-loop must not pull it back into manual mode
        _suspendMasterCurveModeSync = true;
        try
        {
            foreach (MonitorInfo monitor in Monitors)
            {
                if (monitor.SliderState != SliderState.CurveReleased) continue;
                ReengageCurveReleasedMonitor(monitor);
                UpdateCurveStopwatchVisibility(monitor);
            }

            ReengageFailedCurveReleases();
        }
        finally
        {
            _suspendMasterCurveModeSync = false;
        }
    }

    /// <summary>
    /// Keeps the master's curve mode a reflection of the individual displays instead of a state it imposes on them.
    /// Any display in manual override puts the master in manual mode, where a master drag moves only the manual
    /// displays; the master returns to curve control once every display has.
    /// </summary>
    private void SyncMasterCurveModeFromIndividuals()
    {
        if (_suspendMasterCurveModeSync || !IsBrightnessCurveEnabled || !IsCurveAbsoluteMode) return;

        SliderState previous = MasterMonitor.SliderState;
        SliderState next = ResolveMasterCurveModeFromIndividuals(previous, Monitors, _isInCurveDisabledPeriod);
        if (next == previous) return;

        if (next == SliderState.CurveReleased)
        {
            MasterMonitor.SliderState = next;
            PersistCurveReleaseState(MasterMonitor, released: true);
            // A bulk operation in progress owns the master value; otherwise the master now shows the manual rows
            if (!_suppressPropagation) UpdateMasterFromEnabledIndividuals();
        }
        else
            ReengageCurveReleasedMonitor(MasterMonitor);

        UpdateCurveStopwatchVisibility(MasterMonitor);
    }

    /// <summary>
    /// Resolves the master's curve state from the displays. Any display in manual override, including one that is
    /// unreachable while it carries the override, makes the master manual; a manual master with at least one display
    /// left, all of them curve-driven, returns to the curve. Other master states are not curve modes and stay put.
    /// </summary>
    internal static SliderState ResolveMasterCurveModeFromIndividuals(
        SliderState masterState,
        IEnumerable<MonitorInfo> monitors,
        bool inDisabledPeriod)
    {
        if (masterState is not (SliderState.CurveActive or SliderState.CurveSleeping or SliderState.CurveReleased))
            return masterState;

        bool anyCurveDriven = false;
        foreach (MonitorInfo monitor in monitors)
        {
            if (monitor.IsCurveReleased || monitor.IsFailedWhileCurveReleased) return SliderState.CurveReleased;
            anyCurveDriven |= monitor.IsCurveDriven;
        }

        return anyCurveDriven ? SliderStateMachine.OnUserReengage(masterState, inDisabledPeriod) : masterState;
    }

    /// <summary>
    /// True for a display the brightness curve keeps driving while the master is in manual mode. Master drags,
    /// master recomputes, and slider replays leave it at its curve value.
    /// </summary>
    internal bool IsCurveHeldUnderManualMaster(MonitorInfo monitor) =>
        IsCurveHeldUnderManualMaster(IsBrightnessCurveEnabled, IsCurveAbsoluteMode, MasterMonitor, monitor);

    internal static bool IsCurveHeldUnderManualMaster(
        bool isCurveEnabled,
        bool isAbsoluteMode,
        MonitorInfo master,
        MonitorInfo monitor) =>
        isCurveEnabled
        && isAbsoluteMode
        && master.IsCurveReleased
        && monitor is { IsMaster: false, SliderState: SliderState.CurveActive };

    /// <summary>
    /// Extends a curve re-engage to displays that are powered off, unreachable, or disconnected right now.
    /// Without this they return from failure still released while the master follows the curve again.
    /// </summary>
    private void ReengageFailedCurveReleases()
    {
        foreach (MonitorInfo monitor in _monitorService.ReengageFailedCurveReleases(_isInCurveDisabledPeriod))
        {
            PersistCurveReleaseState(monitor, released: false);
            // The override is over, so a stopwatch still timing it must not re-release the row on reconnect
            UpdateCurveStopwatchVisibility(monitor);
        }
    }

    /// <summary>
    /// Re-enters brightness curve control after the curve crosses the released master value.
    /// Called by the curve evaluator before it writes the current tick target.
    /// </summary>
    private void AutoEngageBrightnessCurveManualOverride()
    {
        if (!MasterMonitor.IsCurveReleased) return;

        ReengageCurveReleasedMonitor(MasterMonitor);
        ReengageIndividualBrightnessCurveOverridesFromMaster();
        UpdateCurveStopwatchVisibility(MasterMonitor);
        BrightnessUpdated?.Invoke();
        QueueRebuild();
    }

    private void ReengageCurveReleasedMonitor(MonitorInfo monitor)
    {
        // A Failed row resumes curve control through its stashed state once its hardware returns
        if (monitor.ReengageFailedCurveRelease(_isInCurveDisabledPeriod))
        {
            PersistCurveReleaseState(monitor, released: false);
            return;
        }

        bool wasReleased = monitor.SliderState == SliderState.CurveReleased;
        SliderState next = SliderStateMachine.OnUserReengage(monitor.SliderState, _isInCurveDisabledPeriod);
        if (next is SliderState.CurveActive or SliderState.CurveSleeping
            && monitor.SliderState is not (SliderState.CurveActive or SliderState.CurveSleeping))
            monitor.SeedCurveTargetBrightnessFromSlider();
        monitor.SliderState = next;
        if (wasReleased && next != SliderState.CurveReleased)
            PersistCurveReleaseState(monitor, released: false);
    }

    private void ToggleCurveStopwatch(MonitorInfo monitor)
    {
        if (monitor.IsCurveStopwatchEnabled)
        {
            monitor.IsCurveStopwatchEnabled = false;
            monitor.CurveStopwatchEngagedAtUtc = default;
            monitor.CurveStopwatchReenableAtUtc = default;
            PersistCurveStopwatch(monitor, enabled: false);
            StartCurveStopwatchTimerIfNeeded();
            RebuildNow();
            return;
        }

        DateTime now = DateTime.UtcNow;
        int minutes = Math.Max(val1: 1, monitor.CurveStopwatchMinutes);
        monitor.CurveStopwatchEngagedAtUtc = now;
        monitor.CurveStopwatchReenableAtUtc = now.AddMinutes(minutes);
        monitor.IsCurveStopwatchEnabled = true;
        PersistCurveStopwatch(monitor, enabled: true);
        StartCurveStopwatchTimerIfNeeded();
        RebuildNow();
    }

    private void SetCurveStopwatchMinutes(MonitorInfo monitor, int value)
    {
        if (monitor is { IsCurveStopwatchVisible: false, IsCurveStopwatchEnabled: false }) return;

        monitor.CurveStopwatchMinutes = Math.Max(val1: 1, value);
        if (monitor.IsCurveStopwatchEnabled)
        {
            DateTime engagedAt = monitor.CurveStopwatchEngagedAtUtc == default
                ? DateTime.UtcNow
                : monitor.CurveStopwatchEngagedAtUtc;
            monitor.CurveStopwatchEngagedAtUtc = engagedAt;
            monitor.CurveStopwatchReenableAtUtc = engagedAt.AddMinutes(monitor.CurveStopwatchMinutes);
            monitor.RefreshCurveStopwatchToolTip();
            PersistCurveStopwatch(monitor, enabled: true);
            ProcessCurveStopwatchDeadlines();
            // Queued, because focus loss commits from inside the pointer press or key that moved focus elsewhere
            QueueRebuild();
            return;
        }

        PersistCurveStopwatch(monitor, enabled: false);
    }

    protected override void OnDockStateChanged(FlyoutDockStateChange change)
    {
        _undockButtonController?.UpdateVisual();
        OnPropertyChanged(nameof(IsUndocked));
    }

    /// <summary>
    /// Registers unmodified digits 1 through 9 on a content generation while NumberKeysSwitchProfile is on, one per
    /// profile button. Settings and profile list changes rebuild the generation, so the registrations stay current.
    /// </summary>
    private void MapProfileNumberCommands(Control generationRoot)
    {
        // NOTE: a map command handler cannot decline its key, so a digit that selects nothing gets no handler and
        // still reaches the focused control, such as the stopwatch minutes box
        if (_settings?.FlyoutNumberKeysSwitchProfile != true) return;

        int profileCount = Math.Min(ProfileButtons.Count, ProfileNumberCommands.Length);
        for (int profileIndex = 0; profileIndex < profileCount; profileIndex++)
        {
            int selectedIndex = profileIndex;
            generationRoot.MapCommand(
                ProfileNumberCommands[profileIndex],
                () => SelectProfileApplyingMode(selectedIndex));
        }
    }

    protected override void OnFlyoutClosed()
    {
        // External publishers are the roots that can keep this window alive. Remove them before hardware work.
        RunCloseCleanup(nameof(UIResourceScope.Dispose), _externalResources.Dispose);
        RunCloseCleanup(nameof(DisposeContentGeneration), DisposeContentGeneration);
        RunCloseCleanup(nameof(StopCurveStopwatchTimer), StopCurveStopwatchTimer);

        BrightnessUpdated = null;
        SettingsRequested = null;
        PreviewSweepStateChanged = null;
        PreviewSweepProgress = null;
        PropertyChanged = null;

        RunCloseCleanup(nameof(CancelPreviewSweep), CancelPreviewSweep);
        RunCloseCleanup(nameof(ClearPreviewDateCurve), ClearPreviewDateCurve);

        if (_settings != null)
        {
            RunCloseCleanup(operation: "SaveLastMasterBrightness", () =>
            {
                _settings.LastMasterBrightness =
                    (int)Math.Round(Math.Clamp(MasterMonitor.Brightness, -AppSettings.SubdarkMaxDepthMax, max: 100));
                _settings.Save();
            });
        }

        RunCloseCleanup(nameof(BrightnessFlyoutSession.Dispose), _session.Dispose);
    }

    private static void RunCloseCleanup(string operation, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception exception)
        {
            TADNLog.Log($"BrightnessFlyoutWindow.OnClosed {operation} failed: {exception.Message}");
        }
    }

    private string RowGlyph(MonitorInfo monitor)
    {
        if (monitor.IsNightLight) return GlyphCatalog.LIGHTBULB.Text;
        if (monitor.IsReadDegraded) return GlyphCatalog.DISCONNECT_DISPLAY.Text;
        if (monitor.IsFailed) return GlyphCatalog.WARNING.Text;
        if (monitor.IsMaster) return monitor.IconGlyph;
        return _theme.GlyphMonitor;
    }

    private string RowTitle(MonitorInfo monitor)
    {
        if (monitor.IsNightLight && (_settings?.ShowNightLightKelvinLabel ?? false))
        {
            int strength = FlipIfNightLightInverted(monitor.RoundedBrightness);
            string suffix = _settings?.TurnOffNightLightAtZeroStrength == true && strength <= 0
                ? L(nameof(AppStrings.NightLight_OffSuffix))
                : string.Format(
                    CultureInfo.CurrentCulture,
                    L(nameof(AppStrings.NightLight_KelvinSuffix_Format)),
                    NightLightKelvin.PercentToKelvin(strength));
            return $"{monitor.Name} {suffix}";
        }

        if ((_settings?.ShowFlyoutMonitorNumberBadge ?? false) && monitor.DisplayNumber > 0)
            return $"{monitor.DisplayNumber}: {monitor.Name}";
        return monitor.Name;
    }

    private int DisplayBrightness(MonitorInfo monitor) =>
        Math.Max(monitor.EffectiveRoundedBrightness, ValueFloor(monitor));

    private string ValueText(MonitorInfo monitor) => DisplayBrightness(monitor).ToString(CultureInfo.InvariantCulture);

    private string RowIconTooltip(MonitorInfo monitor)
    {
        if (monitor.IsMaster) return L(nameof(AppStrings.Flyout_SyncAllDisplays));
        if (monitor.IsNightLight) return L(nameof(AppStrings.Flyout_ToggleNightLight));
        if (monitor.IsReadDegraded)
        {
            string detail = monitor.LastDDCError ?? L(nameof(AppStrings.Flyout_DDCCIWarning));
            if (_settings?.AllowBlindDDCWritesDuringDegradedState != true) return detail;

            return detail + Environment.NewLine
                          + L(nameof(AppStrings.Flyout_MonitorIconToggle_ReadDegradedTooltip));
        }

        if (monitor.IsFailed)
            return monitor.LastDDCError ?? L(nameof(AppStrings.Flyout_DDCCIWarning));
        return monitor.IsParticipatingInMaster
            ? L(nameof(AppStrings.Flyout_DisableFromMaster))
            : L(nameof(AppStrings.Flyout_EnableForMaster));
    }

    private string ProfileTooltip(int index)
    {
        string fallback = string.Format(CultureInfo.CurrentCulture, L(nameof(AppStrings.Tray_Profile_Format)), index + 1);
        string? name = _profileManager.GetName(index);
        return string.IsNullOrWhiteSpace(name) ? fallback : name;
    }

    private bool RowCurveEnabled(MonitorInfo monitor) =>
        monitor.IsNightLight ? IsNightLightCurveEnabled : IsBrightnessCurveEnabled;

    internal static bool ShouldShowCurveModeButton(bool isCurveEnabled, SliderState sliderState) =>
        isCurveEnabled
        && sliderState is SliderState.CurveActive or SliderState.CurveSleeping or SliderState.CurveReleased;

    private static Glyph CurveModeGlyph(MonitorInfo monitor) =>
        monitor.IsCurveReleased ? GlyphCatalog.LOCK : GlyphCatalog.UNLOCK;

    private string CurveModeTooltip(MonitorInfo monitor)
    {
        if (!monitor.IsCurveReleased) return L(nameof(AppStrings.Flyout_CurveMode_CurveTooltip));
        return monitor.IsMaster && Monitors.Any(row => row.IsCurveDriven)
            ? L(nameof(AppStrings.Flyout_CurveMode_MixedTooltip))
            : L(nameof(AppStrings.Flyout_CurveMode_ManualTooltip));
    }

    private void ApplyCurveModeButtonVisual(MonitorInfo monitor, Border? button)
    {
        if (button?.Child is not TextBlock glyphText) return;

        Glyph glyph = CurveModeGlyph(monitor);
        GlyphApplicator.ApplyTo(glyphText, glyph);
        glyphText.Opacity = monitor.IsCurveReleased ? 1.0 : Layout.ModeButtonCurveOpacity;
        TrayAppDotNETToolTip.SetTip(button, CurveModeTooltip(monitor));
    }

    private bool CanEditSlider(MonitorInfo monitor)
    {
        if (monitor.IsNightLight)
            return NightLightProvider.IsSupported() && NightLightProvider.IsEnabled();
        if (monitor.IsMaster) return true;
        if (IsSubdarkOnlyRow(monitor)) return true;
        if (monitor.IsReadDegraded && _settings?.AllowBlindDDCWritesDuringDegradedState != true) return false;
        return monitor.IsHardwareFunctional && monitor.SliderState != SliderState.Disabled;
    }

    protected override IReadOnlyList<FlyoutHotkeyTarget> ResolveHotkeyTargets()
    {
        if (_settings == null || _profilePreviewRows.Count == 0) return [];

        return BrightnessHotkeyTargetOrder.Resolve(
            TrayAppDotNETCommon.Models.HotkeyTargetGroups
                .IncludedInOrder<BrightnessHotkeyTargetGroupSetting, BrightnessHotkeyTargetGroup>(
                    _settings.HotkeyTargetGroups),
            MasterMonitor,
            Monitors,
            NightLightMonitor,
            static monitor => monitor.EDIDKey,
            _settings.HotkeyExcludedDisplays,
            ResolveHotkeyTarget);
    }

    // A row the current content does not show, or whose slider is disabled, cannot be selected
    private FlyoutHotkeyTarget? ResolveHotkeyTarget(MonitorInfo monitor)
    {
        if (!_profilePreviewRows.TryGetValue(monitor, out ProfilePreviewRowVisuals? visuals)
            || !visuals.Slider.IsEnabled)
            return null;

        string key = monitor.IsMaster
            ? "master"
            : monitor.IsNightLight
                ? "nightlight"
                : "display:" + (monitor.EDIDKey.Length > 0 ? monitor.EDIDKey : monitor.ID);
        return new FlyoutHotkeyTarget(key, visuals.Slider);
    }

    protected override double ResolveHotkeyStepSize(FlyoutHotkeyTarget target, HotkeyHoldStep step) => step switch
    {
        HotkeyHoldStep.Fine => _settings?.FlyoutScrollWheelFineStep ?? 1,
        HotkeyHoldStep.Coarse => _settings?.FlyoutScrollWheelCoarseStep ?? 10,
        _ => _settings?.FlyoutScrollWheelStep ?? 2
    };

    private double RowOpacity(MonitorInfo monitor)
    {
        if (monitor.PreviewEnablementDiffers) return 0.7;
        if (monitor.IsNightLight && !_isNightLightActive) return 0.4;
        // A display without DDC/CI stays readable while subdark gives its slider the range below 0
        if (monitor.IsFailed && !IsSubdarkOnlyRow(monitor)) return 0.4;
        if (monitor.SliderState == SliderState.Disabled) return 0.4;
        return 1.0;
    }

    private bool ShouldShowCurveIndicator(MonitorInfo monitor) =>
        monitor is { HasCurveTargetBrightness: true, IsCurveDriven: true }
        && (_settings?.ShowEnvironmentalCurvesButton ?? true);

    private static string TimeLeftText(MonitorInfo monitor)
    {
        TimeSpan remaining = monitor.CurveStopwatchReenableAtUtc - DateTime.UtcNow;
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        if (remaining.TotalHours >= 1)
            return $"{(int)remaining.TotalHours}h";
        return $"{Math.Max(val1: 1, (int)Math.Ceiling(remaining.TotalMinutes))}m";
    }

    private SliderThumbGlyphOption ResolveSliderThumbOption()
    {
        List<SliderThumbGlyphOption> options =
            _settings?.SliderThumbOptions is { Count: > 0 } list
                ? list
                : SliderThumbGlyphOption.CreateDefaults();
        return options.FirstOrDefault(o => o.Name == _settings?.SliderThumbGlyph) ?? options[0];
    }

    private CornerRadius Rounded(CornerRadius radius) =>
        _settings?.EnableRoundedCorners ?? true ? radius : Layout.ZeroCornerRadius;

    private static FlyoutControlPalette CreateFlyoutPalette(BrightnessAppTheme theme, AppSettings? settings,
        SettingsPalette sp, bool isLight) =>
        new(
            theme.ResolveForeground(settings, isLight),
            theme.SecondaryForeground.For(isLight),
            theme.Border.For(isLight),
            theme.ButtonHover.For(isLight),
            theme.ButtonPressed.For(isLight),
            theme.ControlBackground.For(isLight),
            theme.CardBackground.For(isLight),
            theme.IconForeground.For(isLight),
            sp.SliderTrack,
            sp.SliderProgress,
            sp.SliderThumb);

    private static bool IsControlDown() =>
        (User32.GetAsyncKeyState(User32.VK_CONTROL) & unchecked((short)0x8000)) != 0;

    private static string L(string key) => LocalizationManager.Instance[key];

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed record ProfilePreviewRowVisuals(
    FlyoutSlider Slider,
    Border Row,
    TextBlock Value,
    Border? CurveModeButton);

/// <summary>
/// Control map nodes of one display row kind. Only the repeated display rows tag their row; the master and night
/// light rows exist once each, so their controls resolve without one.
/// </summary>
internal sealed record FlyoutRowNodes(
    ControlMapNodeID? Row,
    ControlMapNodeID Icon,
    ControlMapNodeID StopwatchMinutes,
    ControlMapNodeID Stopwatch,
    ControlMapNodeID CurveMode,
    ControlMapNodeID Slider);

internal sealed class FlyoutVisualState
{
    public Dictionary<MonitorInfo, ProfilePreviewRowVisuals> ProfilePreviewRows { get; } = [];
    public Border RootCard { get; set; } = null!;
    public Border UndockButton { get; set; } = null!;
    public FlyoutUndockButtonController UndockButtonController { get; set; } = null!;
    public ScrollViewer ScrollViewer { get; set; } = null!;
    public TrayAppDotNETConfirmOverlay ConfirmOverlay { get; set; } = null!;
    public List<SettingsNumberBox> CurveStopwatchBoxes { get; } = [];
}

public sealed class ProfileButtonItem : INotifyPropertyChanged
{
    public required int Index { get; init; }
    public required string Glyph { get; init; }

    public bool IsSelected
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
