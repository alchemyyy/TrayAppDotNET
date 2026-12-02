using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using TrayAppDotNETCommon.Localization;
using TrayAppDotNETCommon.UI.ControlMapping;
using TrayAppDotNETCommon.UI.Debugging;
using TrayAppDotNETCommon.UI.Settings;
using TrayAppDotNETCommon.Visuals;

namespace TrayAppDotNETCommon.UI.Controls;

internal static class SettingsCardsLayout
{
    private static CardsResources AXAMLResources => CardsResources.Current;

    public static double NumberBoxWidth => AXAMLResources.AxamlSettingsCards.NumberBoxWidth;
    public static double ResetButtonSpacing => AXAMLResources.AxamlSettingsCards.ResetButtonSpacing;
    public static Thickness RightControlMargin => AXAMLResources.AxamlSettingsCards.RightControlMargin;
    public static Thickness CardPadding => AXAMLResources.AxamlSettingsCards.CardPadding;
    public static Thickness CardMargin => AXAMLResources.AxamlSettingsCards.CardMargin;
    public static double ControlDisabledOpacity => AXAMLResources.AxamlSettingsCards.ControlDisabledOpacity;
    public static double ProgressBarHeight => AXAMLResources.AxamlSettingsCards.ProgressBarHeight;
    public static Thickness ProgressRowMargin => AXAMLResources.AxamlSettingsCards.ProgressRowMargin;
    public static Thickness ProgressStatusMargin => AXAMLResources.AxamlSettingsCards.ProgressStatusMargin;
    public static Thickness SubOptionMargin => AXAMLResources.AxamlSettingsCards.SubOptionMargin;
    public static Thickness ToggleListRowsMargin => AXAMLResources.AxamlSettingsCards.ToggleListRowsMargin;
    public static Thickness ToggleListRowMargin => AXAMLResources.AxamlSettingsCards.ToggleListRowMargin;
    public static double ToggleListMoveButtonWidth => AXAMLResources.AxamlSettingsCards.ToggleListMoveButtonWidth;
    public static Thickness ToggleListMoveButtonPadding =>
        AXAMLResources.AxamlSettingsCards.ToggleListMoveButtonPadding;
    public static double ToggleListMoveButtonSpacing => AXAMLResources.AxamlSettingsCards.ToggleListMoveButtonSpacing;
}

/// <summary>
/// A row of <see cref="TrayAppDotNETSettingsCards.ToggleListCard"/>: an item the user includes or not.
/// </summary>
public sealed record TrayAppDotNETToggleListItem(string Key, string Text, bool IsIncluded);

public static class TrayAppDotNETSettingsCards
{
    /// <summary>
    /// Marks a custom settings card or row so stitched search results can filter it independently; its first text is
    /// its title.
    /// </summary>
    public static T RegisterSearchCard<T>(T card, params string[] searchKeywords)
        where T : Control
    {
        ArgumentNullException.ThrowIfNull(card);
        SettingsSearchMetadata.Mark(card, SettingsSearchRole.Card);
        return SettingsSearchMetadata.AddSearchKeywords(card, searchKeywords);
    }

    public static StackPanel PageStack(string title, SettingsPalette palette)
    {
        StackPanel stack = new() { Background = TrayAppDotNETSettingsUI.Brush(palette.Background) };
        stack.Children.Add(TrayAppDotNETSettingsUI.SectionHeader(title, palette));
        DebugUIProvenance.RecordBuilder(stack);
        return stack;
    }

    public static SettingsButton Button(string text, SettingsPalette palette, CornerRadius cornerRadius)
    {
        SettingsButton button = TrayAppDotNETSettingsUI.Button(text, palette);
        button.CornerRadius = cornerRadius;
        DebugUIProvenance.RecordBuilder(button);
        return button;
    }

    /// <summary>Creates a settings card button whose label uses glyph metadata.</summary>
    public static SettingsButton Button(Glyph glyph, SettingsPalette palette, CornerRadius cornerRadius)
    {
        SettingsButton button = TrayAppDotNETSettingsUI.Button(glyph, palette);
        button.CornerRadius = cornerRadius;
        DebugUIProvenance.RecordBuilder(button);
        return button;
    }

