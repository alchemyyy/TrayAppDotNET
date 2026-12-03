using Avalonia.Controls;

namespace TaskManagerTrayAppDotNET.UI;

public sealed partial class TaskManagerSettingsWindow
{
    private StackPanel BuildTrayIconPage()
    {
        SettingsPalette palette = Palette;
        StackPanel stack = PageStack(L(nameof(CommonStrings.Settings_TrayIcon_SectionHeader)), palette);
        stack.Children.Add(ComboCard(
            L(nameof(AppStrings.Settings_TrayIcon_GraphStyle_Title)),
            L(nameof(AppStrings.Settings_TrayIcon_GraphStyle_Description)),
            [
                (nameof(TrayGraphStyle.Current), L(nameof(AppStrings.Settings_TrayIcon_GraphStyle_Current))),
                (nameof(TrayGraphStyle.Marquee), L(nameof(AppStrings.Settings_TrayIcon_GraphStyle_Marquee)))
            ],
            _settings.TrayGraphStyle.ToString(),
            tag =>
            {
                if (Enum.TryParse(tag, out TrayGraphStyle value))
                    _settings.TrayGraphStyle = value;
            },
            palette,
            searchKeywords: [L(nameof(AppStrings.Settings_TrayIcon_GraphStyle_SearchKeywords))],
            node: ControlMap.Settings.TrayIconPage.GraphStyle));
        // The graphs themselves are chosen on each Performance device card; this card says so where users look
        stack.Children.Add(Card(
            L(nameof(AppStrings.Settings_TrayIcon_Graphs_Title)),
            L(nameof(AppStrings.Settings_TrayIcon_Graphs_Description)),
            rightControl: null,
            palette,
            searchKeywords: [L(nameof(AppStrings.Settings_TrayIcon_Graphs_SearchKeywords))]));
        stack.Children.Add(BoolCard(
            L(nameof(AppStrings.Settings_TrayIcon_ShowHighestCoreTrace_Title)),
            L(nameof(AppStrings.Settings_TrayIcon_ShowHighestCoreTrace_Description)),
            _settings.ShowTrayCPUHighestCoreTrace,
            value => _settings.ShowTrayCPUHighestCoreTrace = value,
            palette,
            searchKeywords: [L(nameof(AppStrings.Settings_TrayIcon_ShowHighestCoreTrace_SearchKeywords))],
            node: ControlMap.Settings.TrayIconPage.ShowHighestCoreTrace));
        return stack;
    }
}
