using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace SqlWorkbay.App;

public partial class EditEnvironmentsDialog : Window
{
    private readonly ProfileEnvironment[] Originals;
    private readonly ObservableCollection<EnvironmentEntry> Entries;
    private readonly Func<ProfileEnvironment[], Task> SaveEnvironments;
    private bool Saving;

    internal EditEnvironmentsDialog(ProfileEnvironment[] Environments, Func<ProfileEnvironment[], Task> SaveEnvironmentsArgument)
    {
        Originals = Environments;
        Entries = new(Environments.Select(Item => new EnvironmentEntry(Item.Id, Item.Name)));
        SaveEnvironments = SaveEnvironmentsArgument;
        InitializeComponent();
        EnvironmentList.ItemsSource = Entries;
        EnvironmentList.SelectedIndex = Entries.Count == 0 ? -1 : 0;
        UpdateSelection();
    }

    internal ProfileEnvironment[]? SavedEnvironments { get; private set; }

    private void ShowSelectedEnvironment(object Sender, SelectionChangedEventArgs E) => UpdateSelection();

    private void UpdateSelection()
    {
        bool Selected = EnvironmentList.SelectedItem is EnvironmentEntry;
        NameEditor.Visibility = Selected ? Visibility.Visible : Visibility.Collapsed;
        RemoveButton.IsEnabled = Selected;
        EmptyEnvironments.Visibility = Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddEnvironment(object Sender, RoutedEventArgs E)
    {
        var Item = new EnvironmentEntry(Guid.NewGuid().ToString("N"), "New environment");
        Entries.Add(Item);
        EnvironmentList.SelectedItem = Item;
        EnvironmentList.ScrollIntoView(Item);
        NameInput.Focus();
        NameInput.SelectAll();
    }

    private void RemoveEnvironment(object Sender, RoutedEventArgs E)
    {
        if (EnvironmentList.SelectedItem is not EnvironmentEntry Item)
        {
            return;
        }
        int Index = EnvironmentList.SelectedIndex;
        Entries.RemoveAt(Index);
        EnvironmentList.SelectedIndex = Math.Min(Index, Entries.Count - 1);
        if (Originals.Any(Original => Original.HasId(Item.Id)))
        {
            ShowStatus("Saving removes this label from any profiles that use it.", IsError: false);
        }
    }

    private async void SaveEnvironmentsAsync(object Sender, RoutedEventArgs E)
    {
        var Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ProfileEnvironment.Unassigned.Name };
        foreach (var Entry in Entries)
        {
            string Name = Entry.Name.Trim();
            if (Name.Length == 0 || !Names.Add(Name))
            {
                EnvironmentList.SelectedItem = Entry;
                ShowStatus(Name.Length == 0 ? "Enter an environment name." : "Choose a unique environment name. None is reserved for unassigned profiles.");
                NameInput.Focus();
                return;
            }
        }

        var Updated = Entries.Select(Entry => new ProfileEnvironment(Entry.Id, Entry.Name.Trim())).ToArray();
        if (Updated.SequenceEqual(Originals))
        {
            Close();
            return;
        }

        Saving = true;
        EnvironmentFields.IsEnabled = false;
        try
        {
            await SaveEnvironments(Updated);
            SavedEnvironments = Updated;
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
        {
            ShowStatus($"Could not save environments. {Error.Message}");
            return;
        }
        finally
        {
            Saving = false;
            EnvironmentFields.IsEnabled = true;
        }
        DialogResult = true;
    }

    private void ShowStatus(string Message, bool IsError = true)
    {
        EnvironmentStatus.SetResourceReference(TextBlock.ForegroundProperty, IsError ? "Danger" : "SecondaryInk");
        EnvironmentStatus.Text = Message;
        EnvironmentStatus.Visibility = Visibility.Visible;
    }

    protected override void OnClosing(CancelEventArgs E)
    {
        E.Cancel = Saving;
        base.OnClosing(E);
    }

    private sealed class EnvironmentEntry(string IdValue, string NameValue) : INotifyPropertyChanged
    {
        internal string Id { get; } = IdValue;
        public string Name
        {
            get => field;
            set
            {
                field = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        } = NameValue;

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
