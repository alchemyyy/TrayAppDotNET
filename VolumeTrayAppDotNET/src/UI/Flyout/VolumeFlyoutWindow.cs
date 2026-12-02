#if DEBUG
using GlyphCatalogHotReload = TrayAppDotNETCommon.Visuals.GlyphCatalogHotReload;
#endif
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VolumeTrayAppDotNET.Audio;
using VolumeTrayAppDotNET.Interop;
using TrayAppDotNETCommon.UI.ControlMapping;
using Glyph = TrayAppDotNETCommon.Visuals.Glyph;
using GlyphApplicator = TrayAppDotNETCommon.Visuals.GlyphApplicator;


namespace VolumeTrayAppDotNET.UI.Flyout;

internal enum BluetoothButtonAction
{
    None,
    Connect,
    Retry,
    Disconnect
}

public sealed partial class VolumeFlyoutWindow : FlyoutWindowCommon
{
    private static readonly FontFamily FlyoutFont = new("Segoe UI");

    private static readonly HashSet<string> DeviceRebuildProperties = new(StringComparer.Ordinal)
    {
        nameof(AudioDevice.IsActive),
        nameof(AudioDevice.IsBluetooth),
        nameof(AudioDevice.IsBluetoothConnected),
        nameof(AudioDevice.IsBluetoothAudioWaiting),
        nameof(AudioDevice.IsBluetoothConnectionPending),
        nameof(AudioDevice.BluetoothConnectionDeadlineMilliseconds),
        nameof(AudioDevice.State),
        nameof(AudioDevice.BatteryLevel),
        nameof(AudioDevice.LastKnownBatteryLevel),
        nameof(AudioDevice.DefaultFormat),
        nameof(AudioDevice.CurrentCodecName)
    };

    private readonly AudioDeviceManager _audioManager;
    private readonly AppSettings _settings;
    private readonly Action _openSettings;
    private readonly BluetoothRadioController? _bluetoothRadioController;
    private readonly AppVolumeFeedbackPlayer? _feedback;
    private readonly string? _ownAppID;
    private readonly bool _hasRuntimeServices;
    private readonly HashSet<AudioDevice> _visibilityTrackedDevices = [];
    private readonly HashSet<AudioAppGroup> _appStateChanges = [];
    private bool _isBluetoothRadioToggleInFlight;
    private FlyoutAxamlProperties? _layout;
    private VolumeFlyoutContentGeneration? _activeContent;
    private VolumeFlyoutContentGeneration? _buildingContent;
    private ContextMenuWindow? _menu;

    public VolumeFlyoutWindow()
        : base(ControlMap.Flyout.Close)
    {
        _audioManager = null!;
        _settings = null!;
        _openSettings = () => { };
        _bluetoothRadioController = null;
        InitializeComponent();
        InitializeComponentState();
    }

    internal VolumeFlyoutWindow(AudioDeviceManager audioManager, AppSettings settings, Action openSettings)
        : base(ControlMap.Flyout.Close)
    {
        _audioManager = audioManager;
        _settings = settings;
        _openSettings = openSettings;
        _hasRuntimeServices = true;
        _bluetoothRadioController = new BluetoothRadioController(Dispatcher.UIThread);
        _feedback = new AppVolumeFeedbackPlayer(Dispatcher.UIThread, settings);
        _ownAppID = ResolveOwnAppID();

        InitializeComponent();

        InitializeDocking(_settings);

        _settings.Changed += OnSettingsChanged;
        WindowResources.Add(() => _settings.Changed -= OnSettingsChanged);
        _audioManager.PropertyChanged += OnAudioManagerPropertyChanged;
        WindowResources.Add(() => _audioManager.PropertyChanged -= OnAudioManagerPropertyChanged);
        _bluetoothRadioController.StateChanged += OnBluetoothRadioStateChanged;
        WindowResources.Add(() =>
        {
            _bluetoothRadioController.StateChanged -= OnBluetoothRadioStateChanged;
            _bluetoothRadioController.Dispose();
        });
        _bluetoothRadioController.Refresh();
        INotifyCollectionChanged devices = _audioManager.Devices;
        devices.CollectionChanged += OnDevicesCollectionChanged;
        WindowResources.Add(() => devices.CollectionChanged -= OnDevicesCollectionChanged);
        SyncDeviceVisibilitySubscriptions();
        WindowResources.Add(ClearDeviceVisibilitySubscriptions);

        if (AppServices.UpdateCheckService is { } updateService)
        {
            updateService.StateChanged += NotifyUpdateStateChanged;
            WindowResources.Add(() => updateService.StateChanged -= NotifyUpdateStateChanged);
        }

        // The ducking watcher reports both this flyout's toggle and changes made in Windows
        CommunicationsDucking.Changed += QueueRebuild;
        WindowResources.Add(() => CommunicationsDucking.Changed -= QueueRebuild);

        this.MapTo(ControlMap.Flyout.ID);
#if DEBUG
        GlyphCatalogHotReload.ResourcesReloaded += OnGlyphCatalogResourcesReloaded;
        WindowResources.Add(() => GlyphCatalogHotReload.ResourcesReloaded -= OnGlyphCatalogResourcesReloaded);
#endif

        InitializeComponentState();
    }

#if DEBUG
    /// <summary>
    /// Rebuilds code-created flyout glyphs after a catalog source reload.
    /// </summary>
    private void OnGlyphCatalogResourcesReloaded() => QueueRebuild();
#endif

    /// <summary>Refreshes AXAML-backed layout and root geometry after initialization or hot reload.</summary>
    private void InitializeComponentState()
    {
        _layout = AxamlFlyout;
        SetFixedFlyoutWidth(Layout.WindowWidth);

        if (_hasRuntimeServices)
            RebuildNow();
    }

    private FlyoutAxamlProperties Layout =>
        _layout ?? throw new InvalidOperationException("Flyout layout resources have not been loaded.");

    protected override void OnShowing()
    {
        if (!_hasRuntimeServices) return;
        _bluetoothRadioController?.Refresh();
        _audioManager.ReconcileSessions();
    }

    protected override void OnShown() => ScrollCellsToBottomNow();

    protected override void OnRevealing()
    {
        ScrollCellsToBottomNow();
        StartFlyoutActivity();
    }

    protected override void OnHiding()
    {
        CloseOpenMenu();
        StopFlyoutActivity();
        _activeContent?.ActiveVolumeSliderDragCount = 0;
    }

    protected override bool HasOpenChildWindow => IsFlyoutMenuOpen;

    public void NotifyUpdateStateChanged() => QueueRebuild();

    private void OnSettingsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (IsWindowClosed) return;
        if (Docking.RedockIfUndockingDisabled()) return;