    public static Border BoolCard(
        string title,
        string description,
        bool value,
        Action<bool> set,
        SettingsPalette palette,
        CornerRadius cardRadius,
        Action save,
        Action? afterSave = null,
        IReadOnlyList<string>? searchKeywords = null,
        ControlMapNodeID? node = null)
    {
        SettingsToggle toggle = TrayAppDotNETSettingsUI.Toggle(palette, value, (_, enabled) =>
        {
            set(enabled);
            save();
            afterSave?.Invoke();
        }).MapTo(node);
        return Card(title, description, toggle, palette, cardRadius, searchKeywords);
    }

    public static Border IntCard(
        string title,
        string description,
        int value,
        int min,
        int max,
        Action<int> set,
        SettingsPalette palette,
        CornerRadius cardRadius,
        Action save,
        string suffix = "",
        IReadOnlyList<string>? searchKeywords = null,
        ControlMapNodeID? node = null)
    {
        SettingsNumberBox input = TrayAppDotNETSettingsUI.NumberBox(
            palette,
            value,
            min,
            max,
            SettingsCardsLayout.NumberBoxWidth,
            suffix).MapTo(node);
        input.ValueChanged += (_, e) =>
        {
            if (!e.NewValue.HasValue) return;
            set((int)e.NewValue.Value);
            save();
        };
        return Card(title, description, input, palette, cardRadius, searchKeywords);
    }

    public static Border DoubleCard(
        string title,
        string description,
        double value,
        double min,
        double max,
        Action<double> set,
        SettingsPalette palette,
        CornerRadius cardRadius,
        Action save,
        string suffix = "",
        IReadOnlyList<string>? searchKeywords = null,
        int decimalPlaces = 1,
        double step = 0.1,
        ControlMapNodeID? node = null)
    {
        SettingsNumberBox input = new SettingsNumberBox(
            palette,
            value,
            min,
            max,
            SettingsCardsLayout.NumberBoxWidth,
            suffix,
            decimalPlaces) { Step = step, WheelStep = step }.MapTo(node);
        input.ValueChanged += (_, eventArgs) =>
        {
            if (!eventArgs.NewValue.HasValue) return;
            set(eventArgs.NewValue.Value);
            save();
        };
        return Card(title, description, input, palette, cardRadius, searchKeywords);
    }

    /// <summary>
    /// Builds a numeric card whose Reset button returns the value to a target read on demand, which may change.
    /// Call <see cref="SettingsResettableNumber.Refresh"/> when the value or the target changes outside the card.
    /// </summary>
    public static Border ResettableDoubleCard(
        string title,
        string description,
        Func<double> read,
        Action<double> set,
        Func<double> readResetValue,
        double min,
        double max,
        SettingsPalette palette,
        CornerRadius cardRadius,
        CornerRadius buttonRadius,
        Action save,
        string resetText,
        out SettingsResettableNumber resettableNumber,
        string suffix = "",
        IReadOnlyList<string>? searchKeywords = null,
        int decimalPlaces = 1,
        double step = 0.1,
        ControlMapNodeID? node = null)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(readResetValue);
        ArgumentNullException.ThrowIfNull(save);

        SettingsNumberBox input = new(
            palette,
            read(),
            min,
            max,
            SettingsCardsLayout.NumberBoxWidth,
            suffix,
            decimalPlaces) { Step = step, WheelStep = step };
        input.MapTo(ControlMap.ResettableNumberCard.Value);
        SettingsButton resetButton = Button(resetText, palette, buttonRadius)
            .MapTo(ControlMap.ResettableNumberCard.Reset);
        SettingsResettableNumber number = new(input, resetButton, read, readResetValue, decimalPlaces);
        input.ValueChanged += (_, eventArgs) =>
        {
            // A sync from settings may round the shown value; writing that back would change the setting
            if (eventArgs.NewValue is not { } value || number.IsRefreshing) return;

            if (read() != value)
            {
                set(value);
                save();
            }

            number.RefreshResetButton();
        };
        resetButton.Click += (_, _) => input.Value = readResetValue();
        number.RefreshResetButton();
        resettableNumber = number;

