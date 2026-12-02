using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace SqlWorkbay.App;

public partial class SettingsPane
{
    private readonly ObservableCollection<ToolbarOption> ToolbarOptions = [];

    internal void ShowToolbarSettings() => Categories.SelectedItem = ToolbarCategory;

    internal void RefreshToolbarAndEditorOptions(WorkbaySettings SettingsArgument)
    {
        if (SettingsArgument == Settings)
        {
            return;
        }

        bool ReloadToolbar = SettingsArgument.ToolbarButtons != Settings.ToolbarButtons;
        Ready = false;
        Settings = SettingsArgument;
        WordWrapInput.IsChecked = SettingsArgument.QueryWordWrap;
        ToolbarIconsOnlyInput.IsChecked = SettingsArgument.ToolbarIconsOnly;
        if (ReloadToolbar)
        {
            LoadToolbarOptions(SettingsArgument.ToolbarButtons);
        }
        Ready = true;
    }

    private void LoadToolbarOptions(ToolbarButtonSetting[]? Stored)
    {
        string? Selected = (ToolbarCommandsList.SelectedItem as ToolbarOption)?.Id;
        ToolbarOptions.Clear();
        foreach (var Button in ToolbarLayout.Normalize(Stored))
        {
            ToolbarOptions.Add(new ToolbarOption(Button.Id, Button.Visible));
        }
        ToolbarCommandsList.SelectedItem = ToolbarOptions.FirstOrDefault(Option => Option.Id == Selected);
    }

    private void UpdateToolbarMoveButtons(object Sender, SelectionChangedEventArgs E) => UpdateToolbarMoveButtons();

    private void UpdateToolbarMoveButtons()
    {
        int Index = ToolbarCommandsList.SelectedIndex;
        MoveToolbarUpButton.IsEnabled = Index > 0;
        MoveToolbarDownButton.IsEnabled = Index >= 0 && Index < ToolbarOptions.Count - 1;
    }

    private void ChangeToolbarVisibility(object Sender, RoutedEventArgs E)
    {
        if (Ready && Sender is CheckBox { DataContext: ToolbarOption Option, IsChecked: bool Visible } && Option.Visible != Visible)
        {
            Option.Visible = Visible;
            SaveToolbarOptions();
        }
    }

    private void MoveToolbarButton(object Sender, RoutedEventArgs E)
    {
        int Current = ToolbarCommandsList.SelectedIndex;
        int Destination = Current + (ReferenceEquals(Sender, MoveToolbarUpButton) ? -1 : 1);
        if (Current >= 0 && Destination >= 0 && Destination < ToolbarOptions.Count)
        {
            var Selected = ToolbarOptions[Current];
            ToolbarOptions.Move(Current, Destination);
            ToolbarCommandsList.SelectedItem = Selected;
            ToolbarCommandsList.ScrollIntoView(Selected);
            UpdateToolbarMoveButtons();
            SaveToolbarOptions();
        }
    }

    private void SaveToolbarOptions() =>
        PublishSettings(Settings with
        {
            ToolbarButtons = ToolbarOptions.Select(Option => new ToolbarButtonSetting(Option.Id, Option.Visible)).ToArray()
        });

    private void RestoreToolbarDefaults(object Sender, RoutedEventArgs E)
    {
        var Defaults = Settings with { ToolbarButtons = null, ToolbarIconsOnly = false };
        if (Defaults != Settings)
        {
            RefreshToolbarAndEditorOptions(Defaults);
            SettingsChanged?.Invoke(Defaults);
        }
    }

    private sealed class ToolbarOption(string IdArgument, bool VisibleArgument)
    {
        public string Id { get; } = IdArgument;
        public string Label => ToolbarLayout.LabelFor(Id);
        public bool Visible { get; set; } = VisibleArgument;
    }
}
