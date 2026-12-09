using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace SqlWorkbay.App;

internal sealed record SavedProfileChange(ConnectionPreferences Original, ConnectionPreferences? Replacement);

public partial class ManageProfilesDialog : Window
{
    private readonly ConnectionPreferences[] Originals;
    private readonly ObservableCollection<ProfileEntry> Entries;
    private readonly Func<IReadOnlyList<SavedProfileChange>, Task<string?>> SaveProfiles;
    private readonly Func<ProfileEnvironment[], ProfileEnvironment[], Task> SaveEnvironments;
    private ProfileEnvironment[] Environments;
    private bool UpdatingEnvironment;
    private bool Saving;

    internal ManageProfilesDialog(ConnectionPreferences[] Profiles, Guid? SelectedId, ProfileEnvironment[] EnvironmentValues,
        Func<IReadOnlyList<SavedProfileChange>, Task<string?>> SaveProfilesArgument,
        Func<ProfileEnvironment[], ProfileEnvironment[], Task> SaveEnvironmentsArgument)
    {
        Originals = Profiles;
        Entries = new(Profiles.Select(Profile => new ProfileEntry(Profile, Profile)));
        SaveProfiles = SaveProfilesArgument;
        SaveEnvironments = SaveEnvironmentsArgument;
        Environments = EnvironmentValues;
        InitializeComponent();
        UpdateEnvironmentInput(RefreshChoices: true);
        ProfileList.ItemsSource = Entries;
        ProfileList.SelectedItem = Entries.FirstOrDefault(Entry => Entry.Preferences.ProfileId == SelectedId) ?? Entries.FirstOrDefault();
        SaveButton.IsEnabled = Profiles.Length > 0;
        UpdateSelection();
    }

    internal string? SaveWarning { get; private set; }

    private void ShowSelectedProfile(object Sender, SelectionChangedEventArgs E) => UpdateSelection();

    private void UpdateSelection()
    {
        ProfileEditor.Visibility = ProfileList.SelectedItem is ProfileEntry ? Visibility.Visible : Visibility.Collapsed;
        EmptyProfiles.Visibility = Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateEnvironmentInput();
    }

    private void UpdateEnvironmentInput(bool RefreshChoices = false)
    {
        UpdatingEnvironment = true;
        try
        {
            if (RefreshChoices)
            {
                EnvironmentInput.ItemsSource = (ProfileEnvironment[])[ProfileEnvironment.Unassigned, .. Environments];
            }
            string? Id = (ProfileList.SelectedItem as ProfileEntry)?.EnvironmentId;
            EnvironmentInput.SelectedValue = Environments.FirstOrDefault(Item => Item.HasId(Id))?.Id ?? ProfileEnvironment.Unassigned.Id;
        }
        finally
        {
            UpdatingEnvironment = false;
        }
    }

    private void ChangeEnvironment(object Sender, SelectionChangedEventArgs E)
    {
        if (!UpdatingEnvironment && ProfileList.SelectedItem is ProfileEntry Entry && EnvironmentInput.SelectedItem is ProfileEnvironment Choice)
        {
            Entry.EnvironmentId = Choice.Id.Length == 0 ? null : Choice.Id;
        }
    }

    private void EditEnvironments(object Sender, RoutedEventArgs E)
    {
        var Dialog = new EditEnvironmentsDialog(Environments, Updated => SaveEnvironments(Environments, Updated)) { Owner = this };
        if (Dialog.ShowDialog() == true && Dialog.SavedEnvironments is { } Updated)
        {
            Environments = Updated;
            UpdateEnvironmentInput(RefreshChoices: true);
        }
    }