        QueueRebuild();
    });

    private void OnAudioManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AudioDeviceManager.DefaultDevice)
            or nameof(AudioDeviceManager.DefaultCaptureDevice))
            QueueRebuild();
    }

    private void OnBluetoothRadioStateChanged() => QueueRebuild();

    private void OnDevicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncDeviceVisibilitySubscriptions();
        QueueRebuild();
    }

    private void SyncDeviceVisibilitySubscriptions()
    {
        HashSet<AudioDevice> currentDevices = new(_audioManager.Devices);
        List<AudioDevice> removedDevices = [];
        foreach (AudioDevice trackedDevice in _visibilityTrackedDevices)
        {
            if (!currentDevices.Contains(trackedDevice))
                removedDevices.Add(trackedDevice);
        }

        for (int deviceIndex = 0; deviceIndex < removedDevices.Count; deviceIndex++)
        {
            AudioDevice removedDevice = removedDevices[deviceIndex];
            removedDevice.PropertyChanged -= OnDeviceVisibilityPropertyChanged;
            _visibilityTrackedDevices.Remove(removedDevice);
        }

        foreach (AudioDevice currentDevice in currentDevices)
        {
            if (!_visibilityTrackedDevices.Add(currentDevice)) continue;
            currentDevice.PropertyChanged += OnDeviceVisibilityPropertyChanged;
        }
    }

    private void ClearDeviceVisibilitySubscriptions()
    {
        foreach (AudioDevice trackedDevice in _visibilityTrackedDevices)
            trackedDevice.PropertyChanged -= OnDeviceVisibilityPropertyChanged;
        _visibilityTrackedDevices.Clear();
    }

    private void OnDeviceVisibilityPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(AudioDevice.IsBluetooth)
            or nameof(AudioDevice.IsBluetoothConnected)
            or nameof(AudioDevice.IsBluetoothAudioWaiting)
            or nameof(AudioDevice.IsBluetoothConnectionPending)
            or nameof(AudioDevice.BluetoothConnectionDeadlineMilliseconds)
            or nameof(AudioDevice.IsBluetoothOrphaned))
            QueueRebuild();
    }

    private void StartFlyoutActivity()
    {
        if (IsWindowClosed || !_hasRuntimeServices) return;

        _audioManager.StartMetering();
        _bluetoothRadioController?.StartPolling();
        if (_settings.FlyoutCommunicationsButtonVisibility != CommunicationsButtonVisibility.Hidden)
            CommunicationsDucking.Start();
        else
            CommunicationsDucking.Stop();
    }

    private void StopFlyoutActivity()
    {
        if (_hasRuntimeServices) _audioManager.StopMetering();
        _bluetoothRadioController?.StopPolling();
        CommunicationsDucking.Stop();
        SetAllGroupMetersVisible(false);
    }

    /// <summary>Scrolls the measured cells to the bottom and arranges the offset before the next render.</summary>
    private void ScrollCellsToBottomNow()
    {
        ScrollViewer? scroll = _activeContent?.CellsScrollViewer;
        if (scroll == null) return;

        ApplyCellsScrollOffset(scroll, double.PositiveInfinity);
    }

    /// <summary>Clamps and applies a cell offset against the extent measured by the last layout pass.</summary>
    private void ApplyCellsScrollOffset(ScrollViewer scroll, double offset)
    {
        double maxOffset = Math.Max(val1: 0, scroll.Extent.Height - scroll.Viewport.Height);
        scroll.Offset = new Vector(scroll.Offset.X, Math.Clamp(offset, min: 0, maxOffset));
        UpdateLayout();
    }

    /// <summary>
    /// Builds a complete content generation and publishes it, so a failed build keeps the previous UI alive. The
    /// cell list keeps its scroll offset.
    /// </summary>
    protected override void RebuildContent()
    {
        if (!_hasRuntimeServices || _layout == null) return;

        double? previousScrollOffset = _activeContent?.CellsScrollViewer?.Offset.Y;
        VolumeFlyoutContentGeneration candidate = BuildContentGeneration();
        CommitContentGeneration(candidate.Generation);
        if (candidate.Generation.IsDisposed) return;

        _activeContent = candidate;
        if (previousScrollOffset.HasValue)
            RestoreCellsScrollOffset(candidate, previousScrollOffset.Value);
    }

    /// <summary>
    /// Builds a complete unpublished generation. Failure retires only the candidate resources.
    /// </summary>
    private VolumeFlyoutContentGeneration BuildContentGeneration()
    {
        UIResourceScope resources = new(
            ownerName: "VolumeFlyoutWindow.Content",
            exception => TADNLog.Log($"Volume flyout generation cleanup failed: {exception.Message}"));
        VolumeFlyoutContentGeneration candidate = new(resources);
        _buildingContent = candidate;

        try
        {
            bool isLight = ResolveEffectiveIsLight();
            SettingsPalette settingsPalette = AppSettingsPalette.Create(AppServices.Theme, _settings, isLight);
            FlyoutPalette flyoutPalette = FlyoutPalette.Create(
                settingsPalette,
                AppServices.Theme,
                _settings,
                isLight);

            List<AudioDevice> devices = ResolveFlyoutDevices();
            candidate.Devices = devices;
            Dictionary<AudioDevice, List<AudioAppGroup>> visibleGroupsByDevice =
                ResolveVisibleGroupsByDevice(devices);
            candidate.AppDrawerLayout = ResolveAppDrawerLayout(devices, visibleGroupsByDevice);
            StackPanel cellStack = ControlNames.Assign(new StackPanel { Spacing = 0 }, parentName: "DeviceCards");
            for (int index = 0; index < devices.Count; index++)
            {
                AudioDevice device = devices[index];
                cellStack.Children.Add(BuildCell(
                    device,
                    visibleGroupsByDevice[device],
                    flyoutPalette,
                    index == devices.Count - 1));
            }

            Grid body = ControlNames.Assign(new Grid { ClipToBounds = true }, parentName: "FlyoutBody");
            ScrollViewer scroll = new()
            {
                MaxHeight = Placement.ResolveMaxHeight(Layout.ContentHeightReserve),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
                Content = cellStack
            };
            ControlNames.Assign(scroll, parentName: "DeviceCards");
            candidate.CellsScrollViewer = scroll;
            body.Children.Add(scroll);

            TextBlock empty = Text(
                L(nameof(AppStrings.Flyout_NoAudioDevices)),
                flyoutPalette,
                Layout.EmptyStateFontSize);
            ControlNames.Assign(empty, parentName: "EmptyState");
            empty.Opacity = Layout.EmptyStateOpacity;
            empty.Foreground = Brush(flyoutPalette.SecondaryForeground);
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.VerticalAlignment = VerticalAlignment.Center;
            empty.Margin = Layout.EmptyStateMargin;
            empty.IsVisible = devices.Count == 0;
            body.Children.Add(empty);

            DockPanel root = ControlNames.Assign(new DockPanel { LastChildFill = true }, parentName: "FlyoutContent");
            Control header = BuildHeader(flyoutPalette);
            DockPanel.SetDock(header, _settings.FlyoutHeaderAtBottom ? Dock.Bottom : Dock.Top);
            root.Children.Add(header);
            root.Children.Add(body);

            // A bottom header follows the devices in tab order
            root.MapVariant(ControlMap.Variants.HeaderAtBottom, _settings.FlyoutHeaderAtBottom);

            FlyoutFrame frame = new(
                root,
                flyoutPalette.Background,
                flyoutPalette.Border,
                _settings.EnableRoundedCorners,
                contentMargin: Layout.ChromeInnerMargin);
            ControlNames.Assign(frame, parentName: "FlyoutFrame");
            AttachWindowDrag(frame, resources);

            // Retire interaction and drag state before controls release pointer capture
            resources.Add(candidate.Dispose);
            ControlNames.AssignLogicalSubtree(frame, this);
            candidate.Generation = new UIContentGeneration(
                ownerName: "VolumeFlyoutWindow.Content",
                frame,
                resources,
                logError: exception => TADNLog.Log(
                    $"Volume flyout generation release failed: {exception.Message}"));
            return candidate;
        }
        catch
        {
            candidate.Dispose();
            resources.Dispose();
            throw;
        }
        finally
        {
            _buildingContent = null;
        }
    }

    /// <summary>
    /// Adds a cleanup action to the unpublished generation currently being built.
    /// </summary>
    private void AddCleanup(Action cleanup) => BuildingContent.Resources.Add(cleanup);

    private VolumeFlyoutContentGeneration BuildingContent =>
        _buildingContent ?? throw new InvalidOperationException("No Volume flyout generation is being built.");

    private static void BeginVolumeSliderDrag(VolumeFlyoutContentGeneration content) =>
        content.ActiveVolumeSliderDragCount++;

    private void EndVolumeSliderDrag(VolumeFlyoutContentGeneration content)
    {
        content.ActiveVolumeSliderDragCount = Math.Max(val1: 0, content.ActiveVolumeSliderDragCount - 1);
        if (IsWindowClosed || content.Resources.IsDisposed || !ReferenceEquals(_activeContent, content)) return;
        FlushPendingRebuild();
    }

    // A background rebuild would tear down an open menu, a device rename or a percent editor
    protected override bool IsContentInteractionActive =>
        _activeContent is { } content
        && (content.ActiveVolumeSliderDragCount > 0
            || IsFlyoutMenuOpen
            || content.DeviceNameEditInteraction.Active != null
            || content.ActivePercentEditors > 0);

    /// <summary>Restores the previous cell offset before the fresh generation can render at offset zero.</summary>
    private void RestoreCellsScrollOffset(VolumeFlyoutContentGeneration content, double offset)
    {
        ScrollViewer? scroll = content.CellsScrollViewer;
        if (scroll == null || !IsVisible) return;

        // The offset clamps against the extent, so measure the fresh generation first
        UpdateLayout();
        if (!ReferenceEquals(_activeContent, content)) return;

        ApplyCellsScrollOffset(scroll, offset);
    }

    private Grid BuildHeader(FlyoutPalette p)
    {
        Grid grid = ControlNames.Assign(
            new Grid { MinHeight = Layout.HeaderMinHeight, Background = Brush(p.Background) },
            parentName: "FlyoutHeader").MapTo(ControlMap.Flyout.Header.ID);
        bool bottomHeader = _settings.FlyoutHeaderAtBottom;

        StackPanel left = ControlNames.Assign(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = HeaderVerticalAlignment(),
                Margin = bottomHeader
                    ? CenteredHeaderMargin(Layout.HeaderLeftMarginBottom)
                    : Layout.HeaderLeftMarginTop
            }, grid);

        Border settingsButton = HeaderIconButton(GlyphCatalog.SETTINGS, p, OpensWindow(_openSettings),
            L(nameof(CommonStrings.Flyout_Settings_Tooltip))).MapTo(ControlMap.Flyout.Header.OpenSettings);
        ControlNames.Assign(settingsButton, parentName: "SettingsButton");
        left.Children.Add(settingsButton);
        Border soundSettingsButton = HeaderIconButton(GlyphCatalog.SOUND_SETTINGS, p,
            () => DeviceShellLinks.OpenSoundSettings(_settings.SoundSettingsTarget),
            L(nameof(AppStrings.Flyout_SoundSettings_Tooltip))).MapTo(ControlMap.Flyout.Header.OpenSoundSettings);
        ControlNames.Assign(soundSettingsButton, parentName: "SoundSettingsButton");
        left.Children.Add(soundSettingsButton);
        Border disabledDevicesButton = HeaderIconButton(
            DisabledDevicesGlyph,
            p,
            ToggleDisabledDevices,
            L(nameof(AppStrings.Flyout_DisabledDevices_Tooltip)))
            .MapTo(ControlMap.Flyout.Header.ToggleDisabledDevices);
        ControlNames.Assign(disabledDevicesButton, parentName: "DisabledDevicesButton");
        left.Children.Add(disabledDevicesButton);

        if (_settings.ShowBluetoothRadioButtonInFlyoutHeader)
        {
            BluetoothRadioPowerState bluetoothRadioState =
                _bluetoothRadioController?.State ?? BluetoothRadioPowerState.Unavailable;
            // NOTE: Stays enabled while the radio is Unavailable or toggling because quick settings still opens
            Border bluetoothRadioButton = HeaderIconButton(
                GlyphCatalog.BLUETOOTH,
                p,
                OnBluetoothRadioButtonActivated,
                BluetoothRadioTooltip(bluetoothRadioState, _settings.FlyoutBluetoothRadioButtonClickGesture))
                .MapTo(ControlMap.Flyout.Header.ToggleBluetoothRadio);
            ControlNames.Assign(bluetoothRadioButton, parentName: "BluetoothRadioButton");
            bluetoothRadioButton.Opacity = bluetoothRadioState == BluetoothRadioPowerState.On
                ? 1.0
                : Layout.HeaderInactiveIconOpacity;
            left.Children.Add(bluetoothRadioButton);
        }

        if (ShowCommunicationsButton)
        {
            Border communications = HeaderIconButton(
                GlyphCatalog.COMMUNICATIONS_ACTIVITY,
                p,
                e => ToggleCommunicationsDucking(e.KeyModifiers),
                L(nameof(AppStrings.Flyout_Communications_Tooltip)))
                .MapTo(ControlMap.Flyout.Header.ToggleCommunicationsDucking);
            ControlNames.Assign(communications, parentName: "CommunicationsDuckingButton");
            communications.Opacity = CommunicationsDucking.IsActive()
                ? 1.0
                : Layout.HeaderInactiveIconOpacity;
            left.Children.Add(communications);
        }

        grid.Children.Add(left);

        if (IsUpdateButtonVisible)
        {
            Border update = TextButton(L(nameof(CommonStrings.Flyout_Update_ButtonText)), p, ShowUpdateConfirmation)
                .MapTo(ControlMap.Flyout.Header.InstallUpdate);
            ControlNames.Assign(update, parentName: "UpdateButton");
            update.Width = Layout.UpdateButtonWidth;
            update.Height = Layout.UpdateButtonHeight;
            update.BorderThickness = Layout.UpdateButtonBorderThickness;
            update.CornerRadius = Rounded(Layout.UpdateButtonCornerRadius);
            if (update.Child is TextBlock updateLabel)
                updateLabel.FontSize = Layout.UpdateButtonFontSize;
            update.HorizontalAlignment = HorizontalAlignment.Right;
            update.VerticalAlignment = HeaderVerticalAlignment();
            update.Margin = bottomHeader
                ? CenteredHeaderMargin(Layout.UpdateButtonMarginBottom)
                : Layout.UpdateButtonMarginTop;
            TrayAppDotNETToolTip.SetTip(update, L(nameof(CommonStrings.Flyout_Update_Tooltip)));
            update.SetValue(ZIndexProperty, Layout.UpdateButtonZIndex);
            grid.Children.Add(update);
        }

        Border undock = BuildUndockButton(p).MapTo(ControlMap.Flyout.Header.Undock);
        ControlNames.Assign(undock, parentName: "UndockButton");
        undock.IsVisible = _settings.AllowFlyoutUndock;
        undock.HorizontalAlignment = HorizontalAlignment.Right;
        undock.VerticalAlignment = HeaderVerticalAlignment();
        undock.Margin = bottomHeader
            ? CenteredHeaderMargin(Layout.UndockButtonMarginBottom)
            : Layout.UndockButtonMarginTop;
        grid.Children.Add(undock);

        return grid;
    }

    private VerticalAlignment HeaderVerticalAlignment() =>
        _settings.FlyoutHeaderAtBottom ? VerticalAlignment.Center : VerticalAlignment.Top;

    private static Thickness CenteredHeaderMargin(Thickness margin) =>
        new(margin.Left, top: 0, margin.Right, bottom: 0);

    private Grid BuildCell(
        AudioDevice device,
        List<AudioAppGroup> groups,
        FlyoutPalette p,
        bool isLast)
    {
        bool expanded = IsAppDrawerExpanded(device);
        bool drawerVisible = groups.Count > 0 && expanded;
        UpdateGroupMeterVisibility(device, groups, drawerVisible);
        bool appsBottom = _settings.FlyoutDeviceLayout == FlyoutDeviceLayoutStyle.AppsBelowDevice;

        Grid root = new Grid().MapTo(ControlMap.Flyout.Devices.Device.ID);
        if (DeviceLayoutVariant(appsBottom) is { } layoutVariant)
            root.MapVariant(layoutVariant);
        root.Children.Add(new Border
        {
            Background = Brush(p.FooterBackground),
            CornerRadius = Rounded(Layout.DeviceCornerRadius),
            Margin = Layout.DeviceCellOuterMargin,
            IsHitTestVisible = false
        });

        Border contentInset = new() { Padding = Layout.DeviceCellContentPadding };
        Grid content = new();
        content.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        content.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        bool gridDrawer = UsesGridDrawer(device);
        Control drawer = gridDrawer
            ? BuildIconGridDrawer(device, groups, p)
            : BuildSliderDrawer(device, groups, p);

        Border appBand = new()
        {
            Background = Brush(p.FooterBackground),
            IsVisible = drawerVisible,
            Padding = gridDrawer
                ? Layout.DeviceAppBandGridPadding
                : appsBottom
                    ? Layout.DeviceAppBandSliderBottomPadding
                    : Layout.DeviceAppBandSliderTopPadding,
            Margin = gridDrawer
                ? appsBottom ? Layout.DeviceAppBandGridBottomMargin : Layout.DeviceAppBandGridTopMargin
                : Layout.ZeroThickness,
            CornerRadius = isLast && appsBottom ? FooterBottomRadius : Layout.ZeroCornerRadius,
            Child = drawer
        };
        Grid.SetRow(appBand, appsBottom ? 1 : 0);
        content.Children.Add(appBand);

        Border deviceBand = new()
        {
            Background = Brush(p.FooterBackground),
            Padding = ResolveDeviceBandPadding(appsBottom),
            CornerRadius = ResolveDeviceBandRadius(isLast, appsBottom, drawerVisible),
            Child = BuildDeviceRow(device, groups, p)
        };
        Grid.SetRow(deviceBand, appsBottom ? 0 : 1);
        content.Children.Add(deviceBand);

        contentInset.Child = content;
        root.Children.Add(contentInset);

        root.Children.Add(new Border
        {
            BorderBrush = Brush(p.SliderTrack, opacity: 0.4),
            BorderThickness = Layout.DeviceOutlineBorderThickness,
            CornerRadius = Rounded(Layout.DeviceCornerRadius),
            Margin = Layout.DeviceCellOuterMargin,
            IsHitTestVisible = false
        });

        HookDeviceForRebuild(device);
        return root;
    }

    /// <summary>
    /// Returns the control map variant for a device card whose apps or title move out of the default order of
    /// apps above the device and title below the slider, or null for that default.
    /// </summary>
    private string? DeviceLayoutVariant(bool appsBottom)
    {
        bool titleAbove = _settings.FlyoutDeviceTitlePosition == FlyoutDeviceTitlePosition.AboveSlider;
        return (appsBottom, titleAbove) switch
        {
            (false, false) => null,
            (false, true) => ControlMap.Variants.TitleAboveSlider,
            (true, false) => ControlMap.Variants.AppsBelowDevice,
            (true, true) => ControlMap.Variants.AppsBelowDeviceTitleAboveSlider
        };
    }

    private ScrollViewer BuildSliderDrawer(AudioDevice device, IReadOnlyList<AudioAppGroup> groups, FlyoutPalette p)
    {
        StackPanel stack = new() { Spacing = 0 };
        foreach (AudioAppGroup group in groups)
            stack.Children.Add(BuildAppSliderRow(device, group, p));

        return new ScrollViewer
        {
            MaxHeight = ResolveSliderDrawerMaxHeight(device),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };
    }

    private ScrollViewer BuildIconGridDrawer(AudioDevice device, IReadOnlyList<AudioAppGroup> groups, FlyoutPalette p)
    {
        WrapPanel panel = new()
        {
            ItemWidth = Layout.AppIconGridSlotSize,
            ItemHeight = Layout.AppIconGridSlotSize,
            HorizontalAlignment = _settings.AppDrawerIconsCenterMode == AppDrawerIconsCenterMode.Off
                ? HorizontalAlignment.Left
                : HorizontalAlignment.Center,
            Orientation = IsVerticalIconStackDirection ? Orientation.Vertical : Orientation.Horizontal,
            MaxWidth = Layout.AppIconGridSlotSize * Math.Max(val1: 1, AppDrawerIconsPerRow)
        };

        IEnumerable<AudioAppGroup> ordered = ResolveGridOrder(groups);
        foreach (AudioAppGroup group in ordered)
            panel.Children.Add(BuildAppIconCell(device, group, p));

        return new ScrollViewer
        {
            MaxHeight = ResolveGridDrawerMaxHeight(device),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = panel
        };
    }

    private Grid BuildAppSliderRow(AudioDevice device, AudioAppGroup group, FlyoutPalette p)
    {
        Grid grid = new Grid
        {
            Margin = Layout.AppSliderRowMargin,
            Opacity = ResolveAppOpacity(device, group),
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            }
        }.MapTo(ControlMap.Flyout.Devices.Device.AppDrawer.App.ID);
        AddAppStateRefresh(group, () => grid.Opacity = ResolveAppOpacity(device, group));

        Control icon = BuildAppIcon(device, group, p, Layout.AppIconImageSize, Layout.AppIconGlyphSize,
            clickable: true);
        icon.Margin = Layout.AppSliderIconMargin;
        Grid.SetColumn(icon, value: 0);
        grid.Children.Add(icon);

        // Read once per generation: toggling the setting fires Changed, and the rebuild re-positions every app
        // slider from the current Windows levels
        bool isLogarithmic = _settings.UseLogarithmicVolumeScale;
        double sliderPercent = AppVolumeScale.SliderPercentFromLevel(group.Volume, isLogarithmic);
        FlyoutSlider slider = BuildVolumeSlider(
            sliderPercent,
            AppSliderPeaks(group.PeakValues, group.Volume, isLogarithmic),
            p,
            v => group.Volume = AppVolumeScale.LevelFromSliderPercent(v, isLogarithmic),
            immediate => _feedback?.PlayForApp(group, immediate));
        slider.MapTo(ControlMap.Flyout.Devices.Device.AppDrawer.App.Volume);
        Grid.SetColumn(slider, value: 1);
        grid.Children.Add(slider);

        (Grid percentHost, TextBlock percent) = BuildPercentLabel(PercentText(sliderPercent), p);
        percent.MapTo(ControlMap.Flyout.Devices.Device.AppDrawer.App.EditPercent);
        ControlMapNodeID editorNode = ControlMap.Flyout.Devices.Device.AppDrawer.App.PercentEditor;
        WirePercentEditor(percentHost, percent, slider, p, editorNode, v =>
        {
            group.Volume = AppVolumeScale.LevelFromSliderPercent(v, isLogarithmic);
            _feedback?.PlayForApp(group, immediate: true);
        });
        Grid.SetColumn(percentHost, value: 2);
        grid.Children.Add(percentHost);

        bool isUserAdjusting = false;
        bool hasDeferredVolume = false;
        slider.UserAdjustmentStarted += (_, _) => isUserAdjusting = true;
        slider.UserAdjustmentCompleted += (_, _) =>
        {
            isUserAdjusting = false;
            if (!hasDeferredVolume) return;
            hasDeferredVolume = false;
            ApplyGroupVolume();
        };
        slider.ValueChanged += (_, value) =>
        {
            if (!isUserAdjusting) return;
            percent.Text = PercentText(value);
        };

        group.PropertyChanged += OnGroupChanged;
        AddCleanup(() => group.PropertyChanged -= OnGroupChanged);
        return grid;

        void OnGroupChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(AudioAppGroup.Volume) when isUserAdjusting:
                    hasDeferredVolume = true;
                    return;
                case nameof(AudioAppGroup.Volume):
                    ApplyGroupVolume();
                    break;
                case nameof(AudioAppGroup.PeakValues):
                    slider.PeakValues = AppSliderPeaks(group.PeakValues, group.Volume, isLogarithmic);
                    break;
            }
        }

        void ApplyGroupVolume()
        {
            double position = AppVolumeScale.SliderPercentFromLevel(group.Volume, isLogarithmic);
            slider.Value = position;
            percent.Text = PercentText(position);
            // The logarithmic meter fraction depends on the level, so it follows volume changes too
            slider.PeakValues = AppSliderPeaks(group.PeakValues, group.Volume, isLogarithmic);
        }
    }

    private Grid BuildAppIconCell(AudioDevice device, AudioAppGroup group, FlyoutPalette p)
    {
        double scale = _settings.AppDrawerIconScalePercent / 100.0;
        double imageSize = Layout.AppIconImageSize * scale;
        double glyphSize = Layout.AppIconGlyphSize * scale;
        double pillSize = Math.Min(Layout.AppIconGridSlotSize, imageSize + Layout.AppIconCellPillExtra);

        Grid cell = new()
        {
            Width = Layout.AppIconGridSlotSize,
            Height = Layout.AppIconGridSlotSize,
            Background = Brushes.Transparent,
            Cursor = device.IsCaptureDevice ? TrayAppDotNETCursors.Arrow : TrayAppDotNETCursors.Hand,
            Opacity = ResolveAppOpacity(device, group)
        };
        TrayAppDotNETToolTip.SetTip(cell, group.TooltipText);
        AddAppStateRefresh(group, () => cell.Opacity = ResolveAppOpacity(device, group));

        Border hover = new()
        {
            Width = pillSize,
            Height = pillSize,
            CornerRadius = Rounded(Layout.AppIconHoverCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            IsHitTestVisible = false
        };
        cell.PointerEntered += (_, _) => hover.Background = Brush(p.ButtonHover);
        cell.PointerExited += (_, _) => hover.Background = Brushes.Transparent;
        cell.Children.Add(hover);

        Control icon = BuildAppIcon(device, group, p, imageSize, glyphSize, clickable: false);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        cell.Children.Add(icon);

        switch (device.IsCaptureDevice)
        {
            case true when _settings.CaptureActivityIndicator == CaptureActivityIndicator.ActiveGlyph
                           && group.State == AudioSessionState.Active:
            {
                TextBlock badge = Text(device.IsExclusiveControlHeld ? GlyphCatalog.LOCK : GlyphCatalog.CIRCLE, p,
                    Layout.AppIconCellBadgeFontSize);
                badge.Foreground = Brush(p.IconForeground);
                badge.HorizontalAlignment = HorizontalAlignment.Right;
                badge.VerticalAlignment = VerticalAlignment.Bottom;
                badge.Margin = Layout.AppIconCellBadgeMargin;
                cell.Children.Add(badge);
                break;
            }
            case false:
                cell.PointerReleased += (_, e) =>
                {
                    if (e.InitialPressMouseButton != MouseButton.Left) return;
                    group.IsMuted = !group.IsMuted;
                    e.Handled = true;
                };
                break;
        }

        return cell;
    }

    private Grid BuildAppIcon(
        AudioDevice device,
        AudioAppGroup group,
        FlyoutPalette p,
        double imageSize,
        double glyphSize,
        bool clickable)
    {
        Grid root = new()
        {
            Width = imageSize,
            Height = imageSize,
            Background = Brushes.Transparent,
            Cursor = clickable && !device.IsCaptureDevice
                ? TrayAppDotNETCursors.Hand
                : TrayAppDotNETCursors.Arrow
        };
        TrayAppDotNETToolTip.SetTip(root, group.TooltipText);

        AppIconResolver.IconHandle? iconHandle = group.AcquireIconHandle();
        if (iconHandle != null)
        {
            BuildingContent.Resources.Own(iconHandle);
            root.Children.Add(new Image
            {
                Source = iconHandle.Icon,
                Width = imageSize,
                Height = imageSize,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        else
        {
            TextBlock fallback = Text(GlyphCatalog.APP_FALLBACK, p, glyphSize);
            fallback.Foreground = Brush(p.IconForeground);
            fallback.HorizontalAlignment = HorizontalAlignment.Center;
            fallback.VerticalAlignment = VerticalAlignment.Center;
            root.Children.Add(fallback);
        }

        TextBlock muteOverlay = Text(GlyphCatalog.APP_MUTE_OVERLAY, p, glyphSize);
        muteOverlay.Foreground = Brush(p.IconForeground);
        muteOverlay.HorizontalAlignment = HorizontalAlignment.Center;
        muteOverlay.VerticalAlignment = VerticalAlignment.Center;
        muteOverlay.Opacity = Layout.AppIconMuteOverlayOpacity;
        muteOverlay.IsVisible = group.IsMuted;
        muteOverlay.IsHitTestVisible = false;
        root.Children.Add(muteOverlay);
        AddAppStateRefresh(group, () => muteOverlay.IsVisible = group.IsMuted);

        root.PointerEntered += (_, _) =>
        {
            if (!device.IsCaptureDevice) muteOverlay.IsVisible = true;
        };
        root.PointerExited += (_, _) =>
        {
            if (!group.IsMuted) muteOverlay.IsVisible = false;
        };
        if (clickable && !device.IsCaptureDevice)
        {
            root.PointerReleased += (_, e) =>
            {
                if (e.InitialPressMouseButton != MouseButton.Left) return;
                e.Handled = true;
                ToggleGroupMute();
            };
            root.MapTo(ControlMap.Flyout.Devices.Device.AppDrawer.App.ToggleMute);
            root.MapActivation(_ => ToggleGroupMute());
        }

        return root;

        void ToggleGroupMute() => group.IsMuted = !group.IsMuted;
    }

    private Grid BuildDeviceRow(AudioDevice device, IReadOnlyList<AudioAppGroup> groups, FlyoutPalette p)
    {
        Grid grid = new();
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        Grid titleRow = BuildDeviceTitleRow(device, groups, p);
        Grid.SetRow(titleRow, DeviceTitleRowIndex);
        grid.Children.Add(titleRow);

        Grid sliderRow = BuildDeviceSliderRow(device, p);
        Grid.SetRow(sliderRow, DeviceSliderRowIndex);
        grid.Children.Add(sliderRow);

        return grid;
    }

    private Grid BuildDeviceTitleRow(AudioDevice device, IReadOnlyList<AudioAppGroup> groups, FlyoutPalette p)
    {
        VolumeFlyoutContentGeneration content = BuildingContent;
        Grid row = new()
        {
            Margin = _settings.FlyoutDeviceTitlePosition == FlyoutDeviceTitlePosition.AboveSlider
                ? Layout.DeviceTitleRowMarginAbove
                : Layout.DeviceTitleRowMarginInline,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            }
        };

        string formatLine = DeviceFormatLine(device);
        Grid nameStack = new Grid { Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center }
            .MapTo(ControlMap.Flyout.Devices.Device.DeviceName);
        if (string.IsNullOrEmpty(formatLine))
            nameStack.RenderTransform = CloneTransform(Layout.DeviceTitleNameNoFormatTransform);

        TextBlock name = Text(device.FriendlyName, p, Layout.DeviceTitleFontSize);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.VerticalAlignment = VerticalAlignment.Center;
        nameStack.PointerPressed += (_, e) =>
        {
            if (e.ClickCount != 2 || e.GetCurrentPoint(nameStack).Properties.PointerUpdateKind !=
                PointerUpdateKind.LeftButtonPressed) return;
            BeginDeviceNameEdit(content, nameStack, device, p);
            e.Handled = true;
        };

        // Keyboard activation renames like a double-click; the right-click format menu has no keyboard path
        nameStack.MapActivation(_ => BeginDeviceNameEdit(content, nameStack, device, p));
        nameStack.Children.Add(name);

        TextBlock? format = null;
        if (!string.IsNullOrEmpty(formatLine))
        {
            Canvas formatCanvas = new()
            {
                ClipToBounds = false,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            format = Text(formatLine, p, Layout.DeviceFormatFontSize);
            format.Background = Brushes.Transparent;
            format.Opacity = Layout.DeviceFormatOpacity;
            format.TextTrimming = TextTrimming.CharacterEllipsis;
            Canvas.SetTop(format, Layout.DeviceFormatCanvasTop);
            formatCanvas.Children.Add(format);
            nameStack.Children.Add(formatCanvas);
        }

        nameStack.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Right) return;
            ShowDefaultFormatMenu(nameStack, device);
            e.Handled = true;
        };

        row.Children.Add(nameStack);

        // The buttons share one panel so the toolbar's single tab stop does not take in the device name
        StackPanel toolbar = new StackPanel { Orientation = Orientation.Horizontal }
            .MapTo(ControlMap.Flyout.Devices.Device.Toolbar.ID);
        Grid.SetColumn(toolbar, value: 1);
        row.Children.Add(toolbar);
        AddTitleButton(toolbar, BuildBatteryButton(device, p),
            ControlMap.Flyout.Devices.Device.Toolbar.ConnectBluetooth);
        AddTitleButton(toolbar, BuildExclusiveButton(device, p),
            ControlMap.Flyout.Devices.Device.Toolbar.ToggleExclusiveMode);
        AddTitleButton(toolbar, BuildEqualizerButton(device, p),
            ControlMap.Flyout.Devices.Device.Toolbar.ToggleEqualizerAPO);
        AddTitleButton(toolbar, BuildListenButton(device, p),
            ControlMap.Flyout.Devices.Device.Toolbar.ToggleListen);
        AddTitleButton(toolbar, BuildDeviceStateButton(device, p),
            ControlMap.Flyout.Devices.Device.Toolbar.SetDefault);
        AddTitleButton(toolbar, BuildDrawerButton(device, groups, p),
            ControlMap.Flyout.Devices.Device.Toolbar.ToggleAppDrawer);

        device.PropertyChanged += OnDeviceChanged;
        AddCleanup(() => device.PropertyChanged -= OnDeviceChanged);
        return row;

        void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(AudioDevice.FriendlyName):
                    name.Text = device.FriendlyName;
                    break;
                case nameof(AudioDevice.BluetoothConnectionSecondsRemaining):
                    format?.Text = DeviceFormatLine(device);
                    break;
                case nameof(AudioDevice.IsDefault) or nameof(AudioDevice.IsDefaultCommunications)
                    when !IsDefaultDeviceButtonVisible(device):
                    RunOnUIThread(() => QueueDeviceOrderingRebuild(content));
                    break;
                default:
                {
                    if (DeviceRebuildProperties.Contains(e.PropertyName ?? string.Empty))
                        QueueRebuild();
                    break;
                }
            }
        }
    }

    private Thickness ResolveDeviceBandPadding(bool appsBottom)
    {
        if (_settings.FlyoutDeviceTitlePosition == FlyoutDeviceTitlePosition.AboveSlider)
        {
            return appsBottom
                ? Layout.DeviceBandBottomPaddingSliderAboveTitle
                : Layout.DeviceBandTopPaddingSliderAboveTitle;
        }

        return appsBottom ? Layout.DeviceBandBottomPadding : Layout.DeviceBandTopPadding;
    }

    private Grid BuildDeviceSliderRow(AudioDevice device, FlyoutPalette p)
    {
        Grid row = new()
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            }
        };

        Border mute = BuildDeviceMuteButton(device, p).MapTo(ControlMap.Flyout.Devices.Device.ToggleMute);
        Grid.SetColumn(mute, value: 0);
        row.Children.Add(mute);

        FlyoutSlider slider = BuildVolumeSlider(
            device.Volume * 100.0,
            SliderPeaks(device.PeakValues),
            p,
            v => device.Volume = (float)(v / 100.0),
            immediate => _feedback?.PlayForDevice(device, immediate)).MapTo(ControlMap.Flyout.Devices.Device.Volume);
        BuildingContent.DeviceSliders[device] = slider;
        Grid.SetColumn(slider, value: 1);
        row.Children.Add(slider);

        (Grid percentHost, TextBlock percent) = BuildPercentLabel(ScalarText(device.Volume), p);
        percent.MapTo(ControlMap.Flyout.Devices.Device.EditPercent);
        WirePercentEditor(percentHost, percent, slider, p, ControlMap.Flyout.Devices.Device.PercentEditor, v =>
        {
            device.Volume = (float)(v / 100.0);
            _feedback?.PlayForDevice(device, immediate: true);
        });
        Grid.SetColumn(percentHost, value: 2);
        row.Children.Add(percentHost);

        bool isUserAdjusting = false;
        bool hasDeferredVolume = false;
        slider.UserAdjustmentStarted += (_, _) => isUserAdjusting = true;
        slider.UserAdjustmentCompleted += (_, _) =>
        {
            isUserAdjusting = false;
            if (!hasDeferredVolume) return;
            hasDeferredVolume = false;
            ApplyDeviceVolume();
        };
        slider.ValueChanged += (_, value) =>
        {
            if (!isUserAdjusting) return;
            percent.Text = ScalarText((float)(value / 100.0));
        };

        device.PropertyChanged += OnDeviceChanged;
        AddCleanup(() => device.PropertyChanged -= OnDeviceChanged);
        UpdateMutedActiveVisuals();
        return row;

        void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(AudioDevice.Volume) when isUserAdjusting:
                    hasDeferredVolume = true;
                    return;
                case nameof(AudioDevice.Volume):
                    ApplyDeviceVolume();
                    break;
                case nameof(AudioDevice.PeakValues):
                    slider.PeakValues = SliderPeaks(device.PeakValues);
                    break;
                case nameof(AudioDevice.IsMuted):
                    RunOnUIThread(UpdateMutedActiveVisuals);
                    break;
                case nameof(AudioDevice.IsActive) or nameof(AudioDevice.State):
                    QueueRebuild();
                    break;
            }
        }

        void UpdateMutedActiveVisuals()
        {
            double opacity = device.IsMuted || !device.IsActive ? 0.4 : 1.0;
            slider.Opacity = opacity;
            percentHost.Opacity = opacity;
        }

        void ApplyDeviceVolume()
        {
            slider.Value = device.Volume * 100.0;
            percent.Text = ScalarText(device.Volume);
        }
    }

    private FlyoutSlider BuildVolumeSlider(
        double percent,
        FlyoutSliderPeakValues peaks,
        FlyoutPalette p,
        Action<double> setPercent,
        Action<bool> playFeedback)
    {
        VolumeFlyoutContentGeneration content = BuildingContent;
        FlyoutSlider slider = new()
        {
            Value = percent,
            PeakValues = peaks,
            Thumb = ResolveSliderThumb(),
            WheelStep = _settings.WheelVolumeStepPercent,
            HitTestVerticalPadding = Layout.SliderHitTestVerticalPadding,
            TrackColor = p.SliderTrack,
            ProgressColor = p.SliderProgress,
            ThumbColor = p.SliderThumb,
            MeterPeakColor = p.MeterPeak,
            MeterPeakStereoColor = p.MeterPeakStereo,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        content.Resources.Own(slider);

        bool updating = false;
        bool dragging = false;
        slider.DragStarted += (_, _) =>
        {
            if (dragging) return;
            dragging = true;
            BeginVolumeSliderDrag(content);
        };
        slider.DragCompleted += (_, _) =>
        {
            if (dragging)
            {
                dragging = false;
                EndVolumeSliderDrag(content);
            }

            playFeedback(true);
        };
        slider.ValueChanged += (_, value) =>
        {
            if (updating) return;
            updating = true;
            try
            {
                setPercent(value);
                if (!dragging) playFeedback(false);
            }
            finally { updating = false; }
        };
        return slider;
    }

    private static FlyoutSliderPeakValues SliderPeaks(MeterPeakValues peaks) => new(peaks.Min, peaks.Max);

    /// <summary>App slider meter, kept on the same scale as the thumb by <see cref="AppVolumeScale"/>.</summary>
    private static FlyoutSliderPeakValues AppSliderPeaks(MeterPeakValues peaks, float level, bool isLogarithmic) =>
        new(
            AppVolumeScale.MeterPeakFraction(peaks.Min, level, isLogarithmic),
            AppVolumeScale.MeterPeakFraction(peaks.Max, level, isLogarithmic));

    private SliderThumbGlyphOption ResolveSliderThumb() =>
        _settings.SliderThumbOptions.FirstOrDefault(o => o.Name == _settings.SliderThumbGlyph)
        ?? SliderThumbGlyphOption.CreateDefaults()[0];

    private (Grid Host, TextBlock Label) BuildPercentLabel(string text, FlyoutPalette p)
    {
        Grid host = new()
        {
            MinWidth = Layout.SliderValueMinWidth,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = Layout.SliderValueMargin
        };

        TextBlock label = Text(text, p, Layout.SliderValueFontSize);
        label.Background = Brushes.Transparent;
        label.TextAlignment = TextAlignment.Right;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.Cursor = TrayAppDotNETCursors.IBeam;
        host.Children.Add(label);
        return (host, label);
    }

    private TextBox BuildPercentEditor(FlyoutPalette p) =>
        new()
        {
            MinWidth = Layout.SliderValueEditorMinWidth,
            FontSize = Layout.SliderValueFontSize,
            Background = Brush(p.Background),
            Foreground = Brush(p.Foreground),
            CaretBrush = Brush(p.Foreground),
            BorderBrush = Brush(p.Border),
            BorderThickness = Layout.SliderValueEditorBorderThickness,
            Padding = Layout.SliderValueEditorPadding,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right
        };

    /// <summary>
    /// Opens an editor over the percent label on a double-click or keyboard activation. The editor is built when it
    /// first opens: every device and app has a percent label, and few of them are ever edited.
    /// </summary>
    private void WirePercentEditor(Grid host, TextBlock label, FlyoutSlider slider, FlyoutPalette p,
        ControlMapNodeID editorNode, Action<double> setPercent)
    {
        VolumeFlyoutContentGeneration content = BuildingContent;
        TextBox? editor = null;
        bool isOpen = false;
        label.PointerPressed += OnLabelPointerPressed;

        // Keyboard activation of the percent label opens the editor like a double-click
        label.MapActivation(_ => OpenEditor());
        content.Resources.Add(() =>
        {
            label.PointerPressed -= OnLabelPointerPressed;
            if (editor != null)
            {
                editor.KeyDown -= OnEditorKeyDown;
                editor.LostFocus -= OnEditorLostFocus;
                editor.IsVisible = false;
                editor.Text = null;
            }

            if (isOpen) content.ActivePercentEditors--;
            isOpen = false;
        });
        return;

        void OnLabelPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.ClickCount != 2) return;
            if (OpenEditor()) e.Handled = true;
        }

        bool OpenEditor()
        {
            if (!slider.IsEnabled || !slider.IsVisible) return false;

            editor ??= CreateEditor();

            // An open editor holds background rebuilds until it commits or cancels
            if (!isOpen) content.ActivePercentEditors++;
            isOpen = true;
            editor.Text = label.Text;
            label.IsVisible = false;
            editor.IsVisible = true;
            editor.Focus();
            editor.SelectAll();
            return true;
        }

        TextBox CreateEditor()
        {
            TextBox created = BuildPercentEditor(p).MapTo(editorNode);
            ControlNames.Assign(created, host);
            created.KeyDown += OnEditorKeyDown;
            created.LostFocus += OnEditorLostFocus;
            host.Children.Add(created);
            return created;
        }

        void CloseEditor()
        {
            editor?.IsVisible = false;
            label.IsVisible = true;
            if (!isOpen) return;

            isOpen = false;
            content.ActivePercentEditors--;
            if (ReferenceEquals(_activeContent, content)) FlushPendingRebuild();
        }

        void OnEditorKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CloseEditor();
                e.Handled = true;
                return;
            }

            if (e.Key != Key.Enter) return;
            Commit();
            e.Handled = true;
        }

        void OnEditorLostFocus(object? sender, RoutedEventArgs e)
        {
            if (editor?.IsVisible != true) return;
            Commit();
        }

        void Commit()
        {
            string text = editor?.Text ?? string.Empty;
            CloseEditor();
            ApplyPercentText(text, slider, setPercent);
        }
    }

    private static void ApplyPercentText(string text, FlyoutSlider slider, Action<double> setPercent)
    {
        if (!TryParseSliderPercent(text, out double value)) return;
        double clamped = Math.Clamp(value, min: 0, max: 100);
        bool changed = Math.Abs(slider.Value - clamped) > 0.001;
        slider.Value = clamped;
        if (!changed) return;
        setPercent(clamped);
    }

    private static bool TryParseSliderPercent(string text, out double value)
    {
        string trimmed = text.Trim();
        if (trimmed.EndsWith('%'))
            trimmed = trimmed[..^1].Trim();

        bool parsed = double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
                      || double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        return parsed && !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private Border BuildDeviceMuteButton(AudioDevice device, FlyoutPalette p)
    {
        Glyph normalGlyph = DeviceVolumeGlyph(device);
        bool isPointerOver = false;
        TextBlock glyph = Text(normalGlyph, p, Layout.DeviceMuteGlyphFontSize);
        glyph.Foreground = Brush(p.IconForeground);
        glyph.VerticalAlignment = VerticalAlignment.Center;
        ApplyDeviceMuteGlyphStyle(glyph, normalGlyph);

        Grid slot = new()
        {
            Width = Layout.DeviceMuteSlotWidth,
            Height = Layout.DeviceMuteSlotHeight,
            ClipToBounds = false,
            Children = { glyph }
        };

        Border button = DeviceIconButton(glyph: null, p, () => device.IsMuted = !device.IsMuted,
            Layout.DeviceMuteButtonWidth, Layout.DeviceMuteButtonHeight);
        button.Margin = Layout.DeviceMuteButtonMargin;
        button.Child = slot;
        UpdateVisual();

        button.PointerEntered += (_, _) =>
        {
            isPointerOver = true;
            UpdateVisual();
        };
        button.PointerExited += (_, _) =>
        {
            isPointerOver = false;
            UpdateVisual();
        };

        device.PropertyChanged += OnDeviceChanged;
        AddCleanup(() => device.PropertyChanged -= OnDeviceChanged);

        return button;

        void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(AudioDevice.Volume)
                or nameof(AudioDevice.IsMuted)
                or nameof(AudioDevice.IsActive)
                or nameof(AudioDevice.IsCaptureSleeping)
                or nameof(AudioDevice.IsListeningToThisDevice))) return;

            RunOnUIThread(UpdateVisual);
        }

        void UpdateVisual()
        {
            normalGlyph = DeviceVolumeGlyph(device);
            Glyph visibleGlyph = isPointerOver ? DeviceMuteTogglePreviewGlyph(device) : normalGlyph;
            ApplyDeviceMuteGlyphStyle(glyph, visibleGlyph);

            button.Opacity = device.IsMuted || !device.IsActive ? 0.4 : 1.0;
            TrayAppDotNETToolTip.SetTip(
                button,
                device.IsMuted
                    ? L(nameof(AppStrings.Flyout_DeviceUnmute_Tooltip))
                    : L(nameof(AppStrings.Flyout_DeviceMute_Tooltip)));
        }
    }

    private void ApplyDeviceMuteGlyphStyle(TextBlock glyphHost, Glyph glyph)
    {
        glyphHost.FontSize = Layout.DeviceMuteGlyphFontSize;
        glyphHost.FontWeight = FontWeight.Normal;
        glyphHost.HorizontalAlignment = IsMicrophoneGlyph(glyph)
            ? HorizontalAlignment.Center
            : HorizontalAlignment.Right;
        glyphHost.RenderTransform = null;
        GlyphApplicator.ApplyTo(glyphHost, glyph);
        PreventIconGlyphClipping(glyphHost, Layout.IconGlyphLineHeightPadding);
    }

    private static bool IsMicrophoneGlyph(Glyph glyph) =>
        glyph.Text == GlyphCatalog.MICROPHONE.Text
        || glyph.Text == GlyphCatalog.MICROPHONE_OFF.Text
        || glyph.Text == GlyphCatalog.MICROPHONE_LISTENING.Text
        || glyph.Text == GlyphCatalog.MICROPHONE_SLEEP.Text;

    private Border? BuildBatteryButton(AudioDevice device, FlyoutPalette p)
    {
        bool visible = device.IsBluetooth
                       && (device.IsCaptureDevice
                           ? _settings.ShowBatteryButtonForRecording
                           : _settings.ShowBatteryButtonForPlayback);
        if (!visible) return null;

        int? displayedBatteryLevel = ResolveBluetoothBatteryLevel(
            device.IsDisconnected,
            device.BatteryLevel,
            device.LastKnownBatteryLevel);
        Glyph glyph = device switch
        {
            { IsBluetoothConnectionPending: true } => GlyphCatalog.BLUETOOTH,
            { IsBluetoothAudioWaiting: true } => GlyphCatalog.BLUETOOTH_AUDIO_WAITING,
            _ when displayedBatteryLevel.HasValue => BatteryGlyph(displayedBatteryLevel.Value),
            _ => GlyphCatalog.BLUETOOTH
        };

        Border button = DeviceIconButton(glyph, p, e =>
        {
            BluetoothButtonAction action = ResolveBluetoothButtonAction(
                device.IsDisconnected,
                device.IsBluetoothConnectionPending,
                e.KeyModifiers);
            switch (action)
            {
                case BluetoothButtonAction.Connect:
                case BluetoothButtonAction.Retry:
                    _audioManager.ConnectBluetoothDevice(device);
                    break;
                case BluetoothButtonAction.Disconnect:
                    _audioManager.DisconnectBluetoothDevice(device);
                    break;
                case BluetoothButtonAction.None:
                default:
                    break;
            }
        });
        button.Margin = Layout.BluetoothBatteryButtonMargin;
        button.Focusable = false;
        button.Opacity = device.IsActive
                         || device.IsBluetoothAudioWaiting
                         || device.IsBluetoothConnectionPending
            ? 1.0
            : 0.4;
        TrayAppDotNETToolTip.SetTip(button, BluetoothButtonTooltip(device, displayedBatteryLevel));

        if (device.IsBluetoothConnectionPending)
        {
            Control? glyphControl = button.Child;
            button.Child = null;
            Grid overlayHost = new() { IsHitTestVisible = false, ClipToBounds = false };
            if (glyphControl != null) overlayHost.Children.Add(glyphControl);
            BluetoothConnectionCountdownOverlay overlay = BuildingContent.Resources.Own(
                new BluetoothConnectionCountdownOverlay(
                    device.BluetoothConnectionDeadlineMilliseconds,
                    TimeConstants.BluetoothConnectionAttemptTimeoutMs,
                    p.IconForeground,
                    Layout.BluetoothConnectionOverlaySize,
                    Layout.BluetoothConnectionOverlayOpacity,
                    Layout.BluetoothConnectionOverlayStrokeThickness));
            overlayHost.Children.Add(overlay);
            button.Child = overlayHost;
        }

        return button;
    }

    internal static int? ResolveBluetoothBatteryLevel(
        bool isDisconnected,
        int? currentBatteryLevel,
        int? lastKnownBatteryLevel) =>
        isDisconnected ? lastKnownBatteryLevel : currentBatteryLevel;

    internal static BluetoothButtonAction ResolveBluetoothButtonAction(
        bool isDisconnected,
        bool isConnectionPending,
        KeyModifiers keyModifiers)
    {
        if (isConnectionPending) return BluetoothButtonAction.Retry;
        if (isDisconnected) return BluetoothButtonAction.Connect;
        return (keyModifiers & KeyModifiers.Control) != 0
            ? BluetoothButtonAction.Disconnect
            : BluetoothButtonAction.None;
    }

    private static string BluetoothButtonTooltip(AudioDevice device, int? displayedBatteryLevel)
    {
        if (device.IsBluetoothConnectionPending)
            return L(nameof(AppStrings.Flyout_BluetoothButton_Tooltip_ConnectionPending));

        if (device.IsBluetoothAudioWaiting) return L(nameof(AppStrings.Flyout_BluetoothButton_Tooltip_AudioWaiting));

        if (device.IsDisconnected)
        {
            return displayedBatteryLevel.HasValue
                ? string.Format(
                    L(nameof(AppStrings.Flyout_BatteryButton_Tooltip_Disconnected_Format)),
                    displayedBatteryLevel.Value)
                : L(nameof(AppStrings.Flyout_BluetoothButton_Tooltip_Disconnected));
        }

        return displayedBatteryLevel.HasValue
            ? string.Format(
                L(nameof(AppStrings.Flyout_BatteryButton_Tooltip_Format)),
                displayedBatteryLevel.Value)
            : L(nameof(AppStrings.Flyout_BluetoothButton_Tooltip_Connected));
    }

    private Border? BuildExclusiveButton(AudioDevice device, FlyoutPalette p)
    {
        bool visible = device.IsCaptureDevice
            ? _settings.ShowLockButtonForRecording
            : _settings.ShowLockButtonForPlayback;
        if (!visible) return null;

        Border button = DeviceIconButton(ExclusiveButtonGlyph(device), p, device.ToggleAllowExclusiveControl);
        TextBlock? glyph = button.Child as TextBlock;
        UpdateVisual();

        device.PropertyChanged += OnDeviceChanged;
        AddCleanup(() => device.PropertyChanged -= OnDeviceChanged);
        return button;

        void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(AudioDevice.IsExclusiveModeAllowed)
                or nameof(AudioDevice.IsExclusiveControlHeld))) return;

            RunOnUIThread(UpdateVisual);
        }

        void UpdateVisual()
        {
            if (glyph != null) GlyphApplicator.ApplyTo(glyph, ExclusiveButtonGlyph(device));
            button.Opacity = device.IsExclusiveModeAllowed ? 1.0 : 0.4;
            TrayAppDotNETToolTip.SetTip(button, device.IsExclusiveModeAllowed
                ? device.IsExclusiveControlHeld
                    ? L(nameof(AppStrings.Flyout_ExclusiveMode_Tooltip_Held))
                    : L(nameof(AppStrings.Flyout_ExclusiveMode_Tooltip_Allowed))
                : L(nameof(AppStrings.Flyout_ExclusiveMode_Tooltip_Disallowed)));
        }
    }

    private Border? BuildEqualizerButton(AudioDevice device, FlyoutPalette p)
    {
        bool visible = device.IsCaptureDevice
            ? _settings.ShowEqualizerAPOButtonForRecording
            : _settings.ShowEqualizerAPOButtonForPlayback;
        if (!visible) return null;

        Border button = DeviceIconButton(glyph: null, p, e =>
        {
            try
            {
                if ((e.KeyModifiers & KeyModifiers.Control) != 0)
                    EqualizerAPOMonitor.OpenConfigurationEditor(device);
                else if (device.EqualizerAPOState == EqualizerAPOState.NotAvailable)
                    ShowEqualizerAPONotAvailableDialog();
                else
                    device.ToggleEqualizerAPO();
            }
            catch (Exception ex) { TADNLog.Log($"VolumeFlyout.EqualizerAPO: {ex.Message}"); }
        }, _ => EqualizerAPOMonitor.OpenConfigurationEditor(device));

        Grid glyphs = new() { ClipToBounds = false };
        TextBlock equalizer = Text(GlyphCatalog.EQUALIZER, p, Layout.EqualizerFontSize);
        equalizer.Foreground = Brush(p.IconForeground);
        PreventIconGlyphClipping(equalizer, Layout.IconGlyphLineHeightPadding);
        glyphs.Children.Add(equalizer);
        TextBlock badge = Text(GlyphCatalog.SIGNAL_NOT_CONNECTED, p, Layout.EqualizerBadgeFontSize,
            FontWeight.ExtraBold);
        badge.Foreground = Brush(p.IconForeground);
        badge.HorizontalAlignment = HorizontalAlignment.Right;
        badge.VerticalAlignment = VerticalAlignment.Bottom;
        badge.Margin = Layout.EqualizerBadgeMargin;
        PreventIconGlyphClipping(badge, Layout.IconGlyphLineHeightPadding);
        glyphs.Children.Add(badge);

        button.Child = glyphs;
        UpdateVisual();

        device.PropertyChanged += OnDeviceChanged;
        AddCleanup(() => device.PropertyChanged -= OnDeviceChanged);
        return button;

        void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(AudioDevice.EqualizerAPOState)) return;
            RunOnUIThread(UpdateVisual);
        }

        void UpdateVisual()
        {
            equalizer.Opacity = device.EqualizerAPOState == EqualizerAPOState.Running ? 1.0 : 0.4;
            badge.IsVisible = device.EqualizerAPOState == EqualizerAPOState.NotAvailable;
            TrayAppDotNETToolTip.SetTip(button, EqualizerTooltip(device.EqualizerAPOState));
        }
    }

    private Border? BuildListenButton(AudioDevice device, FlyoutPalette p)
    {
        if (!device.IsCaptureDevice || !_settings.ShowListenButtonForRecording) return null;

        Border? button = null;
        button = DeviceIconButton(GlyphCatalog.EAR_LISTEN, p, e =>
        {
            if ((e.KeyModifiers & KeyModifiers.Control) != 0)
                device.SetListenTarget(targetDeviceID: null, enable: true);
            else
                device.SetListenEnabled(!device.IsListeningToThisDevice);
        }, _ => ShowListenTargetMenu(button!, device));
        TrayAppDotNETToolTip.SetTip(button, L(nameof(AppStrings.Flyout_ListenButton_Tooltip)));
        UpdateVisual();

        device.PropertyChanged += OnDeviceChanged;
        AddCleanup(() => device.PropertyChanged -= OnDeviceChanged);
        return button;

        void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(AudioDevice.IsListeningToThisDevice)) return;
            RunOnUIThread(UpdateVisual);
        }

        void UpdateVisual() => button.Opacity = device.IsListeningToThisDevice ? 1.0 : 0.4;
    }

    private Border? BuildDeviceStateButton(AudioDevice device, FlyoutPalette p)
    {
        if (!IsDefaultDeviceButtonVisible(device)) return null;

        VolumeFlyoutContentGeneration content = BuildingContent;
        Border button = DeviceIconButton(glyph: null, p, e =>
        {
            if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                device.SetAsDefaultCommunications();
            else if ((e.KeyModifiers & KeyModifiers.Control) != 0)
                device.SetEnabled(!device.IsActive);
            else
                device.SetAsDefault();
        }, _ => DeviceShellLinks.OpenDeviceProperties(device));
        TextBlock glyph = Text(DeviceStateGlyph(device), p, Layout.DeviceStateFontSize);
        glyph.Foreground = Brush(p.IconForeground);
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        button.Child = glyph;
        TrayAppDotNETToolTip.SetTip(button, L(nameof(AppStrings.Flyout_DeviceIcon_Tooltip)));
        TrackDeviceStateButtonHover(content, button);
        UpdateVisual();

        device.PropertyChanged += OnDeviceChanged;
        AddCleanup(() => device.PropertyChanged -= OnDeviceChanged);
        return button;

        void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(AudioDevice.IsDefault)
                or nameof(AudioDevice.IsDefaultCommunications)
                or nameof(AudioDevice.IsActive)
                or nameof(AudioDevice.State))) return;

            RunOnUIThread(() =>
            {
                UpdateVisual();
                if (e.PropertyName is nameof(AudioDevice.IsDefault) or nameof(AudioDevice.IsDefaultCommunications))
                    QueueDeviceOrderingRebuild(content);
            });
        }

        void UpdateVisual()
        {
            Glyph stateGlyph = DeviceStateGlyph(device);
            glyph.FontSize = Layout.DeviceStateFontSize;
            glyph.FontWeight = FontWeight.Normal;
            glyph.RenderTransform = null;
            GlyphApplicator.ApplyTo(glyph, stateGlyph);
            PreventIconGlyphClipping(glyph, Layout.IconGlyphLineHeightPadding);
            button.Opacity = device.IsActive ? 1.0 : 0.4;
        }
    }

    private bool IsDefaultDeviceButtonVisible(AudioDevice device) =>
        device.IsCaptureDevice
            ? _settings.ShowDefaultDeviceButtonForRecording
            : _settings.ShowDefaultDeviceButtonForPlayback;

    private void TrackDeviceStateButtonHover(VolumeFlyoutContentGeneration content, Control button)
    {
        bool pointerOver = false;
        button.PointerEntered += (_, _) =>
        {
            if (pointerOver) return;
            pointerOver = true;
            content.HoveredDeviceStateButtonCount++;
        };
        button.PointerExited += (_, _) =>
        {
            if (!pointerOver) return;
            pointerOver = false;
            content.HoveredDeviceStateButtonCount = Math.Max(val1: 0, content.HoveredDeviceStateButtonCount - 1);
            FlushDeviceOrderingRebuild(content);
        };
        AddCleanup(() =>
        {
            if (!pointerOver) return;
            pointerOver = false;
            content.HoveredDeviceStateButtonCount = Math.Max(val1: 0, content.HoveredDeviceStateButtonCount - 1);
        });
    }

    private void QueueDeviceOrderingRebuild(VolumeFlyoutContentGeneration content)
    {
        if (_settings.FlyoutDeviceSort != FlyoutDeviceSortOrder.StateGrouped) return;

        content.DeviceOrderingRebuildPending = true;
        FlushDeviceOrderingRebuild(content);
    }

    private void FlushDeviceOrderingRebuild(VolumeFlyoutContentGeneration content)
    {
        if (!content.DeviceOrderingRebuildPending || content.HoveredDeviceStateButtonCount > 0) return;
        if (!ReferenceEquals(_activeContent, content)) return;

        content.DeviceOrderingRebuildPending = false;
        QueueRebuild();
    }

    private Border BuildDrawerButton(AudioDevice device, IReadOnlyList<AudioAppGroup> groups, FlyoutPalette p)
    {
        bool hasGroups = groups.Count > 0;
        bool expanded = IsAppDrawerExpanded(device);
        // An expanded drawer shows the down chevron and a collapsed one the up chevron, as it always has
        Border button = DeviceIconButton(expanded ? GlyphCatalog.CHEVRON_DOWN_SMALL : GlyphCatalog.CHEVRON_UP_SMALL, p,
            () =>
            {
                if (!hasGroups) return;
                SetAppDrawerExpanded(device, !expanded);
                RebuildNow();
                QueuePositionNearTray();
            }, enabled: hasGroups);
        button.Opacity = hasGroups ? 1.0 : 0.4;
        return button;
    }

    private static void AddTitleButton(StackPanel toolbar, Control? button, ControlMapNodeID node)
    {
        if (button == null) return;
        toolbar.Children.Add(button.MapTo(node));
    }

    private Border HeaderIconButton(Glyph? glyph, FlyoutPalette p, Action click, string? tooltip,
        bool enabled = true) =>
        HeaderIconButton(glyph, p, _ => click(), tooltip, enabled);

    private Border HeaderIconButton(Glyph? glyph, FlyoutPalette p, Action<ControlActivation> click,
        string? tooltip, bool enabled = true)
    {
        Border button = IconButton(
            glyph,
            HeaderButtonPalette(p),
            p,
            click,
            Layout.HeaderIconButtonWidth,
            Layout.HeaderIconButtonHeight,
            Layout.HeaderIconButtonFontSize,
            enabled,
            _settings.FlyoutHeaderAtBottom
                ? CenteredHeaderMargin(Layout.HeaderIconButtonMargin)
                : Layout.HeaderIconButtonMargin,
            tooltip);
        button.CornerRadius = Rounded(Layout.HeaderIconButtonCornerRadius);
        if (button.Child is TextBlock text)
            text.LineHeight = Layout.HeaderIconButtonGlyphLineHeight;
        return button;
    }

    private Border BuildUndockButton(FlyoutPalette p)
    {
        FlyoutControlPalette palette = HeaderButtonPalette(p);
        VolumeFlyoutContentGeneration content = BuildingContent;
        FlyoutUndockButtonController controller = content.Resources.Own(
            new FlyoutUndockButtonController(new FlyoutUndockButtonOptions
            {
                Width = Layout.UndockButtonWidth,
                Height = Layout.UndockButtonHeight,
                FontSize = Layout.UndockButtonFontSize,
                FontWeight = FontWeight.Normal,
                CornerRadius = Rounded(Layout.UndockButtonCornerRadius),
                IsVisible = _settings.AllowFlyoutUndock,
                Owner = this,
                Docking = Docking,
                Palette = palette,
                CanStartInteraction = () =>
                    !IsWindowClosed
                    && !content.Resources.IsDisposed
                    && ReferenceEquals(_activeContent, content),
                DraggingChanged = SetUndockButtonDragging,
                InteractionCompleted = committedChange =>
                {
                    if (IsWindowClosed || content.Resources.IsDisposed || !ReferenceEquals(_activeContent, content))
                        return;
                    if (committedChange == FlyoutDockStateChange.PositionSaved) RebuildNow();
                    FlushPendingRebuild();
                },
                DragThreshold = Layout.DragThreshold
            }));
        controller.Glyph.Foreground = Brush(p.IconForeground);
        controller.Glyph.LineHeight = Layout.UndockButtonGlyphLineHeight;
        content.UndockButtonController = controller;
        return controller.Button;
    }

    private Border DeviceIconButton(
        Glyph? glyph,
        FlyoutPalette p,
        Action click,
        double? width = null,
        double? height = null,
        double? fontSize = null,
        bool enabled = true) =>
        DeviceIconButton(glyph, p, _ => click(), rightClick: null, width, height, fontSize, enabled);

    private Border DeviceIconButton(
        Glyph? glyph,
        FlyoutPalette p,
        Action<ControlActivation> click,
        Action<ControlActivation>? rightClick = null,
        double? width = null,
        double? height = null,
        double? fontSize = null,
        bool enabled = true) =>
        IconButton(
            glyph,
            DeviceButtonPalette(p),
            p,
            click,
            width ?? Layout.DeviceIconButtonWidth,
            height ?? Layout.DeviceIconButtonHeight,
            fontSize ?? Layout.DeviceIconButtonFontSize,
            enabled,
            Layout.DeviceIconButtonMargin,
            tooltip: null,
            rightClick);

    // Header buttons press darker than device buttons; both follow the one Common hover and pressed rule
    private static FlyoutControlPalette HeaderButtonPalette(FlyoutPalette p) =>
        ButtonPalette(p, p.Pressed, p.Pressed);

    private static FlyoutControlPalette DeviceButtonPalette(FlyoutPalette p) =>
        ButtonPalette(p, p.ButtonHover, p.ButtonPressed);

    private static FlyoutControlPalette ButtonPalette(FlyoutPalette p, Color hover, Color pressed) =>
        new(
            p.Foreground,
            p.SecondaryForeground,
            p.Border,
            hover,
            pressed,
            p.ControlBackground,
            p.Background,
            p.IconForeground,
            p.SliderTrack,
            p.SliderProgress,
            p.SliderThumb);

    private Border IconButton(
        Glyph? glyph,
        FlyoutControlPalette buttonPalette,
        FlyoutPalette p,
        Action<ControlActivation> click,
        double width,
        double height,
        double fontSize,
        bool enabled,
        Thickness margin,
        string? tooltip,
        Action<ControlActivation>? rightClick = null)
    {
        Control content;
        if (glyph == null || fontSize <= 0)
            content = new Grid { IsHitTestVisible = false, ClipToBounds = false };
        else
        {
            TextBlock text = Text(glyph, p, fontSize);
            text.Foreground = Brush(p.IconForeground);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.VerticalAlignment = VerticalAlignment.Center;
            PreventIconGlyphClipping(text, Layout.IconGlyphLineHeightPadding);
            content = text;
        }

        Border button = TrayAppDotNETFlyoutUI.IconButtonCore(
            content,
            buttonPalette,
            click,
            width,
            height,
            enabled,
            margin,
            tooltip,
            rightClick,
            Rounded(Layout.IconButtonCornerRadius));
        button.ClipToBounds = false;
        return button;
    }

    private Border TextButton(string text, FlyoutPalette p, Action click) =>
        TrayAppDotNETFlyoutUI.TextButton(
            text,
            DeviceButtonPalette(p),
            click,
            Layout.TextButtonFontSize,
            padding: new Thickness(0),
            cornerRadius: Rounded(Layout.TextButtonCornerRadius));

    /// <summary>
    /// Runs a UI action without letting observer update failures escape Avalonia callbacks.
    /// </summary>
    private static void RunOnUIThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            RunUIAction(action);
            return;
        }

        Dispatcher.UIThread.Post(() => RunUIAction(action), DispatcherPriority.Background);
    }

    /// <summary>
    /// Executes one UI update and logs failures.
    /// </summary>
    private static void RunUIAction(Action action)
    {
        try { action(); }
        catch (Exception ex) { TADNLog.Log($"VolumeFlyoutWindow UI action failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    protected override void OnDockStateChanged(FlyoutDockStateChange change)
    {
        _activeContent?.UndockButtonController?.UpdateVisual();

        // The header layout differs while undocked
        if (change is FlyoutDockStateChange.Undocked or FlyoutDockStateChange.Redocked) RebuildNow();
    }

    /// <summary>Shows or hides disabled playback and recording devices as one flyout action.</summary>
    private void ToggleDisabledDevices()
    {
        bool showDisabledDevices = !ShowsDisabledDevices;
        _settings.ShowDisabledPlaybackDevices = showDisabledDevices;
        _settings.ShowDisabledRecordingDevices = showDisabledDevices;
    }

    /// <summary>Header Bluetooth button outcome for one left click or Enter/Space press.</summary>
    internal enum BluetoothRadioButtonAction
    {
        None,
        ToggleRadio,
        OpenQuickSettings
    }

    /// <summary>Runs the header Bluetooth button's action for a left click or for Enter/Space.</summary>
    private void OnBluetoothRadioButtonActivated(ControlActivation activation)
    {
        if (IsWindowClosed || !_settings.ShowBluetoothRadioButtonInFlyoutHeader) return;

        BluetoothRadioController? controller = _bluetoothRadioController;
        bool canToggleRadio = controller != null
                              && !_isBluetoothRadioToggleInFlight
                              && controller.State != BluetoothRadioPowerState.Unavailable;
        BluetoothRadioButtonAction action = ResolveBluetoothRadioButtonAction(
            _settings.FlyoutBluetoothRadioButtonClickGesture,
            activation.KeyModifiers,
            canToggleRadio);
        switch (action)
        {
            case BluetoothRadioButtonAction.ToggleRadio when controller != null:
                ToggleBluetoothRadio(controller);
                break;
            case BluetoothRadioButtonAction.OpenQuickSettings:
                // Like the sound settings button: the flyout auto-hides when the panel takes the foreground
                DeviceShellLinks.OpenBluetoothQuickSettings();
                break;
            case BluetoothRadioButtonAction.None:
            default:
                break;
        }
    }

    private async void ToggleBluetoothRadio(BluetoothRadioController controller)
    {
        _isBluetoothRadioToggleInFlight = true;
        try
        {
            await controller.ToggleAsync();
        }
        finally
        {
            _isBluetoothRadioToggleInFlight = false;
        }
    }

    /// <summary>
    /// Resolves a header Bluetooth button activation. The configured power gesture toggles the radio when a toggle
    /// can start; any other modifiers open Windows Bluetooth quick settings. A power gesture that cannot toggle,
    /// because the radio is Unavailable or a toggle is in flight, does nothing rather than open a panel the user did
    /// not ask for.
    /// </summary>
    internal static BluetoothRadioButtonAction ResolveBluetoothRadioButtonAction(
        BluetoothRadioButtonClickGesture powerGesture,
        KeyModifiers modifiers,
        bool canToggleRadio)
    {
        if (modifiers != BluetoothRadioButtonClickGestureModifiers(powerGesture))
            return BluetoothRadioButtonAction.OpenQuickSettings;

        return canToggleRadio ? BluetoothRadioButtonAction.ToggleRadio : BluetoothRadioButtonAction.None;
    }

    /// <summary>Modifiers held with the left click for each click gesture.</summary>
    internal static KeyModifiers BluetoothRadioButtonClickGestureModifiers(BluetoothRadioButtonClickGesture gesture) =>
        gesture switch
        {
            BluetoothRadioButtonClickGesture.LeftClick => KeyModifiers.None,
            BluetoothRadioButtonClickGesture.ControlLeftClick => KeyModifiers.Control,
            BluetoothRadioButtonClickGesture.AltLeftClick => KeyModifiers.Alt,
            BluetoothRadioButtonClickGesture.ShiftLeftClick => KeyModifiers.Shift,
            _ => throw new ArgumentOutOfRangeException(nameof(gesture), gesture, message: null)
        };

    /// <summary>
    /// Click the tooltip names for opening Bluetooth quick settings: a plain click, or Ctrl+Click when a plain click
    /// is the power gesture.
    /// </summary>
    internal static BluetoothRadioButtonClickGesture BluetoothQuickSettingsClickGesture(
        BluetoothRadioButtonClickGesture powerGesture) =>
        powerGesture == BluetoothRadioButtonClickGesture.LeftClick
            ? BluetoothRadioButtonClickGesture.ControlLeftClick
            : BluetoothRadioButtonClickGesture.LeftClick;

    private static string BluetoothRadioTooltip(
        BluetoothRadioPowerState state,
        BluetoothRadioButtonClickGesture powerGesture)
    {
        string powerGestureText = BluetoothRadioButtonClickGestureText(powerGesture);
        string quickSettingsGestureText =
            BluetoothRadioButtonClickGestureText(BluetoothQuickSettingsClickGesture(powerGesture));
        return state switch
        {
            BluetoothRadioPowerState.On => string.Format(
                CultureInfo.CurrentCulture,
                L(nameof(AppStrings.Flyout_BluetoothRadio_Tooltip_On)),
                powerGestureText,
                quickSettingsGestureText),
            BluetoothRadioPowerState.Off => string.Format(
                CultureInfo.CurrentCulture,
                L(nameof(AppStrings.Flyout_BluetoothRadio_Tooltip_Off)),
                powerGestureText,
                quickSettingsGestureText),
            BluetoothRadioPowerState.Unavailable => string.Format(
                CultureInfo.CurrentCulture,
                L(nameof(AppStrings.Flyout_BluetoothRadio_Tooltip_Unavailable)),
                quickSettingsGestureText),
            BluetoothRadioPowerState.Unknown => string.Format(
                CultureInfo.CurrentCulture,
                L(nameof(AppStrings.Flyout_BluetoothRadio_Tooltip_Unknown)),
                quickSettingsGestureText),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, message: null)
        };
    }

    private static string BluetoothRadioButtonClickGestureText(BluetoothRadioButtonClickGesture gesture) =>
        gesture switch
        {
            BluetoothRadioButtonClickGesture.LeftClick =>
                L(nameof(AppStrings.Settings_Flyout_BluetoothRadioButtonClickGesture_LeftClick)),
            BluetoothRadioButtonClickGesture.ControlLeftClick =>
                L(nameof(AppStrings.Settings_Flyout_BluetoothRadioButtonClickGesture_ControlLeftClick)),
            BluetoothRadioButtonClickGesture.AltLeftClick =>
                L(nameof(AppStrings.Settings_Flyout_BluetoothRadioButtonClickGesture_AltLeftClick)),
            BluetoothRadioButtonClickGesture.ShiftLeftClick =>
                L(nameof(AppStrings.Settings_Flyout_BluetoothRadioButtonClickGesture_ShiftLeftClick)),
            _ => throw new ArgumentOutOfRangeException(nameof(gesture), gesture, message: null)
        };

    private static void ToggleCommunicationsDucking(KeyModifiers modifiers)
    {
        CommunicationsDuckingMode mode;
        if ((modifiers & KeyModifiers.Alt) != 0) mode = CommunicationsDuckingMode.Reduce50;
        else if ((modifiers & KeyModifiers.Control) != 0) mode = CommunicationsDuckingMode.Reduce80;
        else
        {
            mode = CommunicationsDucking.IsActive()
                ? CommunicationsDuckingMode.DoNothing
                : CommunicationsDuckingMode.MuteAll;
        }

        CommunicationsDucking.SetMode(mode);
    }

    private void ShowUpdateConfirmation() => ShowInstallUpdatePrompt(() =>
        AppServices.UpdateCheckService is { AvailableUpdate: { } info } service
            ? new TrayAppDotNETUpdatePromptOptions
            {
                Owner = this,
                Service = service,
                UpdateInfo = info,
                Palette = AppSettingsPalette.Create(AppServices.Theme, _settings, ResolveEffectiveIsLight()),
                OwnerBackdrop = (AppServices.Theme ?? AppTheme.Default).FlyoutOverlayBackdrop.For(
                    ResolveEffectiveIsLight()),
                EnableRoundedCorners = _settings.EnableRoundedCorners,
                L = L,
                Log = static message => TADNLog.Log(message),
                FlushLog = static () => TADNLog.Flush(),
                Shutdown = TrayAppDotNETAppLifetime.Exit,
                Node = ControlMap.UpdatePrompt.ID
            }
            : null);

    private void ShowDefaultFormatMenu(Control anchor, AudioDevice device)
    {
        List<(int Channels, int Bits, int SampleRate)> formats = device.EnumerateSupportedFormats();
        (int Channels, int Bits, int SampleRate)? current = device.GetCurrentFormat();
        if (formats.Count == 0 && current.HasValue)
            formats = BuildFallbackFormatMenu(current.Value);
        if (formats.Count == 0) return;

        List<ContextMenuEntry> entries = new(formats.Count);
        foreach ((int channels, int bits, int rate) in formats)
        {
            int capturedChannels = channels;
            int capturedBits = bits;
            int capturedRate = rate;
            bool isCurrent = current.HasValue
                             && current.Value.Channels == channels
                             && current.Value.Bits == bits
                             && current.Value.SampleRate == rate;
            entries.Add(MenuEntry(
                string.Format(
                    L(nameof(AppStrings.Flyout_DeviceFormatMenu_Format)),
                    channels,
                    bits,
                    rate),
                isCurrent,
                () => device.SetDeviceFormat(capturedChannels, capturedBits, capturedRate),
                ControlMap.FormatMenu.Format));
        }

        double maxHeight = formats.Count > Layout.FormatMenuMaxVisibleItems
            ? Layout.FormatMenuMaxVisibleItems * Layout.FormatMenuItemHeight + Layout.FormatMenuPaddingReserve
            : double.PositiveInfinity;
        ShowFlyoutMenu(anchor, entries, ControlMap.FormatMenu.ID, maxHeight);
    }

    private static List<(int Channels, int Bits, int SampleRate)> BuildFallbackFormatMenu(
        (int Channels, int Bits, int SampleRate) current)
    {
        int[] rates = [8000, 11025, 16000, 22050, 32000, 44100, 48000, 88200, 96000, 176400, 192000];
        SortedSet<(int, int, int)> values = [];
        foreach (int rate in rates)
            values.Add((current.Channels, current.Bits, rate));
        values.Add(current);
        return [.. values];
    }

    private void ShowListenTargetMenu(Control anchor, AudioDevice captureDevice)
    {
        string? currentTarget = captureDevice.ListenTargetDeviceID;
        List<ContextMenuEntry> entries =
        [
            MenuEntry(
                L(nameof(AppStrings.Flyout_ListenMenu_DefaultPlaybackDevice)),
                currentTarget == null,
                () => captureDevice.SetListenTarget(targetDeviceID: null, enable: true),
                ControlMap.ListenTargetMenu.DefaultPlaybackDevice)
        ];

        List<AudioDevice> renderTargets = [];
        foreach (AudioDevice device in _audioManager.Devices)
        {
            if (device is { DataFlow: EDataFlow.eRender, IsActive: true })
                renderTargets.Add(device);
        }

        renderTargets.Sort((a, b) =>
            string.Compare(a.FriendlyName, b.FriendlyName, StringComparison.CurrentCultureIgnoreCase));
        foreach (AudioDevice target in renderTargets)
        {
            string targetId = target.Id;
            entries.Add(MenuEntry(
                target.FriendlyName,
                string.Equals(currentTarget, targetId, StringComparison.Ordinal),
                () => captureDevice.SetListenTarget(targetId, enable: true),
                ControlMap.ListenTargetMenu.PlaybackDevice));
        }

        ShowFlyoutMenu(anchor, entries, ControlMap.ListenTargetMenu.ID);
    }

    /// <summary>Builds one selection row; the current choice carries the leading marker.</summary>
    private static ContextMenuEntry MenuEntry(string text, bool isCurrent, Action click, ControlMapNodeID node) =>
        new(text, click) { LeadingGlyph = isCurrent ? GlyphCatalog.CIRCLE : null, Node = node };

    /// <summary>Shows a common context menu over the anchor, tagged with the map surface it stands for.</summary>
    private void ShowFlyoutMenu(
        Control anchor,
        IReadOnlyList<ContextMenuEntry> entries,
        ControlMapNodeID surface,
        double maxHeight = double.PositiveInfinity)
    {
        if (IsWindowClosed) return;

        CloseOpenMenu();
        bool isLight = ResolveEffectiveIsLight();
        AppTheme theme = AppServices.Theme ?? AppTheme.Default;
        ContextMenuWindow menu = new(
            entries,
            new ContextMenuWindowOptions
            {
                Palette = AppSettingsPalette.Create(theme, _settings, isLight),
                Rounded = _settings.EnableRoundedCorners,
                FontSize = _settings.ContextMenuFontSize,
                ContextMenuSettings = _settings,
                ShadowColor = theme.MenuShadow.For(isLight),
                InvokeOnPointerReleased = true,
                InvokeBeforeClose = true,
                MaxHeight = maxHeight
            });

        // ContextMenu is a shared template, so each menu instance carries its own surface id
        menu.MapTo(surface);
        _menu = menu;
        menu.Closed += OnMenuClosed;
        try
        {
            menu.ShowOver(anchor, anchor, this);
        }
        catch
        {
            CloseOpenMenu();
            throw;
        }
    }

    private void OnMenuClosed(object? sender, EventArgs e)
    {
        if (sender is not ContextMenuWindow menu) return;

        menu.Closed -= OnMenuClosed;
        if (!ReferenceEquals(_menu, menu)) return;

        _menu = null;
        if (menu.ClosedFromDeactivation)
            NotifyChildWindowClosedFromDeactivation();
        else if (IsVisible)
            Activate();

        FlushPendingRebuild();
    }

    private void CloseOpenMenu()
    {
        ContextMenuWindow? menu = _menu;
        if (menu == null) return;

        _menu = null;
        menu.Closed -= OnMenuClosed;
        try
        {
            menu.Close();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"VolumeFlyoutWindow failed menu cleanup: {exception.Message}");
        }
    }

    private bool IsFlyoutMenuOpen => _menu?.IsVisible == true;

    private void BeginDeviceNameEdit(
        VolumeFlyoutContentGeneration content,
        Grid host,
        AudioDevice device,
        FlyoutPalette p)
    {
        if (IsWindowClosed || !ReferenceEquals(_activeContent, content) || content.Resources.IsDisposed) return;

        content.DeviceNameEditInteraction.Clear();

        TextBox editor = new TextBox
        {
            Text = device.FriendlyName,
            FontSize = Layout.InlineEditorFontSize,
            Foreground = Brush(p.Foreground),
            Background = Brush(p.ControlBackground),
            BorderBrush = Brush(p.Border),
            BorderThickness = Layout.InlineEditorBorderThickness,
            Padding = Layout.InlineEditorPadding,
            MinHeight = Layout.InlineEditorMinHeight,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            ZIndex = Layout.InlineEditorZIndex
        }.MapTo(ControlMap.Flyout.Devices.Device.NameEditor);
        ControlNames.Assign(editor, host);
        UIResourceScope interactionResources = new(
            ownerName: "VolumeFlyoutWindow.DeviceNameEdit",
            exception => TADNLog.Log($"Volume device-name editor cleanup failed: {exception.Message}"));
        content.DeviceNameEditInteraction.Replace(interactionResources);
        try
        {
            host.Children.Add(editor);
            interactionResources.Add(() =>
            {
                if (host.Children.Contains(editor)) host.Children.Remove(editor);
                editor.Text = null;
            });

            editor.KeyDown += OnEditorKeyDown;
            interactionResources.Add(() => editor.KeyDown -= OnEditorKeyDown);
            editor.LostFocus += OnEditorLostFocus;
            interactionResources.Add(() => editor.LostFocus -= OnEditorLostFocus);
            AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            interactionResources.Add(() => RemoveHandler(PointerPressedEvent, OnWindowPointerPressed));
        }
        catch
        {
            content.DeviceNameEditInteraction.Complete(interactionResources);
            throw;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosed || interactionResources.IsDisposed || content.Resources.IsDisposed
                || !host.Children.Contains(editor))
                return;

            editor.Focus();
            editor.SelectAll();
        }, DispatcherPriority.Input);
        return;

        void OnEditorKeyDown(object? sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Enter:
                    Commit();
                    e.Handled = true;
                    break;
                case Key.Escape:
                    Cancel();
                    e.Handled = true;
                    break;
            }
        }

        void OnEditorLostFocus(object? sender, RoutedEventArgs e) => Commit();

        void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (interactionResources.IsDisposed) return;
            Point point = e.GetPosition(editor);
            if (point is { X: >= 0, Y: >= 0 }
                && point.X <= editor.Bounds.Width
                && point.Y <= editor.Bounds.Height)
                return;

            Commit();
        }

        void Commit()
        {
            if (interactionResources.IsDisposed) return;
            string? customName = editor.Text;
            content.DeviceNameEditInteraction.Complete(interactionResources);
            if (IsWindowClosed || content.Resources.IsDisposed || !ReferenceEquals(_activeContent, content)) return;
            device.SetCustomFriendlyName(customName);
            FlushPendingRebuild();
        }

        void Cancel()
        {
            content.DeviceNameEditInteraction.Complete(interactionResources);
            if (ReferenceEquals(_activeContent, content)) FlushPendingRebuild();
        }
    }

    private void ShowEqualizerAPONotAvailableDialog()
    {
        string body = L(nameof(AppStrings.EqualizerAPO_NotAvailable_Body));
        string download = L(nameof(AppStrings.EqualizerAPO_NotAvailable_DownloadButton));
        SettingsPalette palette = AppSettingsPalette.Create(AppServices.Theme, _settings, ResolveEffectiveIsLight());
        TrayAppDotNETConfirmationWindow dialog = new TrayAppDotNETConfirmationWindow(
            L(nameof(AppStrings.EqualizerAPO_NotAvailable_Title)),
            body,
            download,
            palette,
            _settings.EnableRoundedCorners,
            cancelText: L(nameof(CommonStrings.SettingsWindow_ConfirmOverlay_Cancel)))
        {
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        }.MapTo(ControlMap.EqualizerAPOUnavailable.ID);

        ShowEqualizerDialogAsync(dialog).ForgetLogged("VolumeFlyoutWindow.ShowEqualizerAPONotAvailableDialog");
        return;

        async Task ShowEqualizerDialogAsync(TrayAppDotNETConfirmationWindow prompt)
        {
            // An owned dialog closes with the flyout, so a hidden flyout never leaves it behind
            TrayAppDotNETConfirmationResult result =
                await ShowOwnedDialogAsync<TrayAppDotNETConfirmationResult>(prompt);
            if (result != TrayAppDotNETConfirmationResult.Confirmed) return;
            if (!ExplorerProcessLauncher.TryShellExecute(
                    EqualizerAPOMonitor.LatestInstallerURL,
                    arguments: null,
                    workingDirectory: null,
                    verb: null,
                    out _,
                    out string errorMessage))
                TADNLog.Log($"VolumeFlyoutWindow.ShowEqualizerAPONotAvailableDialog: {errorMessage}");
        }
    }

    private List<AudioDevice> ResolveFlyoutDevices() =>
        FlyoutDeviceOrdering.Build(
            _audioManager.Devices,
            _settings,
            _bluetoothRadioController?.State == BluetoothRadioPowerState.On);

    /// <summary>
    /// The main device sliders the Volume control hold selects between, in the order the user set; app drawer sliders
    /// never take part.
    /// </summary>
    protected override IReadOnlyList<FlyoutHotkeyTarget> ResolveHotkeyTargets()
    {
        VolumeFlyoutContentGeneration? content = _activeContent;
        if (content == null || content.Devices.Count == 0) return [];

        List<AudioDevice> ordered = VolumeHotkeyTargetOrdering.Order(
            content.Devices,
            HotkeyTargetGroups.IncludedInOrder<VolumeHotkeyTargetGroupSetting, VolumeHotkeyTargetGroup>(
                _settings.HotkeyTargetGroups),
            _settings.FlyoutDeviceSort,
            _settings.HotkeyExcludedDeviceIDs,
            static device => device.Id,
            static device => device.IsActive,
            static device => device.DataFlow,
            static device => device.IsDefault);
        List<FlyoutHotkeyTarget> targets = new(ordered.Count);
        foreach (AudioDevice device in ordered)
        {
            if (content.DeviceSliders.TryGetValue(device, out FlyoutSlider? slider) && slider.IsEnabled)
                targets.Add(new FlyoutHotkeyTarget(device.Id, slider));
        }

        return targets;
    }

    // Device sliders run in percent, like the wheel steps
    protected override double ResolveHotkeyStepSize(FlyoutHotkeyTarget target, HotkeyHoldStep step) => step switch
    {
        HotkeyHoldStep.Fine => _settings.WheelVolumeStepFinePercent,
        HotkeyHoldStep.Coarse => _settings.WheelVolumeStepCoarsePercent,
        _ => _settings.WheelVolumeStepPercent
    };

    private Dictionary<AudioDevice, List<AudioAppGroup>> ResolveVisibleGroupsByDevice(
        IReadOnlyList<AudioDevice> devices)
    {
        Dictionary<AudioDevice, List<AudioAppGroup>> visibleGroupsByDevice = [];
        List<(AudioDevice Device, AudioAppGroup Group)> candidateBindings = [];
        List<AppDrawerVisibilityCandidate> candidates = [];

        foreach (AudioDevice device in devices)
        {
            visibleGroupsByDevice.Add(device, []);
            bool isDefaultDevice = IsCurrentDefaultDevice(device);
            foreach (AudioAppGroup group in device.Groups)
            {
                if (!IsLocallyVisibleGroup(device, group)) continue;

                candidateBindings.Add((device, group));
                candidates.Add(new AppDrawerVisibilityCandidate(
                    device.DataFlow,
                    device.Id,
                    isDefaultDevice,
                    group.AppID,
                    group.State));
            }
        }

        bool[] isVisible = AppDrawerVisibilityPolicy.Resolve(candidates);
        for (int candidateIndex = 0; candidateIndex < candidateBindings.Count; candidateIndex++)
        {
            if (!isVisible[candidateIndex]) continue;

            (AudioDevice device, AudioAppGroup group) = candidateBindings[candidateIndex];
            visibleGroupsByDevice[device].Add(group);
        }

        return visibleGroupsByDevice;
    }

    private bool IsLocallyVisibleGroup(AudioDevice device, AudioAppGroup group)
    {
        if (group.State == AudioSessionState.Expired) return false;
        if (group.IsSystemSounds) return false;
        if (_ownAppID != null
            && string.Equals(group.AppID, _ownAppID, StringComparison.OrdinalIgnoreCase)) return false;
        if (group.Sessions.Count == 0) return false;
        if (_settings.CaptureActivityIndicator == CaptureActivityIndicator.HideInactive
            && device.IsCaptureDevice
            && group.State != AudioSessionState.Active) return false;
        return true;
    }

    private bool IsCurrentDefaultDevice(AudioDevice device) => device.DataFlow switch
    {
        EDataFlow.eRender => ReferenceEquals(device, _audioManager.DefaultDevice),
        EDataFlow.eCapture => ReferenceEquals(device, _audioManager.DefaultCaptureDevice),
        _ => false
    };

    private void HookDeviceForRebuild(AudioDevice device)
    {
        device.PropertyChanged += OnDeviceChanged;
        AddCleanup(() => device.PropertyChanged -= OnDeviceChanged);
        ((INotifyCollectionChanged)device.Groups).CollectionChanged += OnDeviceGroupsChanged;
        AddCleanup(() => ((INotifyCollectionChanged)device.Groups).CollectionChanged -= OnDeviceGroupsChanged);

        foreach (AudioAppGroup group in device.Groups)
            HookGroupForRebuild(group);
        return;

        void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(AudioDevice.Groups)) return;
            QueueRebuild();
        }
    }

    private void OnDeviceGroupsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        QueueRebuild();

    private void HookGroupForRebuild(AudioAppGroup group)
    {
        group.PropertyChanged += OnGroupChanged;
        AddCleanup(() => group.PropertyChanged -= OnGroupChanged);
        return;

        void OnGroupChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(AudioAppGroup.State) or nameof(AudioAppGroup.IsMuted):
                    QueueAppStateRefresh(group);
                    break;
                case nameof(AudioAppGroup.Icon) or nameof(AudioAppGroup.DisplayName):
                    QueueRebuild();
                    break;
            }
        }
    }

    /// <summary>
    /// Lists what a generation builds from the activity of the apps: the devices in order, the apps each drawer
    /// shows and the capture app cells that carry the activity badge. While it stays the same, a mute or activity
    /// change of an app only updates that app's controls.
    /// </summary>
    private List<AppDrawerSlot> ResolveAppDrawerLayout(
        List<AudioDevice> devices,
        Dictionary<AudioDevice, List<AudioAppGroup>> visibleGroupsByDevice)
    {
        List<AppDrawerSlot> layout = [];
        foreach (AudioDevice device in devices)
        {
            layout.Add(new AppDrawerSlot(device, Group: null, HasActivityBadge: false));
            bool showsActivityBadges = UsesGridDrawer(device)
                                       && _settings.CaptureActivityIndicator == CaptureActivityIndicator.ActiveGlyph;
            foreach (AudioAppGroup group in visibleGroupsByDevice[device])
            {
                layout.Add(new AppDrawerSlot(
                    device,
                    group,
                    showsActivityBadges && group.State == AudioSessionState.Active));
            }
        }

        return layout;
    }

    /// <summary>Registers how the generation being built shows the current mute and activity state of an app.</summary>
    private void AddAppStateRefresh(AudioAppGroup group, Action refresh)
    {
        Dictionary<AudioAppGroup, Action> refreshers = BuildingContent.AppStateRefreshers;
        refreshers[group] = refreshers.TryGetValue(group, out Action? registered) ? registered + refresh : refresh;
    }

    /// <summary>
    /// Follows a mute or activity change of an app: while the layout the active generation was built from still holds
    /// (<see cref="ResolveAppDrawerLayout"/>), the app's controls update in place, and otherwise the flyout rebuilds.
    /// Session changes arrive in bursts, so one refresh follows all changes queued before it runs.
    /// </summary>
    private void QueueAppStateRefresh(AudioAppGroup group)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => QueueAppStateRefresh(group));
            return;
        }

        if (!_appStateChanges.Add(group) || _appStateChanges.Count > 1) return;
        Dispatcher.UIThread.Post(() => RunUIAction(RefreshAppStates));
    }

    private void RefreshAppStates()
    {
        try
        {
            if (IsWindowClosed || _activeContent is not { AppDrawerLayout: { } builtLayout } content) return;

            List<AudioDevice> devices = ResolveFlyoutDevices();
            if (!builtLayout.SequenceEqual(ResolveAppDrawerLayout(devices, ResolveVisibleGroupsByDevice(devices))))
            {
                QueueRebuild();
                return;
            }

            foreach (AudioAppGroup group in _appStateChanges)
            {
                if (content.AppStateRefreshers.TryGetValue(group, out Action? refresh)) refresh();
            }
        }
        finally
        {
            _appStateChanges.Clear();
        }
    }

    private static void UpdateGroupMeterVisibility(AudioDevice device, IReadOnlyList<AudioAppGroup> visibleGroups,
        bool drawerVisible)
    {
        foreach (AudioAppGroup group in device.Groups)
            group.IsPeakMeterVisible = drawerVisible && visibleGroups.Contains(group);
    }

    private static string? ResolveOwnAppID()
    {
        // Resolved the way AudioSession resolves session app IDs, so the two compare equal
        string? path = ProcessImagePath.TryGet(Environment.ProcessId);
        return string.IsNullOrEmpty(path) ? null : path.ToLowerInvariant();
    }

    private void SetAllGroupMetersVisible(bool visible)
    {
        foreach (AudioDevice device in _audioManager.Devices)
        {
            foreach (AudioAppGroup group in device.Groups)
                group.IsPeakMeterVisible = visible;
        }
    }

    private bool IsAppDrawerExpanded(AudioDevice device)
    {
        DeviceSettingsEntry? entry = AppServices.DeviceSettings?.Find(device.Id);
        return entry?.IsAppDrawerExpanded ?? _settings.DefaultAppDrawerExpanded;
    }

    private static void SetAppDrawerExpanded(AudioDevice device, bool expanded)
    {
        DeviceSettings? store = AppServices.DeviceSettings;
        if (store == null) return;
        DeviceSettingsEntry entry = store.GetOrCreate(device.Id);
        if (entry.IsAppDrawerExpanded == expanded) return;
        entry.IsAppDrawerExpanded = expanded;
        store.Save();
    }

    private bool UsesGridDrawer(AudioDevice device) =>
        device.IsCaptureDevice && _settings.RecordingAppDrawerDisplayType == AppDrawerDisplayType.Icons;

    private bool ShouldShowCommunicationsButton => _settings.FlyoutCommunicationsButtonVisibility switch
    {
        CommunicationsButtonVisibility.Hidden => false,
        CommunicationsButtonVisibility.WhenDuckingOn => CommunicationsDucking.IsActive(),
        _ => true
    };

    private bool ShowsDisabledDevices =>
        _settings.ShowDisabledPlaybackDevices
        && (!_settings.ShowRecordingDevices
            || !_settings.ShowRecordingDevicesInFlyout
            || _settings.ShowDisabledRecordingDevices);

    private Glyph DisabledDevicesGlyph => ShowsDisabledDevices ? GlyphCatalog.VIEW : GlyphCatalog.HIDE;

    private bool ShowCommunicationsButton => ShouldShowCommunicationsButton;

    private bool IsUpdateButtonVisible =>
        _settings.ShowUpdateButtonInFlyout && AppServices.UpdateCheckService?.AvailableUpdate != null;

    private int DeviceTitleRowIndex =>
        _settings.FlyoutDeviceTitlePosition == FlyoutDeviceTitlePosition.AboveSlider ? 0 : 1;

    private int DeviceSliderRowIndex =>
        _settings.FlyoutDeviceTitlePosition == FlyoutDeviceTitlePosition.AboveSlider ? 1 : 0;

    private int AppDrawerIconsPerRow => Math.Clamp(
        _settings.AppDrawerIconsPerRow,
        AppSettings.AppDrawerIconsPerRowMin,
        AppSettings.AppDrawerIconsPerRowMax);

    private bool IsVerticalIconStackDirection =>
        ResolvedStackDirection is AppDrawerStackDirection.LeftRight or AppDrawerStackDirection.RightLeft;

    private AppDrawerStackDirection ResolvedStackDirection
    {
        get
        {
            if (_settings.AppDrawerStackDirection != AppDrawerStackDirection.Auto)
                return _settings.AppDrawerStackDirection;
            return _settings.FlyoutDeviceLayout == FlyoutDeviceLayoutStyle.AppsAboveDevice
                ? AppDrawerStackDirection.BottomTop
                : AppDrawerStackDirection.TopBottom;
        }
    }

    private IEnumerable<AudioAppGroup> ResolveGridOrder(IReadOnlyList<AudioAppGroup> groups)
    {
        return ResolvedStackDirection is AppDrawerStackDirection.BottomTop or AppDrawerStackDirection.RightLeft
            ? groups.Reverse()
            : groups;
    }

    private double ResolveSliderDrawerMaxHeight(AudioDevice device)
    {
        int n = device.IsCaptureDevice
            ? _settings.RecordingAppDrawerSlidersMaxApps
            : _settings.PlaybackAppDrawerSlidersMaxApps;
        return Math.Max(val1: 1, n) * Layout.AppSliderRowHeight;
    }

    private double ResolveGridDrawerMaxHeight(AudioDevice device)
    {
        int n = device.IsCaptureDevice
            ? _settings.RecordingAppDrawerIconsMaxRows
            : _settings.PlaybackAppDrawerIconsMaxRows;
        return Math.Max(val1: 1, n) * Layout.AppIconGridSlotSize;
    }

    private double ResolveAppOpacity(AudioDevice device, AudioAppGroup group)
    {
        if (group.IsMuted || device.IsMuted || !device.IsActive) return 0.4;
        if (device.IsCaptureDevice
            && _settings.CaptureActivityIndicator == CaptureActivityIndicator.DimInactive
            && group.State != AudioSessionState.Active)
            return 0.4;
        return 1.0;
    }

    private string DeviceFormatLine(AudioDevice device)
    {
        string format = _settings.ShowDeviceFormatText ? device.DefaultFormat ?? string.Empty : string.Empty;
        string codec = _settings.ShowDeviceCodecText && device.IsBluetooth ? device.CurrentCodecName : string.Empty;
        string connectionStatus = device switch
        {
            { IsBluetoothConnectionPending: true } => string.Format(
                L(nameof(AppStrings.Flyout_BluetoothStatus_ConnectionPending_Format)),
                device.BluetoothConnectionSecondsRemaining),
            { IsBluetoothAudioWaiting: true } => L(nameof(AppStrings.Flyout_BluetoothStatus_AudioWaiting)),
            _ => string.Empty
        };

        return BuildDeviceFormatLine(format, codec, connectionStatus);
    }

    internal static string BuildDeviceFormatLine(string format, string codec, string connectionStatus)
    {
        List<string> segments = [];
        if (!string.IsNullOrEmpty(format)) segments.Add(format);
        if (!string.IsNullOrEmpty(codec)) segments.Add(codec);
        if (!string.IsNullOrEmpty(connectionStatus)) segments.Add(connectionStatus);
        return string.Join(separator: ", ", segments);
    }

    private CornerRadius ResolveDeviceBandRadius(bool isLast, bool appsBottom, bool drawerVisible)
    {
        if (!isLast) return Layout.ZeroCornerRadius;
        if (!appsBottom) return FooterBottomRadius;
        return drawerVisible ? Layout.ZeroCornerRadius : FooterBottomRadius;
    }

    private CornerRadius FooterBottomRadius => Rounded(Layout.FooterBottomCornerRadius);

    private CornerRadius Rounded(CornerRadius radius) =>
        _settings.EnableRoundedCorners ? radius : Layout.ZeroCornerRadius;

    private static TranslateTransform CloneTransform(TranslateTransform transform) => new()
    {
        X = transform.X, Y = transform.Y
    };

    private bool ResolveEffectiveIsLight() => AppTheme.ResolveIsLight(_settings, AppServices.Theme);

    private Glyph DeviceVolumeGlyph(AudioDevice device) => device.IsCaptureDevice
        ? CaptureDeviceVolumeGlyph(device, device.IsMuted)
        : PlaybackDeviceVolumeGlyph(device, device.IsMuted);

    private Glyph DeviceMuteTogglePreviewGlyph(AudioDevice device)
    {
        bool mutedAfterToggle = !device.IsMuted;
        return device.IsCaptureDevice
            ? CaptureDeviceVolumeGlyph(device, mutedAfterToggle)
            : PlaybackDeviceVolumeGlyph(device, mutedAfterToggle);
    }

    private Glyph PlaybackDeviceVolumeGlyph(AudioDevice device, bool muted)
    {
        if (muted) return GlyphCatalog.PLAYBACK_VOLUME_MUTE;
        return _settings.UseDynamicPlaybackVolumeGlyphInFlyout
            ? GlyphCatalog.GetVolumeTier(device.Volume, muted: false)
            : GlyphCatalog.PLAYBACK_VOLUME_LOW;
    }

    private static Glyph CaptureDeviceVolumeGlyph(AudioDevice device, bool muted)
    {
        if (muted) return GlyphCatalog.MICROPHONE_OFF;
        if (device.IsListeningToThisDevice) return GlyphCatalog.MICROPHONE_LISTENING;
        return device.IsCaptureSleeping ? GlyphCatalog.MICROPHONE_SLEEP : GlyphCatalog.MICROPHONE;
    }

    private static Glyph ExclusiveButtonGlyph(AudioDevice device) =>
        device is { IsExclusiveModeAllowed: true, IsExclusiveControlHeld: true }
            ? GlyphCatalog.LOCK
            : GlyphCatalog.UNLOCK;

    private static Glyph DeviceStateGlyph(AudioDevice device)
    {
        if (!device.IsActive) return GlyphCatalog.PLAYBACK_DEVICE_DISABLED;
        if (device.IsDefault) return GlyphCatalog.PLAYBACK_DEVICE_DEFAULT;
        return device.IsDefaultCommunications
            ? GlyphCatalog.PLAYBACK_DEVICE_DEFAULT_COMMS
            : GlyphCatalog.PLAYBACK_DEVICE_ENABLED;
    }

    private static Glyph BatteryGlyph(int level)
    {
        int index = (int)Math.Round(level / 10.0);
        index = Math.Clamp(index, min: 0, max: 10);
        return index switch
        {
            0 => GlyphCatalog.BT_BATTERY_0,
            1 => GlyphCatalog.BT_BATTERY_1,
            2 => GlyphCatalog.BT_BATTERY_2,
            3 => GlyphCatalog.BT_BATTERY_3,
            4 => GlyphCatalog.BT_BATTERY_4,
            5 => GlyphCatalog.BT_BATTERY_5,
            6 => GlyphCatalog.BT_BATTERY_6,
            7 => GlyphCatalog.BT_BATTERY_7,
            8 => GlyphCatalog.BT_BATTERY_8,
            9 => GlyphCatalog.BT_BATTERY_9,
            _ => GlyphCatalog.BT_BATTERY_10
        };
    }

    private static string EqualizerTooltip(EqualizerAPOState state) => state switch
    {
        EqualizerAPOState.Running => L(nameof(AppStrings.Flyout_EqualizerAPO_Tooltip_Running)),
        EqualizerAPOState.EnhancementsOff => L(nameof(AppStrings.Flyout_EqualizerAPO_Tooltip_EnhancementsOff)),
        EqualizerAPOState.NotInstalled => L(nameof(AppStrings.Flyout_EqualizerAPO_Tooltip_NotInstalled)),
        _ => L(nameof(AppStrings.Flyout_EqualizerAPO_Tooltip_NotAvailable))
    };

    private static string ScalarText(float scalar) => $"{(int)Math.Round(scalar * 100)}";

    /// <summary>Percent label for a slider position. App sliders show their position, not the raw level.</summary>
    private static string PercentText(double percent) => $"{(int)Math.Round(percent)}";

    private static TextBlock Text(string text, FlyoutPalette p, double size, FontWeight? weight = null) => new()
    {
        Text = text,
        FontFamily = FlyoutFont,
        FontSize = size,
        FontWeight = weight ?? FontWeight.Normal,
        Foreground = Brush(p.Foreground),
        TextWrapping = TextWrapping.NoWrap
    };

    private static TextBlock Text(Glyph glyph, FlyoutPalette p, double size, FontWeight? weight = null)
    {
        TextBlock textBlock = Text(glyph.Text, p, size, weight);
        GlyphApplicator.ApplyTo(textBlock, glyph);
        return textBlock;
    }

    private static void PreventIconGlyphClipping(TextBlock glyph, double lineHeightPadding)
    {
        glyph.ClipToBounds = false;
        glyph.LineHeight = Math.Ceiling(glyph.FontSize + lineHeightPadding);
    }

    private static IBrush Brush(Color color, double opacity = 1.0)
    {
        byte alpha = (byte)Math.Clamp((int)Math.Round(color.A * opacity), min: 0, max: 255);
        return TrayAppDotNETBrushes.Solid(Color.FromArgb(alpha, color.R, color.G, color.B));
    }

    private static string L(string key) => LocalizationManager.Instance[key];

    protected override void OnFlyoutClosed()
    {
        CloseOpenMenu();
        StopFlyoutActivity();
        Safe.Dispose(_feedback);
        VolumeFlyoutContentGeneration? buildingContent = _buildingContent;
        _buildingContent = null;
        buildingContent?.Resources.Dispose();
        _activeContent = null;
        _appStateChanges.Clear();
    }

    /// <summary>
    /// Holds every reference and resource whose lifetime is exactly one published visual tree.
    /// </summary>
    private sealed class VolumeFlyoutContentGeneration(UIResourceScope resources) : IDisposable
    {
        public readonly UIResourceScope Resources = resources;
        public UIContentGeneration Generation = null!;
        public ScrollViewer? CellsScrollViewer;
        public FlyoutUndockButtonController? UndockButtonController;
        public readonly ActiveInteractionSlot<UIResourceScope> DeviceNameEditInteraction = new();
        public int ActivePercentEditors;
        public bool DeviceOrderingRebuildPending;
        public List<AppDrawerSlot>? AppDrawerLayout;
        public readonly Dictionary<AudioAppGroup, Action> AppStateRefreshers = [];
        public int HoveredDeviceStateButtonCount;
        public int ActiveVolumeSliderDragCount;
        public List<AudioDevice> Devices = [];
        public readonly Dictionary<AudioDevice, FlyoutSlider> DeviceSliders = [];
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            ActiveVolumeSliderDragCount = 0;
            DeviceNameEditInteraction.Dispose();
            ActivePercentEditors = 0;
            CellsScrollViewer = null;
            UndockButtonController = null;
            DeviceOrderingRebuildPending = false;
            HoveredDeviceStateButtonCount = 0;
            AppDrawerLayout = null;
            AppStateRefreshers.Clear();
            Devices = [];
            DeviceSliders.Clear();
        }
    }

    /// <summary>Owns at most one live interaction and drops completed owners immediately.</summary>
    private sealed class ActiveInteractionSlot<TInteraction> : IDisposable
        where TInteraction : class, IDisposable
    {
        private TInteraction? _active;
        private bool _disposed;

        public TInteraction? Active => _active;

        public void Replace(TInteraction interaction)
        {
            ArgumentNullException.ThrowIfNull(interaction);
            if (_disposed)
            {
                interaction.Dispose();
                return;
            }

            TInteraction? previous = _active;
            _active = interaction;
            previous?.Dispose();
        }

        public void Complete(TInteraction interaction)
        {
            ArgumentNullException.ThrowIfNull(interaction);
            if (ReferenceEquals(_active, interaction)) _active = null;
            interaction.Dispose();
        }

        public void Clear()
        {
            TInteraction? active = _active;
            _active = null;
            active?.Dispose();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Clear();
        }
    }

    /// <summary>A device, or one app its drawer shows, in the order a generation built them.</summary>
    private readonly record struct AppDrawerSlot(AudioDevice Device, AudioAppGroup? Group, bool HasActivityBadge);

    private readonly record struct FlyoutPalette(
        Color Background,
        Color Foreground,
        Color Border,
        Color Pressed,
        Color FooterBackground,
        Color ControlBackground,
        Color ButtonHover,
        Color ButtonPressed,
        Color SecondaryForeground,
        Color IconForeground,
        Color SliderProgress,
        Color SliderTrack,
        Color SliderThumb,
        Color MeterPeak,
        Color MeterPeakStereo)
    {
        public static FlyoutPalette Create(SettingsPalette settings, AppTheme? theme, AppSettings appSettings,
            bool isLight)
        {
            AppTheme resolvedTheme = theme ?? AppTheme.Default;
            return new FlyoutPalette(
                settings.Background,
                settings.Foreground,
                settings.Border,
                settings.Pressed,
                resolvedTheme.FooterBackground.For(isLight),
                settings.ControlBackground,
                resolvedTheme.ButtonHover.For(isLight),
                resolvedTheme.ButtonPressed.For(isLight),
                settings.SecondaryForeground,
                resolvedTheme.IconForeground.For(isLight),
                settings.SliderProgress,
                settings.SliderTrack,
                settings.SliderThumb,
                appSettings.EffectiveMeterPeakColor,
                appSettings.EffectiveMeterPeakStereoColor);
        }
    }
}