        StackPanel controls = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = SettingsCardsLayout.ResetButtonSpacing,
            Children = { input, resetButton }
        };

        // A ResettableNumberCard instance; the caller's id tells its instances apart
        return Card(title, description, controls, palette, cardRadius, searchKeywords).MapTo(node);
    }

    public static Border ComboCard(
        string title,
        string description,
        IReadOnlyList<(string Tag, string Text)> items,
        string selectedTag,
        Action<string> set,
        SettingsPalette palette,
        CornerRadius cardRadius,
        Action save,
        Action? afterSave = null,
        bool autoSizeToText = false,
        SettingsComboBoxAutoSizeMode autoSizeMode = SettingsComboBoxAutoSizeMode.LongestItem,
        IReadOnlyList<string>? searchKeywords = null,
        ControlMapNodeID? node = null)
    {
        SettingsComboBox combo = TrayAppDotNETSettingsUI.ComboBox(
            palette,
            autoSizeToText: autoSizeToText,
            autoSizeMode: autoSizeMode).MapTo(node);
        foreach ((string tag, string text) in items)
            combo.Items.Add(TrayAppDotNETSettingsUI.ComboItem(tag, text, palette));
        TrayAppDotNETSettingsUI.SelectComboByTag(combo, selectedTag);
        combo.SelectionChanged += (_, _) =>
        {
            string? tag = TrayAppDotNETSettingsUI.SelectedTag(combo);
            if (string.IsNullOrEmpty(tag)) return;
            set(tag);
            save();
            afterSave?.Invoke();
        };
        return Card(title, description, combo, palette, cardRadius, searchKeywords);
    }

    public static Border Card(
        string title,
        string description,
        Control? rightControl,
        SettingsPalette palette,
        CornerRadius cardRadius,
        IReadOnlyList<string>? searchKeywords = null)
    {
        StackPanel text = new()
        {
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.Children.Add(TrayAppDotNETSettingsUI.TitleText(title, palette));
        if (!string.IsNullOrEmpty(description))
            text.Children.Add(TrayAppDotNETSettingsUI.DescriptionText(description, palette));
        DebugUIProvenance.RecordBuilder(text);

        Grid grid = new();
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star) { MinWidth = 0 });
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.Children.Add(text);

        if (rightControl != null)
        {
            rightControl.VerticalAlignment = VerticalAlignment.Center;
            rightControl.Margin = SettingsCardsLayout.RightControlMargin;
            Grid.SetColumn(rightControl, value: 1);
            DebugUIProvenance.RecordBuilder(rightControl);
            grid.Children.Add(rightControl);
        }

        Border card = RawCard(grid, palette, cardRadius);
        return SettingsSearchMetadata.MarkCard(card, title, searchKeywords);
    }

    public static Border RawCard(
        Control content,
        SettingsPalette palette,
        CornerRadius cardRadius,
        IReadOnlyList<string>? searchKeywords = null)
    {
        Border card = new()
        {
            Background = TrayAppDotNETSettingsUI.Brush(palette.CardBackground),
            CornerRadius = cardRadius,
            Padding = SettingsCardsLayout.CardPadding,
            Margin = SettingsCardsLayout.CardMargin,
            Child = content
        };
        TrayAppDotNETSettingsUI.ApplyDisabledOpacity(card, SettingsCardsLayout.ControlDisabledOpacity);
        SettingsSearchMetadata.Mark(card, SettingsSearchRole.Card);
        DebugUIProvenance.RecordBuilder(card);
        return SettingsSearchMetadata.AddSearchKeywords(card, searchKeywords);
    }

    /// <summary>
    /// Builds a card whose description text can be updated later.
    /// An optional control is stacked under the description inside the text column.
    /// </summary>
    public static Border MutableCard(
        string title,
        string description,
        Control? rightControl,
        SettingsPalette palette,
        CornerRadius cardRadius,
        out TextBlock descriptionText,
        IReadOnlyList<string>? searchKeywords = null,
        Control? belowDescription = null)
    {
        StackPanel text = new()
        {
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.Children.Add(TrayAppDotNETSettingsUI.TitleText(title, palette));
        descriptionText = TrayAppDotNETSettingsUI.DescriptionText(description, palette);
        descriptionText.IsVisible = !string.IsNullOrEmpty(description);
        DebugUIProvenance.RecordBuilder(descriptionText);
        text.Children.Add(descriptionText);
        if (belowDescription != null)
        {
            DebugUIProvenance.RecordBuilder(belowDescription);
            text.Children.Add(belowDescription);
        }

        DebugUIProvenance.RecordBuilder(text);

        Grid grid = new();
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star) { MinWidth = 0 });
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.Children.Add(text);
        if (rightControl != null)
        {
            rightControl.VerticalAlignment = VerticalAlignment.Center;
            rightControl.Margin = SettingsCardsLayout.RightControlMargin;
            Grid.SetColumn(rightControl, value: 1);
            DebugUIProvenance.RecordBuilder(rightControl);
            grid.Children.Add(rightControl);
        }

        Border card = RawCard(grid, palette, cardRadius);
        return SettingsSearchMetadata.MarkCard(card, title, searchKeywords);
    }

    /// <summary>
    /// A card listing items under its description, each with a toggle that includes it, such as the targets a held
    /// hotkey selects between. With <paramref name="moved"/> every row also gets Move up and Move down buttons, and the
    /// rows keep the order the user gives them. A change goes through <paramref name="included"/> (key, included) or
    /// <paramref name="moved"/> (old index, new index) and is saved at once. The item texts are search keywords too.
    /// </summary>
    public static Border ToggleListCard(
        string title,
        string description,
        IReadOnlyList<TrayAppDotNETToggleListItem> items,
        Action<string, bool> included,
        Action<int, int>? moved,
        SettingsPalette palette,
        CornerRadius cardRadius,
        CornerRadius buttonRadius,
        Action save,
        IReadOnlyList<string>? searchKeywords = null,
        ControlMapNodeID? node = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(included);
        ArgumentNullException.ThrowIfNull(save);

        List<TrayAppDotNETToggleListItem> rows = [.. items];
        StackPanel rowPanel = new() { Margin = SettingsCardsLayout.ToggleListRowsMargin };
        BuildRows(focusIndex: -1, focusMovesUp: false, focusMethod: null);

        StackPanel content = new();
        content.Children.Add(TrayAppDotNETSettingsUI.TitleText(title, palette));
        if (!string.IsNullOrEmpty(description))
            content.Children.Add(TrayAppDotNETSettingsUI.DescriptionText(description, palette));
        content.Children.Add(rowPanel);
        DebugUIProvenance.RecordBuilder(content);

        // A ToggleList instance; the caller's id tells its instances apart
        Border card = RawCard(content, palette, cardRadius).MapTo(node);
        List<string> keywords = [.. searchKeywords ?? [], .. items.Select(static item => item.Text)];
        return SettingsSearchMetadata.MarkCard(card, title, keywords);

        void BuildRows(int focusIndex, bool focusMovesUp, NavigationMethod? focusMethod)
        {
            rowPanel.Children.Clear();
            for (int index = 0; index < rows.Count; index++)
            {
                (Grid row, SettingsButton? up, SettingsButton? down) = BuildRow(index);
                rowPanel.Children.Add(row);
                if (index != focusIndex || focusMethod is not { } method) continue;

                // Focus follows the moved row, onto the other button once the row reached an end
                SettingsButton? preferred = focusMovesUp ? up : down;
                SettingsButton? fallback = focusMovesUp ? down : up;
                if (preferred is { IsEnabled: true }) preferred.Focus(method);
                else fallback?.Focus(method);
            }
        }

        (Grid Row, SettingsButton? Up, SettingsButton? Down) BuildRow(int index)
        {
            TrayAppDotNETToggleListItem item = rows[index];
            Grid row = new Grid { Margin = SettingsCardsLayout.ToggleListRowMargin }
                .MapTo(ControlMap.ToggleList.Row.ID);
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star) { MinWidth = 0 });
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

            TextBlock text = TrayAppDotNETSettingsUI.Text(item.Text, palette);
            text.VerticalAlignment = VerticalAlignment.Center;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(text);

            SettingsButton? up = null;
            SettingsButton? down = null;
            if (moved != null)
            {
                up = MoveButton(
                    GlyphCatalog.CHEVRON_UP,
                    nameof(CommonStrings.Settings_ToggleList_MoveUp_ToolTip),
                    ControlMap.ToggleList.Row.MoveUp);
                down = MoveButton(
                    GlyphCatalog.CHEVRON_DOWN,
                    nameof(CommonStrings.Settings_ToggleList_MoveDown_ToolTip),
                    ControlMap.ToggleList.Row.MoveDown);
                up.IsEnabled = index > 0;
                down.IsEnabled = index < rows.Count - 1;
                SettingsButton upButton = up;
                SettingsButton downButton = down;
                up.Click += (_, _) => Move(index, delta: -1, upButton);
                down.Click += (_, _) => Move(index, delta: 1, downButton);

                StackPanel buttons = new()
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = SettingsCardsLayout.ToggleListMoveButtonSpacing,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = SettingsCardsLayout.RightControlMargin,
                    Children = { up, down }
                };
                Grid.SetColumn(buttons, value: 1);
                row.Children.Add(buttons);
            }

            SettingsToggle toggle = TrayAppDotNETSettingsUI.Toggle(palette, item.IsIncluded, (_, isIncluded) =>
            {
                // A move since this row was built changed its index, never its key
                int current = rows.FindIndex(entry => string.Equals(entry.Key, item.Key, StringComparison.Ordinal));
                if (current >= 0) rows[current] = rows[current] with { IsIncluded = isIncluded };
                included(item.Key, isIncluded);
                save();
            }).MapTo(ControlMap.ToggleList.Row.Included);
            toggle.VerticalAlignment = VerticalAlignment.Center;
            toggle.Margin = SettingsCardsLayout.RightControlMargin;
            Grid.SetColumn(toggle, value: 2);
            row.Children.Add(toggle);
            DebugUIProvenance.RecordBuilder(row);
            return (row, up, down);
        }

        SettingsButton MoveButton(Glyph glyph, string toolTipKey, ControlMapNodeID buttonNode)
        {
            SettingsButton button = Button(glyph, palette, buttonRadius).MapTo(buttonNode);
            button.Width = SettingsCardsLayout.ToggleListMoveButtonWidth;
            button.Padding = SettingsCardsLayout.ToggleListMoveButtonPadding;
            TrayAppDotNETToolTip.SetTip(button, LocalizationManager.Instance[toolTipKey]);
            return button;
        }

        void Move(int index, int delta, SettingsButton source)
        {
            int target = index + delta;
            if (moved == null || target < 0 || target >= rows.Count) return;

            NavigationMethod? focusMethod = FocusMethodOf(source);
            (rows[index], rows[target]) = (rows[target], rows[index]);
            moved(index, target);
            save();
            BuildRows(target, focusMovesUp: delta < 0, focusMethod);
        }
    }

    // A focus ring shows only for keyboard focus, so focus moved to a rebuilt button keeps the way it was taken
    private static NavigationMethod? FocusMethodOf(Control control)
    {
        if (!control.IsFocused) return null;

        return control.Classes.Contains(":focus-visible") ? NavigationMethod.Tab : NavigationMethod.Pointer;
    }
}

