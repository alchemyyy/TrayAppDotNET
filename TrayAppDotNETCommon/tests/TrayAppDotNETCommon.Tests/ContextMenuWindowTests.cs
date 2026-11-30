using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrayAppDotNETCommon.Models;
using TrayAppDotNETCommon.UI;
using TrayAppDotNETCommon.UI.ContextMenus;
using TrayAppDotNETCommon.UI.ControlMapping;
using TrayAppDotNETCommon.UI.Controls;
using TrayAppDotNETCommon.UI.Tray;
using TrayAppDotNETCommon.Visuals;
using Xunit;

namespace TrayAppDotNETCommon.Tests;

public sealed class ContextMenuWindowTests
{
    [Theory]
    [InlineData(3, -1, MenuSelectionMove.Next, 0)]
    [InlineData(3, -1, MenuSelectionMove.Previous, 2)]
    [InlineData(3, -1, MenuSelectionMove.First, 0)]
    [InlineData(3, -1, MenuSelectionMove.Last, 2)]
    [InlineData(3, 1, MenuSelectionMove.Next, 2)]
    [InlineData(3, 1, MenuSelectionMove.Previous, 0)]
    [InlineData(3, 2, MenuSelectionMove.Next, 0)]
    [InlineData(3, 0, MenuSelectionMove.Previous, 2)]
    [InlineData(1, 0, MenuSelectionMove.Next, 0)]
    [InlineData(0, -1, MenuSelectionMove.Next, -1)]
    public void MenuSelectionWrapsAndStartsFromTheEndsLikeWin32Menus(
        int rowCount,
        int currentIndex,
        MenuSelectionMove move,
        int expectedIndex) =>
        Assert.Equal(expectedIndex, MenuKeyboardSelection.ResolveTargetIndex(rowCount, currentIndex, move));

    [Fact]
    public void SelectionKeysMoveTheFocusedRowAndWrapAroundTheMenu() => RunWithMenuMap(() =>
    {
        ContextMenuWindow menu = new(
            [Entry("First"), Entry("Second"), Entry("Third")],
            new ContextMenuWindowOptions { Palette = TestPalettes.Default() });

        try
        {
            ShowActivated(menu);

            // Nothing is selected when the menu opens; Down selects the first row and Up wraps past it
            KeyboardInput.PressKey(menu, Key.Down, PhysicalKey.ArrowDown);
            Assert.Equal(expected: "First", FocusedRowText(menu));
            KeyboardInput.PressKey(menu, Key.Up, PhysicalKey.ArrowUp);
            Assert.Equal(expected: "Third", FocusedRowText(menu));
            KeyboardInput.PressKey(menu, Key.Down, PhysicalKey.ArrowDown);
            Assert.Equal(expected: "First", FocusedRowText(menu));
            KeyboardInput.PressKey(menu, Key.End, PhysicalKey.End);
            Assert.Equal(expected: "Third", FocusedRowText(menu));
            KeyboardInput.PressKey(menu, Key.Home, PhysicalKey.Home);
            Assert.Equal(expected: "First", FocusedRowText(menu));
        }
        finally
        {
            menu.Close();
        }
    });

    [Fact]
    public void SelectionKeysStartFromAMenuOpenedWithNoSelectedRow() => RunWithMenuMap(() =>
    {
        ContextMenuWindow menu = new(
            [Entry("First"), Entry("Second")],
            new ContextMenuWindowOptions { Palette = TestPalettes.Default() });

        try
        {
            ShowActivated(menu);

            KeyboardInput.PressKey(menu, Key.Up, PhysicalKey.ArrowUp);
            Assert.Equal(expected: "Second", FocusedRowText(menu));
        }
        finally
        {
            menu.Close();
        }
    });

