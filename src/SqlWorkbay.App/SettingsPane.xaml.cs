using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace SqlWorkbay.App;

public partial class SettingsPane : UserControl
{
    private WorkbaySettings _settings;
    private bool _ready;

    internal SettingsPane(WorkbaySettings settings)
    {
        _settings = settings;
        InitializeComponent();
        RowLimitInput.Text = settings.DefaultSelectLimit.ToString(CultureInfo.InvariantCulture);
        SafeUpdatesInput.IsChecked = settings.ConfirmUnsafeUpdates;
        RecordHistoryInput.IsChecked = settings.RecordQueryHistory;
        WordWrapInput.IsChecked = settings.QueryWordWrap;
        WrapWorkspaceTabsInput.IsChecked = settings.WrapWorkspaceTabs;
        ToolbarIconsOnlyInput.IsChecked = settings.ToolbarIconsOnly;
        ThemeInput.SelectedValue = Enum.IsDefined(settings.Theme) ? settings.Theme : WorkbayThemes.DefaultTheme;
        ToolbarCommandsList.ItemsSource = _toolbarOptions;
        LoadToolbarOptions(settings.ToolbarButtons);
        UpdateToolbarMoveButtons();
        Categories.SelectedIndex = 0;
        _ready = true;
    }

    internal event Action<WorkbaySettings>? SettingsChanged;

    internal void ShowSaveStatus(string? error = null) =>
        SaveStatus.Text = error ?? "Changes are saved automatically.";

    private void SelectCategory(object sender, SelectionChangedEventArgs e)
    {
        AppearancePage.Visibility = Categories.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExecutionPage.Visibility = Categories.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = Categories.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        EditorPage.Visibility = Categories.SelectedItem == EditorCategory ? Visibility.Visible : Visibility.Collapsed;
        ToolbarPage.Visibility = Categories.SelectedItem == ToolbarCategory ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ChangeSetting(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        bool validLimit = int.TryParse(RowLimitInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int limit) &&
            limit > 0;
        ValidationText.Text = validLimit ? "" : "Enter a whole number between 1 and 2,147,483,647.";
        ValidationText.Visibility = validLimit ? Visibility.Collapsed : Visibility.Visible;
        var settings = _settings with
        {
            DefaultSelectLimit = validLimit ? limit : _settings.DefaultSelectLimit,
            ConfirmUnsafeUpdates = SafeUpdatesInput.IsChecked == true,
            Theme = ThemeInput.SelectedValue is WorkbayThemeName theme ? theme : _settings.Theme,
            RecordQueryHistory = RecordHistoryInput.IsChecked == true,
            QueryWordWrap = WordWrapInput.IsChecked == true,
            WrapWorkspaceTabs = WrapWorkspaceTabsInput.IsChecked == true,
            ToolbarIconsOnly = ToolbarIconsOnlyInput.IsChecked == true
        };
        PublishSettings(settings);
    }

    private void PublishSettings(WorkbaySettings settings)
    {
        if (settings != _settings)
        {
            _settings = settings;
            SettingsChanged?.Invoke(settings);
        }
    }
}
