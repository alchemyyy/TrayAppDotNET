using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TrayAppDotNETCommon.Interop;
using TrayAppDotNETCommon.Models;
using TrayAppDotNETCommon.UI.ControlMapping;
using TrayAppDotNETCommon.UI.Controls;
using TrayAppDotNETCommon.UI.Tray;
using TrayAppDotNETCommon.UI.WarmWindows;
using TrayAppDotNETCommon.Visuals;

namespace TrayAppDotNETCommon.UI.ContextMenus;

public sealed record ContextMenuEntry(string Text, Action Click)
{
    public Glyph? LeadingGlyph { get; init; }
    public string? TrailingGlyph { get; init; }
    public Glyph? TrailingGlyphMetadata { get; init; }
    public Func<IReadOnlyList<ContextMenuEntry>?>? SubmenuFactory { get; init; }
    public Action<bool>? HoverChanged { get; init; }
    public bool HasTopRule { get; init; }
    public bool HasBottomRule { get; init; }

    /// <summary>
    /// False shows the row in the palette's disabled color and ignores clicks and keys on it, as a greyed-out Win32
    /// menu item does; the selection can still land on it so its <see cref="ToolTip"/> can explain why.
    /// </summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>Text shown while the pointer rests on the row.</summary>
    public string? ToolTip { get; init; }

    /// <summary>
    /// Makes the row a check box holding this state. Clicking it, or Enter or Space on it, toggles the box, raises
    /// <see cref="CheckedChanged"/> and keeps the menu open; <see cref="ContextMenuEntry.Click"/> is not run.
    /// </summary>
    public bool? IsChecked { get; init; }

    /// <summary>Receives the new state of a <see cref="IsChecked"/> row after each toggle.</summary>
    public Action<bool>? CheckedChanged { get; init; }

    /// <summary>
    /// In a submenu, places the row above the owner row: the submenu opens with its first unflagged row level with
    /// its owner, where the first row would otherwise be, so flagged leading rows extend upwards.
    /// </summary>
    public bool PrecedesSubmenuAnchor { get; init; }

    // The control map leaf this entry's row represents
    public ControlMapNodeID? Node { get; init; }

    /// <summary>
    /// Gets the app's ContextMenu surface the submenu window is tagged with. Without it the submenu takes its
    /// parent menu's node.
    /// </summary>
    public ControlMapNodeID? SubmenuNode { get; init; }
}

public sealed class ContextMenuEntryBuilder
{
    private readonly List<ContextMenuEntry> _entries = [];
    private bool _nextHasTopRule;

    public int Count => _entries.Count;

    public void Add(ContextMenuEntry entry)
    {
        _entries.Add(entry with { HasTopRule = entry.HasTopRule || _nextHasTopRule });
        _nextHasTopRule = false;
    }

    public void AddSeparator()
    {
        if (_entries.Count == 0) return;

        ContextMenuEntry last = _entries[^1];
        _entries[^1] = last with { HasBottomRule = true };
        _nextHasTopRule = true;
    }

    public List<ContextMenuEntry> ToList() => [.. _entries];
}

public class ContextMenuWindowOptions
{
    public required SettingsPalette Palette { get; init; }
    public bool Rounded { get; init; } = true;
    public double FontSize { get; init; } = 15;
    public FontWeight FontWeight { get; init; } = FontWeight.Normal;

    /// <summary>Sets the minimum highlighted item height, or uses automatic sizing when left as NaN.</summary>
    public double ItemHeight { get; init; } = double.NaN;

    public Color? SeparatorColor { get; init; }
    public Color? ShadowColor { get; init; }
    public bool ScrollToBottom { get; init; }

    /// <summary>Invokes pointer selections after the left button is released over the item.</summary>
    public bool InvokeOnPointerReleased { get; init; }

    /// <summary>Invokes the selected action before dismissing the menu.</summary>
    public bool InvokeBeforeClose { get; init; }

    /// <summary>Controls whether showing the menu transfers keyboard focus into its window.</summary>
    public bool ActivateOnShow { get; init; } = true;

    public ITrayAppDotNETTrayMenuSettings? ContextMenuSettings { get; init; }

    public Thickness RootBorderThickness { get; init; } = new(0);
    public CornerRadius RootCornerRadius { get; init; } = new(8);
    public Thickness RootPadding { get; init; } = new(2);
    public CornerRadius ItemCornerRadius { get; init; } = new(4);
    public Thickness ItemPadding { get; init; } = new(6);
    public Thickness ItemMargin { get; init; } = new(horizontal: 2, vertical: 0);
    public double ItemMinWidth { get; init; } = 150;
    public double RowSpacing { get; init; } = 2;

    /// <summary>Caps the height of the rows' scroll viewer in DIPs, below the work-area or owner limit.</summary>
    public double MaxHeight { get; init; } = double.PositiveInfinity;
}

public class ContextMenuWindow : Window, ITrayAppDotNETWarmWindow
{
    internal static readonly int SystemSubmenuShowDelayMilliseconds = ResolveSystemSubmenuShowDelayMilliseconds();

    private const double LeadingGlyphFontSize = 16;
    private const double LeadingGlyphColumnWidth = 24;
    private const double TrailingGlyphFontSize = 12;
    private const int EdgePadding = 8;
    private const int OffscreenPosition = -32000;
    private const int FallbackWorkAreaWidth = 1920;
    private const int FallbackWorkAreaHeight = 1080;
    private const int PixelMinSize = 1;
    private const double RuleHeight = 1;
    private const double RowRuleSpacing = 4;
    // Device pixels between a submenu and its parent menu; the submenu's hit-testable strip spans them
    private const int SubmenuGapPixels = 1;
    // A check row's box is this much smaller than the theme's, across each side
    private const double CheckRowBoxShrink = 4;
    // Space between a check row's box and its label
    private const double CheckRowLabelGap = 7;
    private const double ShadowOffsetY = 2;
    private const double ShadowBlur = 20;
    private static readonly Thickness RuleMargin = new(horizontal: -2, vertical: 0);
    private static readonly Thickness LeadingGlyphMargin = new(left: 0, top: 0, right: 8, bottom: 0);
    private static readonly Thickness TrailingGlyphMargin = new(left: 24, top: 0, right: 0, bottom: 0);

    private readonly ContextMenuWindowOptions _options;
    private readonly UIResourceScope _windowResources;
    private readonly ContextMenuWindow? _parentMenu;
    private UIContentGeneration? _contentGeneration;
    private StackPanel? _standardEntries;
    private ScrollViewer? _scrollViewer;
    private Border? _menuRoot;
    private Border? _submenuGapHost;
    private ContextMenuItemControl? _gapHoveredItem;
    private DispatcherTimer? _submenuHoverTimer;
    private ContextMenuWindow? _childMenu;
    private ContextMenuItemControl? _childMenuOwner;
    private ContextMenuItemControl? _hoveredItem;
    private ContextMenuEntry? _hoveredEntry;
    private bool _closed;
    private bool _closedFromDeactivation;
    private bool _closedFromSelection;
    private bool _deactivationCheckPending;
    private bool _hasRetainedFrame;
    private bool _selectsFirstRowOnShow;
    public bool IsWarmPriming { get; set; }
    public bool IsManagedByWarmSlot { get; set; }
    public bool ClosedFromDeactivation => _closedFromDeactivation;
    public bool ClosedFromSelection => _closedFromSelection;
    public event EventHandler? WarmDismissed;

