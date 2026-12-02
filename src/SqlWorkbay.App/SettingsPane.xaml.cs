using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace SqlWorkbay.App;

public partial class SettingsPane : UserControl
{
    private WorkbaySettings Settings;
    private bool Ready;

    internal SettingsPane(WorkbaySettings SettingsArgument)
    {
        Settings = SettingsArgument;
        InitializeComponent();
        RowLimitInput.Text = SettingsArgument.DefaultSelectLimit.ToString(CultureInfo.InvariantCulture);
        PreviewLimitHelp.Text = string.Join(" ", DatabaseProviders.All.Select(Provider => Provider.PreviewLimitHelp).OfType<string>());
        SafeUpdatesInput.IsChecked = SettingsArgument.ConfirmUnsafeUpdates;
        RecordHistoryInput.IsChecked = SettingsArgument.RecordQueryHistory;
        WordWrapInput.IsChecked = SettingsArgument.QueryWordWrap;
        WrapWorkspaceTabsInput.IsChecked = SettingsArgument.WrapWorkspaceTabs;
        ToolbarIconsOnlyInput.IsChecked = SettingsArgument.ToolbarIconsOnly;
        ThemeInput.SelectedValue = Enum.IsDefined(SettingsArgument.Theme) ? SettingsArgument.Theme : WorkbayThemes.DefaultTheme;
        ToolbarCommandsList.ItemsSource = ToolbarOptions;
        LoadToolbarOptions(SettingsArgument.ToolbarButtons);
        UpdateToolbarMoveButtons();
        Categories.SelectedIndex = 0;
        Ready = true;
    }

    internal event Action<WorkbaySettings>? SettingsChanged;

    internal void ShowSaveStatus(string? Error = null) =>
        SaveStatus.Text = Error ?? "Changes are saved automatically.";

    private void SelectCategory(object Sender, SelectionChangedEventArgs E)
    {
        AppearancePage.Visibility = Categories.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExecutionPage.Visibility = Categories.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = Categories.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        EditorPage.Visibility = Categories.SelectedItem == EditorCategory ? Visibility.Visible : Visibility.Collapsed;
        ToolbarPage.Visibility = Categories.SelectedItem == ToolbarCategory ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ChangeSetting(object Sender, RoutedEventArgs E)
    {
        if (!Ready)
        {
            return;
        }

        bool ValidLimit = int.TryParse(RowLimitInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int Limit) &&
            Limit > 0;
        ValidationText.Text = ValidLimit ? "" : "Enter a whole number between 1 and 2,147,483,647.";
        ValidationText.Visibility = ValidLimit ? Visibility.Collapsed : Visibility.Visible;
        var SettingsValue = Settings with
        {
            DefaultSelectLimit = ValidLimit ? Limit : Settings.DefaultSelectLimit,
            ConfirmUnsafeUpdates = SafeUpdatesInput.IsChecked == true,
            Theme = ThemeInput.SelectedValue is WorkbayThemeName ThemeValue ? ThemeValue : Settings.Theme,
            RecordQueryHistory = RecordHistoryInput.IsChecked == true,
            QueryWordWrap = WordWrapInput.IsChecked == true,
            WrapWorkspaceTabs = WrapWorkspaceTabsInput.IsChecked == true,
            ToolbarIconsOnly = ToolbarIconsOnlyInput.IsChecked == true
        };
        PublishSettings(SettingsValue);
    }

    private void PublishSettings(WorkbaySettings SettingsArgument)
    {
        if (SettingsArgument != Settings)
        {
            Settings = SettingsArgument;
            SettingsChanged?.Invoke(SettingsArgument);
        }
    }
}
