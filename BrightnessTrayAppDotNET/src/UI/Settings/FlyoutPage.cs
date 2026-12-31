using Avalonia.Controls;
using TrayAppDotNETCommon.UI.Controls;

namespace BrightnessTrayAppDotNET.UI.Settings;

public sealed partial class BrightnessSettingsWindow
{
    private StackPanel BuildFlyoutPage()
    {
        SettingsPalette p = Palette;
        StackPanel stack = PageStack(L(nameof(CommonStrings.Settings_Flyout_SectionHeader)), p);

        stack.Children.Add(BoolCard(
            L(nameof(CommonStrings.Settings_Flyout_RestoreUndockState_Title)),
            L(nameof(CommonStrings.Settings_Flyout_RestoreUndockState_Description)),
            _settings.RestoreFlyoutUndockedOnStartup,
            v => _settings.RestoreFlyoutUndockedOnStartup = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_RestoreUndockState_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.RestoreUndockState));

        stack.Children.Add(TrayAppDotNETSettingsUI.SubsectionHeader(
            L(nameof(CommonStrings.Settings_Flyout_Visibility_Header)),
            p));
        stack.Children.Add(BoolCard(
            L(nameof(CommonStrings.Settings_Flyout_ShowUndockButton_Title)),
            L(nameof(CommonStrings.Settings_Flyout_ShowUndockButton_Description)),
            _settings.AllowFlyoutUndock,
            v => _settings.AllowFlyoutUndock = v,
            p,
            () => RebuildShell(BrightnessSettingsPage.Flyout),
            [
                L(nameof(AppStrings.Settings_Flyout_ShowUndockButton_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowUndockButton));
        stack.Children.Add(Maybe(_settings.AllowFlyoutUndock, BoolCard(
            L(nameof(CommonStrings.Settings_Flyout_ClampUndockedToScreen_Title)),
            L(nameof(CommonStrings.Settings_Flyout_ClampUndockedToScreen_Description)),
            _settings.ClampUndockedFlyoutToScreen,
            v => _settings.ClampUndockedFlyoutToScreen = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ClampUndockedToScreen_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ClampUndockedToScreen)));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_ShowMonitorPowerButtons_Title)),
            L(nameof(AppStrings.Settings_Flyout_ShowMonitorPowerButtons_Description)),
            _settings.ShowFlyoutMonitorPowerButtons,
            v => _settings.ShowFlyoutMonitorPowerButtons = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ShowMonitorPowerButtons_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowMonitorPowerButtons));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_ShowDisplayNumberBadge_Title)),
            L(nameof(AppStrings.Settings_Flyout_ShowDisplayNumberBadge_Description)),
            _settings.ShowFlyoutMonitorNumberBadge,
            v => _settings.ShowFlyoutMonitorNumberBadge = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ShowDisplayNumberBadge_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowDisplayNumberBadge));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_ShowDisplaySettingsButton_Title)),
            L(nameof(AppStrings.Settings_Flyout_ShowDisplaySettingsButton_Description)),
            _settings.ShowFlyoutDisplaySettingsButton,
            v => _settings.ShowFlyoutDisplaySettingsButton = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ShowDisplaySettingsButton_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowDisplaySettingsButton));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_ShowPowerButton_Title)),
            L(nameof(AppStrings.Settings_Flyout_ShowPowerButton_Description)),
            _settings.ShowFlyoutFooterPowerButton,
            v => _settings.ShowFlyoutFooterPowerButton = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ShowPowerButton_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowPowerButton));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_ShowMasterSlider_Title)),
            L(nameof(AppStrings.Settings_Flyout_ShowMasterSlider_Description)),
            _settings.ShowMasterSlider,
            v => _settings.ShowMasterSlider = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ShowMasterSlider_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowMasterSlider));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_ShowIndividualSliders_Title)),
            L(nameof(AppStrings.Settings_Flyout_ShowIndividualSliders_Description)),
            _settings.ShowIndividualSliders,
            v => _settings.ShowIndividualSliders = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ShowIndividualSliders_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowIndividualSliders));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_ShowEnvironmentalCurvesButton_Title)),
            L(nameof(AppStrings.Settings_Flyout_ShowEnvironmentalCurvesButton_Description)),
            _settings.ShowEnvironmentalCurvesButton,
            v => _settings.ShowEnvironmentalCurvesButton = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ShowEnvironmentalCurvesButton_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowEnvironmentalCurvesButton));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_ShowSubdarkButton_Title)),
            L(nameof(AppStrings.Settings_Flyout_ShowSubdarkButton_Description)),
            _settings.ShowSubdarkButton,
            v => _settings.ShowSubdarkButton = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ShowSubdarkButton_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowSubdarkButton));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_ShowSubdarkLimit_Title)),
            L(nameof(AppStrings.Settings_Flyout_ShowSubdarkLimit_Description)),
            _settings.ShowSubdarkLimit,
            v => _settings.ShowSubdarkLimit = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ShowSubdarkLimit_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowSubdarkLimit));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_ShowNightLightKelvinLabel_Title)),
            L(nameof(AppStrings.Settings_Flyout_ShowNightLightKelvinLabel_Description)),
            _settings.ShowNightLightKelvinLabel,
            v => _settings.ShowNightLightKelvinLabel = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_ShowNightLightKelvinLabel_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.ShowNightLightKelvinLabel));

        stack.Children.Add(TrayAppDotNETSettingsUI.SubsectionHeader(
            L(nameof(AppStrings.Settings_Flyout_Behavior_Header)),
            p));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_PowerButtonOnlyEnabled_Title)),
            L(nameof(AppStrings.Settings_Flyout_PowerButtonOnlyEnabled_Description)),
            _settings.FooterPowerButtonOnlyEnabledMonitors,
            v => _settings.FooterPowerButtonOnlyEnabledMonitors = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_PowerButtonOnlyEnabled_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.PowerButtonOnlyEnabled));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_NumberKeysSwitchProfile_Title)),
            L(nameof(AppStrings.Settings_Flyout_NumberKeysSwitchProfile_Description)),
            _settings.FlyoutNumberKeysSwitchProfile,
            v => _settings.FlyoutNumberKeysSwitchProfile = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_NumberKeysSwitchProfile_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.NumberKeysSwitchProfile));
        (MasterSliderMode Value, string Text)[] brightnessModes =
        [
            (MasterSliderMode.Lowest, L(nameof(AppStrings.Settings_Flyout_MasterSliderTracking_Lowest))),
            (MasterSliderMode.Average, L(nameof(AppStrings.Settings_Flyout_MasterSliderTracking_Average))),
            (MasterSliderMode.Highest, L(nameof(AppStrings.Settings_Flyout_MasterSliderTracking_Highest)))
        ];
        stack.Children.Add(StringComboCard(
            L(nameof(AppStrings.Settings_Flyout_MasterSliderTracking_Title)),
            L(nameof(AppStrings.Settings_Flyout_MasterSliderTracking_Description)),
            brightnessModes,
            _settings.MasterSliderMode,
            v => _settings.MasterSliderMode = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_MasterSliderTracking_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.MasterSliderTracking));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_Flyout_PreserveSliderOffsets_Title)),
            L(nameof(AppStrings.Settings_Flyout_PreserveSliderOffsets_Description)),
            _settings.PreserveMasterSliderOffsets,
            v => _settings.PreserveMasterSliderOffsets = v,
            p,
            searchKeywords:
            [
                L(nameof(AppStrings.Settings_Flyout_PreserveSliderOffsets_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.PreserveSliderOffsets));
        stack.Children.Add(StringComboCard(
            L(nameof(AppStrings.Settings_Flyout_SliderSyncGesture_Title)),
            L(nameof(AppStrings.Settings_Flyout_SliderSyncGesture_Description)),
            [
                (SliderSyncGesture.ControlLeftClick, L(nameof(CommonStrings.Settings_TrayIcon_CtrlLeftClick_Title))),
                (SliderSyncGesture.AltLeftClick, L(nameof(CommonStrings.Settings_TrayIcon_AltLeftClick_Title))),
                (SliderSyncGesture.ShiftLeftClick, L(nameof(AppStrings.Settings_Flyout_SliderSyncGesture_ShiftLeftClick))),
                (SliderSyncGesture.ControlRightClick, L(nameof(CommonStrings.Settings_TrayIcon_CtrlRightClick_Title))),
                (SliderSyncGesture.AltRightClick, L(nameof(CommonStrings.Settings_TrayIcon_AltRightClick_Title))),
                (SliderSyncGesture.ShiftRightClick, L(nameof(AppStrings.Settings_Flyout_SliderSyncGesture_ShiftRightClick))),
                (SliderSyncGesture.Disabled, L(nameof(AppStrings.Settings_Flyout_SliderSyncGesture_Disabled)))
            ],
            _settings.FlyoutSliderSyncGesture,
            gesture => _settings.FlyoutSliderSyncGesture = gesture,
            p,
            searchKeywords: [L(nameof(AppStrings.Settings_Flyout_SliderSyncGesture_SearchKeywords))],
            node: ControlMap.Settings.FlyoutPage.SliderSyncGesture));
        stack.Children.Add(StringComboCard(
            L(nameof(AppStrings.Settings_Flyout_SliderSyncMode_Title)),
            L(nameof(AppStrings.Settings_Flyout_SliderSyncMode_Description)),
            brightnessModes,
            _settings.FlyoutSliderSyncMode,
            mode => _settings.FlyoutSliderSyncMode = mode,
            p,
            searchKeywords: [L(nameof(AppStrings.Settings_Flyout_SliderSyncMode_SearchKeywords))],
            node: ControlMap.Settings.FlyoutPage.SliderSyncMode));
        stack.Children.Add(IntCard(
            L(nameof(AppStrings.Settings_Flyout_MouseWheelStep_Title)),
            L(nameof(AppStrings.Settings_Flyout_MouseWheelStep_Description)),
            _settings.FlyoutScrollWheelStep,
            AppSettings.FlyoutScrollWheelStepMin,
            AppSettings.FlyoutScrollWheelStepMax,
            v => _settings.FlyoutScrollWheelStep = v,
            p,
            suffix: "%",
            [
                L(nameof(AppStrings.Settings_Flyout_MouseWheelStep_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.MouseWheelStep));

        stack.Children.Add(IntCard(
            L(nameof(AppStrings.Settings_Flyout_MouseWheelFineStep_Title)),
            L(nameof(AppStrings.Settings_Flyout_MouseWheelFineStep_Description)),
            _settings.FlyoutScrollWheelFineStep,
            AppSettings.FlyoutScrollWheelStepMin,
            AppSettings.FlyoutScrollWheelStepMax,
            v => _settings.FlyoutScrollWheelFineStep = v,
            p,
            suffix: "%",
            [
                L(nameof(AppStrings.Settings_Flyout_MouseWheelFineStep_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.MouseWheelFineStep));

        stack.Children.Add(IntCard(
            L(nameof(AppStrings.Settings_Flyout_MouseWheelCoarseStep_Title)),
            L(nameof(AppStrings.Settings_Flyout_MouseWheelCoarseStep_Description)),
            _settings.FlyoutScrollWheelCoarseStep,
            AppSettings.FlyoutScrollWheelStepMin,
            AppSettings.FlyoutScrollWheelStepMax,
            v => _settings.FlyoutScrollWheelCoarseStep = v,
            p,
            suffix: "%",
            [
                L(nameof(AppStrings.Settings_Flyout_MouseWheelCoarseStep_SearchKeywords))
            ],
            node: ControlMap.Settings.FlyoutPage.MouseWheelCoarseStep));

        return stack;
    }
}
