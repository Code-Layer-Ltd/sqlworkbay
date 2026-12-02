using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace SqlWorkbay.App;

public partial class SettingsPane
{
    private readonly ObservableCollection<ToolbarOption> _toolbarOptions = [];

    internal void ShowToolbarSettings() => Categories.SelectedItem = ToolbarCategory;

    internal void RefreshToolbarAndEditorOptions(WorkbaySettings settings)
    {
        if (settings == _settings)
        {
            return;
        }

        bool reloadToolbar = settings.ToolbarButtons != _settings.ToolbarButtons;
        _ready = false;
        _settings = settings;
        WordWrapInput.IsChecked = settings.QueryWordWrap;
        ToolbarIconsOnlyInput.IsChecked = settings.ToolbarIconsOnly;
        if (reloadToolbar)
        {
            LoadToolbarOptions(settings.ToolbarButtons);
        }
        _ready = true;
    }

    private void LoadToolbarOptions(ToolbarButtonSetting[]? stored)
    {
        string? selected = (ToolbarCommandsList.SelectedItem as ToolbarOption)?.Id;
        _toolbarOptions.Clear();
        foreach (var button in ToolbarLayout.Normalize(stored))
        {
            _toolbarOptions.Add(new ToolbarOption(button.Id, button.Visible));
        }
        ToolbarCommandsList.SelectedItem = _toolbarOptions.FirstOrDefault(option => option.Id == selected);
    }

    private void UpdateToolbarMoveButtons(object sender, SelectionChangedEventArgs e) => UpdateToolbarMoveButtons();

    private void UpdateToolbarMoveButtons()
    {
        int index = ToolbarCommandsList.SelectedIndex;
        MoveToolbarUpButton.IsEnabled = index > 0;
        MoveToolbarDownButton.IsEnabled = index >= 0 && index < _toolbarOptions.Count - 1;
    }

    private void ChangeToolbarVisibility(object sender, RoutedEventArgs e)
    {
        if (_ready && sender is CheckBox { DataContext: ToolbarOption option, IsChecked: bool visible } && option.Visible != visible)
        {
            option.Visible = visible;
            SaveToolbarOptions();
        }
    }

    private void MoveToolbarButton(object sender, RoutedEventArgs e)
    {
        int current = ToolbarCommandsList.SelectedIndex;
        int destination = current + (ReferenceEquals(sender, MoveToolbarUpButton) ? -1 : 1);
        if (current >= 0 && destination >= 0 && destination < _toolbarOptions.Count)
        {
            var selected = _toolbarOptions[current];
            _toolbarOptions.Move(current, destination);
            ToolbarCommandsList.SelectedItem = selected;
            ToolbarCommandsList.ScrollIntoView(selected);
            UpdateToolbarMoveButtons();
            SaveToolbarOptions();
        }
    }

    private void SaveToolbarOptions() =>
        PublishSettings(_settings with
        {
            ToolbarButtons = _toolbarOptions.Select(option => new ToolbarButtonSetting(option.Id, option.Visible)).ToArray()
        });

    private void RestoreToolbarDefaults(object sender, RoutedEventArgs e)
    {
        var defaults = _settings with { ToolbarButtons = null, ToolbarIconsOnly = false };
        if (defaults != _settings)
        {
            RefreshToolbarAndEditorOptions(defaults);
            SettingsChanged?.Invoke(defaults);
        }
    }

    private sealed class ToolbarOption(string id, bool visible)
    {
        public string Id { get; } = id;
        public string Label => ToolbarLayout.LabelFor(Id);
        public bool Visible { get; set; } = visible;
    }
}