    public ContextMenuWindow(IReadOnlyList<ContextMenuEntry> entries, ContextMenuWindowOptions options)
        : this(options, parentMenu: null) =>
        InitializeStandardMenu(entries);

    /// <summary>Initializes the common menu window shell for a derived menu control.</summary>
    protected ContextMenuWindow(ContextMenuWindowOptions options)
        : this(options, parentMenu: null)
    {
    }

    private ContextMenuWindow(
        IReadOnlyList<ContextMenuEntry> entries,
        ContextMenuWindowOptions options,
        ContextMenuWindow? parentMenu)
        : this(options, parentMenu)
    {
        ArgumentNullException.ThrowIfNull(entries);
        InitializeStandardMenu(entries);
    }

    private ContextMenuWindow(ContextMenuWindowOptions options, ContextMenuWindow? parentMenu)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _parentMenu = parentMenu;
        _windowResources = new UIResourceScope(GetType().Name);

        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        CanResize = false;
        Topmost = true;
        ShowActivated = options.ActivateOnShow;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;

        // An app whose map instantiates the template more than once tags each menu with its surface id
        this.MapTo(ControlMap.ContextMenu.ID);
        this.MapCommand(ControlMap.ContextMenu.Dismiss, DismissForWarmCache);
        MapSelectionCommands(
            ControlMap.ContextMenu.SelectPrevious,
            ControlMap.ContextMenu.SelectNext,
            ControlMap.ContextMenu.SelectFirst,
            ControlMap.ContextMenu.SelectLast);
        this.MapCommand(ControlMap.ContextMenu.CloseSubmenu, CloseSubmenuFromKeyboard);
        Activated += OnActivated;
        _windowResources.Add(() => Activated -= OnActivated);
        Deactivated += OnDeactivated;
        _windowResources.Add(() => Deactivated -= OnDeactivated);
    }

    /// <summary>
    /// Retags a standard menu for a common surface that mirrors the ContextMenu template instead of instantiating it,
    /// such as the scroll bar menu, so every app map keeps its own count of ContextMenu instances.
    /// </summary>
    internal void MapToSurface(ControlMapNodeID surface, ControlMapNodeID entries, ControlMapNodeID dismiss)
    {
        this.MapTo(surface);
        _standardEntries?.MapTo(entries);
        this.MapCommand(dismiss, DismissForWarmCache);
    }

    /// <summary>Registers the Up, Down, Home, and End selection commands of the surface this menu is tagged with.</summary>
    protected internal void MapSelectionCommands(
        ControlMapNodeID previous,
        ControlMapNodeID next,
        ControlMapNodeID first,
        ControlMapNodeID last)
    {
        this.MapCommand(previous, () => MoveKeyboardSelection(MenuSelectionMove.Previous));
        this.MapCommand(next, () => MoveKeyboardSelection(MenuSelectionMove.Next));
        this.MapCommand(first, () => MoveKeyboardSelection(MenuSelectionMove.First));
        this.MapCommand(last, () => MoveKeyboardSelection(MenuSelectionMove.Last));
    }

    /// <summary>Gets the rows the selection keys move between, in display order.</summary>
    protected virtual IEnumerable<Control> SelectionRows =>
        _standardEntries?.Children ?? Enumerable.Empty<Control>();

    /// <summary>Moves the keyboard selection, the focused row, as a Win32 popup menu does.</summary>
    protected void MoveKeyboardSelection(MenuSelectionMove move)
    {
        if (_closed) return;

        Control? target = MenuKeyboardSelection.Move(SelectionRows, move);
        if (target != null)
            OnKeyboardSelectionMoved(target);
    }

    /// <summary>Keeps a single selected row once the keyboard selection lands on a row.</summary>
    protected virtual void OnKeyboardSelectionMoved(Control target)
    {
        // Win32 closes an open submenu once the selection leaves the row that owns it
        if (_childMenu != null && !ReferenceEquals(target, _childMenuOwner))
            CloseChildMenu();

        // The row under the pointer gives up its highlight until the pointer moves again
        if (_hoveredItem != null && !ReferenceEquals(_hoveredItem, target))
            _hoveredItem.ClearPointerHover();
    }

    /// <summary>Activates a submenu the keyboard opened and selects its first row.</summary>
    private void EnterFromKeyboard()
    {
        if (_closed || !IsVisible) return;

        Activate();
        MoveKeyboardSelection(MenuSelectionMove.First);
    }

    /// <summary>Left in a submenu closes it and selects its row in the parent menu; the root menu ignores it.</summary>
    private void CloseSubmenuFromKeyboard()
    {
        ContextMenuWindow? parentMenu = _parentMenu;
        if (parentMenu == null || !ReferenceEquals(parentMenu._childMenu, this)) return;

        ContextMenuItemControl? owner = parentMenu._childMenuOwner;
        parentMenu.Activate();
        parentMenu.CloseChildMenu();
        owner?.Focus(NavigationMethod.Directional);
    }

    private void InitializeStandardMenu(IReadOnlyList<ContextMenuEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        StackPanel items = new StackPanel().MapTo(ControlMap.ContextMenu.Entries.ID);
        _standardEntries = items;
        bool hasSubmenus = false;
        UIResourceScope contentResources = new($"{GetType().Name}.Content");
        foreach (ContextMenuEntry entry in entries)
        {
            hasSubmenus |= entry.SubmenuFactory != null;
            ContextMenuItemControl item = contentResources.Own(new ContextMenuItemControl(
                entry,
                _options,
                OnItemInvoked,
                OnItemHoverChanged));
            item.MapTo(entry.Node);
            items.Children.Add(item);
        }

        InitializeMenuContent(items, contentResources, hasSubmenus);
    }

    /// <summary>Installs custom menu rows into the common context-menu window shell.</summary>
    protected void InitializeMenuContent(
        Control itemsContent,
        UIResourceScope contentResources,
        bool hasSubmenus = false)
    {
        ArgumentNullException.ThrowIfNull(itemsContent);
        ArgumentNullException.ThrowIfNull(contentResources);
        if (_contentGeneration != null)
            throw new InvalidOperationException("Context menu content has already been initialized.");

        if (hasSubmenus)
        {
            _submenuHoverTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(Math.Max(val1: 1, ResolveSubmenuShowDelayMilliseconds()))
            };
            _submenuHoverTimer.Tick += OnSubmenuHoverTimerTick;
            _windowResources.Add(() =>
            {
                _submenuHoverTimer.Stop();
                _submenuHoverTimer.Tick -= OnSubmenuHoverTimerTick;
            });
        }

        _scrollViewer = new ScrollViewer
        {
            Content = itemsContent,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false
        };

        Border root = new()
        {
            Background = TrayAppDotNETSettingsUI.Brush(_options.Palette.Background),
            BorderBrush = TrayAppDotNETSettingsUI.Brush(_options.Palette.Border),
            BorderThickness = _options.RootBorderThickness,
            CornerRadius = ResolveCornerRadius(_options.RootCornerRadius),
            Padding = _options.RootPadding,
            Child = _scrollViewer,
            Focusable = true
        };

        // The root holds focus while no row is selected. With nothing focused, Avalonia answers every arrow key by
        // focusing the first row, so Up could not select the last row as it does in a Win32 menu
        KeyboardNavigation.SetIsTabStop(root, false);
        _menuRoot = root;

        if (_options.ShadowColor is { } shadowColor)
        {
            root.BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetY = ShadowOffsetY, Blur = ShadowBlur, Color = shadowColor
            });
        }

        // A submenu window also spans the gap to its parent menu, transparent but hit-testable, so the pointer
        // crossing from the parent row stays over a menu instead of reaching whatever lies beneath. The gap acts as
        // the row level with the pointer, as if each row reached across it
        Control contentRoot = root;
        if (_parentMenu != null)
        {
            Border gapHost = new() { Background = Brushes.Transparent, Child = root };
            gapHost.PointerMoved += OnGapPointerMoved;
            gapHost.PointerExited += OnGapPointerExited;
            gapHost.PointerPressed += OnGapPointerPressed;
            gapHost.PointerReleased += OnGapPointerReleased;
            _windowResources.Add(() =>
            {
                gapHost.PointerMoved -= OnGapPointerMoved;
                gapHost.PointerExited -= OnGapPointerExited;
                gapHost.PointerPressed -= OnGapPointerPressed;
                gapHost.PointerReleased -= OnGapPointerReleased;
            });
            _submenuGapHost = gapHost;
            contentRoot = gapHost;
        }

        _contentGeneration = new UIContentGeneration(
            $"{GetType().Name}.Content",
            contentRoot,
            contentResources);
        ControlNameScope.For(this).AssignLogicalSubtree(contentRoot, this);
        Content = _contentGeneration.Root;
    }

    // The gap host's own events are the pointer over the gap; events bubbling up from the menu are not
    private ContextMenuItemControl? ResolveGapRow(PointerEventArgs eventArgs)
    {
        if (!ReferenceEquals(eventArgs.Source, _submenuGapHost) || _standardEntries == null) return null;

        foreach (Control child in _standardEntries.Children)
        {
            if (child is not ContextMenuItemControl row) continue;

            double rowY = eventArgs.GetPosition(row).Y;
            if (rowY >= 0 && rowY < row.Bounds.Height) return row;
        }

        return null;
    }

    private void OnGapPointerMoved(object? sender, PointerEventArgs eventArgs) =>
        SetGapHoveredItem(ResolveGapRow(eventArgs));

    private void OnGapPointerExited(object? sender, PointerEventArgs eventArgs) => SetGapHoveredItem(null);

    private void OnGapPointerPressed(object? sender, PointerPressedEventArgs eventArgs) =>
        ResolveGapRow(eventArgs)?.RelayPointerPressed(eventArgs);

    private void OnGapPointerReleased(object? sender, PointerReleasedEventArgs eventArgs) =>
        ResolveGapRow(eventArgs)?.RelayPointerReleased(eventArgs);

    private void SetGapHoveredItem(ContextMenuItemControl? item)
    {
        if (ReferenceEquals(item, _gapHoveredItem)) return;

        _gapHoveredItem?.SetRelayedPointerOver(false);
        _gapHoveredItem = item;
        item?.SetRelayedPointerOver(true);
        if (_submenuGapHost != null) _submenuGapHost.Cursor = item?.Cursor;
    }

    public void ShowAt(
        TrayAppDotNETShellTrayIcon trayIcon,
        PixelPoint cursorPoint,
        TrayAppDotNETContextMenuPosition placement)
    {
        if (_closed) return;

        _closedFromDeactivation = false;
        _closedFromSelection = false;
        if (_hasRetainedFrame)
        {
            // A warm menu keeps its size, so its retained frame appears where the menu belongs at once.
            // Settling in the same dispatcher turn keeps the first rendered frame from painting transparent over it.
            Position = ResolvePosition(trayIcon, cursorPoint, placement, ResolveWorkArea(cursorPoint));
            Show();
            TrySettleTrayMenu(trayIcon, cursorPoint, placement);
            if (!_options.ActivateOnShow) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (_windowResources.IsDisposed || !IsVisible) return;
                Activate();
            }, DispatcherPriority.Loaded);
            return;
        }

        // Nothing has been presented yet, so stage transparently on the target monitor until layout settles
        PixelRect stagingWorkArea = ResolveWorkArea(cursorPoint);
        Opacity = 0;
        Position = stagingWorkArea.Position;
        Show();

        Dispatcher.UIThread.Post(() =>
        {
            if (_windowResources.IsDisposed || !IsVisible) return;
            if (!TrySettleTrayMenu(trayIcon, cursorPoint, placement)) return;

            Opacity = 1;
            _hasRetainedFrame = true;
            if (_options.ActivateOnShow) Activate();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Constrains, lays out, and positions a visible tray menu for its cursor point.</summary>
    private bool TrySettleTrayMenu(
        TrayAppDotNETShellTrayIcon trayIcon,
        PixelPoint cursorPoint,
        TrayAppDotNETContextMenuPosition placement)
    {
        ScrollViewer? scrollViewer = _scrollViewer;
        if (scrollViewer == null) return false;

        PixelRect workArea = ResolveWorkArea(cursorPoint);
        scrollViewer.MaxHeight = CapHeight(Math.Max(
            PixelMinSize,
            (workArea.Height - 2 * EdgePadding) / RenderScaling));

        UpdateLayout();
        Position = ResolvePosition(trayIcon, cursorPoint, placement, workArea);
        if (_options.ScrollToBottom) ScrollToBottom();
        return true;
    }

    /// <summary>Shows the menu at an arbitrary screen point within its owner's work area.</summary>
    public void ShowAt(Window owner, PixelPoint screenPosition)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ShowAtScreenPoint(screenPosition, owner);
    }

    /// <summary>Shows an unowned menu at an arbitrary screen point.</summary>
    public void ShowAt(PixelPoint screenPosition) => ShowAtScreenPoint(screenPosition, owner: null);

    /// <summary>
    /// Shows the menu inside a containing window, horizontally aligned to one anchor and vertically outside another.
    /// </summary>
    public void ShowOver(Control alignmentAnchor, Control edgeAnchor, Window containingWindow)
    {
        ArgumentNullException.ThrowIfNull(alignmentAnchor);
        ArgumentNullException.ThrowIfNull(edgeAnchor);
        ArgumentNullException.ThrowIfNull(containingWindow);
        if (_closed) return;

        PixelRect containingBounds = ScreenBounds(containingWindow);

        _closedFromDeactivation = false;
        _closedFromSelection = false;
        Opacity = 0;
        Position = containingBounds.Position;
        Show(containingWindow);

        Dispatcher.UIThread.Post(() =>
        {
            if (_windowResources.IsDisposed || !IsVisible) return;
            RepositionOver(alignmentAnchor, edgeAnchor, containingWindow);
            if (_options.ScrollToBottom) ScrollToBottom();
            Opacity = 1;
            if (_options.ActivateOnShow) Activate();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Repositions a visible overlaid menu against its current controls and containing window.</summary>
    public void RepositionOver(Control alignmentAnchor, Control edgeAnchor, Window containingWindow)
    {
        ArgumentNullException.ThrowIfNull(alignmentAnchor);
        ArgumentNullException.ThrowIfNull(edgeAnchor);
        ArgumentNullException.ThrowIfNull(containingWindow);
        if (_closed || _windowResources.IsDisposed || !IsVisible) return;

        ScrollViewer? scrollViewer = _scrollViewer;
        if (scrollViewer == null) return;

        PixelRect alignmentBounds = ScreenBounds(alignmentAnchor);
        PixelRect edgeBounds = ScreenBounds(edgeAnchor);
        PixelRect anchorBounds = new(
            alignmentBounds.X,
            edgeBounds.Y,
            alignmentBounds.Width,
            edgeBounds.Height);
        PixelRect containingBounds = ScreenBounds(containingWindow);
        int availableHeight = ResolveOverlayAvailableHeight(containingBounds, anchorBounds);
        double chromeHeight = _options.RootBorderThickness.Top
                              + _options.RootBorderThickness.Bottom
                              + _options.RootPadding.Top
                              + _options.RootPadding.Bottom;
        scrollViewer.MaxHeight = CapHeight(Math.Max(
            PixelMinSize,
            availableHeight / RenderScaling - chromeHeight));

        UpdateLayout();
        int menuWidth = Math.Max(
            PixelMinSize,
            (int)Math.Ceiling(Bounds.Width * RenderScaling));
        int menuHeight = Math.Max(
            PixelMinSize,
            (int)Math.Ceiling(Bounds.Height * RenderScaling));
        Position = ResolveOverlayPosition(
            containingBounds,
            anchorBounds,
            new PixelSize(menuWidth, menuHeight));
    }

    private void OnItemInvoked(ContextMenuItemControl item, ContextMenuEntry entry, bool isFromKeyboard)
    {
        if (entry.SubmenuFactory != null)
        {
            SwitchSubmenu(item, entry, isFromKeyboard);
            return;
        }

        if (entry.IsChecked.HasValue)
        {
            item.ToggleChecked();
            return;
        }

        InvokeAndClose(entry.Click);
    }

    private void OnItemHoverChanged(ContextMenuItemControl item, ContextMenuEntry entry, bool isHovered)
    {
        DispatcherTimer? submenuHoverTimer = _submenuHoverTimer;
        if (isHovered)
        {
            _hoveredItem = item;
            _hoveredEntry = entry;

            // The hovered row is the selection, so the keys continue from it and Enter runs it
            if (IsActive)
                item.Focus(NavigationMethod.Pointer);

            if (ReferenceEquals(item, _childMenuOwner))
            {
                submenuHoverTimer?.Stop();
                return;
            }

            bool requiresSubmenuTransition = entry.SubmenuFactory != null || _childMenu != null;
            if (!requiresSubmenuTransition)
            {
                submenuHoverTimer?.Stop();
                return;
            }

            int submenuShowDelayMilliseconds = ResolveSubmenuShowDelayMilliseconds();
            if (submenuShowDelayMilliseconds <= 0)
            {
                SwitchSubmenu(item, entry, enterSubmenu: false);
                return;
            }

            if (submenuHoverTimer == null) return;
            submenuHoverTimer.Stop();
            submenuHoverTimer.Interval = TimeSpan.FromMilliseconds(submenuShowDelayMilliseconds);
            submenuHoverTimer.Start();
            return;
        }

        if (!ReferenceEquals(item, _hoveredItem)) return;
        _hoveredItem = null;
        _hoveredEntry = null;
        submenuHoverTimer?.Stop();
    }

    private void OnSubmenuHoverTimerTick(object? sender, EventArgs eventArgs)
    {
        _submenuHoverTimer?.Stop();
        ContextMenuItemControl? hoveredItem = _hoveredItem;
        ContextMenuEntry? hoveredEntry = _hoveredEntry;
        if (hoveredItem == null || hoveredEntry == null) return;

        SwitchSubmenu(hoveredItem, hoveredEntry, enterSubmenu: false);
    }

    /// <summary>
    /// Opens an entry's submenu. A submenu opened from the keyboard takes activation and selects its first row, as Right
    /// and Enter do in Win32 menus; one opened by hover stays inactive.
    /// </summary>
    private void SwitchSubmenu(ContextMenuItemControl owner, ContextMenuEntry entry, bool enterSubmenu)
    {
        if (ReferenceEquals(owner, _childMenuOwner) && _childMenu is { IsVisible: true } openChildMenu)
        {
            if (enterSubmenu)
                openChildMenu.EnterFromKeyboard();
            return;
        }

        CloseChildMenu();
        Func<IReadOnlyList<ContextMenuEntry>?>? submenuFactory = entry.SubmenuFactory;
        if (submenuFactory == null) return;

        IReadOnlyList<ContextMenuEntry> submenuEntries;
        try
        {
            submenuEntries = submenuFactory() ?? [];
        }
        catch (Exception exception)
        {
            TADNLog.Log(
                $"{GetType().Name} submenu creation failed for '{entry.Text}': " +
                $"{exception.GetType().Name}: {exception.Message}");
            return;
        }

        if (submenuEntries.Count == 0) return;

        ContextMenuWindow childMenu = new(submenuEntries, _options, this)
        {
            ShowActivated = false, _selectsFirstRowOnShow = enterSubmenu
        };
        childMenu.MapTo(entry.SubmenuNode ?? ControlMapBinding.GetNode(this));
        _childMenu = childMenu;
        _childMenuOwner = owner;
        owner.SetSubmenuOpen(true);
        try
        {
            childMenu.ShowAsSubmenu(owner);
        }
        catch
        {
            _childMenu = null;
            _childMenuOwner = null;
            owner.SetSubmenuOpen(false);
            childMenu.Close();
            throw;
        }
    }

    private void ShowAsSubmenu(ContextMenuItemControl owner)
    {
        ContextMenuWindow parentMenu = _parentMenu
                                       ?? throw new InvalidOperationException("A submenu requires a parent menu.");
        Opacity = 0;
        Position = new PixelPoint(OffscreenPosition, OffscreenPosition);
        Show(parentMenu);

        Dispatcher.UIThread.Post(() =>
        {
            if (_windowResources.IsDisposed || !IsVisible || !parentMenu.IsVisible) return;
            ScrollViewer? scrollViewer = _scrollViewer;
            if (scrollViewer == null) return;

            // Rows that precede the anchor extend above the owner row instead of pushing the anchor down
            PixelRect ownerBounds = ScreenBounds(owner);
            PixelRect parentBounds = parentMenu._menuRoot is { } parentRoot ? ScreenBounds(parentRoot) : ownerBounds;
            PixelPoint ownerCenter = new(
                ownerBounds.X + ownerBounds.Width / 2,
                ownerBounds.Y + ownerBounds.Height / 2);
            PixelRect workArea = ResolveWorkArea(ownerCenter);
            scrollViewer.MaxHeight = CapHeight(Math.Max(
                PixelMinSize,
                (workArea.Height - 2 * EdgePadding) / RenderScaling));

            Border? gapHost = _submenuGapHost;
            double gapWidth = SubmenuGapPixels / RenderScaling;
            if (gapHost != null) gapHost.Padding = new Thickness(gapWidth, top: 0, right: 0, bottom: 0);

            UpdateLayout();
            // Placed against the parent menu's visible edge, the window's gap strip fills the space between them
            PixelRect anchorBounds = new(
                parentBounds.X,
                ResolveSubmenuTop(owner),
                parentBounds.Width,
                ownerBounds.Height);
            int menuWidth = Math.Max(
                PixelMinSize,
                (int)Math.Ceiling(Bounds.Width * RenderScaling));
            int menuHeight = Math.Max(
                PixelMinSize,
                (int)Math.Ceiling(Bounds.Height * RenderScaling));
            PixelPoint position = ResolveSubmenuPosition(
                workArea,
                anchorBounds,
                new PixelSize(menuWidth, menuHeight),
                EdgePadding);

            // A submenu that opens to the parent's left faces it with its right side
            if (gapHost != null && position.X < anchorBounds.X)
                gapHost.Padding = new Thickness(left: 0, top: 0, gapWidth, bottom: 0);
            Position = position;
            Opacity = 1;
            if (!_selectsFirstRowOnShow) return;

            _selectsFirstRowOnShow = false;
            EnterFromKeyboard();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Returns the screen top that puts the first row not flagged to precede the anchor level with the owner row:
    /// their highlights line up, whatever rows, padding or rule spacing sit above either.
    /// </summary>
    private int ResolveSubmenuTop(ContextMenuItemControl owner)
    {
        int ownerTop = ScreenBounds(owner.Highlight).Y;
        if (_standardEntries == null) return ownerTop;

        foreach (Control row in _standardEntries.Children)
        {
            if (row is not ContextMenuItemControl { Entry.PrecedesSubmenuAnchor: false } anchor) continue;

            return anchor.Highlight.TranslatePoint(new Point(x: 0, y: 0), this) is { } anchorTop
                ? ownerTop - (int)Math.Round(anchorTop.Y * RenderScaling)
                : ownerTop;
        }

        return ownerTop;
    }

    internal static PixelPoint ResolveSubmenuPosition(
        PixelRect workArea,
        PixelRect ownerBounds,
        PixelSize menuSize,
        int edgePadding)
    {
        int minimumX = workArea.X + edgePadding;
        int maximumX = Math.Max(minimumX, workArea.Right - menuSize.Width - edgePadding);
        int rightX = ownerBounds.Right;
        int leftX = ownerBounds.X - menuSize.Width;
        int requestedX = rightX <= maximumX
            ? rightX
            : leftX >= minimumX
                ? leftX
                : maximumX;
        int minimumY = workArea.Y + edgePadding;
        int maximumY = Math.Max(minimumY, workArea.Bottom - menuSize.Height - edgePadding);

        return new PixelPoint(
            Math.Clamp(requestedX, minimumX, maximumX),
            Math.Clamp(ownerBounds.Y, minimumY, maximumY));
    }

    internal static PixelPoint ResolveScreenPointPosition(
        PixelRect workArea,
        PixelPoint screenPosition,
        PixelSize menuSize,
        int edgePadding)
    {
        int minimumX = workArea.X + edgePadding;
        int minimumY = workArea.Y + edgePadding;
        int maximumX = Math.Max(minimumX, workArea.Right - menuSize.Width - edgePadding);
        int maximumY = Math.Max(minimumY, workArea.Bottom - menuSize.Height - edgePadding);
        return new PixelPoint(
            Math.Clamp(screenPosition.X, minimumX, maximumX),
            Math.Clamp(screenPosition.Y, minimumY, maximumY));
    }

    private PixelPoint ResolvePosition(
        TrayAppDotNETShellTrayIcon trayIcon,
        PixelPoint cursorPoint,
        TrayAppDotNETContextMenuPosition placement,
        PixelRect workArea)
    {
        double scale = RenderScaling;
        int menuWidth = Math.Max(
            PixelMinSize,
            (int)Math.Ceiling(Bounds.Width * scale));
        int menuHeight = Math.Max(
            PixelMinSize,
            (int)Math.Ceiling(Bounds.Height * scale));

        int minTop = workArea.Y + EdgePadding;
        int maxTop = Math.Max(minTop, workArea.Bottom - menuHeight - EdgePadding);

        if (placement == TrayAppDotNETContextMenuPosition.Modern)
        {
            PixelRect? iconRect = null;
            if (trayIcon.TryGetIconRect(out PixelRect resolvedIconRect))
                iconRect = resolvedIconRect;

            return TrayPopupPositioning.ResolveDockedPosition(
                workArea,
                new PixelSize(menuWidth, menuHeight),
                iconRect,
                EdgePadding);
        }

        return new PixelPoint(cursorPoint.X, Math.Clamp(cursorPoint.Y, minTop, maxTop));
    }

    private void ShowAtScreenPoint(PixelPoint screenPosition, Window? owner)
    {
        if (_closed) return;

        _closedFromDeactivation = false;
        _closedFromSelection = false;
        Opacity = 0;
        Position = new PixelPoint(OffscreenPosition, OffscreenPosition);
        if (owner == null)
            Show();
        else
            Show(owner);

        Dispatcher.UIThread.Post(() =>
        {
            if (_windowResources.IsDisposed || !IsVisible) return;
            ScrollViewer? scrollViewer = _scrollViewer;
            if (scrollViewer == null) return;

            PixelRect workArea = ResolveWorkArea(screenPosition);
            scrollViewer.MaxHeight = CapHeight(Math.Max(
                PixelMinSize,
                (workArea.Height - 2 * EdgePadding) / RenderScaling));

            UpdateLayout();
            int menuWidth = Math.Max(
                PixelMinSize,
                (int)Math.Ceiling(Bounds.Width * RenderScaling));
            int menuHeight = Math.Max(
                PixelMinSize,
                (int)Math.Ceiling(Bounds.Height * RenderScaling));
            Position = ResolveScreenPointPosition(
                workArea,
                screenPosition,
                new PixelSize(menuWidth, menuHeight),
                EdgePadding);
            if (_options.ScrollToBottom) ScrollToBottom();
            Opacity = 1;
            if (_options.ActivateOnShow) Activate();
        }, DispatcherPriority.Loaded);
    }

    private double CapHeight(double availableHeight) => Math.Min(availableHeight, _options.MaxHeight);

    private PixelRect ResolveWorkArea(PixelPoint cursorPoint) =>
        TrayWorkArea.Resolve(
            Screens,
            cursorPoint,
            new PixelRect(x: 0, y: 0, FallbackWorkAreaWidth, FallbackWorkAreaHeight));

    internal static PixelPoint ResolveOverlayPosition(
        PixelRect containingBounds,
        PixelRect anchorBounds,
        PixelSize menuSize)
    {
        int minLeft = containingBounds.X;
        int maxLeft = Math.Max(minLeft, containingBounds.Right - menuSize.Width);
        int minTop = containingBounds.Y;
        int maxTop = Math.Max(minTop, containingBounds.Bottom - menuSize.Height);
        bool showAbove = anchorBounds.Center.Y >= containingBounds.Center.Y;
        int requestedTop = showAbove
            ? anchorBounds.Y - menuSize.Height
            : anchorBounds.Bottom;

        return new PixelPoint(
            Math.Clamp(anchorBounds.X, minLeft, maxLeft),
            Math.Clamp(requestedTop, minTop, maxTop));
    }

    internal static int ResolveOverlayAvailableHeight(PixelRect containingBounds, PixelRect anchorBounds) =>
        Math.Max(
            val1: 1,
            anchorBounds.Center.Y >= containingBounds.Center.Y
                ? anchorBounds.Y - containingBounds.Y
                : containingBounds.Bottom - anchorBounds.Bottom);

    private static PixelRect ScreenBounds(Control control)
    {
        PixelPoint topLeft = control.PointToScreen(new Point(x: 0, y: 0));
        PixelPoint bottomRight = control.PointToScreen(new Point(control.Bounds.Width, control.Bounds.Height));
        return new PixelRect(
            topLeft.X,
            topLeft.Y,
            Math.Max(val1: 1, bottomRight.X - topLeft.X),
            Math.Max(val1: 1, bottomRight.Y - topLeft.Y));
    }

    private void ScrollToBottom()
    {
        ScrollViewer? scrollViewer = _scrollViewer;
        if (scrollViewer == null) return;

        double maxOffset = Math.Max(val1: 0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, maxOffset);
    }

    private void CloseChildMenu()
    {
        ContextMenuWindow? childMenu = _childMenu;
        if (childMenu == null) return;

        _childMenu = null;
        _childMenuOwner?.SetSubmenuOpen(false);
        _childMenuOwner = null;
        childMenu.CloseDescendantMenus();
        if (!childMenu._closed) childMenu.Close();
    }

    private void CloseDescendantMenus()
    {
        List<ContextMenuWindow> descendants = [];
        ContextMenuWindow? current = _childMenu;
        while (current != null)
        {
            descendants.Add(current);
            current = current._childMenu;
        }

        _childMenuOwner?.SetSubmenuOpen(false);
        _childMenuOwner = null;
        _childMenu = null;
        for (int menuIndex = 0; menuIndex < descendants.Count; menuIndex++)
        {
            ContextMenuWindow menu = descendants[menuIndex];
            menu._childMenuOwner?.SetSubmenuOpen(false);
            menu._childMenuOwner = null;
            menu._childMenu = null;
        }

        for (int menuIndex = descendants.Count - 1; menuIndex >= 0; menuIndex--)
        {
            ContextMenuWindow menu = descendants[menuIndex];
            if (!menu._closed) menu.Close();
        }
    }

    private ContextMenuWindow GetRootMenu()
    {
        ContextMenuWindow rootMenu = this;
        while (rootMenu._parentMenu != null)
            rootMenu = rootMenu._parentMenu;
        return rootMenu;
    }

    private bool IsAnyMenuActive()
    {
        ContextMenuWindow? menu = this;
        while (menu != null)
        {
            if (menu.IsActive) return true;
            menu = menu._childMenu;
        }

        return false;
    }

    /// <summary>Invokes an entry action using this menu's configured close ordering.</summary>
    protected void InvokeAndClose(Action action)
    {
        ContextMenuWindow rootMenu = GetRootMenu();
        rootMenu._closedFromSelection = true;
        rootMenu._closedFromDeactivation = false;
        if (_options.InvokeBeforeClose)
        {
            try
            {
                action();
            }
            finally
            {
                rootMenu.DismissForWarmCache();
            }

            return;
        }

        rootMenu.DismissForWarmCache();
        action();
    }

    public virtual void DismissForWarmCache()
    {
        ContextMenuWindow rootMenu = GetRootMenu();
        if (!ReferenceEquals(rootMenu, this))
        {
            rootMenu.DismissForWarmCache();
            return;
        }

        if (IsWarmPriming) return;
        CloseDescendantMenus();
        _submenuHoverTimer?.Stop();
        _hoveredItem = null;
        _hoveredEntry = null;

        if (IsManagedByWarmSlot)
        {
            Hide();
            WarmDismissed?.Invoke(this, EventArgs.Empty);
            return;
        }

        Close();
    }

    public virtual void CloseForWarmEviction()
    {
        ContextMenuWindow rootMenu = GetRootMenu();
        if (!ReferenceEquals(rootMenu, this))
        {
            rootMenu.CloseForWarmEviction();
            return;
        }

        CloseDescendantMenus();
        IsManagedByWarmSlot = false;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        CloseDescendantMenus();
        ContextMenuWindow? parentMenu = _parentMenu;
        if (parentMenu != null && ReferenceEquals(parentMenu._childMenu, this))
        {
            parentMenu._childMenu = null;
            parentMenu._childMenuOwner?.SetSubmenuOpen(false);
            parentMenu._childMenuOwner = null;
        }

        UIContentGeneration? contentGeneration = Interlocked.Exchange(ref _contentGeneration, value: null);
        try
        {
            Content = null;
        }
        finally
        {
            contentGeneration?.Dispose();
            _scrollViewer = null;
            _menuRoot = null;
            _windowResources.Dispose();
            WarmDismissed = null;
            base.OnClosed(e);
        }
    }

    // An activated menu with no selected row parks focus on its root, so the first selection key reaches the map
    private void OnActivated(object? sender, EventArgs e)
    {
        Border? menuRoot = _menuRoot;
        if (menuRoot == null || IsKeyboardFocusWithin) return;

        menuRoot.Focus();
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        ContextMenuWindow rootMenu = GetRootMenu();
        if (rootMenu._closedFromSelection || rootMenu._deactivationCheckPending) return;

        rootMenu._deactivationCheckPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            rootMenu._deactivationCheckPending = false;
            if (rootMenu._closed || rootMenu._closedFromSelection || rootMenu.IsAnyMenuActive()) return;
            if (!rootMenu.ShouldDismissAfterDeactivation()) return;

            rootMenu._closedFromDeactivation = true;
            rootMenu.DismissForWarmCache();
        }, DispatcherPriority.Input);
    }

    /// <summary>Lets derived menu controls retain ownership during a deferred deactivation check.</summary>
    protected virtual bool ShouldDismissAfterDeactivation() => true;

    private static int ResolveSystemSubmenuShowDelayMilliseconds()
    {
        if (OperatingSystem.IsWindows() &&
            User32.SystemParametersInfo(User32.SPI_GETMENUSHOWDELAY, uiParam: 0, out int delayMilliseconds, fWinIni: 0))
            return Math.Clamp(delayMilliseconds, min: 0, TimeConstants.TrayMenuSubmenuShowDelayMaxMs);

        return TimeConstants.TrayMenuSubmenuShowDelayDefaultMs;
    }

    private int ResolveSubmenuShowDelayMilliseconds() =>
        _options.ContextMenuSettings?.UseSystemSubmenuShowDelay == true
            ? SystemSubmenuShowDelayMilliseconds
            : Math.Clamp(
                _options.ContextMenuSettings?.SubmenuShowDelayMs ?? TimeConstants.TrayMenuSubmenuShowDelayDefaultMs,
                TimeConstants.TrayMenuSubmenuShowDelayMinMs,
                TimeConstants.TrayMenuSubmenuShowDelayMaxMs);

    private CornerRadius ResolveCornerRadius(CornerRadius roundedRadius) =>
        _options.Rounded ? roundedRadius : new CornerRadius(0);

    /// <summary>
    /// Lays out a row's content at the height of a sizing control instead of its own, centered vertically; a content
    /// taller than the sizing control overhangs it instead of growing the row.
    /// </summary>
    private sealed class TextRowHeightPanel : Panel
    {
        private readonly Control _sizing;
        private readonly Control _content;

        public TextRowHeightPanel(Control sizing, Control content)
        {
            _sizing = sizing;
            _content = content;
            Children.Add(sizing);
            Children.Add(content);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            _sizing.Measure(availableSize);
            _content.Measure(availableSize);
            return new Size(_content.DesiredSize.Width, _sizing.DesiredSize.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            _sizing.Arrange(new Rect(finalSize));
            double contentHeight = _content.DesiredSize.Height;
            _content.Arrange(new Rect(x: 0, (finalSize.Height - contentHeight) / 2, finalSize.Width, contentHeight));
            return finalSize;
        }
    }

    private sealed class ContextMenuItemControl : Border, IDisposable
    {
        private readonly ContextMenuEntry _entry;
        private readonly ContextMenuWindowOptions _options;
        private readonly Border _itemBorder;
        private readonly CheckBox? _checkBox;

        // Runs the entry; the flag is true for a key press, which also enters a submenu
        private readonly Action<ContextMenuItemControl, ContextMenuEntry, bool> _invoke;
        private readonly Action<ContextMenuItemControl, ContextMenuEntry, bool> _itemHoverChanged;
        private readonly Action<bool>? _hoverChanged;
        private bool _isPointerOver;
        private bool _isSubmenuOpen;
        private bool _isKeyboardSelected;
        private bool _disposed;

        public ContextMenuItemControl(
            ContextMenuEntry entry,
            ContextMenuWindowOptions options,
            Action<ContextMenuItemControl, ContextMenuEntry, bool> invoke,
            Action<ContextMenuItemControl, ContextMenuEntry, bool> itemHoverChanged)
        {
            _entry = entry;
            _options = options;
            // A disabled row keeps its hover and selection but never runs: Win32 leaves the menu open on such a click
            _invoke = entry.IsEnabled ? invoke : static (_, _, _) => { };
            _itemHoverChanged = itemHoverChanged;
            _hoverChanged = entry.HoverChanged;
            Background = Brushes.Transparent;
            Cursor = entry.IsEnabled ? TrayAppDotNETCursors.Hand : null;
            Focusable = true;
            if (!string.IsNullOrEmpty(entry.ToolTip))
                TrayAppDotNETToolTip.SetTip(this, entry.ToolTip);

            Control content;
            if (entry.IsChecked is { } isChecked)
            {
                _checkBox = BuildCheckBox(entry, options, isChecked);
                // An unseen text row label sets the height, so the check row is exactly as tall as the text rows
                Control sizingLabel = BuildContent(entry with { IsChecked = null }, options);
                sizingLabel.Opacity = 0;
                sizingLabel.IsHitTestVisible = false;
                content = new TextRowHeightPanel(sizingLabel, _checkBox);
            }
            else
                content = BuildContent(entry, options);

            _itemBorder = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = ResolveCornerRadius(options, options.ItemCornerRadius),
                Padding = options.ItemPadding,
                Margin = options.ItemMargin,
                MinHeight = double.IsFinite(options.ItemHeight) ? options.ItemHeight : 0,
                MinWidth = options.ItemMinWidth,
                Child = content
            };

            Grid layout = new();
            layout.RowDefinitions.Add(
                new RowDefinition(new GridLength(entry.HasTopRule ? RowRuleSpacing : options.RowSpacing)));
            layout.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            layout.RowDefinitions.Add(
                new RowDefinition(new GridLength(entry.HasBottomRule ? RowRuleSpacing : options.RowSpacing)));
            layout.RowDefinitions.Add(new RowDefinition(new GridLength(entry.HasBottomRule ? RuleHeight : 0)));

            Grid.SetRow(_itemBorder, value: 1);
            layout.Children.Add(_itemBorder);

            Border rule = new()
            {
                Height = RuleHeight,
                Background = TrayAppDotNETSettingsUI.Brush(options.SeparatorColor ?? options.Palette.Border),
                Margin = RuleMargin,
                IsVisible = entry.HasBottomRule
            };
            Grid.SetRow(rule, value: 3);
            layout.Children.Add(rule);

            Child = layout;

            PointerEntered += OnPointerEntered;
            PointerMoved += OnPointerMoved;
            PointerExited += OnPointerExited;
            PointerPressed += OnPointerPressed;
            PointerReleased += OnPointerReleased;
            KeyDown += OnKeyDown;
            GotFocus += OnGotFocus;
            LostFocus += OnLostFocus;

            // Accelerators on the entry's leaf run it like a key press
            this.MapActivation(_ =>
            {
                if (!_disposed) _invoke(this, _entry, arg3: true);
            });
        }

        public ContextMenuEntry Entry => _entry;

        /// <summary>Gets the row's visible highlight, which excludes its rule spacing.</summary>
        public Control Highlight => _itemBorder;

        /// <summary>Flips a check row's box and reports its new state.</summary>
        public void ToggleChecked()
        {
            if (_disposed || _checkBox == null) return;

            bool isChecked = _checkBox.IsChecked != true;
            _checkBox.IsChecked = isChecked;
            _entry.CheckedChanged?.Invoke(isChecked);
        }

        // The row takes the pointer and keys, so the box only shows the state. It starts half as far in as the text of
        // other rows, measured from the menu's visible edge
        private static CheckBox BuildCheckBox(ContextMenuEntry entry, ContextMenuWindowOptions options, bool isChecked)
        {
            double textInset = options.RootBorderThickness.Left
                               + options.RootPadding.Left
                               + options.ItemMargin.Left
                               + options.ItemPadding.Left;
            CheckBox checkBox = new()
            {
                Content = entry.Text,
                IsChecked = isChecked,
                IsHitTestVisible = false,
                Focusable = false,
                MinHeight = 0,
                Margin = new Thickness(-textInset / 2, top: 0, right: 0, bottom: 0),
                // The theme would draw the label in its own font, whose metrics sit it lower than the text rows' labels
                FontFamily = TrayAppDotNETSettingsUI.UIFont,
                FontSize = options.FontSize,
                FontWeight = options.FontWeight,
                Foreground = TrayAppDotNETSettingsUI.Brush(entry.IsEnabled
                    ? options.Palette.Foreground
                    : options.Palette.DisabledForeground),
                VerticalAlignment = VerticalAlignment.Center
            };
            checkBox.TemplateApplied += OnCheckBoxTemplateApplied;
            return checkBox;
        }

        /// <summary>
        /// Shrinks the Fluent box and its glyph, narrows the box column to the box so the label follows at
        /// <see cref="CheckRowLabelGap"/>, and lets the column size to the box: Fluent pins it 32 DIPs tall, which would
        /// make the check row taller than the text rows.
        /// </summary>
        private static void OnCheckBoxTemplateApplied(object? sender, TemplateAppliedEventArgs eventArgs)
        {
            if (sender is not CheckBox checkBox
                || eventArgs.NameScope.Find<Border>("NormalRectangle") is not { } box
                || !double.IsFinite(box.Width))
                return;

            double boxSize = Math.Max(val1: 0, box.Width - CheckRowBoxShrink);
            box.Width = boxSize;
            box.Height = boxSize;
            box.HorizontalAlignment = HorizontalAlignment.Left;
            checkBox.Padding = new Thickness(CheckRowLabelGap, top: 0, right: 0, bottom: 0);
            if (eventArgs.NameScope.Find<Grid>("RootGrid") is { ColumnDefinitions.Count: > 0 } rootGrid)
                rootGrid.ColumnDefinitions[0].Width = new GridLength(boxSize);
            if (box.Parent is not Grid boxColumn) return;

            boxColumn.Height = double.NaN;
            boxColumn.VerticalAlignment = VerticalAlignment.Center;
            foreach (Control child in boxColumn.Children)
            {
                if (child is not Viewbox glyph) continue;
                glyph.Width = boxSize;
                glyph.Height = boxSize;
                glyph.HorizontalAlignment = HorizontalAlignment.Left;
            }
        }

        private static Control BuildContent(ContextMenuEntry entry, ContextMenuWindowOptions options)
        {
            TextBlock label = TrayAppDotNETSettingsUI.Text(entry.Text, options.Palette, options.FontSize);
            if (!entry.IsEnabled)
                label.Foreground = TrayAppDotNETSettingsUI.Brush(options.Palette.DisabledForeground);
            label.FontWeight = options.FontWeight;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            Glyph? trailingGlyphMetadata = entry.SubmenuFactory != null
                ? GlyphCatalog.CHEVRON_RIGHT
                : entry.TrailingGlyphMetadata;
            string? resolvedTrailingGlyph = trailingGlyphMetadata?.Text ?? entry.TrailingGlyph;

            if (entry.LeadingGlyph == null && string.IsNullOrEmpty(resolvedTrailingGlyph))
                return label;

            Grid content = new()
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(new GridLength(
                        entry.LeadingGlyph == null ? 0 : LeadingGlyphColumnWidth)),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(
                        string.IsNullOrEmpty(resolvedTrailingGlyph) ? new GridLength(0) : GridLength.Auto)
                }
            };

            if (entry.LeadingGlyph is { } leadingGlyph)
            {
                TextBlock leadingGlyphText = TrayAppDotNETSettingsUI.Text(
                    string.Empty,
                    options.Palette,
                    LeadingGlyphFontSize);
                GlyphApplicator.ApplyTo(leadingGlyphText, leadingGlyph);
                leadingGlyphText.Margin = LeadingGlyphMargin;
                leadingGlyphText.HorizontalAlignment = HorizontalAlignment.Center;
                leadingGlyphText.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(leadingGlyphText, value: 0);
                content.Children.Add(leadingGlyphText);
            }

            Grid.SetColumn(label, value: 1);
            content.Children.Add(label);

            if (string.IsNullOrEmpty(resolvedTrailingGlyph))
                return content;

            TextBlock trailingGlyphText = TrayAppDotNETSettingsUI.Text(
                resolvedTrailingGlyph,
                options.Palette,
                TrailingGlyphFontSize);
            if (trailingGlyphMetadata != null)
                GlyphApplicator.ApplyTo(trailingGlyphText, trailingGlyphMetadata);
            else
                trailingGlyphText.FontFamily = TrayAppDotNETSettingsUI.IconFont;
            trailingGlyphText.Margin = TrailingGlyphMargin;
            trailingGlyphText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(trailingGlyphText, value: 2);
            content.Children.Add(trailingGlyphText);

            return content;
        }

        private void UpdateVisual()
        {
            Color background = _isPointerOver || _isSubmenuOpen || _isKeyboardSelected
                ? _options.Palette.Hover
                : Colors.Transparent;
            _itemBorder.Background = TrayAppDotNETSettingsUI.Brush(background);
        }

        public void SetSubmenuOpen(bool isOpen)
        {
            if (_disposed || _isSubmenuOpen == isOpen) return;

            _isSubmenuOpen = isOpen;
            UpdateVisual();
        }

        /// <summary>Drops the hover highlight after the keyboard selected another row.</summary>
        public void ClearPointerHover()
        {
            if (_disposed || !_isPointerOver) return;

            _isPointerOver = false;
            UpdateVisual();
            _itemHoverChanged(this, _entry, arg3: false);
            _hoverChanged?.Invoke(false);
        }

        private void OnPointerEntered(object? sender, PointerEventArgs e) => EnterPointerHover();

        private void EnterPointerHover()
        {
            if (_disposed) return;
            _isPointerOver = true;
            UpdateVisual();
            _itemHoverChanged(this, _entry, arg3: true);
            _hoverChanged?.Invoke(true);
        }

        // A row the keyboard selection took the highlight from hovers again once the pointer moves
        private void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            if (!_isPointerOver) EnterPointerHover();
        }

        /// <summary>Hovers or unhovers the row for the pointer over the gap beside it, as if the row reached it.</summary>
        public void SetRelayedPointerOver(bool isOver)
        {
            if (isOver)
            {
                if (!_isPointerOver) EnterPointerHover();
                return;
            }

            // The pointer moved from the gap onto the row itself, which keeps its hover
            if (!IsPointerOver) ClearPointerHover();
        }

        public void RelayPointerPressed(PointerPressedEventArgs e) => OnPointerPressed(this, e);

        public void RelayPointerReleased(PointerReleasedEventArgs e) => OnPointerReleased(this, e);

        private void OnPointerExited(object? sender, PointerEventArgs e) => ClearPointerHover();

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (_disposed || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

            if (!_options.InvokeOnPointerReleased)
                _invoke(this, _entry, arg3: false);

            e.Handled = true;
        }

        private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (_disposed || !_options.InvokeOnPointerReleased || e.InitialPressMouseButton != MouseButton.Left)
                return;

            if (_isPointerOver)
                _invoke(this, _entry, arg3: false);

            e.Handled = true;
        }

        private void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (_disposed) return;
            bool invokesEntry = e.Key is Key.Enter or Key.Space ||
                                (e.Key == Key.Right && _entry.SubmenuFactory != null);
            if (!invokesEntry) return;

            _invoke(this, _entry, arg3: true);
            e.Handled = true;
        }

        // Keyboard focus is the menu's selection; focus taken by the pointer shows through the hover highlight
        private void OnGotFocus(object? sender, FocusChangedEventArgs e)
        {
            if (_disposed || !ReferenceEquals(e.Source, this)) return;

            _isKeyboardSelected = MenuKeyboardSelection.IsKeyboardNavigation(e.NavigationMethod);
            UpdateVisual();
        }

        private void OnLostFocus(object? sender, FocusChangedEventArgs e)
        {
            if (_disposed || !_isKeyboardSelected) return;

            _isKeyboardSelected = false;
            UpdateVisual();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_isPointerOver)
            {
                _itemHoverChanged(this, _entry, arg3: false);
                _hoverChanged?.Invoke(false);
            }

            _isPointerOver = false;
            _isSubmenuOpen = false;
            _isKeyboardSelected = false;
            PointerEntered -= OnPointerEntered;
            PointerMoved -= OnPointerMoved;
            PointerExited -= OnPointerExited;
            PointerPressed -= OnPointerPressed;
            PointerReleased -= OnPointerReleased;
            KeyDown -= OnKeyDown;
            GotFocus -= OnGotFocus;
            LostFocus -= OnLostFocus;
            Cursor = null;
            Child = null;
        }

        private static CornerRadius ResolveCornerRadius(ContextMenuWindowOptions options, CornerRadius roundedRadius) =>
            options.Rounded ? roundedRadius : new CornerRadius(0);
    }
}