/// <summary>Keeps a resettable number card's shown value and Reset button in step with its settings.</summary>
public sealed class SettingsResettableNumber
{
    private readonly SettingsNumberBox _input;
    private readonly SettingsButton _resetButton;
    private readonly Func<double> _read;
    private readonly Func<double> _readResetValue;
    private readonly int _decimalPlaces;

    /// <summary>Gets whether the shown value is being synced from settings rather than edited.</summary>
    internal bool IsRefreshing { get; private set; }

    internal SettingsResettableNumber(
        SettingsNumberBox input,
        SettingsButton resetButton,
        Func<double> read,
        Func<double> readResetValue,
        int decimalPlaces)
    {
        _input = input;
        _resetButton = resetButton;
        _read = read;
        _readResetValue = readResetValue;
        _decimalPlaces = Math.Max(val1: 0, decimalPlaces);
    }

    /// <summary>Shows the current value and enables Reset only while it differs from the reset target.</summary>
    public void Refresh()
    {
        double value = _read();
        if (_input.Value is not { } shownValue || !MatchesAsShown(shownValue, value))
        {
            IsRefreshing = true;
            try
            {
                _input.Value = value;
            }
            finally
            {
                IsRefreshing = false;
            }
        }

        RefreshResetButton();
    }

    internal void RefreshResetButton() =>
        _resetButton.IsEnabled = !MatchesAsShown(_read(), _readResetValue());

    // Values that display identically count as equal, so Reset never looks enabled for an invisible difference
    private bool MatchesAsShown(double left, double right) =>
        Math.Round(left, _decimalPlaces, MidpointRounding.AwayFromZero)
        == Math.Round(right, _decimalPlaces, MidpointRounding.AwayFromZero);
}
