using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BrightnessTrayAppDotNET.Localization;
using BrightnessTrayAppDotNET.Models;
using BrightnessTrayAppDotNET.Services;
using BrightnessTrayAppDotNET.UI.Flyout;
using BrightnessTrayAppDotNET.UI.Settings;
using BrightnessTrayAppDotNET.Utils;
using BrightnessTrayAppDotNET.Visuals;
using TrayAppDotNETCommon.Localization;
using TrayAppDotNETCommon.UI.ControlMapping;
using TrayAppDotNETCommon.UI.Controls;
using Xunit;

namespace BrightnessTrayAppDotNET.Tests;

public sealed class BrightnessSliderSyncTests
{
    [Theory]
    [InlineData(46, 46, 28, 0.01, 46)]
    [InlineData(14, 81, 28, 0.50, 81)]
    [InlineData(81, 14, 95, 0.99, 81)]
    public void ControlClickMatchesOnlyTheClickedDisplayWithoutWritingThePointerPosition(
        int first, int second, int third, double position, int expected) =>
        WithDisplays([first, second, third], (window, _) =>
        {
            MonitorInfo clicked = window.Monitors[2];
            List<int> changes = [];
            clicked.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MonitorInfo.Brightness)) changes.Add(clicked.RoundedBrightness);
            };

            Point press = SliderPoint(window, 2, position);
            Point release = SliderPoint(window, 2, 1 - position);
            window.MouseDown(press, MouseButton.Left, RawInputModifiers.Control);
            window.MouseMove(release, RawInputModifiers.Control);
            window.MouseUp(release, MouseButton.Left);

            Assert.Equal([expected], changes);
            Assert.Equal([first, second, expected], window.Monitors.Select(display => display.RoundedBrightness));
            Assert.Equal((first + second + expected) / 3.0, window.MasterMonitor.Brightness);
            Assert.False(clicked.IsDragging);
            Assert.False(window.HasUnsavedChanges);
        });

    [Theory]
    [InlineData(SliderSyncGesture.AltLeftClick, RawInputModifiers.Alt, MouseButton.Left, MasterSliderMode.Lowest, 20)]
    [InlineData(SliderSyncGesture.ShiftLeftClick, RawInputModifiers.Shift, MouseButton.Left, MasterSliderMode.Average, 48)]
    [InlineData(SliderSyncGesture.ControlRightClick, RawInputModifiers.Control, MouseButton.Right, MasterSliderMode.Highest, 75)]
    [InlineData(SliderSyncGesture.AltRightClick, RawInputModifiers.Alt, MouseButton.Right, MasterSliderMode.Average, 48)]
    [InlineData(SliderSyncGesture.ShiftRightClick, RawInputModifiers.Shift, MouseButton.Right, MasterSliderMode.Lowest, 20)]
    public void ReboundGestureUsesTheSelectedRuleAndSkipsUnavailablePeers(
        SliderSyncGesture gesture, RawInputModifiers modifiers, MouseButton button, MasterSliderMode mode, int expected) =>
        WithDisplays([20, 88, 75, 100, 0], (window, settings) =>
        {
            settings.FlyoutSliderSyncGesture = gesture;
            settings.FlyoutSliderSyncMode = mode;
            window.Monitors[3].SliderState = SliderState.Disabled;
            window.Monitors[4].SliderState = SliderState.Failed;
            Point point = SliderPoint(window, 1);
            window.MouseDown(point, button, modifiers);
            window.MouseUp(point, button, modifiers);

            Assert.Equal([20, expected, 75, 100, 0], window.Monitors.Select(display => display.RoundedBrightness));
        });

    [Fact]
    public void WithoutAnotherDisplayTheShortcutDoesNotStartADrag() => WithDisplays([28], (window, _) =>
    {
        Point point = SliderPoint(window, 0);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);

        Assert.Equal(28, window.Monitors[0].RoundedBrightness);
        Assert.False(window.BrightnessChanged);
    });

    [Fact]
    public void NonmatchingClicksStillSetTheSliderAndControlWheelStillStepsIt() => WithDisplays([28, 46], (window, settings) =>
    {
        Point middle = SliderPoint(window, 0);
        window.MouseDown(middle, MouseButton.Left, RawInputModifiers.Control | RawInputModifiers.Shift);
        window.MouseUp(middle, MouseButton.Left);
        Assert.Equal(50, window.Monitors[0].RoundedBrightness);

        window.MouseWheel(middle, new Vector(0, 1), RawInputModifiers.Control);
        Assert.Equal(50 + settings.FlyoutScrollWheelCoarseStep, window.Monitors[0].RoundedBrightness);

        settings.FlyoutSliderSyncGesture = SliderSyncGesture.Disabled;
        window.MouseDown(middle, MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(middle, MouseButton.Left);
        Assert.Equal(50, window.Monitors[0].RoundedBrightness);
    });

    [Fact]
    public void FlyoutSettingsSaveTheShortcutAndRuleSeparatelyFromMasterTracking() => AvaloniaTestHost.RunWithFluentTheme(() =>
    {
        LocalizationManager.Instance.Initialize(Strings.ResourceManager);
        using TempDirectory directory = new();
        string path = directory.Combine("settings.xml");
        AppSettings settings = AppSettings.LoadOrDefault(path);
        settings.Autosave = false;
        BrightnessSettingsWindow window = new(settings, static (_, _) => Task.FromResult(false));
        try
        {
            window.Show();
            window.SelectPage(BrightnessSettingsPage.Flyout);
            window.UpdateLayout();
            SettingsComboBox gesture = FindCombo(UI.ControlMap.Settings.FlyoutPage.SliderSyncGesture);
            SettingsComboBox mode = FindCombo(UI.ControlMap.Settings.FlyoutPage.SliderSyncMode);
            gesture.SelectedItem = gesture.Items.Single(item => item.Text == CommonStrings.Settings_TrayIcon_AltRightClick_Title);
            mode.SelectedItem = mode.Items.Single(item => item.Text == Strings.Settings_Flyout_MasterSliderTracking_Lowest);
        }
        finally
        {
            window.Close();
            settings.SaveOnExit();
        }

        AppSettings loaded = AppSettings.ReadOrDefault<AppSettings>(path);
        Assert.Equal(SliderSyncGesture.AltRightClick, loaded.FlyoutSliderSyncGesture);
        Assert.Equal(MasterSliderMode.Lowest, loaded.FlyoutSliderSyncMode);
        Assert.Equal(MasterSliderMode.Average, loaded.MasterSliderMode);
        return;

        SettingsComboBox FindCombo(ControlMapNodeID node) => window.GetVisualDescendants().OfType<SettingsComboBox>()
            .Single(combo => ControlMapBinding.GetNode(combo) == node);
    });

    private static Point SliderPoint(BrightnessFlyoutWindow window, int index, double position = 0.5)
    {
        window.UpdateLayout();
        FlyoutSlider slider = window.GetVisualDescendants().OfType<FlyoutSlider>().ElementAt(index);
        return slider.TranslatePoint(new Point(slider.Bounds.Width * position, slider.Bounds.Height / 2), window)!.Value;
    }

    private static void WithDisplays(int[] levels, Action<BrightnessFlyoutWindow, AppSettings> test) =>
        AvaloniaTestHost.RunWithFluentTheme(() =>
        {
            LocalizationManager.Instance.Initialize(Strings.ResourceManager);
            using TempDirectory directory = new();
            AppSettings settings = new() { ApplyBrightnessOnStartup = false, ShowNightLightSlider = false };
            settings.OnTrayXmlDeserialized();
            using KnownDisplaysStore knownDisplays = new(directory.Combine("displays.json"));
            using MonitorService service = new(new MonitorRecoveryTests.FakeDisplayService(), settings, knownDisplays,
                new AvaloniaMonitorServiceDispatcher(Dispatcher.UIThread));
            using ProfileManager profiles = new(directory.Combine("profiles.xml"));
            foreach (int level in levels)
            {
                string name = $"Display {service.Monitors.Count + 1}";
                service.Monitors.Add(new MonitorInfo { ID = name, EDIDKey = name, Name = name, Brightness = level });
            }

            AppSettings? previous = AppServices.Settings;
            AppServices.Settings = settings;
            try
            {
                BrightnessFlyoutWindow window = new(profiles, AppTheme.Default, service);
                try
                {
                    AvaloniaTestHost.ShowActivated(window);
                    test(window, settings);
                }
                finally { window.Close(); }
            }
            finally { AppServices.Settings = previous; }
        });
}