    private void DuplicateProfile(object Sender, RoutedEventArgs E)
    {
        if (ProfileList.SelectedItem is not ProfileEntry Source)
        {
            return;
        }

        string BaseName = string.IsNullOrWhiteSpace(Source.Name) ? Source.Original.Name! : Source.Name.Trim();
        int Number = 1;
        string Name = CopyName(" (copy)");
        while (Entries.Any(Entry => string.Equals(Entry.Name.Trim(), Name, StringComparison.CurrentCultureIgnoreCase)))
        {
            Name = CopyName($" (copy {++Number})");
        }

        var Copy = new ProfileEntry(Source.Original, Source.Preferences with
        {
            Name = Name,
            ProfileId = Guid.NewGuid(),
            EnvironmentId = Source.EnvironmentId,
            DriverConnectionId = Source.Preferences.DriverConnectionId is null ? null : Guid.NewGuid(),
            RememberPassword = false,
            ScopedCredential = false
        });
        Entries.Insert(ProfileList.SelectedIndex + 1, Copy);
        ProfileList.SelectedItem = Copy;
        ProfileList.ScrollIntoView(Copy);
        NameInput.Focus();
        NameInput.SelectAll();

        string CopyName(string Suffix) => BaseName[..Math.Min(BaseName.Length, NameInput.MaxLength - Suffix.Length)].TrimEnd() + Suffix;
    }

    private void RemoveProfile(object Sender, RoutedEventArgs E)
    {
        if (ProfileList.SelectedItem is not ProfileEntry Entry)
        {
            return;
        }

        int Index = ProfileList.SelectedIndex;
        Entries.RemoveAt(Index);
        ProfileList.SelectedIndex = Math.Min(Index, Entries.Count - 1);
        if (Entry.Preferences.ProfileId == Entry.Original.ProfileId)
        {
            ShowStatus("Save changes to remove the profile and its saved credential.", IsError: false);
        }
    }

    private async void SaveChangesAsync(object Sender, RoutedEventArgs E)
    {
        var Changes = new List<SavedProfileChange>();
        foreach (var Entry in Entries)
        {
            string Name = Entry.Name.Trim();
            if (Name.Length == 0)
            {
                ProfileList.SelectedItem = Entry;
                ShowStatus("Enter a profile name.");
                NameInput.Focus();
                return;
            }
            var Updated = Entry.Preferences with { Name = Name, EnvironmentId = Entry.EnvironmentId };
            if (Updated != Entry.Original)
            {
                Changes.Add(new(Entry.Original, Updated));
            }
        }
        var Remaining = Entries.Select(Entry => Entry.Preferences.ProfileId).ToHashSet();
        Changes.AddRange(Originals.Where(Profile => !Remaining.Contains(Profile.ProfileId)).Select(Profile => new SavedProfileChange(Profile, null)));
        if (Changes.Count == 0)
        {
            Close();
            return;
        }

        Saving = true;
        ProfileManagerFields.IsEnabled = false;
        try
        {
            SaveWarning = await SaveProfiles(Changes);
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or Win32Exception or JsonException)
        {
            ShowStatus($"Could not save profile changes. {Error.Message}");
            return;
        }
        finally
        {
            Saving = false;
            ProfileManagerFields.IsEnabled = true;
        }
        DialogResult = true;
    }

    private void ShowStatus(string Message, bool IsError = true)
    {
        ProfileStatus.SetResourceReference(TextBlock.ForegroundProperty, IsError ? "Danger" : "SecondaryInk");
        ProfileStatus.Text = Message;
        ProfileStatus.Visibility = Visibility.Visible;
    }

    protected override void OnClosing(CancelEventArgs E)
    {
        E.Cancel = Saving;
        base.OnClosing(E);
    }

    private sealed class ProfileEntry(ConnectionPreferences OriginalValue, ConnectionPreferences PreferencesValue) : INotifyPropertyChanged
    {
        internal ConnectionPreferences Original { get; } = OriginalValue;
        internal ConnectionPreferences Preferences { get; } = PreferencesValue;
        internal string? EnvironmentId { get; set; } = PreferencesValue.EnvironmentId;
        public string Name
        {
            get => field;
            set
            {
                field = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        } = PreferencesValue.Name!;

        public string Details => Preferences.DriverConnectionId is null
            ? $"{DatabaseProviders.NameFor(Preferences.Engine)} · {Preferences.Endpoint}" : DatabaseProviders.NameFor(Preferences.Engine);

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