    [Fact]
    public void RightEntersASubmenuAndLeftReturnsToItsRow() => RunWithMenuMap(() =>
    {
        ContextMenuWindow menu = new(
            [
                Entry("Open"),
                new ContextMenuEntry(Text: "More", static () => { })
                {
                    SubmenuFactory = static () => [Entry("Inner one"), Entry("Inner two")]
                }
            ],
            new ContextMenuWindowOptions { Palette = TestPalettes.Default() });

        try
        {
            ShowActivated(menu);
            KeyboardInput.PressKey(menu, Key.End, PhysicalKey.End);
            Assert.Equal(expected: "More", FocusedRowText(menu));

            // The submenu positions itself on a posted pass, then takes the selection on its first row
            KeyboardInput.PressKey(menu, Key.Right, PhysicalKey.ArrowRight);
            Dispatcher.UIThread.RunJobs();
            ContextMenuWindow submenu = Assert.IsType<ContextMenuWindow>(Assert.Single(menu.OwnedWindows));
            Assert.Equal(expected: "Inner one", FocusedRowText(submenu));
            KeyboardInput.PressKey(submenu, Key.Down, PhysicalKey.ArrowDown);
            Assert.Equal(expected: "Inner two", FocusedRowText(submenu));

            KeyboardInput.PressKey(submenu, Key.Left, PhysicalKey.ArrowLeft);
            Assert.False(submenu.IsVisible);
            Assert.Equal(expected: "More", FocusedRowText(menu));
        }
        finally
        {
            menu.Close();
        }
    });

    [Fact]
    public void ACheckRowAboveTheAnchorOpensItsSubmenuLevelWithTheOwnerAndAsTallAsTextRows() =>
        RunWithMenuMap(() =>
        {
            ContextMenuWindow menu = new(
                [
                    Entry("Open"),
                    new ContextMenuEntry(Text: "More", static () => { })
                    {
                        HasTopRule = true,
                        SubmenuFactory = static () =>
                        [
                            new ContextMenuEntry(Text: "Apply", static () => { })
                            {
                                IsChecked = false, PrecedesSubmenuAnchor = true, HasBottomRule = true
                            },
                            Entry("Inner one") with { HasTopRule = true },
                            Entry("Inner two")
                        ]
                    }
                ],
                new ContextMenuWindowOptions { Palette = TestPalettes.Default() });

            try
            {
                // Clear of the work area's top, which would push a submenu that extends above its owner down
                ShowActivated(menu);
                menu.Position = new PixelPoint(x: 200, y: 300);
                KeyboardInput.PressKey(menu, Key.End, PhysicalKey.End);
                KeyboardInput.PressKey(menu, Key.Right, PhysicalKey.ArrowRight);
                Dispatcher.UIThread.RunJobs();
                ContextMenuWindow submenu = Assert.IsType<ContextMenuWindow>(Assert.Single(menu.OwnedWindows));

                Border owner = RowHighlight(menu, "More");
                Border anchor = RowHighlight(submenu, "Inner one");
                Border checkRow = Assert.Single(submenu.GetVisualDescendants().OfType<CheckBox>())
                    .GetVisualAncestors().OfType<Border>().First();
                Assert.Equal(owner.PointToScreen(default).Y, anchor.PointToScreen(default).Y);
                Assert.True(checkRow.PointToScreen(default).Y < owner.PointToScreen(default).Y);
                Assert.Equal(anchor.Bounds.Height, checkRow.Bounds.Height, precision: 3);

                // The theme's box is 20 DIPs; the check row's is 4 smaller, with its label 7 after it
                Border box = submenu.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NormalRectangle");
                Assert.Equal(expected: 16, box.Bounds.Width, precision: 3);
                Assert.Equal(expected: 16, box.Bounds.Height, precision: 3);
                AccessText checkLabel = Assert.Single(submenu.GetVisualDescendants().OfType<AccessText>());
                Assert.Equal(
                    expected: 7,
                    checkLabel.TranslatePoint(default, box)!.Value.X - box.Bounds.Width,
                    precision: 3);

                // The check row's label sits where a text row's label does
                TextBlock anchorLabel = anchor.GetVisualDescendants().OfType<TextBlock>().First();
                Assert.Equal(anchorLabel.FontFamily, checkLabel.FontFamily);
                Assert.Equal(
                    anchorLabel.TranslatePoint(default, anchor)!.Value.Y,
                    checkLabel.TranslatePoint(default, checkRow)!.Value.Y,
                    precision: 3);

                // One device pixel separates the menus' visible edges
                Border parentRoot = MenuRoot(menu);
                Border submenuRoot = MenuRoot(submenu);
                Assert.Equal(
                    parentRoot.PointToScreen(new Point(parentRoot.Bounds.Width, y: 0)).X + 1,
                    submenuRoot.PointToScreen(default).X);

                // The pointer over the gap hovers the row level with it
                double anchorMiddle = anchor.TranslatePoint(new Point(x: 0, anchor.Bounds.Height / 2), submenu)!.Value.Y;
                submenu.MouseMove(new Point(x: 0.5, anchorMiddle));
                Assert.Equal(
                    TestPalettes.Default().Hover,
                    Assert.IsAssignableFrom<ISolidColorBrush>(anchor.Background).Color);
            }
            finally
            {
                menu.Close();
            }
        }, useFluentTheme: true);

