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
using Avalonia.VisualTree;
using FanControlTrayAppDotNET.Services;
using FanControlTrayAppDotNET.UI.Curves;
using FanControlTrayAppDotNET.UI.Settings;
using TrayAppDotNETCommon.UI.ControlMapping;
using Glyph = TrayAppDotNETCommon.Visuals.Glyph;
using GlyphApplicator = TrayAppDotNETCommon.Visuals.GlyphApplicator;

namespace FanControlTrayAppDotNET.UI.Flyout;

public sealed partial class FanFlyoutWindow : FlyoutWindowCommon, INotifyPropertyChanged
{
    private static readonly FontFamily FlyoutFont = new("Segoe UI");

    private const string NewGroupBaseName = "New_Fan_Group";
    private const string NewProbeCardBaseName = "New_Probe_Card";
#if DEBUG
    private static readonly bool EnableFanDragDebugOverlay = true;
#else
    private static readonly bool EnableFanDragDebugOverlay = false;
#endif

    private readonly LHMService? _lhmService;
    private readonly AppSettings _settings;
    private readonly Action<FanSettingsPage?> _openSettings;
    private readonly UpdateCheckService? _subscribedUpdateCheckService;
    private readonly List<string> _groupNames = [];
    private readonly List<ProbeCard> _probeCards = [];
    private readonly Dictionary<string, FanGroup> _groupSettingsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Fan, FanPropertiesWindow> _fanPropertiesWindows = [];
    private readonly Dictionary<Curve, FanCurveEditorWindow> _fanCurveEditorWindows = [];
    private readonly Dictionary<ProbeCard, ProbeDataSelectorWindow> _probeSelectorWindows = [];
    private readonly Dictionary<Window, UIResourceScope> _childWindowSubscriptionResources = [];
    private readonly List<Fan> _fanPropertiesOrder = [];
    private readonly Dictionary<Fan, UIResourceScope> _fanSubscriptionResources = [];
    private readonly List<Control> _dragDebugVisuals = [];

    private FanFlyoutVisualGeneration? _activeVisualGeneration;
    private ContextMenuWindow? _addItemMenu;
    private FlyoutAxamlProperties? _layout;
    private Border? _dragGhost;
    private UIResourceScope? _dragGhostResources;
    private Border? _dragPlaceholder;
    private Border? _dragDebugPointer;
    private FanDragEngine? _dragEngine;
    private FanDragPlacement? _dragPlacement;
    private Control? _dragSourceControl;
    private Fan? _draggedFan;
    private FanFlyoutCell? _draggedGroupCell;
    private ProbeCard? _draggedProbeCard;
    private double _dragStartY;
    private PixelPoint _dragWindowBasePosition;
    private int _dragWindowBaseHeight;
    private bool _showFanDragDebugVisuals = EnableFanDragDebugOverlay;
    private bool _suppressFanRebuild;
    private bool _isCompletingDrag;
    private bool _isResettingPointerGestures;
    private bool _isPublishingVisualGeneration;
    private int _activeSliderDrags;
    private int? _lastRequestedProfile;
    private IPointer? _capturedCardDragPointer;
    private IPointer? _capturedSliderPointer;

    public FanFlyoutWindow()
        : this(lhmService: null, new AppSettings(), static _ => { })
    {
    }

    internal FanFlyoutWindow(LHMService? lhmService, AppSettings settings, Action<FanSettingsPage?> openSettings)
        : base(ControlMap.Flyout.Close)
    {
        _lhmService = lhmService;
        _settings = settings;
        _openSettings = openSettings;
        _subscribedUpdateCheckService = AppServices.UpdateCheckService;

        try
        {
            InitializeComponent();

            InitializeDocking(_settings);

            _settings.EnsureFanProfileLayouts();
            LoadGroupCatalog();
            LoadProbeCards();
            _settings.Changed += OnSettingsChanged;
            WindowResources.Add(() => _settings.Changed -= OnSettingsChanged);
            if (_lhmService != null)
            {
                INotifyCollectionChanged fanCollection = _lhmService.Fans;
                fanCollection.CollectionChanged += OnFansChanged;
                WindowResources.Add(() => fanCollection.CollectionChanged -= OnFansChanged);
                _lhmService.PollTickCompleted += OnPollTickCompleted;
                WindowResources.Add(() => _lhmService.PollTickCompleted -= OnPollTickCompleted);
                WireFanPropertySubscriptions();
            }

            if (_subscribedUpdateCheckService != null)
            {
                _subscribedUpdateCheckService.StateChanged += NotifyUpdateStateChanged;
                WindowResources.Add(() =>
                    _subscribedUpdateCheckService.StateChanged -= NotifyUpdateStateChanged);
            }

            this.MapTo(ControlMap.Flyout.ID);
#if DEBUG
            GlyphCatalogHotReload.ResourcesReloaded += OnGlyphCatalogResourcesReloaded;
            WindowResources.Add(() =>
                GlyphCatalogHotReload.ResourcesReloaded -= OnGlyphCatalogResourcesReloaded);
            FanFlyoutCellResources.ResourcesReloaded += OnGlyphCatalogResourcesReloaded;
            WindowResources.Add(() =>
                FanFlyoutCellResources.ResourcesReloaded -= OnGlyphCatalogResourcesReloaded);
#endif

            InitializeComponentState();
        }
        catch
        {
            WindowResources.Dispose();
            _fanSubscriptionResources.Clear();
            _activeVisualGeneration = null;
            DisposeActiveContentResilient();
            throw;
        }
    }

#if DEBUG
    /// <summary>
    /// Rebuilds code-created flyout glyphs and cell layout after a catalog or cell dictionary source reload.
    /// </summary>
    private void OnGlyphCatalogResourcesReloaded() => QueueRebuild();
#endif

    /// <summary>Refreshes AXAML-backed layout and root geometry after initialization or hot reload.</summary>
    private void InitializeComponentState()
    {
        _layout = AxamlFlyout;
        SetFixedFlyoutWidth(Layout.WindowWidth);

        RebuildNow();
    }

    private FlyoutAxamlProperties Layout =>
        _layout ?? throw new InvalidOperationException("Fan flyout layout resources have not been loaded.");

    private IReadOnlyList<FanFlyoutCell> Cells =>
        _activeVisualGeneration?.Cells ?? [];

    private StackPanel? CellStack => _activeVisualGeneration?.CellStack;

    private Canvas? DragOverlay => _activeVisualGeneration?.DragOverlay;

    private Border? RootCard => _activeVisualGeneration?.RootCard;

    private FlyoutUndockButtonController? UndockButtonController =>
        _activeVisualGeneration?.UndockButtonController;

    private TextBlock? NonFunctioningFansButtonGlyph =>
        _activeVisualGeneration?.NonFunctioningFansButtonGlyph;

    private TextBlock? FanDragDebugVisualsButtonGlyph =>
        _activeVisualGeneration?.FanDragDebugVisualsButtonGlyph;

    private TrayAppDotNETConfirmOverlay? ConfirmOverlay => _activeVisualGeneration?.ConfirmOverlay;

    private Dictionary<Fan, List<FanRowVisualRefs>>? FanRowRefs =>
        _activeVisualGeneration?.FanRowRefs;

    private Dictionary<FanFlyoutCell, GroupHeaderVisualRefs>? GroupHeaderRefs =>
        _activeVisualGeneration?.GroupHeaderRefs;

    private Dictionary<ProbeCard, List<ProbeCardRowVisualRefs>>? ProbeRowRefs =>
        _activeVisualGeneration?.ProbeRowRefs;

    public new event PropertyChangedEventHandler? PropertyChanged;

    private Glyph NonFunctioningFansGlyph => _settings.ShowNonFunctioningFans ? GlyphCatalog.VIEW : GlyphCatalog.HIDE;

    private Glyph FanDragDebugVisualsGlyph =>
        _showFanDragDebugVisuals ? GlyphCatalog.VIEW : GlyphCatalog.HIDE;

    private bool FanDragDebugVisualsEnabled =>
        EnableFanDragDebugOverlay && _showFanDragDebugVisuals;

    protected override bool HasOpenChildWindow => _addItemMenu?.IsVisible == true;

    // Card, group, probe and slider drags own the content until they finish
    protected override bool IsContentInteractionActive =>
        _activeSliderDrags > 0
        || _draggedFan != null
        || _draggedGroupCell != null
        || _draggedProbeCard != null;

    protected override bool CanStartWindowDrag =>
        ConfirmOverlay?.IsOpen != true
        && !HasCapturedPointer
        && _draggedFan == null
        && _draggedGroupCell == null
        && _draggedProbeCard == null;

    protected override void OnRevealing() => ShowPinnedFanPropertiesWindows();

    protected override void OnPositionedNearTray() => PositionFanPropertiesWindows();

    protected override void OnHiding()
    {
        CloseAddItemMenu();
        ResetPointerGestureState();
        CancelConfirmOverlay();
        ForceCloseAllFanCurveEditorWindows();
        ForceCloseAllProbeSelectorWindows();
        HideFanPropertiesWindowsForFlyoutHide();
    }

    /// <summary>Builds the visual tree before replacing the existing content.</summary>
    protected override void RebuildContent()
    {
        if (_layout == null) return;

        FanFlyoutVisualGeneration replacement = BuildVisualGeneration();
        CommitVisualGeneration(replacement);
    }

    /// <summary>Builds cells, controls, maps, and disposable resources in an unpublished generation.</summary>
    private FanFlyoutVisualGeneration BuildVisualGeneration()
    {
        UIResourceScope resources = new($"{nameof(FanFlyoutWindow)}.Content");
        FanFlyoutVisualGeneration generation = new(resources);
        resources.Add(generation.Retire);

        try
        {
            if (_lhmService != null)
            {
                // Track filter membership even for fans in collapsed groups, which have no rendered rows
                foreach (Fan fan in _lhmService.Fans)
                {
                    if (IsFanVisibleInFlyout(fan)) generation.FanRowRefs.Add(fan, []);
                }

                generation.Cells.AddRange(
                    BuildCellsForVisualOrder(
                        OrderFansForFlyout(generation.FanRowRefs.Keys),
                        fan => fan.Group,
                        resources,
                        generation.GroupStage));
            }

            bool isLight = AppTheme.ResolveIsLight(_settings, AppServices.Theme);
            AppTheme theme = AppServices.Theme ?? AppTheme.Default;
            SettingsPalette settingsPalette = AppSettingsPalette.Create(theme, _settings, isLight);
            FlyoutControlPalette flyoutPalette = CreateFlyoutPalette(theme, settingsPalette, isLight);

            DockPanel body = ControlNames.Assign(
                new DockPanel { LastChildFill = true },
                parentName: "FlyoutContent");
            Control header = BuildHeader(flyoutPalette, generation);
            DockPanel.SetDock(header, Dock.Top);
            body.Children.Add(header);
            body.Children.Add(BuildCellList(flyoutPalette, theme, isLight, generation));

            Grid rootGrid = ControlNames.Assign(new Grid(), parentName: "FlyoutContent");
            rootGrid.Children.Add(body);
            generation.ConfirmOverlay = resources.Own(new TrayAppDotNETConfirmOverlay(
                new TrayAppDotNETConfirmOverlayOptions
                {
                    Palette = settingsPalette,
                    Backdrop = (AppServices.Theme ?? AppTheme.Default).FlyoutOverlayBackdrop.For(isLight),
                    EnableRoundedCorners = _settings.EnableRoundedCorners,
                    BackdropCornerRadius = FlyoutFrame.ResolveCornerRadius(_settings.EnableRoundedCorners),
                    Node = ControlMap.Flyout.ConfirmOverlay.ID
                }));
            ControlNames.Assign(generation.ConfirmOverlay, parentName: "ConfirmationOverlay");
            rootGrid.Children.Add(generation.ConfirmOverlay);
            Canvas dragOverlay = ControlNames.Assign(
                new Canvas { IsHitTestVisible = false },
                parentName: "DragOverlay");
            generation.DragOverlay = dragOverlay;
            rootGrid.Children.Add(dragOverlay);

            FlyoutFrame rootCard = ControlNames.Assign(
                new FlyoutFrame(
                    rootGrid,
                    theme.ResolveFlyoutBackground(_settings, isLight),
                    theme.Border.For(isLight),
                    _settings.EnableRoundedCorners,
                    Layout.RootInnerPadding) { Focusable = true },
                parentName: "FlyoutFrame");

            // Focusable so clicks and card drags can pull focus out of inline editors; the map gives it no tab stop
            KeyboardNavigation.SetIsTabStop(rootCard, false);
            generation.RootCard = rootCard;
            AttachWindowDrag(rootCard, resources);

            generation.AttachContentGeneration(new UIContentGeneration(
                $"{nameof(FanFlyoutWindow)}.Content",
                rootCard,
                resources));
            return generation;
        }
        catch
        {
            resources.Dispose();
            throw;
        }
    }

    /// <summary>Publishes a completed generation and retires the previous generation afterward.</summary>
    private void CommitVisualGeneration(FanFlyoutVisualGeneration replacement)
    {
        FanFlyoutVisualGeneration? previous = _activeVisualGeneration;
        bool updateCardVisibilityChanged = previous == null
                                           || previous.HasUpdateCard != replacement.HasUpdateCard;
        object? previousWindowContent = Content;
        bool groupStagePublished = false;
        _isPublishingVisualGeneration = true;
        _activeVisualGeneration = replacement;
        try
        {
            // Publish the root while the previous generation remains available for rollback
            Content = replacement.ContentGeneration.Root;
            replacement.GroupStage.Publish(_groupSettingsByName, FanGroup.FanGroups);
            groupStagePublished = true;
            CommitContentGeneration(replacement.ContentGeneration);
            replacement.GroupStage.CompletePublication();
        }
        catch (Exception exception)
        {
            if (groupStagePublished)
            {
                try
                {
                    replacement.GroupStage.Rollback(_groupSettingsByName, FanGroup.FanGroups);
                }
                catch (Exception rollbackException)
                {
                    TADNLog.Log(
                        $"FanFlyoutWindow group rollback failed after {exception.GetType().Name}: " +
                        $"{rollbackException.GetType().Name}: {rollbackException.Message}");
                }
            }

            _activeVisualGeneration = previous;
            try
            {
                Content = previousWindowContent;
            }
            catch (Exception rollbackException)
            {
                TADNLog.Log(
                    $"FanFlyoutWindow content rollback failed after {exception.GetType().Name}: " +
                    $"{rollbackException.GetType().Name}: {rollbackException.Message}");
            }

            // A failed publication may have caused Avalonia to drop the old pointer capture
            try
            {
                ResetPointerGestureState();
            }
            catch (Exception resetException)
            {
                TADNLog.Log($"FanFlyoutWindow rollback gesture reset failed: {resetException.Message}");
            }
            finally
            {
                if (!replacement.ContentGeneration.IsDisposed)
                    replacement.ContentGeneration.Dispose();
                replacement.GroupStage.ReleaseUnpublished();
            }

            throw;
        }
        finally
        {
            _isPublishingVisualGeneration = false;
        }

        if (updateCardVisibilityChanged)
            RestoreAutomaticHeightSizing();

        // Irreversible gesture and confirmation cleanup happens only after publication succeeds
        try
        {
            ResetPointerGestureState();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"FanFlyoutWindow post-commit gesture reset failed: {exception.Message}");
        }

