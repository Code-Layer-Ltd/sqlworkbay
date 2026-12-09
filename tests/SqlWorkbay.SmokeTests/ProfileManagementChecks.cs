using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckSavedProfileManagementAsync(string DirectoryPath)
    {
        string Workspace = Directory.CreateDirectory(Path.Combine(DirectoryPath, "manage-profiles")).FullName;
        string Settings = Path.Combine(Workspace, "connection.json");
        string ProfilesPath = Path.Combine(Workspace, UserDataDirectory.ProfilesFile);
        var Preferences = new ConnectionPreferencesFile(Settings);
        var Profiles = new LocalJsonFile<ConnectionPreferences[]>(ProfilesPath, ConnectionPreferencesFile.JsonOptions);
        var Inventory = new ConnectionPreferences("", 0, "", "", default, "", DatabaseEngine.Sqlite,
            Name: "Inventory", ProfileId: Guid.NewGuid(), FilePath: Program.WriteSqliteFixture(Workspace));
        var Reporting = new ConnectionPreferences("", 0, "", "", default, "", DatabaseEngine.Odbc,
            Name: "Reporting", ProfileId: Guid.NewGuid(), RememberPassword: true, DriverConnectionId: Guid.NewGuid(), ScopedCredential: true);
        const string DriverFixture = "DSN=ProfileFixture;PWD=synthetic-test-secret;";
        await Preferences.SaveAsync(Inventory, CancellationToken.None);
        await Profiles.SaveAsync([Inventory, Reporting], CancellationToken.None);
        WindowsCredentials.SaveScoped(Reporting, DriverFixture);
        WindowsCredentials.Save(Reporting.ProfileId!.Value, "", DriverFixture);
        try
        {
            var Window = CreateWindow(Settings, OpenConnectionOnLoad: true);
            try
            {
                Window.Show();
                var Query = GetActiveQuery(Window);
                await WaitUntilAsync(() => Query.Session is { IsConnected: true } && MainWindow.ConnectCommand.CanExecute(null, Window),
                    "The saved SQLite profile did not connect on startup.");
                var Session = Query.Session;

                await OpenProfileManagerAsync(Window, (_, Manager) =>
                {
                    Manager.NameInput.SetCurrentValue(TextBox.TextProperty, "Discarded name");
                    Manager.ProfileList.SelectedIndex = 1;
                    Click(Manager.RemoveButton);
                    Manager.Close();
                    return Task.CompletedTask;
                });
                Program.Check(Profiles.Load()?.SequenceEqual([Inventory, Reporting]) == true && WindowsCredentials.Read(Reporting) == DriverFixture,
                    "Cancelling profile management must discard pending edits and removals.");

                var Other = Inventory with { Name = "Other window", ProfileId = Guid.NewGuid() };
                await OpenProfileManagerAsync(Window, async (Connect, Manager) =>
                {
                    Program.Check(Manager.NameInput.Text == Inventory.Name, "Manage Profiles must open on the selected saved profile.");
                    Manager.NameInput.SetCurrentValue(TextBox.TextProperty, "Warehouse");
                    Manager.EnvironmentInput.SelectedValue = "Production";
                    Manager.ProfileList.SelectedIndex = 1;
                    Click(Manager.DuplicateButton);
                    Program.Check(Manager.NameInput.Text == "Reporting (copy)", "Duplicate must select the new copy for editing.");
                    Manager.EnvironmentInput.SelectedValue = "Staging";
                    Manager.ProfileList.SelectedIndex = 1;
                    Click(Manager.RemoveButton);
                    await Profiles.SaveAsync([Inventory, Reporting, Other], CancellationToken.None);
                    Click(Manager.SaveButton);
                    await WaitUntilAsync(() => !Manager.IsVisible && Connect.ProfileInput.IsEnabled, "Profile changes did not finish saving.");
                    Program.Check(Connect.ProfileNameInput.Text == "Warehouse" && Connect.ProfileInput.Items.Count == 4 &&
                        Connect.ReadRequest()?.Preferences.EnvironmentId == "Production",
                        "Saving must refresh the connection dialog with the renamed profile and its environment.");
                });

                var Saved = Profiles.Load()!;
                var Warehouse = Saved.Single(Profile => Profile.ProfileId == Inventory.ProfileId);
                var Copy = Saved.Single(Profile => Profile.Name == "Reporting (copy)");
                Program.Check(Warehouse == Inventory with { Name = "Warehouse", EnvironmentId = "Production" } &&
                    ReferenceEquals(Query.Session, Session) && Find<ComboBox>(Window, "ActiveServerBox").Text.StartsWith("Production · ", StringComparison.Ordinal),
                    "Renaming and labeling a profile must update the picker without replacing the active session.");
                Program.Check(Copy.ProfileId != Reporting.ProfileId && Copy.DriverConnectionId != Reporting.DriverConnectionId &&
                    Copy.EnvironmentId == "Staging" && WindowsCredentials.Read(Copy) == DriverFixture &&
                    !(await File.ReadAllTextAsync(ProfilesPath)).Contains("synthetic-test-secret", StringComparison.Ordinal),
                    "A duplicate must have its own identity and a separately stored Windows credential.");
                Program.Check(Saved.Contains(Other) && Saved.All(Profile => Profile.ProfileId != Reporting.ProfileId) && WindowsCredentials.Read(Reporting) is null &&
                    WindowsCredentials.Read(Reporting.ProfileId!.Value) is null && Preferences.Load() == Warehouse,
                    "Removing a profile must remove its credentials and keep unrelated profiles and the updated previous connection.");
            }
            finally
            {
                await CloseAsync(Window);
            }

            var Reopened = CreateWindow(Settings, OpenConnectionOnLoad: true);
            try
            {
                Reopened.Show();
                var Picker = Find<ComboBox>(Reopened, "ActiveServerBox");
                await WaitUntilAsync(() => Picker.Text.StartsWith("Production · ", StringComparison.Ordinal),
                    "The profile environment must return with the restored connection.");
                var RestoredSession = GetActiveQuery(Reopened).Session;
                await OpenProfileManagerAsync(Reopened, async (Connect, Manager) =>
                {
                    Click(Manager.RemoveButton);
                    Click(Manager.SaveButton);
                    await WaitUntilAsync(() => !Manager.IsVisible && Connect.ProfileInput.IsEnabled, "Removing the selected profile did not finish saving.");
                    Program.Check(Connect.ProfileInput.Text == "New profile" && Connect.ProfileNameInput.Text.Length == 0,
                        "Removing the selected profile must reset the connection form to a new profile.");
                });
                Program.Check(Preferences.Load() is { ProfileId: null, Name: null } Last && Last.FilePath == Inventory.FilePath &&
                    ReferenceEquals(GetActiveQuery(Reopened).Session, RestoredSession) && !Picker.Text.StartsWith("Production · ", StringComparison.Ordinal),
                    "Removing the active profile must drop its label and saved identity while keeping the open database session usable.");
            }
            finally
            {
                await CloseAsync(Reopened);
            }
        }
        finally
        {
            WindowsCredentials.RemoveScoped(Reporting);
            WindowsCredentials.Save(Reporting.ProfileId!.Value, "", null);
            foreach (var Added in (Profiles.Load() ?? []).Where(Profile => Profile.RememberPassword))
            {
                WindowsCredentials.RemoveScoped(Added);
            }
        }
        Console.WriteLine("PASS saved profiles rename, duplicate, remove, and label connections without reopening them");
    }

    private static async Task CheckEditableProfileEnvironmentsAsync(string DirectoryPath)
    {
        string Workspace = Directory.CreateDirectory(Path.Combine(DirectoryPath, "edit-environments")).FullName;
        string SettingsPath = Path.Combine(Workspace, UserDataDirectory.ConnectionFile);
        string EnvironmentsPath = Path.Combine(Workspace, UserDataDirectory.EnvironmentsFile);
        var Profile = new ConnectionPreferences("", 0, "", "", default, "", DatabaseEngine.Sqlite,
            Name: "Inventory", ProfileId: Guid.NewGuid(), FilePath: Program.WriteSqliteFixture(Workspace), EnvironmentId: "Production");
        await new ConnectionPreferencesFile(SettingsPath).SaveAsync(Profile, CancellationToken.None);
        await new LocalJsonFile<ConnectionPreferences[]>(Path.Combine(Workspace, UserDataDirectory.ProfilesFile), ConnectionPreferencesFile.JsonOptions)
            .SaveAsync([Profile], CancellationToken.None);
        var Window = CreateWindow(SettingsPath, OpenConnectionOnLoad: true);
        try
        {
            Window.Show();
            var Picker = Find<ComboBox>(Window, "ActiveServerBox");
            await WaitUntilAsync(() => Picker.IsEnabled && Picker.Text.StartsWith("Production · ", StringComparison.Ordinal),
                "An existing Production assignment must display with the default environment list.");
            await OpenProfileManagerAsync(Window, async (_, Manager) =>
            {
                var Editor = await OpenEnvironmentEditorAsync(Manager);
                Editor.NameInput.SetCurrentValue(TextBox.TextProperty, "Discarded label");
                Editor.Close();
                Program.Check(!File.Exists(EnvironmentsPath), "Closing the environment editor must discard unsaved changes.");

                Editor = await OpenEnvironmentEditorAsync(Manager);
                Editor.EnvironmentList.SelectedIndex = 2;
                Editor.NameInput.SetCurrentValue(TextBox.TextProperty, "Live");
                Click(Editor.AddButton);
                Editor.NameInput.SetCurrentValue(TextBox.TextProperty, "live");
                Click(Editor.SaveButton);
                Program.Check(Editor.IsVisible && Editor.EnvironmentStatus.IsVisible && !File.Exists(EnvironmentsPath),
                    "Environment names must be unique regardless of case.");
                Editor.NameInput.SetCurrentValue(TextBox.TextProperty, "QA");
                Click(Editor.SaveButton);
                await WaitUntilAsync(() => Manager.EnvironmentInput.SelectedItem is ProfileEnvironment { Name: "Live" },
                    "Renaming an environment must update the profile's selected label without changing its assignment.");
            });
            Program.Check(Picker.IsEnabled && Picker.Text.StartsWith("Live · ", StringComparison.Ordinal),
                "Renaming an environment must refresh the existing server picker when the dialogs close.");
        }
        finally
        {
            await CloseAsync(Window);
        }

        var Reopened = CreateWindow(SettingsPath, OpenConnectionOnLoad: true);
        try
        {
            Reopened.Show();
            var Picker = Find<ComboBox>(Reopened, "ActiveServerBox");
            await WaitUntilAsync(() => Picker.IsEnabled && Picker.Text.StartsWith("Live · ", StringComparison.Ordinal),
                "The renamed environment must return after restarting.");
            await OpenProfileManagerAsync(Reopened, async (Connect, Manager) =>
            {
                var Custom = Manager.EnvironmentInput.Items.OfType<ProfileEnvironment>().Single(Item => Item.Name == "QA");
                Manager.EnvironmentInput.SelectedValue = Custom.Id;
                Click(Manager.SaveButton);
                await WaitUntilAsync(() => !Manager.IsVisible && Connect.ProfileInput.IsEnabled, "The custom assignment did not save.");
            });
            Program.Check(Picker.Text.StartsWith("QA · ", StringComparison.Ordinal), "The server picker must display the assigned custom environment.");

            await OpenProfileManagerAsync(Reopened, async (_, Manager) =>
            {
                var Editor = await OpenEnvironmentEditorAsync(Manager);
                for (int Remaining = Editor.EnvironmentList.Items.Count; Remaining > 0; Remaining--)
                {
                    Click(Editor.RemoveButton);
                }
                Click(Editor.SaveButton);
                await WaitUntilAsync(() => Manager.EnvironmentInput.Items.Count == 1, "The custom list should allow removing all environments.");
                Program.Check(Manager.EnvironmentInput.SelectedItem is ProfileEnvironment { Id: "", Name: "None" },
                    "Profiles using a deleted environment must show None.");
            });
            Program.Check(Picker.Text.StartsWith("SQLite · ", StringComparison.Ordinal) && new ProfileEnvironmentsFile(EnvironmentsPath).Load().Length == 0,
                "Deleted labels must be absent from the active picker and the stored list.");
        }
        finally
        {
            await CloseAsync(Reopened);
        }
        Console.WriteLine("PASS environment labels can be added, renamed, and removed and retain their assignments across restarts");

        static async Task<EditEnvironmentsDialog> OpenEnvironmentEditorAsync(ManageProfilesDialog Manager)
        {
            InvokeButton(Manager.EditEnvironmentsButton);
            EditEnvironmentsDialog? Editor = null;
            await WaitUntilAsync(() => (Editor = Application.Current.Windows.OfType<EditEnvironmentsDialog>()
                .SingleOrDefault(Dialog => Dialog.Owner == Manager && Dialog.IsVisible)) is not null, "The environment editor did not open.");
            return Editor!;
        }
    }

    private static async Task OpenProfileManagerAsync(MainWindow Window, Func<ConnectionDialog, ManageProfilesDialog, Task> Interact)
    {
        var Interaction = Window.Dispatcher.InvokeAsync(async () =>
        {
            var Connect = Application.Current.Windows.OfType<ConnectionDialog>().Single(Dialog => Dialog.Owner == Window);
            ManageProfilesDialog? Manager = null;
            try
            {
                InvokeButton(Connect.ManageProfilesButton);
                await WaitUntilAsync(() => (Manager = Application.Current.Windows.OfType<ManageProfilesDialog>()
                    .SingleOrDefault(Dialog => Dialog.Owner == Connect && Dialog.IsVisible)) is not null,
                    "Manage Profiles did not open from the connection dialog.");
                await Interact(Connect, Manager!);
            }
            finally
            {
                if (Manager is { IsVisible: true })
                {
                    Manager.Close();
                }
                Connect.Close();
            }
        }, DispatcherPriority.Background);
        MainWindow.ConnectCommand.Execute(null, Window);
        await Interaction.Task.Unwrap();
    }
}