    [Fact]
    public void TrailingGlyphMetadataAppliesFontWeightAndTransform() =>
        AvaloniaTestHost.Run(() =>
        {
            const string GlyphText = "\uE73E";
            Glyph trailingGlyph = Glyph.MDL2(
                GlyphText,
                FontWeight.Bold,
                translateX: 1);
            ContextMenuWindow menu = new(
                [
                    new ContextMenuEntry(Text: "Selected", static () => { }) { TrailingGlyphMetadata = trailingGlyph }
                ],
                new ContextMenuWindowOptions { Palette = TestPalettes.Default() });

            try
            {
                menu.Show();
                menu.UpdateLayout();
                TextBlock glyphText = Assert.Single(
                    menu.GetVisualDescendants().OfType<TextBlock>(),
                    textBlock => textBlock.Text == GlyphText);

                Assert.Equal(
                    TADNFontResolver.ResolveFontFamily(TADNFont.SegoeMDL2Assets),
                    glyphText.FontFamily);
                Assert.Equal(FontWeight.Bold, glyphText.FontWeight);
                Assert.IsType<TransformGroup>(glyphText.RenderTransform);
            }
            finally
            {
                menu.Close();
            }
        });

    [Fact]
    public void WarmTrayMenuReshowsOpaqueAtItsFinalPositionBeforeTheNextRender() =>
        AvaloniaTestHost.RunAsync(async () =>
        {
            using TrayAppDotNETShellTrayIcon trayIcon = new(
                Guid.NewGuid().ToString(),
                nameof(ContextMenuWindowTests));
            ContextMenuWindow menu = new(
                [new ContextMenuEntry(Text: "Settings", static () => { })],
                new ContextMenuWindowOptions { Palette = TestPalettes.Default() }) { IsManagedByWarmSlot = true };

            try
            {
                menu.ShowAt(trayIcon, new PixelPoint(x: 400, y: 300), TrayAppDotNETContextMenuPosition.Classic);
                Assert.Equal(expected: 0d, menu.Opacity);

                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ContextIdle);
                Assert.Equal(expected: 1d, menu.Opacity);

                menu.DismissForWarmCache();
                Assert.False(menu.IsVisible);

                PixelPoint secondCursor = new(x: 600, y: 200);
                menu.ShowAt(trayIcon, secondCursor, TrayAppDotNETContextMenuPosition.Classic);

                Assert.True(menu.IsVisible);
                Assert.Equal(expected: 1d, menu.Opacity);
                Assert.Equal(secondCursor, menu.Position);
            }
            finally
            {
                menu.Close();
            }
        });

    [Fact]
    public void OverlayPositionUsesSpaceBelowTopMountedAnchor()
    {
        PixelRect containingBounds = new(x: 100, y: 100, width: 350, height: 500);
        PixelRect anchorBounds = new(x: 210, y: 100, width: 37, height: 38);
        PixelSize menuSize = new(width: 180, height: 80);

        PixelPoint position = ContextMenuWindow.ResolveOverlayPosition(
            containingBounds,
            anchorBounds,
            menuSize);

        Assert.Equal(new PixelPoint(x: 210, y: 138), position);
        Assert.Equal(
            containingBounds.Bottom - anchorBounds.Bottom,
            ContextMenuWindow.ResolveOverlayAvailableHeight(containingBounds, anchorBounds));
    }

    [Fact]
    public void OverlayPositionUsesSpaceAboveBottomMountedAnchorAndStaysInsideFlyout()
    {
        PixelRect containingBounds = new(x: 100, y: 100, width: 350, height: 500);
        PixelRect anchorBounds = new(x: 430, y: 562, width: 37, height: 38);
        PixelSize menuSize = new(width: 180, height: 80);

        PixelPoint position = ContextMenuWindow.ResolveOverlayPosition(
            containingBounds,
            anchorBounds,
            menuSize);

        Assert.Equal(new PixelPoint(x: 270, y: 482), position);
        Assert.Equal(
            anchorBounds.Y - containingBounds.Y,
            ContextMenuWindow.ResolveOverlayAvailableHeight(containingBounds, anchorBounds));
    }

    [Fact]
    public void SubmenuPositionOpensBesideOwnerWhenRightSideHasSpace()
    {
        PixelRect workArea = new(x: 0, y: 0, width: 1000, height: 800);
        PixelRect ownerBounds = new(x: 200, y: 300, width: 160, height: 30);
        PixelSize menuSize = new(width: 180, height: 200);

        PixelPoint position = ContextMenuWindow.ResolveSubmenuPosition(
            workArea,
            ownerBounds,
            menuSize,
            edgePadding: 8);

        Assert.Equal(new PixelPoint(x: 360, y: 300), position);
    }

    [Fact]
    public void SubmenuPositionFlipsLeftAndClampsToBottomEdge()
    {
        PixelRect workArea = new(x: 0, y: 0, width: 1000, height: 800);
        PixelRect ownerBounds = new(x: 900, y: 750, width: 80, height: 30);
        PixelSize menuSize = new(width: 180, height: 200);

        PixelPoint position = ContextMenuWindow.ResolveSubmenuPosition(
            workArea,
            ownerBounds,
            menuSize,
            edgePadding: 8);

        Assert.Equal(new PixelPoint(x: 720, y: 592), position);
    }

    [Fact]
    public void ScreenPointPositionClampsMenuInsideWorkArea()
    {
        PixelRect workArea = new(x: 100, y: 100, width: 500, height: 400);
        PixelSize menuSize = new(width: 180, height: 200);

        PixelPoint insidePosition = ContextMenuWindow.ResolveScreenPointPosition(
            workArea,
            new PixelPoint(x: 250, y: 180),
            menuSize,
            edgePadding: 8);
        PixelPoint clampedPosition = ContextMenuWindow.ResolveScreenPointPosition(
            workArea,
            new PixelPoint(x: 590, y: 490),
            menuSize,
            edgePadding: 8);

        Assert.Equal(new PixelPoint(x: 250, y: 180), insidePosition);
        Assert.Equal(new PixelPoint(x: 412, y: 292), clampedPosition);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(50, 500)]
    [InlineData(100, 1000)]
    public void ScrollHereCentersThumbAtRequestedTrackPoint(double pointerAxis, double expectedOffset)
    {
        double offset = SettingsScrollBar.CalculateScrollHereOffset(
            pointerAxis,
            trackLength: 100,
            buttonLength: 10,
            thumbLength: 20,
            maximumOffset: 1000);

        Assert.Equal(expectedOffset, offset);
    }

    [Fact]
    public void ScrollBarContextMenuUsesOrientationSpecificCommands() =>
        AvaloniaTestHost.Run(() =>
        {
            SettingsPalette palette = TestPalettes.Default();
            SettingsScrollBarStyle style = new(
                TrackThickness: 20,
                IdleThumbThickness: 4,
                HoverThumbThickness: 12,
                ThumbEndMargin: 4,
                MinimumThumbLength: 24,
                Colors.Transparent,
                Colors.Gray,
                Colors.LightGray,
                Colors.White,
                Colors.White,
                ShowButtonsOnHover: true);
            ContextMenuWindowOptions options = new() { Palette = palette };
            using SettingsScrollBar verticalScrollBar = new(
                Orientation.Vertical,
                style,
                TrayAppDotNETCursors.Arrow,
                options);
            using SettingsScrollBar horizontalScrollBar = new(
                Orientation.Horizontal,
                style,
                TrayAppDotNETCursors.Arrow,
                options);

            string[] verticalCommands = verticalScrollBar.BuildContextMenuEntries(50)
                .Select(entry => entry.Text)
                .ToArray();
            string[] horizontalCommands = horizontalScrollBar.BuildContextMenuEntries(50)
                .Select(entry => entry.Text)
                .ToArray();

            Assert.Equal(
                ["Scroll Here", "Top", "Bottom", "Page Up", "Page Down", "Scroll Up", "Scroll Down"],
                verticalCommands);
            Assert.Equal(
                [
                    "Scroll Here", "Left Edge", "Right Edge", "Page Left", "Page Right", "Scroll Left",
                    "Scroll Right"
                ],
                horizontalCommands);
        });

    [Fact]
    public void PointerReleaseSelectionKeepsMenuOpenThroughAction() =>
        AvaloniaTestHost.Run(() =>
        {
            bool invoked = false;
            bool wasVisibleDuringAction = false;
            ContextMenuWindow? menu = null;
            menu = new ContextMenuWindow(
                [
                    new ContextMenuEntry(
                        Text: "Add Group Card",
                        () =>
                        {
                            invoked = true;
                            wasVisibleDuringAction = menu!.IsVisible;
                        })
                ],
                new ContextMenuWindowOptions
                {
                    Palette = TestPalettes.Default(), InvokeOnPointerReleased = true, InvokeBeforeClose = true
                });

            try
            {
                menu.Show();
                menu.UpdateLayout();
                Point itemPoint = new(menu.Bounds.Width / 2, menu.Bounds.Height / 2);
                menu.MouseMove(itemPoint, RawInputModifiers.None);
                menu.MouseDown(itemPoint, MouseButton.Left, RawInputModifiers.None);

                Assert.False(invoked);
                Assert.True(menu.IsVisible);

                menu.MouseUp(itemPoint, MouseButton.Left, RawInputModifiers.None);

                Assert.True(invoked);
                Assert.True(wasVisibleDuringAction);
                Assert.True(menu.ClosedFromSelection);
                Assert.False(menu.ClosedFromDeactivation);
                Assert.False(menu.IsVisible);
            }
            finally
            {
                if (menu.IsVisible)
                    menu.Close();
            }
        });

    [Fact]
    public void InlineActionKeepsParentEntryHoveredAcrossPointerTransitions() =>
        AvaloniaTestHost.Run(() =>
        {
            EditableContextMenuWindow menu = new(
                [
                    new EditableContextMenuEntry(Text: "Saved Search 1", static () => { })
                    {
                        SecondaryText = "{Name}=~\"browser\"",
                        TrailingButton = new EditableContextMenuEntryButton(static () => { })
                        {
                            Text = "x", Size = 24, FontSize = 20
                        }
                    }
                ],
                new EditableContextMenuWindowOptions
                {
                    Palette = TestPalettes.Default(), ItemHeight = 32, ItemMinWidth = 260, InvokeOnPointerReleased = true
                });

            try
            {
                menu.Show();
                menu.UpdateLayout();
                SettingsButton deleteButton = menu.GetVisualDescendants()
                    .OfType<SettingsButton>()
                    .Single();
                Assert.Equal(expected: 0d, deleteButton.Opacity);
                Assert.False(deleteButton.IsHitTestVisible);

                Point entryCenter = new(menu.Bounds.Width / 2, menu.Bounds.Height / 2);
                menu.MouseMove(entryCenter, RawInputModifiers.None);
                Assert.Equal(expected: 1d, deleteButton.Opacity);
                Assert.True(deleteButton.IsHitTestVisible);

                Point? deleteCenter = deleteButton.TranslatePoint(
                    new Point(deleteButton.Bounds.Width / 2, deleteButton.Bounds.Height / 2),
                    menu);
                Assert.NotNull(deleteCenter);
                menu.MouseMove(deleteCenter.Value, RawInputModifiers.None);
                menu.MouseMove(entryCenter, RawInputModifiers.None);

                Assert.Equal(expected: 1d, deleteButton.Opacity);
                Assert.True(deleteButton.IsHitTestVisible);
            }
            finally
            {
                if (menu.IsVisible)
                    menu.Close();
            }
        });

    [Fact]
    public void NonDismissingInlineActionCanReplaceEntriesWithoutClosingMenu() =>
        AvaloniaTestHost.Run(() =>
        {
            bool invoked = false;
            EditableContextMenuWindow? menu = null;
            menu = new EditableContextMenuWindow(
                [
                    new EditableContextMenuEntry(Text: "Saved Search 1", static () => { })
                    {
                        TrailingButton = new EditableContextMenuEntryButton(() =>
                        {
                            invoked = true;
                            menu!.ReplaceEntries(
                                [new EditableContextMenuEntry(Text: "Saved Search 2", static () => { })]);
                        }) { DismissMenuOnClick = false }
                    }
                ],
                new EditableContextMenuWindowOptions
                {
                    Palette = TestPalettes.Default(), ItemHeight = 32, ItemMinWidth = 260, InvokeOnPointerReleased = true
                });

            try
            {
                menu.Show();
                menu.UpdateLayout();
                Point entryCenter = new(menu.Bounds.Width / 2, menu.Bounds.Height / 2);
                menu.MouseMove(entryCenter, RawInputModifiers.None);

                SettingsButton actionButton = menu.GetVisualDescendants()
                    .OfType<SettingsButton>()
                    .Single();
                Point? actionCenter = actionButton.TranslatePoint(
                    new Point(actionButton.Bounds.Width / 2, actionButton.Bounds.Height / 2),
                    menu);
                Assert.NotNull(actionCenter);
                menu.MouseDown(actionCenter.Value, MouseButton.Left, RawInputModifiers.None);
                menu.MouseUp(actionCenter.Value, MouseButton.Left, RawInputModifiers.None);
                menu.UpdateLayout();

                Assert.True(invoked);
                Assert.True(menu.IsVisible);
                Assert.False(menu.ClosedFromSelection);
                Assert.DoesNotContain(
                    menu.GetVisualDescendants().OfType<TextBlock>(),
                    textBlock => textBlock.Text == "Saved Search 1");
                Assert.Contains(
                    menu.GetVisualDescendants().OfType<TextBlock>(),
                    textBlock => textBlock.Text == "Saved Search 2");
            }
            finally
            {
                if (menu.IsVisible)
                    menu.Close();
            }
        });

    [Fact]
    public void EnteringAnotherItemClearsPreviousInlineActionHover() =>
        AvaloniaTestHost.Run(() =>
        {
            EditableContextMenuWindow menu = new(
                [
                    Entry("Saved Search 1"),
                    Entry("Saved Search 2")
                ],
                new EditableContextMenuWindowOptions
                {
                    Palette = TestPalettes.Default(),
                    ItemHeight = 32,
                    ItemPadding = default,
                    ItemMargin = default,
                    RootBorderThickness = default,
                    RootPadding = default,
                    RowSpacing = 0,
                    InvokeOnPointerReleased = true
                });

            try
            {
                menu.Show();
                menu.UpdateLayout();
                SettingsButton[] actionButtons =
                [
                    ..
                    menu.GetVisualDescendants().OfType<SettingsButton>()
                ];
                Assert.Equal(expected: 2, actionButtons.Length);

                menu.MouseMove(new Point(menu.Bounds.Width / 2, y: 16), RawInputModifiers.None);
                Assert.Equal(expected: 1d, actionButtons[0].Opacity);
                Assert.Equal(expected: 0d, actionButtons[1].Opacity);

                menu.MouseMove(new Point(menu.Bounds.Width / 2, y: 48), RawInputModifiers.None);
                Assert.Equal(expected: 0d, actionButtons[0].Opacity);
                Assert.Equal(expected: 1d, actionButtons[1].Opacity);
            }
            finally
            {
                if (menu.IsVisible)
                    menu.Close();
            }

            return;

            static EditableContextMenuEntry Entry(string text) =>
                new(text, static () => { }) { TrailingButton = new EditableContextMenuEntryButton(static () => { }) };
        });

    [Fact]
    public void InlineTextEditEnterCommitsWithoutSelectingOrClosing() =>
        AvaloniaTestHost.Run(() =>
        {
            bool entryInvoked = false;
            string committedText = string.Empty;
            EditableContextMenuWindow menu = new(
                [
                    new EditableContextMenuEntry(Text: "Saved Search 1", () => entryInvoked = true)
                    {
                        LeadingButton = new EditableContextMenuEntryButton(static () => { }),
                        InlineTextEdit = new EditableContextMenuInlineTextEdit(text =>
                        {
                            committedText = text;
                            return text.Trim();
                        })
                    }
                ],
                new EditableContextMenuWindowOptions
                {
                    Palette = TestPalettes.Default(), ItemHeight = 32, ItemMinWidth = 260, InvokeOnPointerReleased = true
                });

            try
            {
                menu.Show();
                menu.UpdateLayout();
                Point entryCenter = new(menu.Bounds.Width / 2, menu.Bounds.Height / 2);
                menu.MouseMove(entryCenter, RawInputModifiers.None);

                SettingsButton renameButton = menu.GetVisualDescendants()
                    .OfType<SettingsButton>()
                    .Single();
                Point? renameCenter = renameButton.TranslatePoint(
                    new Point(renameButton.Bounds.Width / 2, renameButton.Bounds.Height / 2),
                    menu);
                Assert.NotNull(renameCenter);
                menu.MouseDown(renameCenter.Value, MouseButton.Left, RawInputModifiers.None);
                menu.MouseUp(renameCenter.Value, MouseButton.Left, RawInputModifiers.None);

                TextBox editor = menu.GetVisualDescendants().OfType<TextBox>().Single();
                Assert.True(editor.IsVisible);
                editor.Text = "  Browsers  ";
                editor.Focus();
                menu.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, keySymbol: null);

                Assert.Equal(expected: "  Browsers  ", committedText);
                Assert.False(editor.IsVisible);
                Assert.False(entryInvoked);
                Assert.True(menu.IsVisible);
                Assert.False(menu.ClosedFromSelection);
            }
            finally
            {
                if (menu.IsVisible)
                    menu.Close();
            }
        });

    [Fact]
    public void InlineTextEditClickOutCommitsAndConsumesTheSelection() =>
        AvaloniaTestHost.Run(() =>
        {
            int selectedEntryIndex = -1;
            string committedText = string.Empty;
            EditableContextMenuWindow menu = new(
                [
                    new EditableContextMenuEntry(Text: "Saved Search 1", () => selectedEntryIndex = 0)
                    {
                        LeadingButton = new EditableContextMenuEntryButton(static () => { }),
                        InlineTextEdit = new EditableContextMenuInlineTextEdit(text =>
                        {
                            committedText = text;
                            return text;
                        })
                    },
                    new EditableContextMenuEntry(Text: "Saved Search 2", () => selectedEntryIndex = 1)
                ],
                new EditableContextMenuWindowOptions
                {
                    Palette = TestPalettes.Default(),
                    ItemHeight = 32,
                    ItemPadding = default,
                    ItemMargin = default,
                    RootBorderThickness = default,
                    RootPadding = default,
                    RowSpacing = 0,
                    ItemMinWidth = 260,
                    InvokeOnPointerReleased = true
                });

            try
            {
                menu.Show();
                menu.UpdateLayout();
                menu.MouseMove(new Point(menu.Bounds.Width / 2, y: 16), RawInputModifiers.None);

                SettingsButton renameButton = menu.GetVisualDescendants()
                    .OfType<SettingsButton>()
                    .Single();
                Point? renameCenter = renameButton.TranslatePoint(
                    new Point(renameButton.Bounds.Width / 2, renameButton.Bounds.Height / 2),
                    menu);
                Assert.NotNull(renameCenter);
                menu.MouseDown(renameCenter.Value, MouseButton.Left, RawInputModifiers.None);
                menu.MouseUp(renameCenter.Value, MouseButton.Left, RawInputModifiers.None);

                TextBox editor = menu.GetVisualDescendants().OfType<TextBox>().Single();
                editor.Text = "Browsers";
                Point secondEntryCenter = new(menu.Bounds.Width / 2, y: 48);
                menu.MouseMove(secondEntryCenter, RawInputModifiers.None);
                menu.MouseDown(secondEntryCenter, MouseButton.Left, RawInputModifiers.None);
                menu.MouseUp(secondEntryCenter, MouseButton.Left, RawInputModifiers.None);

                Assert.Equal(expected: "Browsers", committedText);
                Assert.Equal(expected: -1, selectedEntryIndex);
                Assert.True(menu.IsVisible);
                Assert.False(menu.ClosedFromSelection);
            }
            finally
            {
                if (menu.IsVisible)
                    menu.Close();
            }
        });

    private static ContextMenuEntry Entry(string text) => new(text, static () => { });

    // Shows a menu activated, as a tray menu opens, so it takes the keys the way it does on the desktop. The headless
    // platform raises Activated from a posted job; running it here parks focus on the menu before the first key, so a
    // menu that did not take the keyboard fails here instead of as a wrong selection
    private static void ShowActivated(ContextMenuWindow menu)
    {
        AvaloniaTestHost.ShowActivated(menu);
        Assert.True(menu.IsKeyboardFocusWithin);
    }

    // The focused row is the menu's selection; a row's only text block carries its entry text
    private static string? FocusedRowText(TopLevel topLevel) =>
        topLevel.FocusManager?.GetFocusedElement() is Visual focused
            ? focused.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text
            : null;

    // A text row's label sits directly in the row's highlight
    private static Border RowHighlight(TopLevel topLevel, string text) =>
        topLevel.GetVisualDescendants().OfType<TextBlock>().First(label => label.Text == text)
            .GetVisualAncestors().OfType<Border>().First();

    // The menu's visible frame holds its rows' scroll viewer
    private static Border MenuRoot(TopLevel topLevel) =>
        topLevel.GetVisualDescendants().OfType<ScrollViewer>().First()
            .GetVisualAncestors().OfType<Border>().First();

    // A menu tags itself with the ContextMenu template root, which resolves only through an app map that instantiates
    // the template, as every app's tray menu does
    private static void RunWithMenuMap(Action test, bool useFluentTheme = false)
    {
        Action registeredTest = () =>
        {
            ControlMapCatalog.Register(new ContextMenuTestMap());
            try
            {
                test();
            }
            finally
            {
                ControlMapCatalog.Unregister(ContextMenuTestMap.TestMapName);
            }
        };
        if (useFluentTheme)
            AvaloniaTestHost.RunWithFluentTheme(registeredTest);
        else
            AvaloniaTestHost.Run(registeredTest);
    }

    // An app map with one menu surface instantiating the common ContextMenu template
    private sealed class ContextMenuTestMap : UI.ControlMapping.ControlMap
    {
        public const string TestMapName = "ContextMenuWindowTests";

        public ContextMenuTestMap() : base(TestMapName) =>
            Children.Add(new Surface { ID = "TrayMenu", Kind = SurfaceKind.Popup, Template = "ContextMenu" });
    }
}