        try
        {
            CancelConfirmOverlay();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"FanFlyoutWindow post-commit confirmation reset failed: {exception.Message}");
        }
    }

    private Border BuildHeader(
        FlyoutControlPalette flyoutControlPalette,
        FanFlyoutVisualGeneration generation)
    {
        Grid grid = ControlNames.Assign(
            new Grid { Margin = Layout.HeaderMargin },
            parentName: "FlyoutHeader");

        // Actions and profiles each sit in a grid of their own, the container their control map scope needs
        Grid actions = ControlNames.Assign(new Grid(), parentName: "HeaderActions")
            .MapTo(ControlMap.Flyout.Header.Actions.ID);
        const int primaryButtonColumnCount = 4;
        const int profileButtonCount = FanProfile.SlotCount;
        for (int columnIndex = 0; columnIndex < primaryButtonColumnCount; columnIndex++)
            actions.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(Layout.HeaderWideColumnWidth)));

        Grid profiles = ControlNames.Assign(new Grid(), parentName: "HeaderProfiles")
            .MapTo(ControlMap.Flyout.Header.Profiles.ID);
        for (int profileIndex = 0; profileIndex < profileButtonCount; profileIndex++)
            profiles.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(Layout.HeaderNarrowColumnWidth)));

        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        int profilesColumn = grid.ColumnDefinitions.Count;
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        int undockColumn = grid.ColumnDefinitions.Count;
        grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(Layout.HeaderWideColumnWidth)));

        grid.Children.Add(actions);
        Grid.SetColumn(profiles, profilesColumn);
        grid.Children.Add(profiles);

        AddHeaderButton(
            actions,
            column: 0,
            ControlMap.Flyout.Header.Actions.Settings,
            GlyphCatalog.SETTINGS,
            flyoutControlPalette,
            OpensWindow(() => _openSettings(null)),
            L(nameof(CommonStrings.Flyout_Settings_Tooltip)),
            controlName: "SettingsButton");
        AddHeaderButton(
            actions,
            column: 1,
            ControlMap.Flyout.Header.Actions.CurveEditor,
            GlyphCatalog.CURVE_WINDOW,
            flyoutControlPalette,
            OpensWindow(OpenHeaderCurveEditor),
            tooltip: L(nameof(AppStrings.Flyout_CurveEditor_Tooltip)),
            controlName: "CurveEditorButton",
            Layout.HeaderManagerIconButtonFontSize);
        generation.NonFunctioningFansButtonGlyph = AddHeaderButton(
            actions,
            column: 2,
            ControlMap.Flyout.Header.Actions.NonFunctioningFans,
            NonFunctioningFansGlyph,
            flyoutControlPalette,
            ToggleNonFunctioningFans,
            tooltip: L(nameof(AppStrings.Flyout_NonFunctioningFans_Tooltip)),
            controlName: "NonFunctioningFansButton");
        AddItemButton(actions, column: 3, flyoutControlPalette);

        // A flag rather than #if DEBUG, so Release compilations still see the map id and the tag analyzer stays quiet
        if (EnableFanDragDebugOverlay)
        {
            int dragDebugVisualsColumn = actions.ColumnDefinitions.Count;
            actions.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(Layout.HeaderWideColumnWidth)));
            generation.FanDragDebugVisualsButtonGlyph = AddHeaderButton(
                actions,
                dragDebugVisualsColumn,
                ControlMap.Flyout.Header.Actions.DragDebug,
                FanDragDebugVisualsGlyph,
                flyoutControlPalette,
                ToggleFanDragDebugVisuals,
                tooltip: "Toggle fan drag debug visuals",
                controlName: "DragDebugButton");
        }

        AddProfileButton(profiles, column: 0, profileNumber: 1, ControlMap.Flyout.Header.Profiles.Profile1,
            flyoutControlPalette);
        AddProfileButton(profiles, column: 1, profileNumber: 2, ControlMap.Flyout.Header.Profiles.Profile2,
            flyoutControlPalette);
        AddProfileButton(profiles, column: 2, profileNumber: 3, ControlMap.Flyout.Header.Profiles.Profile3,
            flyoutControlPalette);

        FlyoutUndockButtonController undockButtonController =
            BuildUndockButton(flyoutControlPalette, generation);
        Border undockButton = undockButtonController.Button.MapTo(ControlMap.Flyout.Header.Undock);
        ControlNames.Assign(undockButton, parentName: "UndockButton");
        Grid.SetColumn(undockButton, undockColumn);
        grid.Children.Add(undockButton);
        return ControlNames.Assign(
            new Border
            {
                Height = Layout.HeaderHeight,
                Background =
                    TrayAppDotNETFlyoutUI.Brush(
                        (AppServices.Theme ?? AppTheme.Default).ResolveFlyoutTitleBarBackground(
                            _settings,
                            AppTheme.ResolveIsLight(_settings, AppServices.Theme))),
                Child = grid
            },
            parentName: "FlyoutHeader");
    }

    private void OpenHeaderCurveEditor()
    {
        Fan? fan = ResolveCurveEditorFan();
        if (fan == null)
        {
            _openSettings(FanSettingsPage.FanProperties);
            return;
        }

        OpenCurveEditor(fan);
    }

    private Fan? ResolveCurveEditorFan()
    {
        Fan? fan = Cells
            .SelectMany(static cell => cell.Fans)
            .FirstOrDefault(static candidate => candidate.AssignedCurve != null);
        fan ??= Cells
            .SelectMany(static cell => cell.Fans)
            .FirstOrDefault();
        if (fan != null || _lhmService == null) return fan;

        fan = _lhmService.Fans.FirstOrDefault(static candidate => candidate.AssignedCurve != null);
        return fan ?? _lhmService.Fans.FirstOrDefault();
    }

    private Grid BuildCellList(
        FlyoutControlPalette p,
        AppTheme theme,
        bool isLight,
        FanFlyoutVisualGeneration generation)
    {
        Grid holder = ControlNames.Assign(
            new Grid
            {
                ClipToBounds = true,
                Margin = CellListMargin(Math.Clamp(
                    _settings.FlyoutTitleBarCardSpacing,
                    min: 0,
                    Layout.MaxSettingSpacing))
            },
            parentName: "CellList").MapTo(ControlMap.Flyout.Cards.ID);

        StackPanel cellStack = ControlNames.Assign(
            new StackPanel { Spacing = 0 },
            parentName: "CellList");
        generation.CellStack = cellStack;
        cellStack.PointerMoved += OnCardPointerMoved;
        cellStack.PointerReleased += OnCardPointerReleased;
        cellStack.PointerCaptureLost += OnCardPointerCaptureLost;
        generation.HasUpdateCard = IsUpdateCardVisible;
        if (generation.HasUpdateCard)
            cellStack.Children.Add(BuildUpdateCard(p, theme, isLight));

        foreach (FlyoutVisualSlot slot in BuildVisualSlots(p, theme, isLight, generation))
            cellStack.Children.Add(slot.Control);

        ScrollViewer scrollViewer = ControlNames.Assign(
            new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
                Content = cellStack
            },
            parentName: "CellList");
        generation.ScrollViewer = scrollViewer;
        holder.Children.Add(scrollViewer);

        TextBlock empty = TrayAppDotNETFlyoutUI.Text(L(nameof(AppStrings.Flyout_NoFans)), p, Layout.EmptyStateFontSize,
            color: p.SecondaryForeground);
        empty.Opacity = Layout.EmptyStateOpacity;
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.VerticalAlignment = VerticalAlignment.Center;
        ControlNames.Assign(empty, parentName: "EmptyState");
        empty.IsVisible = generation.Cells.Count == 0
                          && !_probeCards.Any(card => card.IsVisibleOnProfile(_settings.SelectedFanProfileIndex))
                          && !generation.HasUpdateCard;
        holder.Children.Add(empty);
        return holder;
    }

    /// <summary>
    /// Builds non-update flyout cards in persisted display order.
    /// </summary>
    private List<FlyoutVisualSlot> BuildVisualSlots(
        FlyoutControlPalette p,
        AppTheme theme,
        bool isLight,
        FanFlyoutVisualGeneration generation)
    {
        List<FlyoutVisualSlot> slots = [];
        int sequence = 0;
        foreach (FanFlyoutCell cell in generation.Cells)
        {
            slots.Add(new FlyoutVisualSlot(
                NormalizeDisplayOrder(ResolveCellDisplayOrder(cell)),
                sequence++,
                ResolveCellTie(cell),
                BuildCell(cell, p, theme, isLight, generation, generation.Resources)));
        }

        foreach (ProbeCard probeCard in _probeCards)
        {
            if (!probeCard.IsVisibleOnProfile(_settings.SelectedFanProfileIndex)) continue;
            slots.Add(new FlyoutVisualSlot(
                NormalizeDisplayOrder(probeCard.DisplayOrder),
                sequence++,
                probeCard.DisplayName,
                BuildProbeCard(probeCard, p, theme, isLight, generation, generation.Resources)));
        }

        return
        [
            .. slots
                .OrderBy(static s => s.Order)
                .ThenBy(static s => s.Sequence)
                .ThenBy(static s => s.Tie, StringComparer.OrdinalIgnoreCase)
        ];
    }

    /// <summary>
    /// Resolves the persisted display order for a fan or group cell.
    /// </summary>
    private static int ResolveCellDisplayOrder(FanFlyoutCell cell)
    {
        if (cell.HasGroupHeader) return cell.GroupSettings?.DisplayOrder ?? -1;
        return cell.Fans.Count == 1 ? cell.Fans[0].FlyoutDisplayOrder : -1;
    }

    /// <summary>
    /// Resolves a stable visual tie-breaker for a fan or group cell.
    /// </summary>
    private static string ResolveCellTie(FanFlyoutCell cell)
    {
        if (cell.HasGroupHeader) return cell.GroupName ?? string.Empty;
        return cell.Fans.Count == 1 ? cell.Fans[0].DisplayName : string.Empty;
    }

    private Border BuildUpdateCard(FlyoutControlPalette p, AppTheme theme, bool isLight)
    {
        UpdateInfo? update = AppServices.UpdateCheckService?.AvailableUpdate;
        string releaseName = update?.ReleaseName ?? L(nameof(CommonStrings.UpdateNotification_Title));

        Grid row = new()
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            }
        };

        Border icon = new()
        {
            Width = Layout.FanButtonWidth,
            Height = Layout.FanButtonHeight,
            Margin = Layout.FanButtonUngroupedMargin,
            Child = IconText(GlyphCatalog.INFO, p, Layout.FanButtonFontSize),
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(icon, value: 0);
        row.Children.Add(icon);

        StackPanel text = new()
        {
            VerticalAlignment = VerticalAlignment.Center, Margin = Layout.FanNameStackUngroupedMargin
        };
        TextBlock title = TrayAppDotNETFlyoutUI.Text(
            L(nameof(CommonStrings.UpdateNotification_Title)),
            p,
            Layout.FanNameFontSize,
            FontWeight.SemiBold);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        TextBlock subtitle = TrayAppDotNETFlyoutUI.Text(
            string.Format(CultureInfo.CurrentCulture,
                L(nameof(CommonStrings.UpdateNotification_BodyFormat)),
                releaseName),
            p,
            Layout.FanSubtitleFontSize,
            color: p.SecondaryForeground);
        subtitle.Margin = Layout.SubtitleMargin;
        subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Children.Add(title);
        text.Children.Add(subtitle);
        Grid.SetColumn(text, value: 1);
        row.Children.Add(text);

        Border install = TrayAppDotNETFlyoutUI.TextButton(
            L(nameof(CommonStrings.Settings_About_InstallUpdate_Available)),
            p,
            ShowUpdateConfirmation,
            Layout.UpdateButtonFontSize,
            Layout.UpdateButtonPadding).MapTo(ControlMap.Flyout.Cards.InstallUpdate);
        ControlNames.Assign(install, parentName: "UpdateButton");
        install.VerticalAlignment = VerticalAlignment.Center;
        install.Margin = Layout.TelemetryMargin;
        Grid.SetColumn(install, value: 2);
        row.Children.Add(install);

        Thickness borderThickness = _settings.EnableCardBorders ? Layout.CardBorderThickness : Layout.ZeroThickness;
        return ControlNames.Assign(
            TrayAppDotNETFlyoutUI.Card(
                row,
                theme.ResolveFanCardBackground(_settings, isLight),
                theme.ResolveFlyoutCardBorder(_settings, isLight),
                Rounded(Layout.CardCornerRadius),
                Layout.CardPadding,
                CardMargin(
                    Math.Clamp(_settings.FlyoutCardHorizontalInset, min: 0, Layout.MaxSettingSpacing),
                    Math.Clamp(_settings.FlyoutCardHorizontalInset, min: 0, Layout.MaxSettingSpacing),
                    Math.Clamp(_settings.FlyoutCardSpacing, min: 0, Layout.MaxSettingSpacing)),
                borderThickness),
            parentName: "UpdateCard");
    }

    private Border BuildCell(
        FanFlyoutCell cell,
        FlyoutControlPalette p,
        AppTheme theme,
        bool isLight,
        FanFlyoutVisualGeneration? generation,
        UIResourceScope resources,
        bool interactive = true)
    {
        StackPanel content = new() { Spacing = 0 };
        if (cell.HasGroupHeader)
        {
            content.Children.Add(BuildGroupHeader(cell, p, generation, resources, interactive));
            if (cell.AreGroupFansVisible)
            {
                foreach (Fan fan in cell.Fans)
                {
                    content.Children.Add(BuildFanRow(
                        fan,
                        p,
                        resources,
                        generation,
                        grouped: true,
                        interactive));
                }
            }
        }
        else if (cell.Fans.Count == 1)
        {
            content.Children.Add(BuildFanRow(
                cell.Fans[0],
                p,
                resources,
                generation,
                grouped: false,
                interactive));
        }

        Border card = ControlNames.Assign(
            BuildFanCardSurface(content, cell.HasGroupHeader, theme, isLight),
            cell.HasGroupHeader ? "FanGroupCard" : "FanCard");
        card.Tag = cell;
        if (interactive)
        {
            // Drag ghosts reuse the card builders; only live cards join the control map
            card.MapTo(cell.HasGroupHeader
                ? ControlMap.Flyout.Cards.GroupCard.ID
                : ControlMap.Flyout.Cards.FanCard.ID);
            card.PointerPressed += OnCardPointerPressed;
        }

        return card;
    }

    private Border BuildFanCardSurface(
        StackPanel content,
        bool hasGroupHeader,
        AppTheme theme,
        bool isLight)
    {
        Color background = hasGroupHeader
            ? theme.ResolveGroupCardBackground(_settings, isLight)
            : theme.ResolveFanCardBackground(_settings, isLight);
        Color border = theme.ResolveFlyoutCardBorder(_settings, isLight);
        Thickness borderThickness = _settings.EnableCardBorders ? Layout.CardBorderThickness : Layout.ZeroThickness;
        return TrayAppDotNETFlyoutUI.Card(
            content,
            background,
            border,
            Rounded(Layout.CardCornerRadius),
            Layout.CardPadding,
            CardMargin(
                Math.Clamp(_settings.FlyoutCardHorizontalInset, min: 0, Layout.MaxSettingSpacing),
                Math.Clamp(_settings.FlyoutCardHorizontalInset, min: 0, Layout.MaxSettingSpacing),
                Math.Clamp(_settings.FlyoutCardSpacing, min: 0, Layout.MaxSettingSpacing)),
            borderThickness);
    }

    /// <summary>
    /// Builds a flyout card that displays selected probe values.
    /// </summary>
    private Border BuildProbeCard(
        ProbeCard probeCard,
        FlyoutControlPalette p,
        AppTheme theme,
        bool isLight,
        FanFlyoutVisualGeneration? generation,
        UIResourceScope resources,
        bool interactive = true)
    {
        DeviceNicknameResolver nicknameResolver = DeviceNicknameResolver.Create(_settings);
        ProbeNicknameResolver probeNicknameResolver = ProbeNicknameResolver.Create(_settings);
        StackPanel content = new() { Spacing = 0 };
        content.Children.Add(BuildProbeHeader(probeCard,
            p, interactive)); //, ProbeCardDominantDeviceName(probeCard, nicknameResolver)));

        if (!probeCard.IsCollapsed)
        {
            StackPanel rows = new() { Margin = Layout.ProbeRowsMargin };

            List<ProbeCardProbe> selectedProbes =
            [
                .. probeCard.Probes
                    .Where(static probe => probe.IsSelected && !string.IsNullOrWhiteSpace(probe.DataSourceKey))
            ];
            if (selectedProbes.Count == 0)
            {
                TextBlock empty = TrayAppDotNETFlyoutUI.Text(L(nameof(AppStrings.Flyout_NoProbesSelected)), p, Layout.ProbeEmptyFontSize,
                    color: p.SecondaryForeground);
                empty.Opacity = Layout.ProbeEmptyOpacity;
                rows.Children.Add(empty);
            }
            else
            {
                foreach (ProbeCardProbe probe in selectedProbes)
                {
                    rows.Children.Add(BuildProbeRow(
                        probeCard,
                        probe,
                        p,
                        nicknameResolver,
                        probeNicknameResolver,
                        generation,
                        interactive));
                }
            }

            content.Children.Add(rows);
        }

        Thickness borderThickness = _settings.EnableCardBorders ? Layout.CardBorderThickness : Layout.ZeroThickness;
        Border card = ControlNames.Assign(
            TrayAppDotNETFlyoutUI.Card(
                content,
                theme.ResolveFanCardBackground(_settings, isLight),
                theme.ResolveFlyoutCardBorder(_settings, isLight),
                Rounded(Layout.CardCornerRadius),
                Layout.CardPadding,
                CardMargin(
                    Math.Clamp(_settings.FlyoutCardHorizontalInset, min: 0, Layout.MaxSettingSpacing),
                    Math.Clamp(_settings.FlyoutCardHorizontalInset, min: 0, Layout.MaxSettingSpacing),
                    Math.Clamp(_settings.FlyoutCardSpacing, min: 0, Layout.MaxSettingSpacing)),
                borderThickness),
            parentName: "ProbeCard");
        card.Tag = probeCard;
        if (interactive)
        {
            card.MapTo(ControlMap.Flyout.Cards.ProbeCard.ID);
            card.PointerPressed += OnCardPointerPressed;
        }

        return card;
    }

    /// <summary>
    /// Builds the probe-card header with a selector button and editable title.
    /// </summary>
    private Grid BuildProbeHeader(ProbeCard probeCard, FlyoutControlPalette p, bool interactive) //, string deviceName)
    {
        Grid row = ControlNames.Assign(
            new Grid
            {
                Tag = probeCard,
                Background = Brushes.Transparent,
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Auto)
                }
            },
            parentName: "ProbeHeader");

        Border probeButton = IconButton(
            GlyphCatalog.PROBE,
            p,
            OpensWindow(_ => ToggleProbeSelectorWindow(probeCard)),
            Layout.ProbeButtonWidth,
            Layout.ProbeButtonHeight,
            Layout.ProbeButtonFontSize,
            margin: Layout.ProbeButtonMargin,
            tooltip: L(nameof(AppStrings.Flyout_ProbeCardEditor_Tooltip)));
        probeButton.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(probeButton);

        Grid nameGrid = new();
        TextBlock name = TrayAppDotNETFlyoutUI.Text(probeCard.DisplayName, p, Layout.ProbeNameFontSize);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.Tag = probeCard;
        name.PointerPressed += ProbeNameTextPointerPressed;
        TextBox edit = InlineTextBox(probeCard.DisplayName, p);
        ControlNames.Assign(edit, parentName: "ProbeNameEdit");
        edit.IsVisible = false;
        edit.KeyDown += ProbeNameEditKeyDown;
        edit.LostFocus += ProbeNameEditLostFocus;
        nameGrid.Children.Add(name);
        nameGrid.Children.Add(edit);
        // TextBlock device = TrayAppDotNETFlyoutUI.Text(deviceName, p, Layout.FanSubtitleFontSize);
        // device.Opacity = 0.8;
        // device.Margin = Layout.SubtitleMargin;
        // device.TextTrimming = TextTrimming.CharacterEllipsis;

        StackPanel nameStack = new()
        {
            VerticalAlignment = VerticalAlignment.Center, Margin = Layout.ProbeNameStackMargin
        };
        nameStack.Children.Add(nameGrid);
        // nameStack.Children.Add(device);
        Grid.SetColumn(nameStack, value: 1);
        row.Children.Add(nameStack);

        Border expand = IconButton(ProbeExpansionGlyph(probeCard), p, _ =>
            {
                probeCard.IsCollapsed = !probeCard.IsCollapsed;
                SaveProbeCardChanges();
                RebuildNow();
            }, Layout.GroupHeaderButtonWidth, Layout.GroupHeaderButtonHeight, Layout.GroupExpandFontSize,
            margin: Layout.GroupHeaderButtonMargin, tooltip: ProbeExpansionTooltip(probeCard));
        Grid.SetColumn(expand, value: 2);
        row.Children.Add(expand);

        Border delete = IconButton(GlyphCatalog.DELETE, p,
            _ => DeleteProbeCardAsync(probeCard).ForgetLogged("FanFlyoutWindow.DeleteProbeCard"),
            Layout.GroupHeaderButtonWidth, Layout.GroupHeaderButtonHeight, Layout.GroupDeleteFontSize,
            margin: Layout.GroupHeaderButtonMargin, tooltip: L(nameof(AppStrings.Flyout_DeleteProbeCard_Title)));
        Grid.SetColumn(delete, value: 3);
        row.Children.Add(delete);

        // Drag ghosts reuse this builder and stay out of the control map
        if (!interactive) return row;

        // The name and its inline rename box take turns; Enter or Space on the focused name renames, as a double-click
        // does, and the box is a tab stop while it is shown
        probeButton.MapTo(ControlMap.Flyout.Cards.ProbeCard.OpenEditor);
        name.MapTo(ControlMap.Flyout.Cards.ProbeCard.DisplayName)
            .MapActivation(_ => BeginInlineEdit(name, probeCard, probeCard.DisplayName));
        edit.MapTo(ControlMap.Flyout.Cards.ProbeCard.NameEditor);
        expand.MapTo(ControlMap.Flyout.Cards.ProbeCard.Expanded);
        delete.MapTo(ControlMap.Flyout.Cards.ProbeCard.Delete);
        return row;
    }

    /// <summary>
    /// Resolves the device name represented by the most selected probes in a probe card.
    /// </summary>
    private static string ProbeCardDominantDeviceName(ProbeCard probeCard, DeviceNicknameResolver nicknameResolver)
    {
        Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> firstIndexes = new(StringComparer.OrdinalIgnoreCase);
        string bestDeviceName = string.Empty;
        int bestCount = 0;
        int bestIndex = int.MaxValue;
        int index = 0;

        foreach (ProbeCardProbe probe in probeCard.Probes)
        {
            if (!probe.IsSelected || string.IsNullOrWhiteSpace(probe.DataSourceKey)) continue;

            DataSource? source = DataSource.Find(probe.DataSourceKey);
            if (source == null) continue;

            string deviceName = nicknameResolver.Resolve(source);
            if (string.IsNullOrWhiteSpace(deviceName)) continue;

            if (!firstIndexes.ContainsKey(deviceName))
                firstIndexes[deviceName] = index;

            int count = counts.GetValueOrDefault(deviceName) + 1;
            counts[deviceName] = count;
            int firstIndex = firstIndexes[deviceName];
            if (count < bestCount || (count == bestCount && firstIndex >= bestIndex))
            {
                index++;
                continue;
            }

            bestDeviceName = deviceName;
            bestCount = count;
            bestIndex = firstIndex;
            index++;
        }

        return bestDeviceName;
    }

    /// <summary>
    /// Builds one selected-probe row for a probe card.
    /// </summary>
    private Grid BuildProbeRow(
        ProbeCard probeCard,
        ProbeCardProbe probe,
        FlyoutControlPalette p,
        DeviceNicknameResolver nicknameResolver,
        ProbeNicknameResolver probeNicknameResolver,
        FanFlyoutVisualGeneration? generation,
        bool registerVisual)
    {
        DataSource? source = DataSource.Find(probe.DataSourceKey);
        Grid row = ControlNames.Assign(
            new Grid
            {
                Margin = Layout.ProbeRowMargin,
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto) { MinWidth = Layout.ProbeRowValueMinWidth }
                }
            },
            parentName: "ProbeRow");

        TextBlock glyph = IconText(
            ProbeValueFormatter.GlyphFor(source?.DataSourceType ?? DataSourceTypeEnum.Unknown),
            p,
            Layout.ProbeRowGlyphFontSize);
        glyph.Width = Layout.ProbeRowGlyphWidth;
        row.Children.Add(glyph);

        TextBlock label = TrayAppDotNETFlyoutUI.Text(
            $"{ProbeLabel(source, probe, nicknameResolver, probeNicknameResolver)}: ",
            p,
            Layout.ProbeRowTextFontSize);
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, value: 1);
        row.Children.Add(label);

        TextBlock value = TrayAppDotNETFlyoutUI.Text(
            ProbeValue(source, probe),
            p,
            Layout.ProbeRowTextFontSize);
        value.HorizontalAlignment = HorizontalAlignment.Right;
        value.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(value, value: 2);
        row.Children.Add(value);
        if (generation != null && registerVisual)
            RegisterProbeRowRef(generation, probeCard, new ProbeCardRowVisualRefs(probe, value));
        return row;
    }

    private Grid BuildFanRow(
        Fan fan,
        FlyoutControlPalette p,
        UIResourceScope resources,
        FanFlyoutVisualGeneration? generation,
        bool grouped,
        bool interactive = true)
    {
        Grid row = ControlNames.Assign(
            new Grid
            {
                Tag = fan,
                Background = Brushes.Transparent,
                Margin =
                    grouped
                        ? FanRowGroupedMargin(Math.Clamp(
                            _settings.FlyoutCardSpacing,
                            min: 0,
                            Layout.MaxSettingSpacing))
                        : Layout.ZeroThickness,
                RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto) }
            },
            parentName: "FanRow");
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        Border fanButton = IconButton(
            GlyphCatalog.FAN,
            p,
            _ => ToggleFanPropertiesWindow(fan),
            Layout.FanButtonWidth,
            Layout.FanButtonHeight,
            Layout.FanButtonFontSize,
            margin: grouped ? Layout.FanButtonGroupedMargin : Layout.FanButtonUngroupedMargin,
            tooltip: L(nameof(AppStrings.Flyout_FanProperties_Tooltip)));
        fanButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(fanButton, value: 0);
        Grid.SetColumn(fanButton, value: 0);
        row.Children.Add(fanButton);

        Grid nameGrid = new();
        TextBlock name = TrayAppDotNETFlyoutUI.Text(fan.DisplayName, p, Layout.FanNameFontSize);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.Tag = fan;
        name.PointerPressed += FanNameTextPointerPressed;
        TextBox edit = InlineTextBox(fan.DisplayName, p);
        ControlNames.Assign(edit, parentName: "FanNameEdit");
        edit.IsVisible = false;
        edit.KeyDown += FanNameEditKeyDown;
        edit.LostFocus += FanNameEditLostFocus;
        nameGrid.Children.Add(name);
        nameGrid.Children.Add(edit);

        string subtitleText = grouped
            ? $"{fan.CurrentDutyCycle.ToString(format: "0", CultureInfo.InvariantCulture)}%"
            : fan.AssignedCurveDisplayLabel;
        TextBlock subtitle = TrayAppDotNETFlyoutUI.Text(subtitleText, p, Layout.FanSubtitleFontSize);
        subtitle.Opacity = Layout.SubtitleOpacity;
        subtitle.Margin = Layout.SubtitleMargin;
        subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
        StackPanel nameStack = new()
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = grouped ? Layout.FanNameStackGroupedMargin : Layout.FanNameStackUngroupedMargin
        };
        nameStack.Children.Add(nameGrid);
        nameStack.Children.Add(subtitle);
        Grid.SetRow(nameStack, value: 0);
        Grid.SetColumn(nameStack, value: 1);
        row.Children.Add(nameStack);

        StackPanel telemetry = new()
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = Layout.TelemetryMargin
        };
        TextBlock rpm = TrayAppDotNETFlyoutUI.Text($"{fan.CurrentRPM} RPM", p, Layout.RPMFontSize);
        rpm.Opacity = Layout.RPMOpacity;
        rpm.VerticalAlignment = VerticalAlignment.Center;
        TextBlock warning = IconText(GlyphCatalog.WARNING, p, Layout.RPMFontSize);
        warning.Margin = Layout.SpeedWarningGlyphMargin;
        warning.IsHitTestVisible = true;
        ApplyFanWarningVisual(fan, warning);
        StackPanel rpmLine = new()
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        rpmLine.Children.Add(warning);
        rpmLine.Children.Add(rpm);
        TextBlock controller = TrayAppDotNETFlyoutUI.Text(fan.ControllerDisplayLabel, p, Layout.ControllerFontSize);
        controller.Opacity = Layout.ControllerOpacity;
        controller.HorizontalAlignment = HorizontalAlignment.Right;
        controller.TextTrimming = TextTrimming.CharacterEllipsis;
        controller.Margin = Layout.ControllerMargin;
        telemetry.Children.Add(rpmLine);
        telemetry.Children.Add(controller);
        Grid.SetRow(telemetry, value: 0);
        Grid.SetColumn(telemetry, value: 2);
        row.Children.Add(telemetry);

        TextBlock? valueText = null;
        FlyoutSlider? slider = null;
        TextBlock? modeGlyph = null;
        Border? mode = null;
        Viewbox? valueDisplay = null;
        TextBox? valueEdit = null;
        if (!grouped)
        {
            mode = IconButton(
                ControlModeGlyph(fan.CurrentControlMode),
                p,
                _ => ToggleFanMode(fan),
                Layout.ModeButtonWidth,
                Layout.ModeButtonHeight,
                Layout.ModeButtonFontSize,
                margin: Layout.ModeButtonUngroupedMargin,
                tooltip: ControlModeTooltip(fan.CurrentControlMode));
            mode.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(mode, value: 1);
            Grid.SetColumn(mode, value: 0);
            row.Children.Add(mode);
            modeGlyph = mode.Child as TextBlock;
            ApplyControlModeGlyphVisual(modeGlyph, fan.CurrentControlMode);

            Grid sliderRow = new()
            {
                Height = Layout.SliderRowHeight,
                Margin = Layout.SliderRowMargin,
                VerticalAlignment = VerticalAlignment.Center
            };
            sliderRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            sliderRow.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(fan.FanDisplayedValueSlotWidth)));
            SpeedSliderRange sliderRange = ResolveFanSliderRange(fan);
            double? curveSliderValue = ResolveFanCurveSliderValue(fan, sliderRange);
            slider = CreateSlider(
                p,
                FanSliderValue(fan, curveSliderValue, sliderRange),
                sliderRange,
                fan.RPMMode ? 50 : 2,
                ResolveFanSliderThumb(fan),
                resources,
                generation);
            ConfigureFanSliderMultipleValues(fan, slider, sliderRange);
            bool sliderDragging = false;
            slider.DragStarted += (_, _) =>
            {
                sliderDragging = true;
                _activeSliderDrags++;
            };
            slider.DragCompleted += (_, _) =>
            {
                sliderDragging = false;
                if (_activeSliderDrags > 0) _activeSliderDrags--;
                if (fan.CurrentControlMode == FanControlMode.Manual)
                    AppServices.LHMService?.PersistLiveState();
                FlushPendingFanRebuild();
            };
            slider.ValueChanged += (_, value) =>
            {
                if (fan.CurrentControlMode != FanControlMode.Manual)
                {
                    SpeedSliderRange currentSliderRange = ResolveFanSliderRange(fan);
                    ApplySliderRange(slider, currentSliderRange);
                    double? currentCurveSliderValue = ResolveFanCurveSliderValue(fan, currentSliderRange);
                    valueText?.Text = FanSliderValueText(fan, currentCurveSliderValue, currentSliderRange);
                    slider.Thumb = ResolveFanSliderThumb(fan);
                    slider.Value = FanSliderValue(fan, currentCurveSliderValue, currentSliderRange);
                    ConfigureFanSliderMultipleValues(fan, slider, currentSliderRange);
                    if (valueText != null) ApplyFanRelinquishedControlVisual(fan, name, valueText, slider);
                    ApplyControlModeGlyphVisual(modeGlyph, fan.CurrentControlMode);
                    TrayAppDotNETToolTip.SetTip(mode, ControlModeTooltip(fan.CurrentControlMode));
                    return;
                }

                SpeedSliderRange currentManualSliderRange = ResolveFanSliderRange(fan);
                int next = ClampSliderValue(value, currentManualSliderRange);
                fan.FanDisplayedValue = next;
                valueText?.Text = FanSliderValueText(fan, curveSliderValue: null, currentManualSliderRange);
                slider.Thumb = ResolveFanSliderThumb(fan);
                ConfigureFanSliderMultipleValues(fan, slider, currentManualSliderRange);
                if (valueText != null) ApplyFanRelinquishedControlVisual(fan, name, valueText, slider);
                ApplyControlModeGlyphVisual(modeGlyph, fan.CurrentControlMode);
                TrayAppDotNETToolTip.SetTip(mode, ControlModeTooltip(fan.CurrentControlMode));
                if (!sliderDragging) AppServices.LHMService?.PersistLiveState();
            };
            sliderRow.Children.Add(slider);

            Grid valueGrid = new()
            {
                Width = fan.FanDisplayedValueSlotWidth,
                Height = Layout.SliderRowHeight,
                Margin = Layout.SliderValueMargin,
                VerticalAlignment = VerticalAlignment.Center
            };
            valueText = TrayAppDotNETFlyoutUI.Text(FanSliderValueText(fan, curveSliderValue, sliderRange), p,
                Layout.SliderValueFontSize);
            valueText.HorizontalAlignment = HorizontalAlignment.Right;
            valueText.VerticalAlignment = VerticalAlignment.Center;
            ApplyFanRelinquishedControlVisual(fan, name, valueText, slider);
            valueDisplay = new Viewbox
            {
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = fan,
                Child = valueText
            };
            valueDisplay.PointerPressed += FanValueTextPointerPressed;
            valueEdit = InlineTextBox(FanSliderValueText(fan, curveSliderValue, sliderRange), p);
            ControlNames.Assign(valueEdit, parentName: "FanDisplayedValueEdit");
            valueEdit.IsVisible = false;
            valueEdit.KeyDown += FanValueEditKeyDown;
            valueEdit.LostFocus += FanValueEditLostFocus;
            valueGrid.Children.Add(valueDisplay);
            valueGrid.Children.Add(valueEdit);
            Grid.SetColumn(valueGrid, value: 1);
            sliderRow.Children.Add(valueGrid);
            Grid.SetRow(sliderRow, value: 1);
            Grid.SetColumn(sliderRow, value: 1);
            Grid.SetColumnSpan(sliderRow, value: 2);
            row.Children.Add(sliderRow);
        }

        if (generation != null && interactive)
        {
            generation.FanRowRefs[fan].Add(
                new FanRowVisualRefs(grouped, name, rpm, warning, subtitle, valueText, slider, modeGlyph, mode));
            if (grouped)
                row.PointerPressed += OnCardPointerPressed;
        }

        // Drag ghosts reuse this builder and stay out of the control map
        if (!interactive) return row;

        // The name and value displays take turns with their inline edit boxes; Enter or Space on a focused display
        // starts editing, as a double-click does, and each box is a tab stop while it is shown
        if (grouped)
        {
            row.MapTo(ControlMap.Flyout.Cards.GroupCard.GroupedFan.ID);
            fanButton.MapTo(ControlMap.Flyout.Cards.GroupCard.GroupedFan.OpenProperties);
            name.MapTo(ControlMap.Flyout.Cards.GroupCard.GroupedFan.DisplayName)
                .MapActivation(_ => BeginInlineEdit(name, fan, fan.DisplayName));
            edit.MapTo(ControlMap.Flyout.Cards.GroupCard.GroupedFan.NameEditor);
            return row;
        }

        fanButton.MapTo(ControlMap.Flyout.Cards.FanCard.OpenProperties);
        name.MapTo(ControlMap.Flyout.Cards.FanCard.DisplayName)
            .MapActivation(_ => BeginInlineEdit(name, fan, fan.DisplayName));
        edit.MapTo(ControlMap.Flyout.Cards.FanCard.NameEditor);
        mode?.MapTo(ControlMap.Flyout.Cards.FanCard.ControlMode);
        slider?.MapTo(ControlMap.Flyout.Cards.FanCard.Speed);
        if (valueDisplay is { } speedDisplay)
        {
            speedDisplay.MapTo(ControlMap.Flyout.Cards.FanCard.SpeedValue)
                .MapActivation(_ => BeginFanValueEdit(speedDisplay, fan));
        }

        valueEdit?.MapTo(ControlMap.Flyout.Cards.FanCard.SpeedEditor);
        return row;
    }

    private Grid BuildGroupHeader(
        FanFlyoutCell cell,
        FlyoutControlPalette p,
        FanFlyoutVisualGeneration? generation,
        UIResourceScope resources,
        bool registerVisual)
    {
        Grid row = ControlNames.Assign(
            new Grid
            {
                Tag = cell,
                Background = Brushes.Transparent,
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Auto)
                },
                RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto) }
            },
            parentName: "GroupHeader");

        Border groupIcon = IconButton(GlyphCatalog.GROUP, p, _ => { }, Layout.GroupIconWidth,
            Layout.GroupIconHeight, Layout.GroupIconFontSize, margin: Layout.FanButtonUngroupedMargin,
            tooltip: L(nameof(AppStrings.Flyout_Group_Tooltip)));
        groupIcon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(groupIcon, value: 0);
        row.Children.Add(groupIcon);

        Border expand = IconButton(cell.GroupExpansionGlyph, p, _ =>
            {
                if (cell.GroupSettings == null) return;
                cell.GroupSettings.IsCollapsed = !cell.GroupSettings.IsCollapsed;
                SaveGroupChanges();
                RebuildNow();
            }, Layout.GroupHeaderButtonWidth, Layout.GroupHeaderButtonHeight, Layout.GroupExpandFontSize,
            margin: Layout.GroupHeaderButtonMargin, tooltip: cell.GroupExpansionTooltip);
        Grid.SetColumn(expand, value: 2);
        row.Children.Add(expand);

        Grid nameGrid = new();
        TextBlock name = TrayAppDotNETFlyoutUI.Text(cell.GroupName ?? string.Empty, p, Layout.GroupNameFontSize,
            FontWeight.SemiBold);
        name.Opacity = Layout.GroupNameOpacity;
        name.Tag = cell;
        name.PointerPressed += GroupNameTextPointerPressed;
        TextBox edit = InlineTextBox(cell.GroupName ?? string.Empty, p);
        ControlNames.Assign(edit, parentName: "GroupNameEdit");
        edit.IsVisible = false;
        edit.KeyDown += GroupNameEditKeyDown;
        edit.LostFocus += GroupNameEditLostFocus;
        nameGrid.Children.Add(name);
        nameGrid.Children.Add(edit);
        TextBlock activeCurve = TrayAppDotNETFlyoutUI.Text(cell.ActiveCurveText, p, Layout.FanSubtitleFontSize);
        activeCurve.Opacity = Layout.SubtitleOpacity;
        activeCurve.Margin = Layout.SubtitleMargin;
        StackPanel title = new() { VerticalAlignment = VerticalAlignment.Center, Margin = Layout.GroupTitleMargin };
        title.Children.Add(nameGrid);
        title.Children.Add(activeCurve);
        Grid.SetColumn(title, value: 1);
        row.Children.Add(title);

        Border delete = IconButton(GlyphCatalog.DELETE, p,
            _ => DeleteGroupAsync(cell).ForgetLogged("FanFlyoutWindow.DeleteGroup"),
            Layout.GroupHeaderButtonWidth, Layout.GroupHeaderButtonHeight, Layout.GroupDeleteFontSize,
            margin: Layout.GroupHeaderButtonMargin, tooltip: L(nameof(AppStrings.Flyout_DeleteGroup_Title)));
        Grid.SetColumn(delete, value: 3);
        row.Children.Add(delete);

        Border mode = IconButton(
            ControlModeGlyph(cell.GroupCurrentControlMode),
            p,
            _ => ToggleGroupMode(cell),
            Layout.ModeButtonWidth,
            Layout.ModeButtonHeight,
            Layout.ModeButtonFontSize,
            margin: Layout.GroupModeMargin,
            tooltip: ControlModeTooltip(cell.GroupCurrentControlMode));
        mode.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(mode, value: 1);
        Grid.SetColumn(mode, value: 0);
        row.Children.Add(mode);
        TextBlock? modeGlyph = mode.Child as TextBlock;
        ApplyControlModeGlyphVisual(modeGlyph, cell.GroupCurrentControlMode);

        Grid sliderRow = new()
        {
            Height = Layout.SliderRowHeight,
            Margin = Layout.GroupSliderRowMargin,
            VerticalAlignment = VerticalAlignment.Center
        };
        sliderRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        sliderRow.ColumnDefinitions.Add(
            new ColumnDefinition(new GridLength(cell.GroupDisplayedValueSlotWidth)));

        SpeedSliderRange sliderRange = ResolveGroupSliderRange(cell);
        double? groupCurveSliderValue = ResolveGroupCurveSliderValue(cell, sliderRange);
        FlyoutSlider slider = CreateSlider(
            p,
            GroupSliderValue(cell, groupCurveSliderValue, sliderRange),
            sliderRange,
            cell.GroupRPMMode ? 50 : 2,
            ResolveGroupSliderThumb(cell),
            resources,
            generation);
        ConfigureGroupSliderMultipleValues(cell, slider, sliderRange);
        bool sliderDragging = false;
        slider.DragStarted += (_, _) =>
        {
            sliderDragging = true;
            _activeSliderDrags++;
        };
        slider.DragCompleted += (_, _) =>
        {
            sliderDragging = false;
            if (_activeSliderDrags > 0) _activeSliderDrags--;
            if (cell.GroupCurrentControlMode == FanControlMode.Manual)
                SaveGroupChanges();
            FlushPendingFanRebuild();
        };
        TextBlock? valueText = null;
        slider.ValueChanged += (_, value) =>
        {
            if (cell.GroupCurrentControlMode != FanControlMode.Manual)
            {
                SpeedSliderRange currentSliderRange = ResolveGroupSliderRange(cell);
                ApplySliderRange(slider, currentSliderRange);
                double? currentCurveSliderValue = ResolveGroupCurveSliderValue(cell, currentSliderRange);
                valueText?.Text = GroupSliderValueText(cell, currentCurveSliderValue, currentSliderRange);
                slider.Thumb = ResolveGroupSliderThumb(cell);
                slider.Value = GroupSliderValue(cell, currentCurveSliderValue, currentSliderRange);
                ConfigureGroupSliderMultipleValues(cell, slider, currentSliderRange);
                ApplyControlModeGlyphVisual(modeGlyph, cell.GroupCurrentControlMode);
                TrayAppDotNETToolTip.SetTip(mode, ControlModeTooltip(cell.GroupCurrentControlMode));
                if (valueText != null) ApplyGroupRelinquishedControlVisual(cell, name, valueText, slider);
                return;
            }

            SpeedSliderRange currentManualSliderRange = ResolveGroupSliderRange(cell);
            cell.GroupFanDisplayedValue =
                ClampSliderValue(value, currentManualSliderRange);
            ApplyGroupManualValueToFans(cell);
            valueText?.Text = GroupSliderValueText(cell, curveSliderValue: null, currentManualSliderRange);
            slider.Thumb = ResolveGroupSliderThumb(cell);
            ConfigureGroupSliderMultipleValues(cell, slider, currentManualSliderRange);
            if (sliderDragging) AppServices.LHMService?.PersistLiveState(false);
            else SaveGroupChanges();
        };
        sliderRow.Children.Add(slider);
        Grid valueGrid = new()
        {
            Width = cell.GroupDisplayedValueSlotWidth,
            Height = Layout.SliderRowHeight,
            Margin = Layout.GroupSliderValueMargin,
            VerticalAlignment = VerticalAlignment.Center
        };
        valueText = TrayAppDotNETFlyoutUI.Text(GroupSliderValueText(cell, groupCurveSliderValue, sliderRange), p,
            Layout.SliderValueFontSize);
        valueText.HorizontalAlignment = HorizontalAlignment.Right;
        valueText.VerticalAlignment = VerticalAlignment.Center;
        ApplyGroupRelinquishedControlVisual(cell, name, valueText, slider);
        valueGrid.Children.Add(new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = valueText
        });
        Grid.SetColumn(valueGrid, value: 1);
        sliderRow.Children.Add(valueGrid);
        Grid.SetRow(sliderRow, value: 1);
        Grid.SetColumn(sliderRow, value: 1);
        Grid.SetColumnSpan(sliderRow, value: 3);
        row.Children.Add(sliderRow);

        if (generation != null && registerVisual)
        {
            RegisterGroupHeaderRefs(
                generation,
                cell,
                new GroupHeaderVisualRefs(name, activeCurve, valueText, slider, modeGlyph, mode));
        }

        // Drag ghosts reuse this builder and stay out of the control map
        if (!registerVisual) return row;

        // The name and its inline rename box take turns; Enter or Space on the focused name renames, as a double-click
        // does, and the box is a tab stop while it is shown
        groupIcon.MapTo(ControlMap.Flyout.Cards.GroupCard.Icon);
        name.MapTo(ControlMap.Flyout.Cards.GroupCard.DisplayName)
            .MapActivation(_ => BeginInlineEdit(name, cell, cell.GroupName));
        edit.MapTo(ControlMap.Flyout.Cards.GroupCard.NameEditor);
        expand.MapTo(ControlMap.Flyout.Cards.GroupCard.Expanded);
        delete.MapTo(ControlMap.Flyout.Cards.GroupCard.Delete);
        mode.MapTo(ControlMap.Flyout.Cards.GroupCard.ControlMode);
        slider.MapTo(ControlMap.Flyout.Cards.GroupCard.Speed);
        return row;
    }

    private FlyoutSlider CreateSlider(
        FlyoutControlPalette p,
        int value,
        SpeedSliderRange range,
        int wheelStep,
        SliderThumbGlyphOption thumb,
        UIResourceScope resources,
        FanFlyoutVisualGeneration? generation)
    {
        FlyoutSlider slider = ControlNames.Assign(
            new FlyoutSlider
            {
                Minimum = range.Minimum,
                Maximum = range.Maximum,
                Value = ClampSliderValue(value, range),
                WheelStep = wheelStep,
                KeyboardStep = wheelStep,
                LargeKeyboardStep = wheelStep * 5,
                HitTestVerticalPadding = Layout.SliderHitTestVerticalPadding,
                TrackColor = p.SliderTrack,
                ProgressColor = p.SliderProgress,
                ThumbColor = p.SliderThumb,
                IndicatorColor = p.IconForeground,
                Thumb = thumb,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch
            },
            parentName: "FanSpeed");
        resources.Own(slider);
        if (generation != null)
        {
            slider.PointerPressed += OnFlyoutSliderPointerPressed;
            slider.PointerCaptureLost += OnFlyoutSliderPointerCaptureLost;
            resources.Add(() =>
            {
                slider.PointerPressed -= OnFlyoutSliderPointerPressed;
                slider.PointerCaptureLost -= OnFlyoutSliderPointerCaptureLost;
            });
        }

        return slider;
    }

    private void OnFlyoutSliderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control) return;
        if (!e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
        if (HasCapturedPointer)
        {
            if (!ReferenceEquals(_capturedSliderPointer, e.Pointer)
                && !ReferenceEquals(_capturedCardDragPointer, e.Pointer)
                && !ReferenceEquals(UndockButtonController?.CapturedPointer, e.Pointer))
                ReleasePointerCapture(e.Pointer, gestureName: "rejected slider press");

            e.Handled = true;
            return;
        }

        _capturedSliderPointer = e.Pointer;
    }

    private void OnFlyoutSliderPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (ReferenceEquals(_capturedSliderPointer, e.Pointer))
            _capturedSliderPointer = null;
    }

    private static void RegisterGroupHeaderRefs(
        FanFlyoutVisualGeneration generation,
        FanFlyoutCell cell,
        GroupHeaderVisualRefs refs) =>
        generation.GroupHeaderRefs[cell] = refs;

    /// <summary>
    /// Registers a probe value text block for live refresh.
    /// </summary>
    private static void RegisterProbeRowRef(
        FanFlyoutVisualGeneration generation,
        ProbeCard probeCard,
        ProbeCardRowVisualRefs refs)
    {
        if (!generation.ProbeRowRefs.TryGetValue(probeCard, out List<ProbeCardRowVisualRefs>? list))
        {
            list = [];
            generation.ProbeRowRefs[probeCard] = list;
        }

        list.Add(refs);
    }

    /// <summary>
    /// Refreshes selected probe values in all visible probe cards.
    /// </summary>
    private void RefreshProbeCardVisuals()
    {
        Dictionary<ProbeCard, List<ProbeCardRowVisualRefs>>? probeRowRefs = ProbeRowRefs;
        if (probeRowRefs == null) return;

        foreach (List<ProbeCardRowVisualRefs> refsList in probeRowRefs.Values)
        {
            foreach (ProbeCardRowVisualRefs refs in refsList)
            {
                DataSource? source = DataSource.Find(refs.Probe.DataSourceKey);
                refs.Value.Text = ProbeValue(source, refs.Probe);
            }
        }
    }

    /// <summary>
    /// Resolves the label shown for a probe source.
    /// </summary>
    private static string ProbeLabel(
        DataSource? source,
        ProbeCardProbe probe,
        DeviceNicknameResolver nicknameResolver,
        ProbeNicknameResolver probeNicknameResolver)
    {
        if (source == null) return probe.DataSourceKey;
        return $"{nicknameResolver.Resolve(source)} {probeNicknameResolver.Resolve(source.DisplayName)}".Trim();
    }

    /// <summary>
    /// Resolves the value text shown for a probe source.
    /// </summary>
    private static string ProbeValue(DataSource? source, ProbeCardProbe probe) =>
        source == null ? "--" : ProbeValueFormatter.FormatValue(source, probe, probe.TruncateValue);

    /// <summary>
    /// Resolves the probe-card drawer expansion glyph.
    /// </summary>
    private static Glyph ProbeExpansionGlyph(ProbeCard probeCard) =>
        probeCard.IsCollapsed ? GlyphCatalog.COLLAPSED : GlyphCatalog.EXPANDED;

    /// <summary>
    /// Resolves the probe-card drawer expansion tooltip.
    /// </summary>
    private static string ProbeExpansionTooltip(ProbeCard probeCard) =>
        L(probeCard.IsCollapsed
            ? nameof(AppStrings.Flyout_ExpandProbeCard_Tooltip)
            : nameof(AppStrings.Flyout_CollapseProbeCard_Tooltip));

    /// <summary>
    /// Resolves a stable sort label for selected probes.
    /// </summary>
    private static string ProbeSortLabel(
        DataSource? source,
        ProbeCardProbe probe,
        DeviceNicknameResolver nicknameResolver,
        ProbeNicknameResolver probeNicknameResolver) =>
        source == null
            ? probe.DataSourceKey
            : $"{nicknameResolver.Resolve(source)}.{probeNicknameResolver.Resolve(source.DisplayName)}";

    private void RefreshFanRowVisuals(Fan fan, string? propertyName)
    {
        if (IsRebuildPending && !IsFanVisibleInFlyout(fan)) return;
        Dictionary<Fan, List<FanRowVisualRefs>>? fanRowRefs = FanRowRefs;
        if (fanRowRefs == null || !fanRowRefs.TryGetValue(fan, out List<FanRowVisualRefs>? refsList)) return;

        foreach (FanRowVisualRefs refs in refsList)
        {
            if (propertyName is null or nameof(Fan.CurrentRPM))
                refs.RPM.Text = $"{fan.CurrentRPM} RPM";

            if (propertyName is null or nameof(Fan.SpeedWarning) or nameof(Fan.CurveFallback))
                ApplyFanWarningVisual(fan, refs.Warning);

            if (refs.Grouped && propertyName is null or nameof(Fan.CurrentDutyCycle))
                refs.Subtitle.Text = $"{fan.CurrentDutyCycle.ToString(format: "0", CultureInfo.InvariantCulture)}%";

            if (propertyName is null or nameof(Fan.FanDisplayedValue) or nameof(Fan.FanDisplayedValueText)
                or nameof(Fan.FanSliderMaximum) or nameof(Fan.CurrentControlMode) or nameof(Fan.CurrentRPM)
                or nameof(Fan.CurrentDutyCycle) or nameof(Fan.CurveFallback))
                RefreshFanSliderVisual(fan, refs);

            if (propertyName is null or nameof(Fan.CurrentControlMode))
            {
                ApplyControlModeGlyphVisual(refs.ModeGlyph, fan.CurrentControlMode);
                if (refs.ModeButton != null)
                    TrayAppDotNETToolTip.SetTip(refs.ModeButton, ControlModeTooltip(fan.CurrentControlMode));
            }
        }
    }

    private void RefreshFanSliderVisual(Fan fan, FanRowVisualRefs refs)
    {
        if (refs.Value == null || refs.Slider == null) return;

        SpeedSliderRange sliderRange = ResolveFanSliderRange(fan);
        double? curveSliderValue = ResolveFanCurveSliderValue(fan, sliderRange);
        refs.Value.Text = FanSliderValueText(fan, curveSliderValue, sliderRange);
        ApplySliderRange(refs.Slider, sliderRange);
        refs.Slider.Thumb = ResolveFanSliderThumb(fan);
        refs.Slider.Value = FanSliderValue(fan, curveSliderValue, sliderRange);
        ConfigureFanSliderMultipleValues(fan, refs.Slider, sliderRange);
        ApplyFanRelinquishedControlVisual(fan, refs.Name, refs.Value, refs.Slider);
    }

    /// <summary>
    /// Shows the warning glyph for a confirmed Warn Low / Warn High excursion or a curve hand-back,
    /// with a tooltip saying which.
    /// </summary>
    private static void ApplyFanWarningVisual(Fan fan, TextBlock warning)
    {
        string? tip = FanWarningTooltip(fan);
        warning.IsVisible = tip != null;
        TrayAppDotNETToolTip.SetTip(warning, tip);
    }

    private static string? FanWarningTooltip(Fan fan)
    {
        List<string> lines = [];
        if (fan.SpeedWarning != FanSpeedWarning.None)
        {
            (string measured, string threshold) = FanSpeedWarnings.Describe(fan, fan.SpeedWarning);
            string format = fan.SpeedWarning == FanSpeedWarning.Low
                ? L(nameof(AppStrings.Flyout_SpeedWarningLow_TooltipFormat))
                : L(nameof(AppStrings.Flyout_SpeedWarningHigh_TooltipFormat));
            lines.Add(string.Format(CultureInfo.CurrentCulture, format, measured, threshold));
        }

        switch (fan.CurveFallback)
        {
            case FanCurveFallback.SourceUnavailable:
                lines.Add(L(nameof(AppStrings.Flyout_CurveFallbackSource_Tooltip)));
                break;
            case FanCurveFallback.CurveUnusable:
                lines.Add(L(nameof(AppStrings.Flyout_CurveFallbackCurve_Tooltip)));
                break;
        }

        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
    }

    private void RefreshGroupHeaderVisuals()
    {
        Dictionary<FanFlyoutCell, GroupHeaderVisualRefs>? groupHeaderRefs = GroupHeaderRefs;
        if (groupHeaderRefs == null) return;

        foreach ((FanFlyoutCell cell, GroupHeaderVisualRefs refs) in groupHeaderRefs)
        {
            SpeedSliderRange sliderRange = ResolveGroupSliderRange(cell);
            double? curveSliderValue = ResolveGroupCurveSliderValue(cell, sliderRange);
            refs.Value.Text = GroupSliderValueText(cell, curveSliderValue, sliderRange);
            ApplySliderRange(refs.Slider, sliderRange);
            refs.Slider.Thumb = ResolveGroupSliderThumb(cell);
            refs.Slider.Value = GroupSliderValue(cell, curveSliderValue, sliderRange);
            ConfigureGroupSliderMultipleValues(cell, refs.Slider, sliderRange);
            refs.ActiveCurve.Text = cell.ActiveCurveText;
            ApplyControlModeGlyphVisual(refs.ModeGlyph, cell.GroupCurrentControlMode);
            TrayAppDotNETToolTip.SetTip(refs.ModeButton, ControlModeTooltip(cell.GroupCurrentControlMode));
            ApplyGroupRelinquishedControlVisual(cell, refs.Name, refs.Value, refs.Slider);
        }
    }

    private static Glyph ControlModeGlyph(FanControlMode mode) =>
        mode == FanControlMode.Manual
            ? GlyphCatalog.FLYOUT_FAN_CONTROL_MODE_MANUAL
            : GlyphCatalog.FLYOUT_FAN_CONTROL_MODE_CURVE;

    private static string ControlModeTooltip(FanControlMode mode) =>
        L(mode == FanControlMode.Manual
            ? nameof(AppStrings.Flyout_ControlMode_Manual)
            : nameof(AppStrings.Flyout_ControlMode_Curve));

    private void ApplyControlModeGlyphVisual(TextBlock? glyph, FanControlMode mode)
    {
        if (glyph == null) return;
        GlyphApplicator.ApplyTo(glyph, ControlModeGlyph(mode));
        glyph.Opacity = mode == FanControlMode.Manual ? Layout.FullOpacity : Layout.RelinquishedControlOpacity;
    }

    private void ApplyFanRelinquishedControlVisual(
        Fan fan,
        TextBlock name,
        TextBlock value,
        FlyoutSlider slider)
    {
        double opacity = IsFanControlRelinquished(fan) ? Layout.RelinquishedControlOpacity : Layout.FullOpacity;
        name.Opacity = Layout.FullOpacity;
        value.Opacity = opacity;
        slider.Opacity = opacity;
    }

    private void ApplyGroupRelinquishedControlVisual(
        FanFlyoutCell cell,
        TextBlock name,
        TextBlock value,
        FlyoutSlider slider)
    {
        double opacity = IsGroupControlRelinquished(cell) ? Layout.RelinquishedControlOpacity : Layout.FullOpacity;
        name.Opacity = cell.HasGroupHeader ? Layout.GroupNameOpacity : Layout.FullOpacity;
        value.Opacity = opacity;
        slider.Opacity = opacity;
    }

    private static bool IsFanControlRelinquished(Fan fan) =>
        fan.CurrentControlMode != FanControlMode.Manual
        && (fan.AssignedCurve?.SelectedDataSource == null || fan.CurveFallback != FanCurveFallback.None);

    private static bool IsGroupControlRelinquished(FanFlyoutCell cell) =>
        cell.GroupCurrentControlMode != FanControlMode.Manual
        && (cell.GroupSettings?.AssignedCurve?.SelectedDataSource == null
            || (cell.Fans.Count > 0
                && cell.Fans.All(static fan => fan.CurveFallback != FanCurveFallback.None)));

    private SliderThumbGlyphOption ResolveFanSliderThumb(Fan fan) =>
        fan.CurrentControlMode == FanControlMode.Manual
            ? ResolveSliderThumbOption()
            : ResolveCurveSliderThumbOption();

    private SliderThumbGlyphOption ResolveGroupSliderThumb(FanFlyoutCell cell) =>
        cell.GroupCurrentControlMode == FanControlMode.Manual
            ? ResolveSliderThumbOption()
            : ResolveCurveSliderThumbOption();

    /// <summary>
    /// Configures the optional dimmed manual or curve value for a fan slider.
    /// </summary>
    private void ConfigureFanSliderMultipleValues(Fan fan, FlyoutSlider slider, SpeedSliderRange sliderRange)
    {
        ClearSliderMultipleValues(slider);
        if (!ShouldShowMultipleSliderValues(fan.CurrentControlMode)) return;

        double? curveSliderValue = ResolveFanCurveSliderValue(fan, sliderRange, requireCurveMode: false);
        if (!curveSliderValue.HasValue) return;

        if (fan.CurrentControlMode == FanControlMode.Manual)
        {
            slider.SecondaryValue = ClampSliderPosition(curveSliderValue.Value, sliderRange);
            slider.SecondaryThumb = ResolveCurveSliderThumbOption();
            slider.SecondaryOpacity = Layout.InactiveSliderValueOpacity;
            return;
        }

        if (IsFanControlRelinquished(fan)) return;

        slider.SecondaryValue = ClampSliderPosition(fan.FanDisplayedValue, sliderRange);
        slider.SecondaryThumb = ResolveSliderThumbOption();
        slider.SecondaryOpacity = Layout.InactiveSliderValueOpacity;
    }

    /// <summary>
    /// Configures the optional dimmed manual or curve value for a group slider.
    /// </summary>
    private void ConfigureGroupSliderMultipleValues(
        FanFlyoutCell cell,
        FlyoutSlider slider,
        SpeedSliderRange sliderRange)
    {
        ClearSliderMultipleValues(slider);
        if (!ShouldShowMultipleSliderValues(cell.GroupCurrentControlMode)) return;

        double? curveSliderValue = ResolveGroupCurveSliderValue(cell, sliderRange, requireCurveMode: false);
        if (!curveSliderValue.HasValue) return;

        if (cell.GroupCurrentControlMode == FanControlMode.Manual)
        {
            slider.SecondaryValue = ClampSliderPosition(curveSliderValue.Value, sliderRange);
            slider.SecondaryThumb = ResolveCurveSliderThumbOption();
            slider.SecondaryOpacity = Layout.InactiveSliderValueOpacity;
            return;
        }

        if (IsGroupControlRelinquished(cell)) return;

        slider.SecondaryValue = ClampSliderPosition(cell.GroupFanDisplayedValue, sliderRange);
        slider.SecondaryThumb = ResolveSliderThumbOption();
        slider.SecondaryOpacity = Layout.InactiveSliderValueOpacity;
    }

    /// <summary>
    /// Resolves whether the current setting allows dual slider values for the active control mode.
    /// </summary>
    private bool ShouldShowMultipleSliderValues(FanControlMode controlMode) =>
        _settings.ShowMultipleSliderValuesMode switch
        {
            MultipleSliderValuesDisplayMode.Enabled => true,
            MultipleSliderValuesDisplayMode.OnlyInManual => controlMode == FanControlMode.Manual,
            _ => false
        };

    /// <summary>
    /// Restores single-value rendering on a slider.
    /// </summary>
    private static void ClearSliderMultipleValues(FlyoutSlider slider)
    {
        slider.SecondaryValue = null;
        slider.SecondaryThumb = null;
        slider.SecondaryProgressColor = null;
    }

    /// <summary>
    /// Applies the displayed slider range without relying on the old default zero baseline.
    /// </summary>
    private static void ApplySliderRange(FlyoutSlider slider, SpeedSliderRange sliderRange)
    {
        slider.Minimum = sliderRange.Minimum;
        slider.Maximum = sliderRange.Maximum;
    }

    /// <summary>
    /// Resolves the current fan slider range in the fan's displayed unit.
    /// </summary>
    private static SpeedSliderRange ResolveFanSliderRange(Fan fan)
    {
        Curve? curve = fan.AssignedCurve;
        if (fan.CurrentControlMode != FanControlMode.Manual && curve != null && !IsFanControlRelinquished(fan))
            return ConvertCurveRangeToFanSliderRange(fan, curve);

        return CreateSpeedSliderRange(minimum: 0.0, fan.RPMMode ? fan.FanSliderMaximum : 100.0);
    }

    /// <summary>
    /// Resolves the current group slider range in the group's displayed unit.
    /// </summary>
    private static SpeedSliderRange ResolveGroupSliderRange(FanFlyoutCell cell)
    {
        Curve? curve = cell.GroupSettings?.AssignedCurve;
        if (cell.GroupCurrentControlMode != FanControlMode.Manual && curve != null && !IsGroupControlRelinquished(cell))
            return ConvertCurveRangeToGroupSliderRange(cell, curve);

        return CreateSpeedSliderRange(minimum: 0.0, cell.GroupSliderMaximum);
    }

    /// <summary>
    /// Converts the assigned curve Y-axis range into the fan slider's active unit.
    /// </summary>
    private static SpeedSliderRange ConvertCurveRangeToFanSliderRange(Fan fan, Curve curve)
    {
        double minimum = curve.ActiveYMinLine;
        double maximum = curve.RPMMode
            ? Math.Max(curve.MinRPM, curve.MaxRPM)
            : Math.Max(curve.MinDutyCycle, curve.MaxDutyCycle);
        if (fan.RPMMode == curve.RPMMode)
            return CreateSpeedSliderRange(minimum, maximum);

        double rpmReference = FanRPMReference(fan, curve);
        return fan.RPMMode
            ? CreateSpeedSliderRange(minimum / 100.0 * rpmReference, maximum / 100.0 * rpmReference)
            : CreateSpeedSliderRange(minimum / rpmReference * 100.0, maximum / rpmReference * 100.0);
    }

    /// <summary>
    /// Converts the assigned curve Y-axis range into the group slider's active unit.
    /// </summary>
    private static SpeedSliderRange ConvertCurveRangeToGroupSliderRange(FanFlyoutCell cell, Curve curve)
    {
        double minimum = curve.ActiveYMinLine;
        double maximum = curve.RPMMode
            ? Math.Max(curve.MinRPM, curve.MaxRPM)
            : Math.Max(curve.MinDutyCycle, curve.MaxDutyCycle);
        return CreateSpeedSliderRange(
            ConvertCurveTargetToGroupSliderValue(cell, curve, minimum),
            ConvertCurveTargetToGroupSliderValue(cell, curve, maximum));
    }

    /// <summary>
    /// Creates a non-negative slider range with a normalized maximum.
    /// </summary>
    private static SpeedSliderRange CreateSpeedSliderRange(double minimum, double maximum)
    {
        double sanitizedMinimum = SanitizeSliderBound(minimum);
        double sanitizedMaximum = Math.Max(sanitizedMinimum, SanitizeSliderBound(maximum));
        return new SpeedSliderRange(sanitizedMinimum, sanitizedMaximum);
    }

    /// <summary>
    /// Drops invalid slider bounds before they reach rendering or input math.
    /// </summary>
    private static double SanitizeSliderBound(double value) =>
        double.IsNaN(value) || double.IsInfinity(value) ? 0.0 : Math.Max(val1: 0.0, value);

    /// <summary>
    /// Clamps a continuous slider position into the active display range.
    /// </summary>
    private static double ClampSliderPosition(double value, SpeedSliderRange sliderRange) =>
        Math.Clamp(value, sliderRange.Minimum, sliderRange.Maximum);

    /// <summary>
    /// Rounds and clamps a slider value into the active display range.
    /// </summary>
    private static int ClampSliderValue(double value, SpeedSliderRange sliderRange) =>
        (int)Math.Round(ClampSliderPosition(value, sliderRange));

    /// <summary>
    /// Resolves the fan slider value in the active display range.
    /// </summary>
    private static int FanSliderValue(Fan fan, double? curveSliderValue, SpeedSliderRange sliderRange)
    {
        if (IsFanControlRelinquished(fan))
        {
            double duty = CurrentDutyCycleValue(fan);
            double value = fan.RPMMode
                ? duty / 100.0 * Math.Max(val1: 1, fan.FanSliderMaximum)
                : duty;
            return ClampSliderValue(value, sliderRange);
        }

        return ClampSliderValue(curveSliderValue ?? fan.FanDisplayedValue, sliderRange);
    }

    /// <summary>
    /// Formats the fan slider value in the active display range.
    /// </summary>
    private static string FanSliderValueText(Fan fan, double? curveSliderValue, SpeedSliderRange sliderRange) =>
        IsFanControlRelinquished(fan)
            ? $"{(int)Math.Round(CurrentDutyCycleValue(fan))}%"
            : $"{FanSliderValue(fan, curveSliderValue, sliderRange)}{fan.FanDisplayedValueSuffix}";

    /// <summary>
    /// Resolves the group slider value in the active display range.
    /// </summary>
    private static int GroupSliderValue(
        FanFlyoutCell cell,
        double? curveSliderValue,
        SpeedSliderRange sliderRange)
    {
        double value = IsGroupControlRelinquished(cell)
            ? GroupCurrentSpeedValue(cell)
            : curveSliderValue ?? cell.GroupFanDisplayedValue;
        return ClampSliderValue(value, sliderRange);
    }

    /// <summary>
    /// Formats the group slider value in the active display range.
    /// </summary>
    private static string GroupSliderValueText(
        FanFlyoutCell cell,
        double? curveSliderValue,
        SpeedSliderRange sliderRange) =>
        $"{GroupSliderValue(cell, curveSliderValue, sliderRange)}{cell.GroupFanDisplayedValueSuffix}";

    private static double CurrentDutyCycleValue(Fan fan) =>
        Math.Clamp(fan.CurrentDutyCycle, min: 0.0, max: 100.0);

    private static double GroupCurrentDutyCycleValue(FanFlyoutCell cell)
    {
        if (cell.Fans.Count == 0) return 0.0;
        double sum = 0.0;
        for (int i = 0; i < cell.Fans.Count; i++)
            sum += CurrentDutyCycleValue(cell.Fans[i]);
        return Math.Clamp(sum / cell.Fans.Count, min: 0.0, max: 100.0);
    }

    /// <summary>
    /// Resolves the live group speed in the group's active unit.
    /// </summary>
    private static double GroupCurrentSpeedValue(FanFlyoutCell cell)
    {
        if (!cell.GroupRPMMode) return GroupCurrentDutyCycleValue(cell);
        if (cell.Fans.Count == 0) return 0.0;
        double sum = 0.0;
        for (int i = 0; i < cell.Fans.Count; i++)
            sum += cell.Fans[i].CurrentRPM;
        return Math.Clamp(sum / cell.Fans.Count, min: 0.0, cell.GroupSliderMaximum);
    }

    /// <summary>
    /// Resolves the assigned curve target as a fan slider value.
    /// </summary>
    private static double? ResolveFanCurveSliderValue(Fan fan, SpeedSliderRange sliderRange) =>
        ResolveFanCurveSliderValue(fan, sliderRange, requireCurveMode: true);

    /// <summary>
    /// Resolves the assigned curve target as a fan slider value.
    /// </summary>
    private static double? ResolveFanCurveSliderValue(
        Fan fan,
        SpeedSliderRange sliderRange,
        bool requireCurveMode)
    {
        if (requireCurveMode && fan.CurrentControlMode == FanControlMode.Manual) return null;
        Curve? curve = fan.AssignedCurve;
        DataSource? source = curve?.SelectedDataSource;
        if (curve == null || source == null) return null;

        if (!FanCurveEvaluator.TryEvaluate(curve, source, out double target)) return null;
        double sliderValue = ConvertCurveTargetToFanSliderValue(fan, curve, target);
        return ClampSliderPosition(sliderValue, sliderRange);
    }

    /// <summary>
    /// Resolves the assigned curve target as a group slider value.
    /// </summary>
    private static double? ResolveGroupCurveSliderValue(FanFlyoutCell cell, SpeedSliderRange sliderRange) =>
        ResolveGroupCurveSliderValue(cell, sliderRange, requireCurveMode: true);

    /// <summary>
    /// Resolves the assigned curve target as a group slider value.
    /// </summary>
    private static double? ResolveGroupCurveSliderValue(
        FanFlyoutCell cell,
        SpeedSliderRange sliderRange,
        bool requireCurveMode)
    {
        if (requireCurveMode && cell.GroupCurrentControlMode == FanControlMode.Manual) return null;
        Curve? curve = cell.GroupSettings?.AssignedCurve;
        DataSource? source = curve?.SelectedDataSource;
        if (curve == null || source == null) return null;

        if (!FanCurveEvaluator.TryEvaluate(curve, source, out double target)) return null;
        target = ConvertCurveTargetToGroupSliderValue(cell, curve, target);

        return ClampSliderPosition(target, sliderRange);
    }

    /// <summary>
    /// Converts a curve target to the grouped slider's active unit.
    /// </summary>
    private static double ConvertCurveTargetToGroupSliderValue(FanFlyoutCell cell, Curve curve, double target)
    {
        if (cell.GroupRPMMode == curve.RPMMode || cell.Fans.Count == 0) return target;

        double sum = 0.0;
        for (int i = 0; i < cell.Fans.Count; i++)
        {
            double rpmReference = FanRPMReference(cell.Fans[i], curve);
            sum += cell.GroupRPMMode ? target / 100.0 * rpmReference : target / rpmReference * 100.0;
        }

        return sum / cell.Fans.Count;
    }

    private static double ConvertCurveTargetToFanSliderValue(Fan fan, Curve curve, double target)
    {
        if (fan.RPMMode == curve.RPMMode) return target;

        double rpmReference = FanRPMReference(fan, curve);
        return fan.RPMMode
            ? target / 100.0 * rpmReference
            : target / rpmReference * 100.0;
    }

    private static double FanRPMReference(Fan fan, Curve curve) =>
        Math.Max(val1: 1.0,
            fan.MaxRPM > 0
                ? fan.MaxRPM
                : fan.CurrentRPM > 0
                    ? Math.Max(val1: 100, fan.CurrentRPM)
                    : curve.MaxRPM > 0
                        ? curve.MaxRPM
                        : fan.FanSliderMaximum);

    private static TextBlock IconText(
        Glyph glyph,
        FlyoutControlPalette palette,
        double fontSize,
        FontWeight? fontWeight = null) =>
        TrayAppDotNETFlyoutUI.IconText(glyph, palette, fontSize, weight: fontWeight);

    private static Border IconButton(
        Glyph glyph,
        FlyoutControlPalette palette,
        Action<ControlActivation> click,
        double width,
        double height,
        double fontSize,
        bool enabled = true,
        Thickness? margin = null,
        string? tooltip = null,
        Action<ControlActivation>? rightClick = null,
        FontWeight? fontWeight = null) =>
        TrayAppDotNETFlyoutUI.IconButton(
            glyph,
            palette,
            click,
            width,
            height,
            fontSize,
            enabled,
            margin,
            tooltip,
            rightClick: rightClick,
            fontWeight: fontWeight);

    private TextBlock? AddHeaderButton(
        Grid grid,
        int column,
        ControlMapNodeID node,
        Glyph glyph,
        FlyoutControlPalette p,
        Action click,
        string tooltip,
        string? controlName = null,
        double? fontSize = null)
    {
        Border button = IconButton(glyph, p, _ => click(), Layout.HeaderIconButtonWidth,
            Layout.HeaderIconButtonHeight, fontSize ?? Layout.HeaderIconButtonFontSize, tooltip: tooltip).MapTo(node);
        ControlNames.Assign(button, controlName ?? tooltip);
        TextBlock? text = button.Child as TextBlock;
        Grid.SetColumn(button, column);
        grid.Children.Add(button);
        return text;
    }

    private void AddItemButton(Grid grid, int column, FlyoutControlPalette p)
    {
        Border button = IconButton(
            GlyphCatalog.ADD,
            p,
            ShowAddItemMenu,
            Layout.HeaderIconButtonWidth,
            Layout.HeaderIconButtonHeight,
            Layout.HeaderIconButtonFontSize,
            tooltip: L(nameof(AppStrings.Flyout_AddItem_Tooltip))).MapTo(ControlMap.Flyout.Header.Actions.AddItem);
        ControlNames.Assign(button, parentName: "AddItemButton");
        Grid.SetColumn(button, column);
        grid.Children.Add(button);
    }

    private void ShowAddItemMenu(ControlActivation activation)
    {
        Border? anchor = FindVisualAncestor<Border>(activation.Source);
        if (anchor == null) return;

        // The menu's vertical edge comes from the title bar border around the header's action grid
        Control edgeAnchor = anchor.GetVisualParent() is { } anchorParent
            ? FindVisualAncestor<Border>(anchorParent) ?? anchor
            : anchor;

        CloseAddItemMenu();
        bool isLight = AppTheme.ResolveIsLight(_settings, AppServices.Theme);
        AppTheme theme = AppServices.Theme ?? AppTheme.Default;
        List<ContextMenuEntry> entries =
        [
            new(Text: L(nameof(AppStrings.Flyout_AddGroupCard)), AddGroup)
            {
                LeadingGlyph = GlyphCatalog.GROUP, Node = ControlMap.AddItemMenu.AddGroupCard
            },
            new(Text: L(nameof(AppStrings.Flyout_AddProbeCard)), AddProbeCard)
            {
                LeadingGlyph = GlyphCatalog.PROBE, Node = ControlMap.AddItemMenu.AddProbeCard
            }
        ];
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
                InvokeBeforeClose = true
            });

        // ContextMenu is a shared template, so each menu instance carries its own surface id
        menu.MapTo(ControlMap.AddItemMenu.ID);
        _addItemMenu = menu;
        menu.Closed += OnAddItemMenuClosed;
        try
        {
            menu.ShowOver(anchor, edgeAnchor, this);
        }
        catch
        {
            CloseAddItemMenu();
            throw;
        }
    }

    private void OnAddItemMenuClosed(object? sender, EventArgs e)
    {
        if (sender is not ContextMenuWindow menu) return;

        menu.Closed -= OnAddItemMenuClosed;
        if (!ReferenceEquals(_addItemMenu, menu)) return;

        _addItemMenu = null;
        if (menu.ClosedFromSelection)
        {
            if (IsVisible)
                Activate();
            return;
        }

        if (menu.ClosedFromDeactivation)
        {
            NotifyChildWindowClosedFromDeactivation();
            return;
        }

        if (IsVisible)
            Activate();
    }

    private void CloseAddItemMenu()
    {
        ContextMenuWindow? menu = Interlocked.Exchange(ref _addItemMenu, value: null);
        if (menu == null) return;

        menu.Closed -= OnAddItemMenuClosed;
        try
        {
            menu.Close();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"FanFlyoutWindow failed add-item menu cleanup: {exception.Message}");
        }
    }

    private void AddProfileButton(
        Grid grid,
        int column,
        int profileNumber,
        ControlMapNodeID node,
        FlyoutControlPalette p)
    {
        TextBlock label = TrayAppDotNETFlyoutUI.Text(profileNumber.ToString(CultureInfo.InvariantCulture), p,
            Layout.ProfileLabelFontSize, FontWeight.SemiBold);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.VerticalAlignment = VerticalAlignment.Center;
        Border underline = new()
        {
            Background = TrayAppDotNETFlyoutUI.Brush(p.Foreground),
            Height = Layout.ProfileSelectionIndicatorHeight,
            Width = Layout.ProfileSelectionIndicatorWidth,
            CornerRadius = Layout.ProfileSelectionIndicatorCornerRadius,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = Layout.ProfileSelectionIndicatorMargin,
            IsVisible = _settings.SelectedFanProfileIndex == profileNumber - 1
        };
        Grid content = new() { IsHitTestVisible = false };
        content.Children.Add(label);
        content.Children.Add(underline);
        Border button = ControlNames.Assign(
            TrayAppDotNETFlyoutUI.IconButtonCore(
                content,
                p,
                _ => SelectFanProfile(profileNumber - 1),
                Layout.ProfileButtonWidth,
                Layout.ProfileButtonHeight,
                tooltip: _settings.FanProfiles[profileNumber - 1].DisplayName(profileNumber - 1)),
            $"ProfileButton{profileNumber}").MapTo(node);
        Grid.SetColumn(button, column);
        grid.Children.Add(button);
    }

    private FlyoutUndockButtonController BuildUndockButton(
        FlyoutControlPalette p,
        FanFlyoutVisualGeneration generation)
    {
        FlyoutUndockButtonController controller = generation.Resources.Own(
            new FlyoutUndockButtonController(new FlyoutUndockButtonOptions
            {
                Width = Layout.UndockButtonWidth,
                Height = Layout.UndockButtonHeight,
                FontSize = Layout.UndockButtonFontSize,
                FontWeight = FontWeight.Normal,
                CornerRadius = Rounded(Layout.UndockButtonCornerRadius),
                IsEnabled = _settings.AllowFlyoutUndock,
                IsVisible = _settings.AllowFlyoutUndock,
                Owner = this,
                Docking = Docking,
                Palette = p,
                CanStartInteraction = () =>
                {
                    if (WindowResources.IsDisposed || _isResettingPointerGestures || _isPublishingVisualGeneration)
                        return false;
                    if (!ReferenceEquals(_activeVisualGeneration, generation)) return false;
                    return !HasCapturedPointer;
                },
                DraggingChanged = SetUndockButtonDragging,
                InteractionCompleted = _ =>
                {
                    if (WindowResources.IsDisposed || !ReferenceEquals(_activeVisualGeneration, generation)) return;
                    FlushPendingFanRebuild();
                },
                DragThreshold = Layout.DragThreshold
            }));
        generation.UndockButtonController = controller;

        // The controller handles only the pointer; Enter, Space and accelerators run what its click runs
        controller.Button.MapActivation(_ =>
        {
            Docking.ToggleUndocked();
            FlushPendingFanRebuild();
        });
        return controller;
    }

    private async Task DeleteGroupAsync(FanFlyoutCell cell)
    {
        if (string.IsNullOrWhiteSpace(cell.GroupName)) return;
        bool ok = await ConfirmAsync(
            L(nameof(AppStrings.Flyout_DeleteGroup_Title)),
            string.Format(
                L(nameof(AppStrings.Flyout_DeleteGroup_MessageFormat)),
                cell.GroupName),
            L(nameof(AppStrings.Flyout_DeleteGroup_Confirm)),
            L(nameof(CommonStrings.SettingsWindow_ConfirmOverlay_Cancel)));
        if (!ok) return;

        _groupNames.RemoveAll(g => string.Equals(g, cell.GroupName, StringComparison.OrdinalIgnoreCase));
        _groupSettingsByName.Remove(cell.GroupName);
        FanGroup.Unregister(cell.GroupName);
        if (_lhmService != null)
        {
            foreach (Fan fan in _lhmService.Fans)
            {
                if (string.Equals(fan.Group, cell.GroupName, StringComparison.OrdinalIgnoreCase))
                    fan.Group = null;
            }
        }

        SaveGroupChanges();
        RebuildNow();
    }

    /// <summary>
    /// Confirms and removes a probe card from the flyout.
    /// </summary>
    private async Task DeleteProbeCardAsync(ProbeCard probeCard)
    {
        bool ok = await ConfirmAsync(
            L(nameof(AppStrings.Flyout_DeleteProbeCard_Title)),
            string.Format(
                CultureInfo.CurrentCulture,
                L(nameof(AppStrings.Flyout_DeleteProbeCard_MessageFormat)),
                probeCard.DisplayName),
            L(nameof(AppStrings.Flyout_DeleteGroup_Confirm)),
            L(nameof(CommonStrings.SettingsWindow_ConfirmOverlay_Cancel)));
        if (!ok) return;

        if (_probeSelectorWindows.TryGetValue(probeCard, out ProbeDataSelectorWindow? selector))
        {
            selector.Close();
            _probeSelectorWindows.Remove(probeCard);
        }

        _probeCards.Remove(probeCard);
        ProbeRowRefs?.Remove(probeCard);
        SaveProbeCardChanges();
        RebuildNow();
    }

    private Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText) =>
        ConfirmOverlay?.ShowAsync(title, message, confirmText, cancelText) ?? Task.FromResult(false);

    private void CancelConfirmOverlay() => ConfirmOverlay?.Cancel();

    private void ToggleNonFunctioningFans()
    {
        if (IsControlDown())
        {
            SortFansByLHMName();
            return;
        }

        _settings.ShowNonFunctioningFans = !_settings.ShowNonFunctioningFans;
        UpdateNonFunctioningFansButtonVisual();
        _settings.Save();
        _settings.RaiseChanged();
        OnPropertyChanged(nameof(NonFunctioningFansGlyph));
        RebuildNow();
    }

    private void UpdateNonFunctioningFansButtonVisual()
    {
        TextBlock? glyph = NonFunctioningFansButtonGlyph;
        if (glyph == null) return;
        GlyphApplicator.ApplyTo(glyph, NonFunctioningFansGlyph);
    }

    private void ToggleFanDragDebugVisuals()
    {
        if (!EnableFanDragDebugOverlay) return;

        _showFanDragDebugVisuals = !_showFanDragDebugVisuals;
        TextBlock? glyph = FanDragDebugVisualsButtonGlyph;
        if (glyph != null)
            GlyphApplicator.ApplyTo(glyph, FanDragDebugVisualsGlyph);

        if (!FanDragDebugVisualsEnabled)
            ClearDragDebugOverlay();
    }

    private void SortFansByLHMName()
    {
        if (_lhmService == null) return;
        List<Fan> sorted =
        [
            .. _lhmService.Fans
                .OrderBy(f => string.IsNullOrWhiteSpace(f.FansName) ? f.DataSourceKey : f.FansName,
                    StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.DataSourceKey, StringComparer.OrdinalIgnoreCase)
        ];
        _suppressFanRebuild = true;
        try
        {
            for (int i = 0; i < sorted.Count; i++)
                sorted[i].FlyoutDisplayOrder = i;
        }
        finally
        {
            _suppressFanRebuild = false;
        }

        _lhmService.PersistLiveState();
        RebuildNow();
    }

    private void AddGroup()
    {
        string groupName = CreateUniqueGroupName();
        OffsetTopLevelDisplayOrders(1);
        _groupNames.Insert(index: 0, groupName);
        GetOrCreateGroupSettings(groupName).DisplayOrder = 0;
        SaveGroupChanges();
        RebuildNow();
    }

    /// <summary>
    /// Adds a new probe card to the top of the flyout.
    /// </summary>
    private void AddProbeCard()
    {
        string name = CreateUniqueProbeCardName();
        OffsetTopLevelDisplayOrders(1);
        ProbeCard probeCard = new() { Name = name, DisplayOrder = 0 };
        probeCard.EnsureProfileVisibility(_settings.SelectedFanProfileIndex);
        _probeCards.Insert(index: 0, probeCard);
        SaveProbeCardChanges();
        RebuildNow();
        QueuePositionNearTray();
    }

    private void ToggleFanMode(Fan fan)
    {
        fan.CurrentControlMode = fan.CurrentControlMode == FanControlMode.Manual
            ? FanControlMode.Curve
            : FanControlMode.Manual;
        AppServices.LHMService?.PersistLiveState();
        RebuildNow();
    }

    private void ToggleGroupMode(FanFlyoutCell cell)
    {
        if (!cell.HasGroupHeader) return;
        cell.GroupCurrentControlMode = cell.GroupCurrentControlMode == FanControlMode.Manual
            ? FanControlMode.Curve
            : FanControlMode.Manual;
        foreach (Fan fan in cell.Fans)
            fan.CurrentControlMode = cell.GroupCurrentControlMode;
        if (cell.GroupCurrentControlMode == FanControlMode.Manual)
            ApplyGroupManualValueToFans(cell);
        SaveGroupChanges();
        RebuildNow();
    }

    private static void ApplyGroupManualValueToFans(FanFlyoutCell cell)
    {
        foreach (Fan fan in cell.Fans)
        {
            fan.RPMMode = cell.GroupRPMMode;
            int max = fan.RPMMode ? fan.FanSliderMaximum : 100;
            int value = Math.Clamp(cell.GroupFanDisplayedValue, min: 0, max);
            fan.FanDisplayedValue = value;
        }
    }

    private void SelectFanProfile(int targetIndex)
    {
        if (_lhmService == null) return;
        _lastRequestedProfile = targetIndex + 1;
        _suppressFanRebuild = true;
        try
        {
            if (!_settings.SelectFanProfile(targetIndex, _lhmService.Fans)) return;
            LoadGroupCatalog();
        }
        finally
        {
            _suppressFanRebuild = false;
        }

        _lhmService.PersistLiveState(false);
        _settings.Save();
        _settings.RaiseChanged();
        RebuildNow();
    }

    private bool IsFanVisibleInFlyout(Fan fan) =>
        _settings.ShowNonFunctioningFans || fan.CurrentState == FanState.Normal;

    private static List<Fan> OrderFansForFlyout(IEnumerable<Fan> fans) =>
    [
        .. fans
            .OrderBy(f => f.FlyoutDisplayOrder < 0 ? int.MaxValue : f.FlyoutDisplayOrder)
            .ThenBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase)
    ];

    private List<FanFlyoutCell> BuildCellsForVisualOrder(
        IEnumerable<Fan> orderedFans,
        Func<Fan, string?> groupSelector,
        UIResourceScope resources,
        FanGroupVisualBuildStage groupStage)
    {
        Dictionary<string, List<Fan>> groups = new(StringComparer.OrdinalIgnoreCase);
        List<(Fan Fan, int Sequence)> ungrouped = [];
        Dictionary<string, int> groupFirstSequence = new(StringComparer.OrdinalIgnoreCase);
        int sequence = 0;

        foreach (Fan fan in orderedFans)
        {
            string? group = NormalizeGroupName(groupSelector(fan));
            if (group == null)
            {
                ungrouped.Add((fan, sequence++));
                continue;
            }

            groupFirstSequence.TryAdd(group, sequence);

            if (!groups.TryGetValue(group, out List<Fan>? list))
            {
                list = [];
                groups[group] = list;
            }

            list.Add(fan);
            sequence++;
        }

        List<(FanFlyoutCell Cell, int Order, int Sequence, string Tie)> slots = [];
        for (int groupIndex = 0; groupIndex < _groupNames.Count; groupIndex++)
        {
            string groupName = _groupNames[groupIndex];
            groups.TryGetValue(groupName, out List<Fan>? fansInGroup);
            FanGroup group = ResolveGroupForVisualBuild(groupName, groupStage);
            int slotSequence = groupFirstSequence.GetValueOrDefault(groupName, groupIndex);
            FanFlyoutCell cell = resources.Own(new FanFlyoutCell(group, fansInGroup ?? []));
            slots.Add((cell, NormalizeDisplayOrder(group.DisplayOrder), slotSequence, groupName));
            if (fansInGroup != null) groups.Remove(groupName);
        }

        foreach (KeyValuePair<string, List<Fan>> kv in groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            FanGroup group = ResolveGroupForVisualBuild(kv.Key, groupStage);
            int slotSequence = groupFirstSequence.TryGetValue(kv.Key, out int firstSequence)
                ? firstSequence
                : sequence++;
            FanFlyoutCell cell = resources.Own(new FanFlyoutCell(group, kv.Value));
            slots.Add((cell, NormalizeDisplayOrder(group.DisplayOrder), slotSequence, kv.Key));
        }

        foreach ((Fan fan, int fanSequence) in ungrouped)
        {
            FanFlyoutCell cell = resources.Own(new FanFlyoutCell(groupSettings: null, [fan]));
            slots.Add((cell, NormalizeDisplayOrder(fan.FlyoutDisplayOrder), fanSequence, fan.DisplayName));
        }

        return
        [
            .. slots
                .OrderBy(s => s.Order)
                .ThenBy(s => s.Sequence)
                .ThenBy(s => s.Tie, StringComparer.OrdinalIgnoreCase)
                .Select(s => s.Cell)
        ];
    }

    private void OnCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control source || CellStack is not { } stack) return;
        if (IsInteractiveCardDragSource(e.Source as Visual, source)) return;
        if (!e.GetCurrentPoint(source).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (HasCapturedPointer) return;

        switch (source.Tag)
        {
            case Fan fan:
                _draggedFan = fan;
                break;
            case FanFlyoutCell { HasGroupHeader: true } group:
                _draggedGroupCell = group;
                break;
            case FanFlyoutCell { Fans: [Fan singleFan] }:
                _draggedFan = singleFan;
                break;
            case ProbeCard probe:
                _draggedProbeCard = probe;
                break;
            default:
                return;
        }

        _dragSourceControl = source;
        _dragStartY = e.GetPosition(this).Y;
        _dragWindowBasePosition = Position;

        // The source leaves layout during preview, so the stack owns capture for the entire gesture
        CapturePointerOrRollback(e.Pointer, stack, ref _capturedCardDragPointer, gestureName: "card drag", ClearDragState);
    }

    private void OnCardPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(_capturedCardDragPointer, e.Pointer) || _dragSourceControl == null) return;
        if (CellStack is not { } stack || DragOverlay is not { } overlay) return;

        // Resizing a docked flyout moves its origin under the pointer
        double pointerY = e.GetPosition(this).Y + DragWindowShiftY;
        if (_dragEngine == null)
        {
            if (Math.Abs(pointerY - _dragStartY) < Layout.DragThreshold) return;
            _dragEngine = CreateDragEngine(stack, _dragSourceControl);
            _dragWindowBaseHeight = Placement.CurrentPixelSize().Height;
            _dragPlaceholder = ControlNames.Assign(new Border { IsHitTestVisible = false }, parentName: "DragPlaceholder");
            _dragGhost = CreateDragGhost();
            overlay.Children.Add(_dragGhost);
            _dragSourceControl.IsVisible = false;
            RootCard?.Focus();
        }

        FanDragPlacement placement = _dragEngine.Resolve(pointerY);
        if (placement != _dragPlacement)
            ApplyDragPreview(placement, stack, overlay);

        double overlayY = this.TranslatePoint(new Point(0, pointerY - DragWindowShiftY), overlay)!.Value.Y;
        Canvas.SetTop(_dragGhost!, overlayY - _dragEngine.GrabRatio * _dragGhost!.Height);
        if (_dragDebugPointer != null)
            Canvas.SetTop(_dragDebugPointer, overlayY - _dragDebugPointer.Height / 2);
        e.Handled = true;
    }

    private double DragWindowShiftY => (Position.Y - _dragWindowBasePosition.Y) / RenderScaling;

    private void OnCardPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(_capturedCardDragPointer, e.Pointer)) return;
        CompleteDrag();
        e.Handled = true;
    }

    private void OnCardPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ReferenceEquals(_capturedCardDragPointer, e.Pointer)
            || _isCompletingDrag || _isResettingPointerGestures || _isPublishingVisualGeneration) return;
        ClearDragState();
        FlushPendingFanRebuild();
    }

    private static bool IsInteractiveCardDragSource(Visual? source, Visual dragRoot)
    {
        for (Visual? current = source;
             current != null && !ReferenceEquals(current, dragRoot);
             current = current.GetVisualParent())
        {
            if (current is FlyoutSlider or TextBox or Button or Slider or Thumb or RepeatButton or ComboBox)
                return true;
            if (current is Control { Cursor: not null })
                return true;
        }

        return false;
    }

    /// <summary>Measures the original card and row positions once, before hiding the source.</summary>
    private FanDragEngine CreateDragEngine(StackPanel stack, Control source)
    {
        List<FanDragSlot> slots = new(stack.Children.Count);
        int sourceIndex = -1;
        foreach (Control card in stack.Children)
        {
            if (card.Tag is not (FanFlyoutCell or ProbeCard)) continue;
            if (ReferenceEquals(card, source)) sourceIndex = slots.Count;
            double top = card.TranslatePoint(default, this)!.Value.Y;
            double height = card.Bounds.Height;
            if (_draggedFan == null || card.Tag is not FanFlyoutCell { HasGroupHeader: true } group)
            {
                slots.Add(new FanDragSlot(top, height));
                continue;
            }

            StackPanel content = (StackPanel)((Border)card).Child!;
            List<FanDragRow> rows = new(content.Children.Count - 1);
            foreach (Control child in content.Children)
            {
                if (child.Tag is not Fan) continue;
                if (ReferenceEquals(child, source)) sourceIndex = slots.Count;
                rows.Add(new FanDragRow(child.TranslatePoint(default, this)!.Value.Y, child.Bounds.Height));
            }

            TextBlock curve = GroupHeaderRefs![group].ActiveCurve;
            double curveBottom = curve.TranslatePoint(new Point(0, curve.Bounds.Height), this)!.Value.Y;
            double slack = Math.Max(2, Layout.DropMarkerHeight * 2);
            double insertionTop = Math.Clamp(curveBottom + slack, top + Layout.DropMarkerHeight * 3, top + height * 0.55);
            slots.Add(new FanDragSlot(top, height, group, insertionTop) { Rows = rows });
        }

        return new FanDragEngine(slots, sourceIndex, _draggedFan, _dragStartY, Layout.FanButtonHeight);
    }

    private Border CreateDragGhost() =>
        ControlNames.Assign(
            new Border
            {
                BoxShadow = new BoxShadows(new BoxShadow
                {
                    OffsetY = Layout.DragGhostShadowOffsetY,
                    Blur = Layout.DragGhostShadowBlur,
                    Color = (AppServices.Theme ?? AppTheme.Default).FlyoutShadow.For(
                        AppTheme.ResolveIsLight(_settings, AppServices.Theme))
                }),
                IsHitTestVisible = false
            },
            parentName: "DragGhost");

    private Control ReplaceDragGhostContent(bool grouped)
    {
        UIResourceScope replacementResources = new($"{nameof(FanFlyoutWindow)}.DragGhost");
        Control replacementContent;
        try
        {
            replacementContent = CreateDragGhostContent(grouped, replacementResources);
            ControlNames.AssignLogicalSubtree(replacementContent, parentName: "DragGhost");
        }
        catch
        {
            replacementResources.Dispose();
            throw;
        }

        UIResourceScope? previousResources = _dragGhostResources;
        _dragGhostResources = replacementResources;
        previousResources?.Dispose();
        return replacementContent;
    }

    private Control CreateDragGhostContent(bool grouped, UIResourceScope resources)
    {
        AppTheme theme = AppServices.Theme ?? AppTheme.Default;
        bool isLight = AppTheme.ResolveIsLight(_settings, AppServices.Theme);
        FlyoutControlPalette palette = CreateFlyoutPalette(theme, Palette(), isLight);

        if (_draggedFan != null && !grouped)
        {
            StackPanel content = new() { Spacing = 0 };
            content.Children.Add(BuildFanRow(
                _draggedFan,
                palette,
                resources,
                generation: null,
                grouped: false,
                interactive: false));
            return BuildFanCardSurface(content, hasGroupHeader: false, theme, isLight);
        }

        if (_draggedFan != null)
        {
            return BuildFanRow(
                _draggedFan,
                palette,
                resources,
                generation: null,
                grouped: true,
                interactive: false);
        }

        if (_draggedProbeCard != null)
        {
            return BuildProbeCard(
                _draggedProbeCard,
                palette,
                theme,
                isLight,
                generation: null,
                resources,
                interactive: false);
        }

        return BuildCell(_draggedGroupCell!, palette, theme, isLight, generation: null, resources, interactive: false);
    }

    /// <summary>The invisible source contributes no space. One measured placeholder owns the destination gap.</summary>
    private void ApplyDragPreview(FanDragPlacement placement, StackPanel stack, Canvas overlay)
    {
        FanDragEngine engine = _dragEngine!;
        Border placeholder = _dragPlaceholder!;
        Border ghost = _dragGhost!;
        if (placeholder.Parent is StackPanel previousHost)
            previousHost.Children.Remove(placeholder);

        StackPanel host = stack;
        int insertion = placement.Index;
        bool grouped = placement.Group != null;
        if (placement.Group is { } group)
        {
            Border card = stack.Children.OfType<Border>().First(child => ReferenceEquals(child.Tag, group));
            host = (StackPanel)card.Child!;
            insertion = group.IsGroupCollapsed ? 1 : insertion + 1;
        }
        else if (_activeVisualGeneration!.HasUpdateCard)
        {
            insertion++;
        }

        // The hidden source is still a child, but the placement index excludes it
        int sourceIndex = host.Children.IndexOf(_dragSourceControl!);
        if (sourceIndex >= 0 && sourceIndex < insertion) insertion++;

        double previousHeight = _dragPlacement == null ? engine.SourceHeight : placeholder.Height;
        if (_dragPlacement == null || (_dragPlacement.Value.Group != null) != grouped)
        {
            Control content = ReplaceDragGhostContent(grouped);
            placeholder.Margin = content.Margin;
            content.Margin = default;
            ghost.Child = content;
            ghost.CornerRadius = grouped ? Rounded(Layout.CardCornerRadius) : Layout.ZeroCornerRadius;
            ghost.Background = grouped
                ? TrayAppDotNETFlyoutUI.Brush((AppServices.Theme ?? AppTheme.Default).ResolveGroupCardBackground(
                    _settings, AppTheme.ResolveIsLight(_settings, AppServices.Theme)))
                : Brushes.Transparent;

            double height = engine.SourceHeight;
            if ((engine.Source.Group != null) != grouped)
            {
                double width = host.Bounds.Width - placeholder.Margin.Left - placeholder.Margin.Right;
                content.Measure(new Size(width, double.PositiveInfinity));
                height = content.DesiredSize.Height;
            }

            ghost.Height = placeholder.Height = height;
        }

        _dragPlacement = placement;
        host.Children.Insert(insertion, placeholder);
        bool resized = previousHeight != placeholder.Height;
        if (resized) RestoreAutomaticHeightSizing();
        UpdateLayout();
        if (resized) PositionDragPreviewWindow();

        ghost.Width = placeholder.Bounds.Width;
        Canvas.SetLeft(ghost, placeholder.TranslatePoint(default, overlay)!.Value.X);
        if (FanDragDebugVisualsEnabled) UpdateDragDebugOverlay(engine, overlay, ghost);
    }

    /// <summary>Keep the original anchor rather than resolving a new tray position during capture.</summary>
    private void PositionDragPreviewWindow()
    {
        int top = _dragWindowBasePosition.Y;
        int height = Placement.CurrentPixelSize().Height;
        if (height != _dragWindowBaseHeight && (!IsUndocked || _settings.ClampUndockedFlyoutToScreen))
        {
            PixelRect workArea = Placement.ResolveWorkArea();
            int bottom = workArea.Bottom - Placement.EdgePaddingPixels;
            if (!IsUndocked && top + _dragWindowBaseHeight == bottom)
                top = bottom - height;
            else if (height > _dragWindowBaseHeight)
                top = Math.Min(top, bottom - height);
        }

        PixelPoint target = new(_dragWindowBasePosition.X, top);
        if (Position == target) return;
        Position = target;
        PositionFanPropertiesWindows();
    }

    private void UpdateDragDebugOverlay(FanDragEngine engine, Canvas overlay, Border ghost)
    {
        ClearDragDebugOverlay();
        double origin = this.TranslatePoint(new Point(0, -DragWindowShiftY), overlay)!.Value.Y;
        foreach (FanDragBoundary boundary in engine.Boundaries)
            AddDragDebugLine(0, origin + boundary.Y, overlay.Bounds.Width, Brushes.Red,
                Layout.DragDebugMarkerHeight, Layout.DragDebugMarkerOpacity);

        _dragDebugPointer = AddDragDebugLine(Canvas.GetLeft(ghost), 0, ghost.Width, Brushes.Yellow,
            Layout.DragDebugPointerHeight, Layout.DragDebugPointerOpacity);
    }

    private Border AddDragDebugLine(double left, double top, double width, IBrush brush, double height, double opacity)
    {
        Border line = ControlNames.Assign(
            new Border
            {
                Width = width,
                Height = height,
                Background = brush,
                Opacity = opacity,
                IsHitTestVisible = false
            },
            parentName: "DragDebugLine");
        Canvas.SetLeft(line, left);
        Canvas.SetTop(line, top - height / 2.0);
        DragOverlay!.Children.Add(line);
        _dragDebugVisuals.Add(line);
        return line;
    }

    private void ClearDragDebugOverlay()
    {
        Canvas? dragOverlay = DragOverlay;
        if (dragOverlay != null)
        {
            foreach (Control visual in _dragDebugVisuals)
                dragOverlay.Children.Remove(visual);
        }

        _dragDebugVisuals.Clear();
        _dragDebugPointer = null;
    }

    private void CompleteDrag()
    {
        if (_dragPlacement is not { } placement || placement == _dragEngine!.Source)
        {
            ClearDragState();
            FlushPendingFanRebuild();
            return;
        }

        _isCompletingDrag = true;
        try
        {
            if (_draggedFan != null) ApplyFanDrop(_draggedFan, placement);
            else if (_draggedGroupCell != null) ApplyGroupDrop(_draggedGroupCell, placement.Index);
            else if (_draggedProbeCard != null) ApplyProbeDrop(_draggedProbeCard, placement.Index);
        }
        finally
        {
            ClearDragState();
            _isCompletingDrag = false;
        }

        RebuildNow();
    }

    private void ClearDragState()
    {
        IPointer? capturedPointer = _capturedCardDragPointer;
        _capturedCardDragPointer = null;
        UIResourceScope? ghostResources = _dragGhostResources;
        _dragGhostResources = null;
        try
        {
            if (_dragGhost == null) return;

            ClearDragDebugOverlay();
            DragOverlay?.Children.Remove(_dragGhost);
            if (_dragPlaceholder?.Parent is StackPanel host)
                host.Children.Remove(_dragPlaceholder);
            _dragSourceControl?.IsVisible = true;
            if (_dragPlaceholder?.Height != _dragEngine!.SourceHeight)
            {
                RestoreAutomaticHeightSizing();
                // A committed drop rebuilds at the preview size. Only cancellation needs the original frame.
                if (!_isCompletingDrag)
                {
                    UpdateLayout();
                    Position = _dragWindowBasePosition;
                    PositionFanPropertiesWindows();
                }
            }
        }
        catch (Exception exception)
        {
            TADNLog.Log($"FanFlyoutWindow drag visual cleanup failed: {exception.Message}");
        }
        finally
        {
            _dragGhost = null;
            _dragPlaceholder = null;
            _dragEngine = null;
            _dragPlacement = null;
            _dragSourceControl = null;
            _draggedFan = null;
            _draggedGroupCell = null;
            _draggedProbeCard = null;
            ReleasePointerCapture(capturedPointer, gestureName: "card drag");
            ghostResources?.Dispose();
        }
    }

    /// <summary>Releases every stored capture before a tree is hidden, replaced, or closed.</summary>
    private void ResetPointerGestureState()
    {
        if (_isResettingPointerGestures) return;

        IPointer? sliderPointer = _capturedSliderPointer;
        _capturedSliderPointer = null;
        _isCompletingDrag = false;
        _activeSliderDrags = 0;

        _isResettingPointerGestures = true;
        try
        {
            UndockButtonController?.CancelInteraction();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"FanFlyoutWindow pointer gesture reset failed: {exception.Message}");
        }
        finally
        {
            ClearDragState();
            ReleasePointerCapture(sliderPointer, gestureName: "slider drag");
            _isResettingPointerGestures = false;
        }
    }

    private void CapturePointerOrRollback(
        IPointer pointer,
        Control target,
        ref IPointer? capturedPointer,
        string gestureName,
        Action rollbackGesture)
    {
        if (HasCapturedPointer)
            throw new InvalidOperationException("The fan flyout already owns a pointer capture.");

        capturedPointer = pointer;
        try
        {
            pointer.Capture(target);
        }
        catch
        {
            if (ReferenceEquals(capturedPointer, pointer))
                capturedPointer = null;
            bool wasResetting = _isResettingPointerGestures;
            _isResettingPointerGestures = true;
            _isCompletingDrag = false;
            try
            {
                try
                {
                    rollbackGesture();
                }
                catch (Exception rollbackException)
                {
                    TADNLog.Log(
                        $"FanFlyoutWindow {gestureName} rollback reset failed: {rollbackException.Message}");
                }

                ReleasePointerCapture(pointer, $"{gestureName} capture rollback");
            }
            finally
            {
                _isResettingPointerGestures = wasResetting;
            }

            throw;
        }
    }

    private static void ReleasePointerCapture(IPointer? pointer, string gestureName)
    {
        if (pointer == null) return;

        try
        {
            pointer.Capture(null);
        }
        catch (Exception exception)
        {
            TADNLog.Log($"FanFlyoutWindow {gestureName} pointer release failed: {exception.Message}");
        }
    }

    private void ApplyFanDrop(Fan fan, FanDragPlacement placement)
    {
        if (placement.Group is { } groupCell)
            ApplyFanDropIntoGroup(fan, groupCell, placement.Index);
        else
            ApplyFanDropTopLevel(fan, placement.Index);
    }

    private void ApplyFanDropIntoGroup(Fan fan, FanFlyoutCell groupCell, int groupFanIndex)
    {
        if (groupCell.GroupName == null) return;

        bool sameGroup = ReferenceEquals(_dragEngine!.Source.Group, groupCell);
        fan.Group = groupCell.GroupName;
        if (!sameGroup && groupCell.GroupSettings != null)
        {
            fan.RPMMode = groupCell.GroupRPMMode;
            fan.CurrentControlMode = groupCell.GroupSettings.CurrentControlMode;
            if (fan.CurrentControlMode == FanControlMode.Manual)
            {
                fan.FanDisplayedValue =
                    Math.Clamp(groupCell.GroupSettings.FanDisplayedValue, min: 0, fan.FanSliderMaximum);
            }
        }

        List<FlyoutTopLevelItem> ordered = MoveFanIntoGroupTopLevelItem(
            BuildTopLevelOrder(),
            fan,
            groupCell,
            groupFanIndex);
        ApplyTopLevelDisplayOrder(ordered);
        ApplyGroupedFanDisplayOrders(ordered);
        SaveGroupChanges();
        SaveProbeCardChanges();
    }

    private void ApplyFanDropTopLevel(Fan fan, int targetIndex)
    {
        fan.Group = null;
        List<FlyoutTopLevelItem> ordered = MoveFanTopLevelItem(BuildTopLevelOrder(), fan, targetIndex);
        ApplyTopLevelDisplayOrder(ordered);
        ApplyGroupedFanDisplayOrders(ordered);
        SaveGroupChanges();
        SaveProbeCardChanges();
    }

    /// <summary>Moves a fan within the combined fan, group, and probe-card order.</summary>
    internal static List<FlyoutTopLevelItem> MoveFanTopLevelItem(
        IEnumerable<FlyoutTopLevelItem> currentOrder,
        Fan fan,
        int targetIndex)
    {
        List<FlyoutTopLevelItem> ordered = RemoveFanFromTopLevelItems(currentOrder, fan);
        ordered.Insert(
            Math.Clamp(targetIndex, min: 0, ordered.Count),
            FlyoutTopLevelItem.ArrangedFanCell(new FanDragCellArrangement(GroupSettings: null, [fan])));
        return ordered;
    }

    /// <summary>Moves a fan into a group without disturbing interleaved probe cards.</summary>
    internal static List<FlyoutTopLevelItem> MoveFanIntoGroupTopLevelItem(
        IEnumerable<FlyoutTopLevelItem> currentOrder,
        Fan fan,
        FanFlyoutCell targetGroup,
        int targetFanIndex)
    {
        List<FlyoutTopLevelItem> ordered = RemoveFanFromTopLevelItems(currentOrder, fan);
        for (int i = 0; i < ordered.Count; i++)
        {
            FanDragCellArrangement? arrangement = ordered[i].CellArrangement;
            if (arrangement == null || !RepresentsGroup(arrangement, targetGroup)) continue;

            List<Fan> fans = [.. arrangement.Fans];
            fans.Insert(Math.Clamp(targetFanIndex, min: 0, fans.Count), fan);
            ordered[i] = FlyoutTopLevelItem.ArrangedFanCell(
                new FanDragCellArrangement(arrangement.GroupSettings, fans));
            break;
        }

        return ordered;
    }

    private static List<FlyoutTopLevelItem> RemoveFanFromTopLevelItems(
        IEnumerable<FlyoutTopLevelItem> currentOrder,
        Fan fan)
    {
        List<FlyoutTopLevelItem> ordered = [];
        foreach (FlyoutTopLevelItem item in currentOrder)
        {
            FanDragCellArrangement? arrangement = item.CellArrangement;
            if (arrangement == null
                || !arrangement.Fans.Any(candidate => ReferenceEquals(candidate, fan)))
            {
                ordered.Add(item);
                continue;
            }

            if (!arrangement.HasGroupHeader) continue;

            List<Fan> remaining =
            [
                .. arrangement.Fans.Where(candidate => !ReferenceEquals(candidate, fan))
            ];
            ordered.Add(FlyoutTopLevelItem.ArrangedFanCell(
                new FanDragCellArrangement(arrangement.GroupSettings, remaining)));
        }

        return ordered;
    }

    private static bool RepresentsGroup(
        FanDragCellArrangement arrangement,
        FanFlyoutCell targetGroup)
    {
        if (arrangement.GroupSettings == null || targetGroup.GroupSettings == null) return false;
        return ReferenceEquals(arrangement.GroupSettings, targetGroup.GroupSettings)
               || string.Equals(arrangement.GroupName, targetGroup.GroupName, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyGroupDrop(FanFlyoutCell cell, int targetIndex)
    {
        List<FlyoutTopLevelItem> ordered = MoveGroupTopLevelItem(BuildTopLevelOrder(), cell, targetIndex);
        ApplyTopLevelDisplayOrder(ordered);
        SaveGroupChanges();
        SaveProbeCardChanges();
    }

    /// <summary>Moves a group within the combined fan, group, and probe-card order.</summary>
    internal static List<FlyoutTopLevelItem> MoveGroupTopLevelItem(
        IEnumerable<FlyoutTopLevelItem> currentOrder,
        FanFlyoutCell groupCell,
        int targetIndex)
    {
        List<FlyoutTopLevelItem> ordered =
        [
            .. currentOrder.Where(item =>
                !ReferenceEquals(item.CellArrangement?.GroupSettings, groupCell.GroupSettings))
        ];
        ordered.Insert(Math.Clamp(targetIndex, min: 0, ordered.Count), FlyoutTopLevelItem.FanCell(groupCell));
        return ordered;
    }

    /// <summary>
    /// Applies a top-level drop for a probe card.
    /// </summary>
    private void ApplyProbeDrop(ProbeCard probeCard, int targetIndex)
    {
        List<FlyoutTopLevelItem> ordered =
        [
            .. BuildTopLevelOrder()
                .Where(item => !ReferenceEquals(item.ProbeCard, probeCard))
        ];
        ordered.Insert(Math.Clamp(targetIndex, min: 0, ordered.Count), FlyoutTopLevelItem.Probe(probeCard));
        ApplyTopLevelDisplayOrder(ordered);
        SaveGroupChanges();
        SaveProbeCardChanges();
    }

    /// <summary>
    /// Applies display order across fan/group/probe top-level cards.
    /// </summary>
    private void ApplyTopLevelDisplayOrder(IEnumerable<FlyoutTopLevelItem> orderedItems)
    {
        _suppressFanRebuild = true;
        try
        {
            _groupNames.Clear();
            int index = 0;
            foreach (FlyoutTopLevelItem item in orderedItems)
            {
                if (item.ProbeCard != null)
                {
                    item.ProbeCard.DisplayOrder = index++;
                    continue;
                }

                FanDragCellArrangement? arrangement = item.CellArrangement;
                if (arrangement == null) continue;
                if (arrangement.HasGroupHeader)
                {
                    if (arrangement.GroupName == null) continue;
                    FanGroup group = GetOrCreateGroupSettings(arrangement.GroupName);
                    group.DisplayOrder = index++;
                    if (!_groupNames.Any(g =>
                            string.Equals(g, arrangement.GroupName, StringComparison.OrdinalIgnoreCase)))
                        _groupNames.Add(arrangement.GroupName);
                    continue;
                }

                if (arrangement.Fans.Count == 1)
                    arrangement.Fans[0].FlyoutDisplayOrder = index++;
            }
        }
        finally
        {
            _suppressFanRebuild = false;
        }
    }

    /// <summary>
    /// Builds current top-level visual order without creating controls.
    /// </summary>
    private List<FlyoutTopLevelItem> BuildTopLevelOrder()
    {
        List<(FlyoutTopLevelItem Item, int Order, int Sequence, string Tie)> slots = [];
        int sequence = 0;
        foreach (FanFlyoutCell cell in Cells)
        {
            slots.Add((FlyoutTopLevelItem.FanCell(cell), NormalizeDisplayOrder(ResolveCellDisplayOrder(cell)),
                sequence++, ResolveCellTie(cell)));
        }

        foreach (ProbeCard probeCard in _probeCards)
        {
            if (!probeCard.IsVisibleOnProfile(_settings.SelectedFanProfileIndex)) continue;
            slots.Add((FlyoutTopLevelItem.Probe(probeCard), NormalizeDisplayOrder(probeCard.DisplayOrder),
                sequence++, probeCard.DisplayName));
        }

        return
        [
            .. slots
                .OrderBy(static slot => slot.Order)
                .ThenBy(static slot => slot.Sequence)
                .ThenBy(static slot => slot.Tie, StringComparer.OrdinalIgnoreCase)
                .Select(static slot => slot.Item)
        ];
    }

    private static void ApplyGroupedFanDisplayOrders(IEnumerable<FlyoutTopLevelItem> orderedItems)
    {
        foreach (FlyoutTopLevelItem item in orderedItems)
        {
            FanDragCellArrangement? arrangement = item.CellArrangement;
            if (arrangement?.HasGroupHeader != true) continue;
            for (int i = 0; i < arrangement.Fans.Count; i++)
                arrangement.Fans[i].FlyoutDisplayOrder = i;
        }
    }

    private void FanNameTextPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not TextBlock { Tag: Fan fan } text) return;
        if (BeginInlineEdit(text, fan, fan.DisplayName)) e.Handled = true;
    }

    private void GroupNameTextPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not TextBlock { Tag: FanFlyoutCell cell } text) return;
        if (BeginInlineEdit(text, cell, cell.GroupName)) e.Handled = true;
    }

    /// <summary>
    /// Starts inline editing for a probe-card title.
    /// </summary>
    private void ProbeNameTextPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not TextBlock { Tag: ProbeCard probeCard } text) return;
        if (BeginInlineEdit(text, probeCard, probeCard.DisplayName)) e.Handled = true;
    }

    private void FanValueTextPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not Control { Tag: Fan fan } display) return;
        if (BeginFanValueEdit(display, fan)) e.Handled = true;
    }

    /// <summary>Starts typing a manual speed into the edit box beside a fan's speed display.</summary>
    private static bool BeginFanValueEdit(Control display, Fan fan)
    {
        SpeedSliderRange sliderRange = ResolveFanSliderRange(fan);
        return BeginInlineEdit(
            display,
            fan,
            FanSliderValueText(fan, ResolveFanCurveSliderValue(fan, sliderRange), sliderRange));
    }

    /// <summary>
    /// Swaps a name or speed display for the inline edit box that shares its grid and focuses the box. A double-click
    /// and Enter or Space on the focused display both start editing here.
    /// </summary>
    private static bool BeginInlineEdit(Control display, object editedItem, string? text)
    {
        Grid? grid = FindVisualAncestor<Grid>(display);
        TextBox? box = grid?.Children.OfType<TextBox>().FirstOrDefault();
        if (box == null) return false;

        box.Tag = editedItem;
        box.Text = text;
        display.IsVisible = false;
        box.IsVisible = true;
        box.Focus();
        box.SelectAll();
        return true;
    }

    // Commits rebuild the cards, and a commit that saves settings queues one more rebuild, so an edit committed from
    // the keyboard returns focus once the queued rebuilds have run, to the display that replaced the edited one
    private void FocusRebuiltDisplay(Func<Control, bool> isDisplay)
    {
        CancellationToken cancellationToken = WindowResources.CancellationToken;
        Dispatcher.UIThread.Post(() =>
        {
            if (cancellationToken.IsCancellationRequested || !IsVisible) return;

            foreach (Visual visual in this.GetVisualDescendants())
            {
                if (visual is not Control { Focusable: true, IsEffectivelyVisible: true } control) continue;
                if (!isDisplay(control)) continue;

                control.Focus(NavigationMethod.Directional);
                return;
            }
        }, DispatcherPriority.ContextIdle);
    }

    private void FanNameEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (e.Key == Key.Escape)
        {
            CancelInlineEdit(box);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            CommitFanNameEdit(box);
            e.Handled = true;
        }
    }

    private void GroupNameEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (e.Key == Key.Escape)
        {
            CancelInlineEdit(box);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            CommitGroupNameEdit(box);
            e.Handled = true;
        }
    }

    /// <summary>
    /// Commits or cancels inline editing for a probe-card title.
    /// </summary>
    private void ProbeNameEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (e.Key == Key.Escape)
        {
            CancelInlineEdit(box);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            CommitProbeNameEdit(box);
            e.Handled = true;
        }
    }

    private void FanValueEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (e.Key == Key.Escape)
        {
            CancelInlineEdit(box);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            CommitFanValueEdit(box);
            e.Handled = true;
        }
    }

    private void FanNameEditLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box) CommitFanNameEdit(box);
    }

    private void GroupNameEditLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box) CommitGroupNameEdit(box);
    }

    /// <summary>
    /// Commits a probe-card title edit when focus leaves the editor.
    /// </summary>
    private void ProbeNameEditLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box) CommitProbeNameEdit(box);
    }

    private void FanValueEditLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box) CommitFanValueEdit(box);
    }

    private void CommitFanNameEdit(TextBox box)
    {
        bool returnsFocus = box.IsKeyboardFocusWithin;
        Fan? editedFan = box.Tag as Fan;
        if (editedFan != null)
        {
            string trimmed = (box.Text ?? string.Empty).Trim();
            editedFan.UserDefinedName =
                string.Equals(trimmed, editedFan.FansName, StringComparison.Ordinal) ? string.Empty : trimmed;
            AppServices.LHMService?.PersistLiveState();
        }

        CancelInlineEdit(box);
        RebuildNow();
        if (returnsFocus && editedFan != null)
            FocusRebuiltDisplay(control => control is TextBlock { Tag: Fan fan } && ReferenceEquals(fan, editedFan));
    }

    private void CommitGroupNameEdit(TextBox box)
    {
        bool returnsFocus = box.IsKeyboardFocusWithin;
        string? renamedGroup = null;
        if (box.Tag is FanFlyoutCell cell && !string.IsNullOrWhiteSpace(cell.GroupName))
        {
            string trimmed = (box.Text ?? string.Empty).Trim();
            if (trimmed.Length > 0 && !string.Equals(trimmed, cell.GroupName, StringComparison.Ordinal))
            {
                renamedGroup = CreateUniqueGroupName(trimmed, cell.GroupName);
                RenameGroup(cell.GroupName, renamedGroup);
            }
        }

        CancelInlineEdit(box);
        if (returnsFocus && renamedGroup != null)
        {
            FocusRebuiltDisplay(control => control is TextBlock { Tag: FanFlyoutCell { GroupName: { } groupName } }
                                           && string.Equals(groupName, renamedGroup, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Persists a probe-card title edit.
    /// </summary>
    private void CommitProbeNameEdit(TextBox box)
    {
        bool returnsFocus = box.IsKeyboardFocusWithin;
        ProbeCard? editedProbeCard = box.Tag as ProbeCard;
        if (editedProbeCard != null)
        {
            string trimmed = (box.Text ?? string.Empty).Trim();
            if (trimmed.Length > 0 && !string.Equals(trimmed, editedProbeCard.Name, StringComparison.Ordinal))
                editedProbeCard.Name = CreateUniqueProbeCardName(trimmed, editedProbeCard.Name);
            SaveProbeCardChanges();
        }

        CancelInlineEdit(box);
        RebuildNow();
        if (returnsFocus && editedProbeCard != null)
        {
            FocusRebuiltDisplay(control => control is TextBlock { Tag: ProbeCard probeCard }
                                           && ReferenceEquals(probeCard, editedProbeCard));
        }
    }

    private void CommitFanValueEdit(TextBox box)
    {
        bool returnsFocus = box.IsKeyboardFocusWithin;
        Fan? editedFan = box.Tag as Fan;
        if (editedFan != null)
        {
            bool wasRelinquished = IsFanControlRelinquished(editedFan);
            SpeedSliderRange sliderRange = ResolveFanSliderRange(editedFan);
            if (TryParseFanDisplayedValue(box.Text, editedFan, sliderRange, wasRelinquished, out int value))
            {
                editedFan.CurrentControlMode = FanControlMode.Manual;
                editedFan.FanDisplayedValue = value;
                AppServices.LHMService?.PersistLiveState();
            }
        }

        CancelInlineEdit(box);
        RebuildNow();
        if (returnsFocus && editedFan != null)
            FocusRebuiltDisplay(control => control is Viewbox { Tag: Fan fan } && ReferenceEquals(fan, editedFan));
    }

    /// <summary>
    /// Parses inline fan speed edits against the same range used by the visible slider.
    /// </summary>
    private static bool TryParseFanDisplayedValue(
        string? text,
        Fan fan,
        SpeedSliderRange sliderRange,
        bool sourceIsDutyCycle,
        out int value)
    {
        string raw = (text ?? string.Empty).Trim();
        bool hasPercent = raw.Contains('%');
        bool hasRPM = raw.Contains(value: "RPM", StringComparison.OrdinalIgnoreCase);
        string normalized = raw.Replace(oldValue: "%", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(oldValue: "RPM", string.Empty, StringComparison.OrdinalIgnoreCase);
        if (int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            if (fan.RPMMode && !hasRPM && (hasPercent || (sourceIsDutyCycle && parsed <= 100)))
            {
                double duty = Math.Clamp(parsed, min: 0, max: 100);
                value = ClampSliderValue(duty / 100.0 * Math.Max(val1: 1, fan.FanSliderMaximum), sliderRange);
                return true;
            }

            value = ClampSliderValue(parsed, sliderRange);
            return true;
        }

        value = ClampSliderValue(fan.FanDisplayedValue, sliderRange);
        return false;
    }

    private static void CancelInlineEdit(TextBox box)
    {
        // Leaving the box with Escape or Enter returns focus to the display it covered
        bool returnsFocus = box.IsKeyboardFocusWithin;
        box.Tag = null;
        box.IsVisible = false;
        if (box.Parent is not Grid grid) return;

        foreach (Control control in grid.Children)
        {
            if (control is not (TextBlock or Viewbox)) continue;

            control.IsVisible = true;
            if (returnsFocus)
                control.Focus(NavigationMethod.Directional);
        }
    }

    private static T? FindVisualAncestor<T>(Visual visual)
        where T : Visual
    {
        for (Visual? current = visual; current != null; current = current.GetVisualParent())
        {
            if (current is T match)
                return match;
        }

        return null;
    }

    private void RenameGroup(string oldName, string newName)
    {
        int index = _groupNames.FindIndex(g => string.Equals(g, oldName, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) _groupNames[index] = newName;
        else _groupNames.Insert(index: 0, newName);
        if (_groupSettingsByName.Remove(oldName, out FanGroup? group))
        {
            group.Name = newName;
            _groupSettingsByName[newName] = group;
        }
        else
            GetOrCreateGroupSettings(newName);

        if (_lhmService != null)
        {
            foreach (Fan fan in _lhmService.Fans)
            {
                if (string.Equals(fan.Group, oldName, StringComparison.OrdinalIgnoreCase))
                    fan.Group = newName;
            }
        }

        SaveGroupChanges();
        RebuildNow();
    }

    private void ToggleFanPropertiesWindow(Fan fan)
    {
        if (_fanPropertiesWindows.TryGetValue(fan, out FanPropertiesWindow? existing))
        {
            if (!existing.IsVisible)
            {
                existing.Show(this);
                PositionFanPropertiesWindows();
                existing.Activate();
                return;
            }

            if (!existing.RequestClose())
                existing.Activate();
            return;
        }

        FanPropertiesWindow window = new(fan, _settings);
        RegisterChildWindowClosed(window, FanPropertiesWindowClosed);
        _fanPropertiesWindows[fan] = window;
        _fanPropertiesOrder.Add(fan);
        try
        {
            window.Show(this);
        }
        catch
        {
            ReleaseChildWindowSubscription(window);
            _fanPropertiesWindows.Remove(fan);
            _fanPropertiesOrder.Remove(fan);
            window.ForceClose();
            throw;
        }

        PositionFanPropertiesWindows();
        window.Activate();
    }

    /// <summary>
    /// Opens or activates the selector window for a probe card.
    /// </summary>
    private void ToggleProbeSelectorWindow(ProbeCard probeCard)
    {
        if (_probeSelectorWindows.TryGetValue(probeCard, out ProbeDataSelectorWindow? existing))
        {
            if (!existing.IsVisible)
                existing.Show(this);
            existing.Activate();
            return;
        }

        ProbeDataSelectorWindow window = new(probeCard, _settings, OnProbeCardSelectorChanged)
        {
            Topmost = Topmost, ShowInTaskbar = false
        };
        _probeSelectorWindows[probeCard] = window;
        RegisterChildWindowClosed(window, ProbeSelectorWindowClosed);
        try
        {
            window.Show(this);
        }
        catch
        {
            ReleaseChildWindowSubscription(window);
            _probeSelectorWindows.Remove(probeCard);
            try { window.Close(); }
            catch (Exception exception)
            {
                TADNLog.Log($"FanFlyoutWindow failed selector cleanup: {exception.Message}");
            }

            throw;
        }

        window.Activate();
    }

    /// <summary>
    /// Persists selector changes and refreshes the flyout card.
    /// </summary>
    private void OnProbeCardSelectorChanged(ProbeCard probeCard)
    {
        SaveProbeCardChanges();
        RebuildNow();
        QueuePositionNearTray();
    }

    private void ShowUpdateConfirmation() => ShowInstallUpdatePrompt(() =>
    {
        UpdateCheckService? service = AppServices.UpdateCheckService;
        UpdateInfo? info = service?.AvailableUpdate;
        if (service == null || info == null) return null;

        bool isLight = AppTheme.ResolveIsLight(_settings, AppServices.Theme);
        return new TrayAppDotNETUpdatePromptOptions
        {
            Owner = this,
            Service = service,
            UpdateInfo = info,
            Palette = AppSettingsPalette.Create(AppServices.Theme, _settings, isLight),
            OwnerBackdrop = (AppServices.Theme ?? AppTheme.Default).FlyoutOverlayBackdrop.For(isLight),
            EnableRoundedCorners = _settings.EnableRoundedCorners,
            L = L,
            Log = static message => TADNLog.Log(message),
            FlushLog = static () => TADNLog.Flush(),
            Shutdown = TrayAppDotNETAppLifetime.Exit
        };
    });

    private bool IsUpdateCardVisible =>
        _settings.ShowUpdateButtonInFlyout && AppServices.UpdateCheckService?.AvailableUpdate != null;

    private void NotifyUpdateStateChanged() => QueueRebuild();

    private void OpenCurveEditor(Fan fan)
    {
        Curve curve = fan.AssignedCurve ?? CreateCurveForFan(fan);
        AssignCurveForEditor(fan, curve.CurveName);
        fan.CurrentControlMode = FanControlMode.Curve;
        PersistAndNotifyCurveEditorLaunch();

        // One editor per curve, so two windows never edit and save the same curve
        if (_fanCurveEditorWindows.TryGetValue(curve, out FanCurveEditorWindow? existing))
        {
            existing.Activate();
            return;
        }

        FanCurveEditorWindow window = new(fan, curve, _settings) { Topmost = Topmost, ShowInTaskbar = false };
        _fanCurveEditorWindows[curve] = window;
        RegisterChildWindowClosed(window, FanCurveEditorWindowClosed);
        try
        {
            window.Show(this);
        }
        catch
        {
            ReleaseChildWindowSubscription(window);
            _fanCurveEditorWindows.Remove(curve);
            try { window.Close(); }
            catch (Exception exception)
            {
                TADNLog.Log($"FanFlyoutWindow failed curve editor cleanup: {exception.Message}");
            }

            throw;
        }

        window.Activate();
    }

    private void FanCurveEditorWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not FanCurveEditorWindow window) return;
        ReleaseChildWindowSubscription(window);
        foreach (KeyValuePair<Curve, FanCurveEditorWindow> entry in _fanCurveEditorWindows)
        {
            if (!ReferenceEquals(entry.Value, window)) continue;
            _fanCurveEditorWindows.Remove(entry.Key);
            break;
        }
    }

    /// <summary>
    /// Removes a closed probe selector from the child-window catalog.
    /// </summary>
    private void ProbeSelectorWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not ProbeDataSelectorWindow window) return;
        ReleaseChildWindowSubscription(window);
        ProbeCard? probeCard = _probeSelectorWindows.FirstOrDefault(kv => ReferenceEquals(kv.Value, window)).Key;
        if (probeCard != null)
            _probeSelectorWindows.Remove(probeCard);
    }

    private static Curve CreateCurveForFan(Fan fan)
    {
        string name = UniqueCurveName($"{fan.DisplayName} Curve");
        int maxRPM = fan.MaxRPM > 0 ? fan.MaxRPM : fan.CurrentRPM > 0 ? Math.Max(val1: 100, fan.CurrentRPM) : 3000;
        Curve curve = new()
        {
            CurveName = name,
            RPMMode = fan.RPMMode,
            MaxRPM = maxRPM,
            MinRPM = 0,
            MaxDutyCycle = 100,
            MinDutyCycle = 0,
            SmoothingFactor = 50,
            PreventDecreasing = true,
            SelectedDataSourceKey = DefaultCurveDataSourceKey()
        };
        Curve.Register(curve);
        return curve;
    }

    private static void AssignCurveForEditor(Fan fan, string curveName)
    {
        if (!string.IsNullOrWhiteSpace(fan.Group) && FanGroup.Find(fan.Group) is { } group)
        {
            group.AssignedCurveName = curveName;
            group.CurrentControlMode = FanControlMode.Curve;
            FanGroup.Register(group);
            return;
        }

        fan.AssignedCurveName = curveName;
    }

    private static string UniqueCurveName(string baseName)
    {
        string normalized = string.IsNullOrWhiteSpace(baseName) ? "Fan Curve" : baseName.Trim();
        string candidate = normalized;
        int suffix = 2;
        while (Curve.Find(candidate) != null)
            candidate = $"{normalized} {suffix++}";
        return candidate;
    }

    private static string DefaultCurveDataSourceKey()
    {
        DataSource? source = DataSource.DataSources.Values
            .OrderByDescending(static s => s.DataSourceType == DataSourceTypeEnum.Temperature)
            .ThenBy(static s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        return source?.DataSourceKey ?? string.Empty;
    }

    private void PersistAndNotifyCurveEditorLaunch()
    {
        AppServices.LHMService?.PersistLiveState(false);
        _settings.SyncFanControlRegistriesForSave();
        _settings.Save();
        _settings.RaiseChanged();
    }

    private void FanPropertiesWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not FanPropertiesWindow window) return;
        ReleaseChildWindowSubscription(window);
        Fan? fanToRemove = _fanPropertiesWindows.FirstOrDefault(kv => ReferenceEquals(kv.Value, window)).Key;
        if (fanToRemove != null)
        {
            _fanPropertiesWindows.Remove(fanToRemove);
            _fanPropertiesOrder.Remove(fanToRemove);
        }

        PositionFanPropertiesWindows();
    }

    private void PositionFanPropertiesWindows()
    {
        if (!IsVisible) return;
        List<Window> visible = [];
        foreach (Fan fan in _fanPropertiesOrder)
        {
            if (_fanPropertiesWindows.TryGetValue(fan, out FanPropertiesWindow? window) && window.IsVisible)
                visible.Add(window);
        }

        Placement.PlaceCompanionsBeside(visible, Layout.FanPropertiesRowsPerColumn);
    }

    private void ShowPinnedFanPropertiesWindows()
    {
        bool showedAny = false;
        foreach (Fan fan in _fanPropertiesOrder.ToArray())
        {
            if (!_fanPropertiesWindows.TryGetValue(fan, out FanPropertiesWindow? window)) continue;
            if (!window.IsPinned) continue;
            if (!window.IsVisible)
            {
                window.Show(this);
                showedAny = true;
            }
        }

        if (showedAny) PositionFanPropertiesWindows();
    }

    private void HideFanPropertiesWindowsForFlyoutHide()
    {
        foreach (FanPropertiesWindow window in _fanPropertiesWindows.Values.ToArray())
        {
            if (window.IsPinned) window.HideForFlyoutDismissal();
            else window.ForceClose();
        }
    }

    private void RegisterChildWindowClosed(Window window, EventHandler closedHandler)
    {
        UIResourceScope resources = WindowResources.CreateChild(
            $"{nameof(FanFlyoutWindow)}.ChildWindowSubscription");
        try
        {
            window.Closed += closedHandler;
            resources.Add(() => window.Closed -= closedHandler);
            _childWindowSubscriptionResources.Add(window, resources);
        }
        catch
        {
            resources.Dispose();
            throw;
        }
    }

    private void ReleaseChildWindowSubscription(Window window)
    {
        if (!_childWindowSubscriptionResources.Remove(window, out UIResourceScope? resources)) return;
        resources.Dispose();
    }

    private void ForceCloseAllFanPropertiesWindows()
    {
        foreach (FanPropertiesWindow window in _fanPropertiesWindows.Values.ToArray())
        {
            ReleaseChildWindowSubscription(window);
            window.ForceClose();
        }

        _fanPropertiesWindows.Clear();
        _fanPropertiesOrder.Clear();
    }

    /// <summary>
    /// Closes all fan curve editor child windows opened by the flyout.
    /// </summary>
    private void ForceCloseAllFanCurveEditorWindows()
    {
        foreach (FanCurveEditorWindow window in _fanCurveEditorWindows.Values.ToArray())
        {
            ReleaseChildWindowSubscription(window);
            try { window.Close(); }
            catch (Exception ex)
            {
                TADNLog.Log($"FanFlyoutWindow curve editor close failed: {ex.Message}");
            }
        }

        _fanCurveEditorWindows.Clear();
    }

    /// <summary>
    /// Closes all probe selector child windows.
    /// </summary>
    private void ForceCloseAllProbeSelectorWindows()
    {
        foreach (ProbeDataSelectorWindow window in _probeSelectorWindows.Values.ToArray())
        {
            ReleaseChildWindowSubscription(window);
            try { window.Close(); }
            catch (Exception exception)
            {
                TADNLog.Log($"FanFlyoutWindow probe selector close failed: {exception.Message}");
            }
        }

        _probeSelectorWindows.Clear();
    }

    private void OnFansChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (WindowResources.IsDisposed) return;
        WireFanPropertySubscriptions();
        QueueRebuild();
    }

    private void WireFanPropertySubscriptions()
    {
        if (_lhmService == null) return;
        HashSet<Fan> liveFans = [.. _lhmService.Fans];
        foreach ((Fan fan, UIResourceScope resources) in _fanSubscriptionResources.ToArray())
        {
            if (liveFans.Contains(fan)) continue;
            resources.Dispose();
            _fanSubscriptionResources.Remove(fan);
        }

        foreach (Fan fan in liveFans)
        {
            if (_fanSubscriptionResources.ContainsKey(fan)) continue;

            UIResourceScope resources = WindowResources.CreateChild(
                $"{nameof(FanFlyoutWindow)}.FanSubscription");
            fan.PropertyChanged += OnFanPropertyChanged;
            resources.Add(() => fan.PropertyChanged -= OnFanPropertyChanged);
            _fanSubscriptionResources.Add(fan, resources);
        }
    }

    private void OnFanPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (WindowResources.IsDisposed) return;
        if (_suppressFanRebuild) return;

        if (sender is Fan changedFan && e.PropertyName == nameof(Fan.CurrentState))
        {
            if (!_settings.ShowNonFunctioningFans
                && _activeVisualGeneration?.FanRowRefs.ContainsKey(changedFan) != IsFanVisibleInFlyout(changedFan))
                QueueRebuild();
            return;
        }

        if (sender is Fan fan
            && e.PropertyName is nameof(Fan.CurrentRPM)
                or nameof(Fan.CurrentDutyCycle)
                or nameof(Fan.FanDisplayedValue)
                or nameof(Fan.FanDisplayedValueText)
                or nameof(Fan.FanSliderMaximum)
                or nameof(Fan.CurrentControlMode)
                or nameof(Fan.SpeedWarning)
                or nameof(Fan.CurveFallback))
        {
            if (!IsVisible || _activeVisualGeneration is not { } generation) return;
            if (!generation.FanRowRefs.TryGetValue(fan, out List<FanRowVisualRefs>? rows) || rows.Count == 0) return;
            string? propertyName = e.PropertyName;
            Dispatcher.UIThread.Post(() =>
            {
                if (WindowResources.IsDisposed
                    || !IsVisible
                    || !ReferenceEquals(_activeVisualGeneration, generation)
                    || !_fanSubscriptionResources.ContainsKey(fan))
                    return;

                try { RefreshFanRowVisuals(fan, propertyName); }
                catch (Exception ex)
                {
                    TADNLog.Log($"FanFlyoutWindow.RefreshFanRowVisuals: {ex.GetType().Name}: {ex.Message}");
                }
            }, DispatcherPriority.Background);
            return;
        }

        if (e.PropertyName is not nameof(Fan.Group)
            and not nameof(Fan.DisplayName)
            and not nameof(Fan.FlyoutDisplayOrder)
            and not nameof(Fan.RPMMode)
            and not nameof(Fan.AssignedCurveDisplayLabel)) return;
        QueueRebuild();
    }

    private void OnPollTickCompleted()
    {
        if (WindowResources.IsDisposed || !IsVisible || IsPointerGestureActive) return;

        Dictionary<Fan, List<FanRowVisualRefs>>? fanRowRefs = FanRowRefs;
        if (fanRowRefs == null) return;

        foreach (Fan fan in fanRowRefs.Keys.ToArray())
            RefreshFanRowVisuals(fan, propertyName: null);
        RefreshGroupHeaderVisuals();
        RefreshProbeCardVisuals();
    }

    private void OnSettingsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (WindowResources.IsDisposed) return;
        if (IsContentInteractionActive || IsWindowDragActive)
        {
            QueueRebuild();
            return;
        }

        if (Docking.RedockIfUndockingDisabled()) return;

        LoadGroupCatalog();
        UpdateNonFunctioningFansButtonVisual();
        QueueRebuild();
    });

    private bool IsPointerGestureActive => IsContentInteractionActive || IsWindowDragActive;

    private bool HasCapturedPointer =>
        _capturedCardDragPointer != null
        || _capturedSliderPointer != null
        || UndockButtonController?.CapturedPointer != null;

    /// <summary>Runs a deferred rebuild after pointer gestures complete.</summary>
    private void FlushPendingFanRebuild()
    {
        if (IsPointerGestureActive) return;
        Docking.RedockIfUndockingDisabled();
        FlushPendingRebuild();
    }

    private void LoadGroupCatalog()
    {
        _groupNames.Clear();
        _groupSettingsByName.Clear();
        foreach (FanGroup group in _settings.FanGroups
                     .Where(g => !string.IsNullOrWhiteSpace(g.Name))
                     .OrderBy(g => g.DisplayOrder)
                     .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            string groupName = group.Name!;
            if (_groupNames.Any(existing =>
                    string.Equals(existing, groupName, StringComparison.OrdinalIgnoreCase))) continue;
            _groupSettingsByName[groupName] = group;
            FanGroup.Register(group);
            _groupNames.Add(groupName);
        }
    }

    /// <summary>
    /// Loads probe cards from persisted settings.
    /// </summary>
    private void LoadProbeCards()
    {
        _probeCards.Clear();
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (ProbeCard probeCard in _settings.ProbeCards
                     .OrderBy(static c => NormalizeDisplayOrder(c.DisplayOrder))
                     .ThenBy(static c => c.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(probeCard.Name))
                probeCard.Name = CreateUniqueProbeCardName();
            if (!names.Add(probeCard.Name))
                probeCard.Name = CreateUniqueProbeCardName(probeCard.Name);
            _probeCards.Add(probeCard);
        }
    }

    private FanGroup GetOrCreateGroupSettings(string groupName)
    {
        if (_groupSettingsByName.TryGetValue(groupName, out FanGroup? group)) return group;
        if (FanGroup.Find(groupName) is { } registeredGroup)
        {
            _groupSettingsByName[groupName] = registeredGroup;
            return registeredGroup;
        }

        group = new FanGroup
        {
            Name = groupName,
            DisplayOrder =
                _groupNames.FindIndex(g => string.Equals(g, groupName, StringComparison.OrdinalIgnoreCase))
        };
        if (group.DisplayOrder < 0) group.DisplayOrder = _groupSettingsByName.Count;
        _groupSettingsByName[groupName] = group;
        FanGroup.Register(group);
        return group;
    }

    private FanGroup ResolveGroupForVisualBuild(
        string groupName,
        FanGroupVisualBuildStage groupStage)
    {
        int configuredOrder = _groupNames.FindIndex(candidate =>
            string.Equals(candidate, groupName, StringComparison.OrdinalIgnoreCase));
        int defaultDisplayOrder = configuredOrder >= 0
            ? configuredOrder
            : _groupSettingsByName.Count + groupStage.Count;
        return groupStage.Resolve(
            groupName,
            _groupSettingsByName,
            FanGroup.Find,
            defaultDisplayOrder);
    }

    private string CreateUniqueGroupName(string baseName = NewGroupBaseName, string? ignoredName = null)
    {
        string normalizedBase = string.IsNullOrWhiteSpace(baseName) ? NewGroupBaseName : baseName.Trim();
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (string groupName in _groupNames)
        {
            if (!string.IsNullOrWhiteSpace(ignoredName) &&
                string.Equals(groupName, ignoredName, StringComparison.OrdinalIgnoreCase)) continue;
            used.Add(groupName);
        }

        if (_lhmService != null)
        {
            foreach (Fan fan in _lhmService.Fans)
            {
                if (string.IsNullOrWhiteSpace(fan.Group)) continue;
                if (!string.IsNullOrWhiteSpace(ignoredName) &&
                    string.Equals(fan.Group, ignoredName, StringComparison.OrdinalIgnoreCase)) continue;
                used.Add(fan.Group);
            }
        }

        if (!used.Contains(normalizedBase)) return normalizedBase;
        int suffix = 2;
        while (used.Contains($"{normalizedBase}_{suffix}")) suffix++;
        return $"{normalizedBase}_{suffix}";
    }

    /// <summary>
    /// Creates a probe-card name that is unique in the current flyout.
    /// </summary>
    private string CreateUniqueProbeCardName(string baseName = NewProbeCardBaseName, string? ignoredName = null)
    {
        string normalizedBase = string.IsNullOrWhiteSpace(baseName) ? NewProbeCardBaseName : baseName.Trim();
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (ProbeCard probeCard in _probeCards)
        {
            if (!string.IsNullOrWhiteSpace(ignoredName) &&
                string.Equals(probeCard.Name, ignoredName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrWhiteSpace(probeCard.Name)) used.Add(probeCard.Name);
        }

        if (!used.Contains(normalizedBase)) return normalizedBase;
        int suffix = 2;
        while (used.Contains($"{normalizedBase}_{suffix}")) suffix++;
        return $"{normalizedBase}_{suffix}";
    }

    private void SaveGroupChanges()
    {
        _settings.FanGroups =
        [
            .. _groupNames.Select(name =>
            {
                FanGroup group = GetOrCreateGroupSettings(name);
                group.Name = name;
                FanGroup.Register(group);
                return group;
            }).OrderBy(g => g.DisplayOrder).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
        ];
        AppServices.LHMService?.PersistLiveState(false);
        _settings.Save();
        _settings.RaiseChanged();
    }

    /// <summary>
    /// Persists probe-card changes and notifies listeners.
    /// </summary>
    private void SaveProbeCardChanges()
    {
        _settings.ProbeCards =
        [
            .. _probeCards
                .OrderBy(static c => NormalizeDisplayOrder(c.DisplayOrder))
                .ThenBy(static c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
        ];
        _settings.Save();
        _settings.RaiseChanged();
    }

    private void OffsetTopLevelDisplayOrders(int offset)
    {
        if (offset == 0) return;
        _suppressFanRebuild = true;
        try
        {
            foreach (string groupName in _groupNames)
            {
                FanGroup group = GetOrCreateGroupSettings(groupName);
                if (group.DisplayOrder >= 0) group.DisplayOrder += offset;
            }

            foreach (ProbeCard probeCard in _probeCards)
            {
                if (!probeCard.IsVisibleOnProfile(_settings.SelectedFanProfileIndex)) continue;
                if (probeCard.DisplayOrder >= 0)
                    probeCard.DisplayOrder += offset;
            }

            if (_lhmService == null) return;
            foreach (Fan fan in _lhmService.Fans)
            {
                if (string.IsNullOrWhiteSpace(fan.Group) && fan.FlyoutDisplayOrder >= 0)
                    fan.FlyoutDisplayOrder += offset;
            }
        }
        finally
        {
            _suppressFanRebuild = false;
        }
    }

    private static int NormalizeDisplayOrder(int displayOrder) =>
        displayOrder < 0 ? int.MaxValue : displayOrder;

    private static string? NormalizeGroupName(string? groupName) =>
        string.IsNullOrWhiteSpace(groupName) ? null : groupName;

    protected override void OnDockStateChanged(FlyoutDockStateChange change)
    {
        UndockButtonController?.UpdateVisual();
        OnPropertyChanged(nameof(IsUndocked));
    }

    private FlyoutControlPalette CreateFlyoutPalette(AppTheme theme, SettingsPalette sp, bool isLight) =>
        new(
            theme.ResolveForeground(_settings, isLight),
            theme.SecondaryForeground.For(isLight),
            theme.ResolveFlyoutCardBorder(_settings, isLight),
            theme.ButtonHover.For(isLight),
            theme.ButtonPressed.For(isLight),
            theme.ControlBackground.For(isLight),
            theme.CardBackground.For(isLight),
            theme.IconForeground.For(isLight),
            sp.SliderTrack,
            sp.SliderProgress,
            sp.SliderThumb);

    private SettingsPalette Palette() =>
        AppSettingsPalette.Create(AppServices.Theme, _settings, AppTheme.ResolveIsLight(_settings, AppServices.Theme));

    private TextBox InlineTextBox(string text, FlyoutControlPalette p) =>
        new()
        {
            Text = text,
            FontFamily = FlyoutFont,
            FontSize = Layout.InlineEditorFontSize,
            Background = TrayAppDotNETFlyoutUI.Brush(p.ControlBackground),
            Foreground = TrayAppDotNETFlyoutUI.Brush(p.Foreground),
            BorderBrush = Brushes.Transparent,
            BorderThickness = Layout.InlineEditorBorderThickness,
            Padding = Layout.InlineEditorPadding,
            VerticalContentAlignment = VerticalAlignment.Center
        };

    private SliderThumbGlyphOption ResolveSliderThumbOption()
    {
        List<SliderThumbGlyphOption> options =
            _settings.SliderThumbOptions is { Count: > 0 } list
                ? list
                : SliderThumbGlyphOption.CreateDefaults();
        return options.FirstOrDefault(o => o.Name == _settings.SliderThumbGlyph) ?? options[0];
    }

    private SliderThumbGlyphOption ResolveCurveSliderThumbOption()
    {
        List<SliderThumbGlyphOption> options =
            _settings.SliderThumbOptions is { Count: > 0 } list
                ? list
                : SliderThumbGlyphOption.CreateDefaults();

        return options.FirstOrDefault(o => o.IsGlyph && o.Name == _settings.CurveSliderThumbGlyph)
               ?? options.FirstOrDefault(static o => o is { IsGlyph: true, Name: "Diamond" })
               ?? options.First(static o => o.IsGlyph);
    }

    private CornerRadius Rounded(CornerRadius radius) =>
        _settings.EnableRoundedCorners ? radius : Layout.ZeroCornerRadius;

    private Thickness CellListMargin(double top) =>
        new(Layout.ZeroThickness.Left, top, Layout.ZeroThickness.Right, Layout.ZeroThickness.Bottom);

    private Thickness CardMargin(double left, double right, double bottom) =>
        new(left, Layout.ZeroThickness.Top, right, bottom);

    private Thickness FanRowGroupedMargin(double bottom) =>
        new(
            Layout.FanRowGroupedMarginBase.Left,
            Layout.FanRowGroupedMarginBase.Top,
            Layout.FanRowGroupedMarginBase.Right,
            bottom);

    private static bool IsControlDown() =>
        (User32.GetAsyncKeyState(User32.VK_CONTROL) & unchecked((short)0x8000)) != 0;

    private static string L(string key) => LocalizationManager.Instance[key];

    private sealed record FanRowVisualRefs(
        bool Grouped,
        TextBlock Name,
        TextBlock RPM,
        TextBlock Warning,
        TextBlock Subtitle,
        TextBlock? Value,
        FlyoutSlider? Slider,
        TextBlock? ModeGlyph,
        Border? ModeButton);

    private sealed record GroupHeaderVisualRefs(
        TextBlock Name,
        TextBlock ActiveCurve,
        TextBlock Value,
        FlyoutSlider Slider,
        TextBlock? ModeGlyph,
        Border ModeButton);

    /// <summary>
    /// Captures the visible speed range used by a flyout slider.
    /// </summary>
    private readonly record struct SpeedSliderRange(double Minimum, double Maximum);

    private sealed record FlyoutVisualSlot(
        int Order,
        int Sequence,
        string Tie,
        Control Control);

    internal sealed record FlyoutTopLevelItem(
        FanFlyoutCell? Cell,
        ProbeCard? ProbeCard,
        FanDragCellArrangement? Arrangement)
    {
        /// <summary>Gets the immutable fan/group arrangement represented by this item.</summary>
        public FanDragCellArrangement? CellArrangement =>
            Arrangement ?? (Cell == null ? null : FanDragCellArrangement.FromCell(Cell));

        /// <summary>
        /// Creates a fan/group top-level item.
        /// </summary>
        public static FlyoutTopLevelItem FanCell(FanFlyoutCell cell) => new(cell, ProbeCard: null, Arrangement: null);

        /// <summary>Creates a transformed fan/group top-level item.</summary>
        public static FlyoutTopLevelItem ArrangedFanCell(FanDragCellArrangement arrangement) =>
            new(Cell: null, ProbeCard: null, arrangement);

        /// <summary>
        /// Creates a probe-card top-level item.
        /// </summary>
        public static FlyoutTopLevelItem Probe(ProbeCard probeCard) => new(Cell: null, probeCard, Arrangement: null);
    }

    private sealed record ProbeCardRowVisualRefs(
        ProbeCardProbe Probe,
        TextBlock Value);

    /// <summary>Owns all controls and view-model cells for one committed flyout tree.</summary>
    private sealed class FanFlyoutVisualGeneration(UIResourceScope resources)
    {
        private UIContentGeneration? _contentGeneration;
        private bool _retired;

        public UIResourceScope Resources { get; } = resources;
        public FanGroupVisualBuildStage GroupStage { get; } = new();
        public List<FanFlyoutCell> Cells { get; } = [];
        public Dictionary<Fan, List<FanRowVisualRefs>> FanRowRefs { get; } = [];
        public Dictionary<FanFlyoutCell, GroupHeaderVisualRefs> GroupHeaderRefs { get; } = [];
        public Dictionary<ProbeCard, List<ProbeCardRowVisualRefs>> ProbeRowRefs { get; } = [];
        public StackPanel? CellStack { get; set; }
        public Canvas? DragOverlay { get; set; }
        public ScrollViewer? ScrollViewer { get; set; }
        public Border? RootCard { get; set; }
        public bool HasUpdateCard { get; set; }
        public FlyoutUndockButtonController UndockButtonController { get; set; } = null!;
        public TextBlock? NonFunctioningFansButtonGlyph { get; set; }
        public TextBlock? FanDragDebugVisualsButtonGlyph { get; set; }
        public TrayAppDotNETConfirmOverlay? ConfirmOverlay { get; set; }

        public UIContentGeneration ContentGeneration =>
            _contentGeneration
            ?? throw new InvalidOperationException("The flyout visual generation has not been completed.");

        public void AttachContentGeneration(UIContentGeneration contentGeneration)
        {
            ArgumentNullException.ThrowIfNull(contentGeneration);
            if (_contentGeneration != null)
                throw new InvalidOperationException("The flyout visual generation is already complete.");
            _contentGeneration = contentGeneration;
        }

        /// <summary>Severs generation-owned maps and child collections during retirement.</summary>
        public void Retire()
        {
            if (_retired) return;
            _retired = true;

            FanRowRefs.Clear();
            GroupHeaderRefs.Clear();
            ProbeRowRefs.Clear();
            Cells.Clear();
            GroupStage.ReleaseUnpublished();
            CellStack?.Children.Clear();
            DragOverlay?.Children.Clear();
            ScrollViewer?.Content = null;
            RootCard?.Child = null;
        }
    }

    protected override void OnFlyoutClosed()
    {
        // External publishers are detached before any fallible visual or child-window cleanup
        WindowResources.Dispose();
        _fanSubscriptionResources.Clear();

        RunCloseCleanup(ResetPointerGestureState, operation: "pointer gesture reset");
        RunCloseCleanup(CancelConfirmOverlay, operation: "confirmation reset");
        RunCloseCleanup(CloseAddItemMenu, operation: "add-item menu close");
        RunCloseCleanup(ForceCloseAllFanPropertiesWindows, operation: "fan properties close");
        RunCloseCleanup(ForceCloseAllFanCurveEditorWindows, operation: "curve editor close");
        RunCloseCleanup(ForceCloseAllProbeSelectorWindows, operation: "probe selector close");
        _childWindowSubscriptionResources.Clear();
        DisposeActiveContentResilient();
        _activeVisualGeneration = null;
        PropertyChanged = null;
    }

    private static void RunCloseCleanup(Action cleanup, string operation)
    {
        try
        {
            cleanup();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"FanFlyoutWindow {operation} failed: {exception.Message}");
        }
    }

    private void DisposeActiveContentResilient()
    {
        UIContentGeneration? generation = ActiveContentGeneration;
        try
        {
            DisposeContentGeneration();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"FanFlyoutWindow content detach failed: {exception.Message}");
        }
        finally
        {
            if (generation is { IsDisposed: false })
                generation.Dispose();
        }
    }

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
