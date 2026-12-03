using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using BrightnessTrayAppDotNET.Interop.Gamma;
using TrayAppDotNETCommon.Services.Install;
using TrayAppDotNETCommon.UI.ControlMapping;
using TrayAppDotNETCommon.UI.Controls;
using TrayAppDotNETCommon.UI.Settings;

namespace BrightnessTrayAppDotNET.UI.Settings;

public sealed partial class BrightnessSettingsWindow
{
    private const double AutoEngageEnvironmentalCurveDelayBoxWidth = 96;
    private const double AutoEngageEnvironmentalCurveControlSpacing = 8;
    private const double GammaRangeStatusSpacing = 8;

    private readonly List<StackPanel> _profileSlotPanelGenerations = [];
    private readonly List<List<ProfileSlotEntry>> _profileSlotEntryGenerations = [];
    private List<ProfileSlotEntry> _profileSlots = [];
    private StackPanel? _profileSlotPanel;

    private StackPanel BuildGeneralPage()
    {
        SettingsPalette p = Palette;
        StackPanel stack = PageStack(L(nameof(CommonStrings.Settings_General_SectionHeader)), p);

        TrayAppDotNETGeneralSettingsSection commonSection =
            CreateGeneralSettingsSection(AppServices.Install, AppLocalizationCultures.Names);
        stack.Children.Add(commonSection.BuildLanguageCard());
        stack.Children.Add(commonSection.BuildStartupCard());
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_General_ApplyBrightnessOnStartup_Title)),
            L(nameof(AppStrings.Settings_General_ApplyBrightnessOnStartup_Description)),
            _settings.ApplyBrightnessOnStartup,
            v => _settings.ApplyBrightnessOnStartup = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_General_ApplyBrightnessOnStartup_SearchKeywords))
            ],
            node: ControlMap.Settings.GeneralPage.ApplyBrightnessOnStartup));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_General_Autosave_Title)),
            L(nameof(AppStrings.Settings_General_Autosave_Description)),
            _settings.AutosaveProfiles,
            v => _settings.AutosaveProfiles = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_General_Autosave_SearchKeywords))
            ],
            node: ControlMap.Settings.GeneralPage.Autosave));
        stack.Children.Add(BuildAutoEngageEnvironmentalCurveCard(p));

        // The flyout hosts the curve session and is always kept warm
        AddRenderingSection(stack, supportsFlyoutWarmWindow: false, supportsTrayContextMenuWarmWindow: true);

        stack.Children.Add(
            TrayAppDotNETSettingsUI.SubsectionHeader(L(nameof(AppStrings.Settings_General_NightLight_Header)), p));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_General_ShowNightLightSlider_Title)),
            L(nameof(AppStrings.Settings_General_ShowNightLightSlider_Description)),
            _settings.ShowNightLightSlider,
            v => _settings.ShowNightLightSlider = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_General_ShowNightLightSlider_SearchKeywords))
            ],
            node: ControlMap.Settings.GeneralPage.ShowNightLightSlider));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_General_InvertNightLightSlider_Title)),
            L(nameof(AppStrings.Settings_General_InvertNightLightSlider_Description)),
            _settings.InvertNightLightSlider,
            v => _settings.InvertNightLightSlider = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_General_InvertNightLightSlider_SearchKeywords))
            ],
            node: ControlMap.Settings.GeneralPage.InvertNightLightSlider));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_General_TurnOffNightLightAtZero_Title)),
            L(nameof(AppStrings.Settings_General_TurnOffNightLightAtZero_Description)),
            _settings.TurnOffNightLightAtZeroStrength,
            v => _settings.TurnOffNightLightAtZeroStrength = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_General_TurnOffNightLightAtZero_SearchKeywords))
            ],
            node: ControlMap.Settings.GeneralPage.TurnOffNightLightAtZero));
        stack.Children.Add(StringComboCard(
            L(nameof(AppStrings.Settings_General_NightLightBackend_Title)),
            L(nameof(AppStrings.Settings_General_NightLightBackend_Description)),
            [
                (NightLightFallbackMode.SettingsHandler,
                    L(nameof(AppStrings.Settings_General_NightLightBackend_SettingsHandler))),
                (NightLightFallbackMode.Registry, L(nameof(AppStrings.Settings_General_NightLightBackend_Registry))),
                (NightLightFallbackMode.GammaRamp, L(nameof(AppStrings.Settings_General_NightLightBackend_GammaRamp)))
            ],
            _settings.NightLightFallbackMode,
            v => _settings.NightLightFallbackMode = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_General_NightLightBackend_SearchKeywords))
            ],
            node: ControlMap.Settings.GeneralPage.NightLightBackend));
        stack.Children.Add(IntCard(
            L(nameof(AppStrings.Settings_General_PDBTimeout_Title)),
            L(nameof(AppStrings.Settings_General_PDBTimeout_Description)),
            _settings.NightLightPDBDownloadTimeoutSeconds,
            min: TimeConstants.PDBSymbolResolverDownloadTimeoutMinSeconds,
            max: TimeConstants.PDBSymbolResolverDownloadTimeoutMaxSeconds,
            v => _settings.NightLightPDBDownloadTimeoutSeconds = v,
            p,
            L(nameof(AppStrings.Common_SecondsSuffix)),
            [
                L(nameof(AppStrings.Settings_General_PDBTimeout_SearchKeywords))
            ],
            node: ControlMap.Settings.GeneralPage.PDBTimeout));
        stack.Children.Add(IntCard(
            L(nameof(AppStrings.Settings_General_EnvironmentalTick_Title)),
            L(nameof(AppStrings.Settings_General_EnvironmentalTick_Description)),
            _settings.EnvironmentalCurveTickIntervalMs,
            min: TimeConstants.EnvironmentalCurveTickIntervalMinMs,
            max: TimeConstants.EnvironmentalCurveTickIntervalMaxMs,
            v => _settings.EnvironmentalCurveTickIntervalMs = v,
            p,
            L(nameof(CommonStrings.Common_MillisecondsSuffix)),
            [
                L(nameof(AppStrings.Settings_General_EnvironmentalTick_SearchKeywords))
            ],
            node: ControlMap.Settings.GeneralPage.EnvironmentalTick));

        AddSubdarkSettings(stack, p);

        stack.Children.Add(
            TrayAppDotNETSettingsUI.SubsectionHeader(L(nameof(AppStrings.Settings_General_Profiles_Header)), p));
        StackPanel profileSlotPanel = new();
        List<ProfileSlotEntry> profileSlots = [];
        _profileSlotPanelGenerations.Add(profileSlotPanel);
        _profileSlotEntryGenerations.Add(profileSlots);
        _profileSlotPanel = profileSlotPanel;
        _profileSlots = profileSlots;
        AddPageCleanup(() =>
        {
            _profileSlotPanelGenerations.Remove(profileSlotPanel);
            _profileSlotEntryGenerations.Remove(profileSlots);
            if (ReferenceEquals(_profileSlotPanel, profileSlotPanel))
            {
                _profileSlotPanel = _profileSlotPanelGenerations.Count > 0
                    ? _profileSlotPanelGenerations[^1]
                    : null;
            }

            if (ReferenceEquals(_profileSlots, profileSlots))
            {
                _profileSlots = _profileSlotEntryGenerations.Count > 0
                    ? _profileSlotEntryGenerations[^1]
                    : [];
            }

            profileSlots.Clear();
        });
        RebuildProfileSlots();
        stack.Children.Add(RawCard(profileSlotPanel, p));

        return stack;
    }

    /// <summary>
    /// Builds the auto-engage card with its conditional seconds delay input.
    /// </summary>
    private Border BuildAutoEngageEnvironmentalCurveCard(SettingsPalette p)
    {
        SettingsNumberBox delayBox = TrayAppDotNETSettingsUI.NumberBox(
            p,
            _settings.AutoEngageEnvironmentalCurveDelaySeconds,
            TimeConstants.AutoEngageEnvironmentalCurveDelayMinSeconds,
            TimeConstants.AutoEngageEnvironmentalCurveDelayMaxSeconds,
            AutoEngageEnvironmentalCurveDelayBoxWidth,
            L(nameof(AppStrings.Common_SecondsSuffix)))
            .MapTo(ControlMap.Settings.GeneralPage.AutoEngageEnvironmentalCurve.DelaySeconds);
        delayBox.IsVisible = _settings.AutoEngageEnvironmentalCurveEnabled;
        delayBox.Margin = new Thickness(left: 0, top: 0, AutoEngageEnvironmentalCurveControlSpacing, bottom: 0);
        delayBox.ValueChanged += (_, e) =>
        {
            if (!e.NewValue.HasValue) return;
            _settings.AutoEngageEnvironmentalCurveDelaySeconds = (int)e.NewValue.Value;
            Save();
        };

        SettingsToggle toggle = TrayAppDotNETSettingsUI.Toggle(
            p,
            _settings.AutoEngageEnvironmentalCurveEnabled,
            (_, enabled) =>
            {
                _settings.AutoEngageEnvironmentalCurveEnabled = enabled;
                delayBox.IsVisible = enabled;
                Save();
            }).MapTo(ControlMap.Settings.GeneralPage.AutoEngageEnvironmentalCurve.Enabled);

        StackPanel controls = TrayAppDotNETSettingsUI.Horizontal(delayBox, toggle);
        return Card(
            L(nameof(AppStrings.Settings_General_AutoEngageEnvironmentalCurve_Title)),
            L(nameof(AppStrings.Settings_General_AutoEngageEnvironmentalCurve_Description)),
            controls,
            p,
            [
                L(nameof(AppStrings.Settings_General_AutoEngageEnvironmentalCurve_SearchKeywords))
            ]);
    }

    /// <summary>
    /// The subdark switch, its depth limit and the Windows gamma range card. The switch follows the flyout button, the
    /// hotkey and a subdark curve while the page is open.
    /// </summary>
    private void AddSubdarkSettings(StackPanel stack, SettingsPalette p)
    {
        stack.Children.Add(
            TrayAppDotNETSettingsUI.SubsectionHeader(L(nameof(AppStrings.Settings_General_Subdark_Header)), p));

        SettingsToggle enabled = TrayAppDotNETSettingsUI.Toggle(
            p,
            _settings.SubdarkEnabled,
            (_, on) =>
            {
                if (AppServices.Subdark is { } subdark)
                {
                    subdark.SetEnabled(on, source: "settings");
                    return;
                }

                _settings.SubdarkEnabled = on;
                Save();
            }).MapTo(ControlMap.Settings.GeneralPage.Subdark.Enabled);
        if (AppServices.Subdark is { } service)
        {
            Action follow = () => enabled.IsChecked = service.IsEnabled;
            service.StateChanged += follow;
            AddPageCleanup(() => service.StateChanged -= follow);
        }

        stack.Children.Add(Card(
            L(nameof(AppStrings.Settings_General_Subdark_Title)),
            L(nameof(AppStrings.Settings_General_Subdark_Description)),
            enabled,
            p,
            [
                L(nameof(AppStrings.Settings_General_Subdark_SearchKeywords))
            ]));
        stack.Children.Add(IntCard(
            L(nameof(AppStrings.Settings_General_SubdarkMaxDepth_Title)),
            L(nameof(AppStrings.Settings_General_SubdarkMaxDepth_Description)),
            _settings.SubdarkMaxDepth,
            min: AppSettings.SubdarkMaxDepthMin,
            max: AppSettings.SubdarkMaxDepthMax,
            v => _settings.SubdarkMaxDepth = v,
            p,
            L(nameof(CommonStrings.Common_PercentSuffix)),
            [
                L(nameof(AppStrings.Settings_General_SubdarkMaxDepth_SearchKeywords))
            ],
            node: ControlMap.Settings.GeneralPage.Subdark.MaxDepth));
        stack.Children.Add(BuildGammaRangeCard(p));
    }

    // Set once this run changed the registry value: Windows applies it only to a new sign-in session
    private static bool _gammaRangeChangedThisRun;

    private Border BuildGammaRangeCard(SettingsPalette p)
    {
        GammaRangeState state = GammaRangeUnlock.ReadState();
        TextBlock status = TrayAppDotNETSettingsUI.DescriptionText(GammaRangeStatus(state), p);
        status.VerticalAlignment = VerticalAlignment.Center;
        status.Margin = new Thickness(left: 0, top: 0, GammaRangeStatusSpacing, bottom: 0);
        SettingsButton unlock = Button(L(nameof(AppStrings.Settings_General_SubdarkGammaRange_Unlock)), p)
            .MapTo(ControlMap.Settings.GeneralPage.Subdark.UnlockGammaRange);
        SettingsButton restore = Button(L(nameof(AppStrings.Settings_General_SubdarkGammaRange_Restore)), p)
            .MapTo(ControlMap.Settings.GeneralPage.Subdark.RestoreGammaRange);
        ShowGammaRangeButtons(state);
        unlock.Click += async (_, _) => await ChangeGammaRangeAsync(unlockRange: true);
        restore.Click += async (_, _) => await ChangeGammaRangeAsync(unlockRange: false);

        return Card(
            L(nameof(AppStrings.Settings_General_SubdarkGammaRange_Title)),
            L(nameof(AppStrings.Settings_General_SubdarkGammaRange_Description)),
            TrayAppDotNETSettingsUI.Horizontal(status, unlock, restore),
            p,
            [
                L(nameof(AppStrings.Settings_General_SubdarkGammaRange_SearchKeywords))
            ]);

        void ShowGammaRangeButtons(GammaRangeState current)
        {
            unlock.IsVisible = current == GammaRangeState.Limited;
            restore.IsVisible = current == GammaRangeState.Unlocked;
        }

        async Task ChangeGammaRangeAsync(bool unlockRange)
        {
            unlock.IsEnabled = false;
            restore.IsEnabled = false;
            try
            {
                TrayAppDotNETElevatedSettingChangeResult result = await GammaRangeUnlock.SetAsync(unlockRange);
                GammaRangeState current = GammaRangeUnlock.ReadState();
                if (result is TrayAppDotNETElevatedSettingChangeResult.Enabled
                    or TrayAppDotNETElevatedSettingChangeResult.Disabled)
                    _gammaRangeChangedThisRun = true;
                status.Text = result == TrayAppDotNETElevatedSettingChangeResult.Failed
                    ? L(nameof(AppStrings.Settings_General_SubdarkGammaRange_StatusFailed))
                    : GammaRangeStatus(current);
                ShowGammaRangeButtons(current);
            }
            finally
            {
                unlock.IsEnabled = true;
                restore.IsEnabled = true;
            }
        }
    }

    private static string GammaRangeStatus(GammaRangeState state)
    {
        if (_gammaRangeChangedThisRun) return L(nameof(AppStrings.Settings_General_SubdarkGammaRange_StatusSignOut));
        return state == GammaRangeState.Unlocked
            ? L(nameof(AppStrings.Settings_General_SubdarkGammaRange_StatusUnlocked))
            : L(nameof(AppStrings.Settings_General_SubdarkGammaRange_StatusDefault));
    }

    private void RebuildProfileSlots()
    {
        if (_profileSlotPanel == null) return;
        _profileSlotPanel.Children.Clear();
        _profileSlots.Clear();
        if (_profileManager == null)
        {
            TextBlock unavailable = ControlNames.Assign(
                TrayAppDotNETSettingsUI.DescriptionText(
                    L(nameof(AppStrings.Settings_General_ProfileManagerUnavailable)),
                    Palette),
                parentName: "ProfileSlots");
            _profileSlotPanel.Children.Add(unavailable);
            return;
        }

        for (int i = 0; i < _profileManager.Profiles.Profiles.Count; i++)
        {
            string defaultName = L(nameof(AppStrings.Settings_General_DefaultProfileName));
            string name = string.IsNullOrWhiteSpace(_profileManager.Profiles.Profiles[i].Name)
                ? defaultName
                : _profileManager.Profiles.Profiles[i].Name!;
            _profileSlots.Add(new ProfileSlotEntry(i, name));
        }

        for (int i = 0; i < _profileSlots.Count; i++) _profileSlotPanel.Children.Add(BuildProfileSlotRow(i));
    }

    private Grid BuildProfileSlotRow(int index)
    {
        SettingsPalette p = Palette;
        ProfileSlotEntry entry = _profileSlots[index];
        TextBlock label = TrayAppDotNETSettingsUI.TitleText((index + 1).ToString(CultureInfo.InvariantCulture), p);
        label.Width = 28;
        label.VerticalAlignment = VerticalAlignment.Center;
        TextBox nameBox = TrayAppDotNETSettingsUI.TextBox(p, width: 220, entry.Name)
            .MapTo(ControlMap.Settings.GeneralPage.ProfileSlot.Name);
        nameBox.LostFocus += (_, _) => CommitProfileName(entry, nameBox.Text);
        SettingsButton up = Button(GlyphCatalog.CHEVRON_UP.Text, p)
            .MapTo(ControlMap.Settings.GeneralPage.ProfileSlot.MoveUp);
        SettingsButton down = Button(GlyphCatalog.CHEVRON_DOWN.Text, p)
            .MapTo(ControlMap.Settings.GeneralPage.ProfileSlot.MoveDown);
        up.Width = 32;
        down.Width = 32;
        up.Padding = new Thickness(0);
        down.Padding = new Thickness(0);
        up.Label.FontFamily = TrayAppDotNETSettingsUI.IconFont;
        down.Label.FontFamily = TrayAppDotNETSettingsUI.IconFont;
        up.IsEnabled = index > 0;
        down.IsEnabled = index < _profileSlots.Count - 1;
        up.Click += (_, _) => MoveProfileSlot(index, delta: -1);
        down.Click += (_, _) => MoveProfileSlot(index, delta: 1);
        Grid row = new() { Margin = new Thickness(left: 0, top: 0, right: 0, bottom: 6) };
        row.MapTo(ControlMap.Settings.GeneralPage.ProfileSlot.ID);
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        row.Children.Add(label);
        Grid.SetColumn(nameBox, value: 1);
        row.Children.Add(nameBox);
        StackPanel buttons = TrayAppDotNETSettingsUI.Horizontal(up, down);
        buttons.Margin = new Thickness(left: 12, top: 0, right: 0, bottom: 0);
        Grid.SetColumn(buttons, value: 3);
        row.Children.Add(buttons);
        ControlNames.AssignLogicalSubtree(row, parentName: "ProfileSlot");
        return row;
    }

    private void CommitProfileName(ProfileSlotEntry entry, string? text)
    {
        if (_profileManager == null) return;
        string trimmed = (text ?? string.Empty).Trim();
        string defaultName = L(nameof(AppStrings.Settings_General_DefaultProfileName));
        string? stored =
            string.IsNullOrWhiteSpace(trimmed) || string.Equals(trimmed, defaultName, StringComparison.CurrentCulture)
                ? null
                : trimmed;
        _profileManager.RenameProfile(entry.Key, stored);
        _profileManager.RaiseProfilesListChanged();
    }

    private void MoveProfileSlot(int index, int delta)
    {
        if (_profileManager == null) return;
        int target = index + delta;
        if (target < 0 || target >= _profileSlots.Count) return;
        (_profileSlots[index], _profileSlots[target]) = (_profileSlots[target], _profileSlots[index]);
        _profileManager.SwapProfileData([.. _profileSlots.Select(static s => s.Key)]);
        _profileManager.RaiseProfilesListChanged();
        RebuildProfileSlots();
    }

    private sealed record ProfileSlotEntry(int Key, string Name);
}
