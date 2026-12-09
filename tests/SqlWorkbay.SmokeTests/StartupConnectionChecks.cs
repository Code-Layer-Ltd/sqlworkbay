using System.IO;
using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static void CheckCredentialTargetChanges()
    {
        const string Secret = "local synthetic smoke value";
        var Profile = new ConnectionPreferences("first.invalid", 3306, "fixture", "demo", ConnectionTlsMode.VerifyIdentity, "",
            Name: "Fixture", ProfileId: Guid.NewGuid(), RememberPassword: true, ScopedCredential: true);
        WindowsCredentials.SaveScoped(Profile, Secret);
        try
        {
            var Window = new ConnectionDialog(Profile, [Profile]);
            Window.DatabaseInput.Text = "another_database";
            Program.Check(Window.ReadRequest()?.Secret == Secret, "Changing the requested database must retain a credential for the same account.");
            Window.HostInput.Text = "second.invalid";
            Program.Check(Window.ReadRequest()?.Secret is { Length: 0 } &&
                WindowsCredentials.Read(Profile with { Host = "second.invalid" }) is null,
                "A saved password cannot follow a profile to a different server.");
            Window.PasswordInput.Password = "replacement";
            Window.UserInput.Text = "different_user";
            Program.Check(Window.ReadRequest()?.Secret is { Length: 0 }, "Changing the account must clear the old credential.");
            Window.Close();

            var TlsWindow = new ConnectionDialog(Profile, [Profile]);
            TlsWindow.TlsInput.SelectedIndex = 1;
            Program.Check(TlsWindow.ReadRequest()?.Secret is { Length: 0 }, "Changing TLS settings must clear a saved credential.");
            TlsWindow.PasswordInput.Password = Secret;
            TlsWindow.TlsInput.SelectedIndex = 0;
            Program.Check(TlsWindow.ReadRequest()?.Secret == Secret, "A freshly entered password remains available when adjusting TLS options.");
            TlsWindow.Close();
        }
        finally
        {
            WindowsCredentials.RemoveScoped(Profile);
        }
        Console.WriteLine("PASS saved credentials are bound to their server and account");
    }

    private static void CheckNewConnectionProfile()
    {
        var Profile = new ConnectionPreferences("first.invalid", 3307, "fixture", "demo", ConnectionTlsMode.RequireEncryption, "",
            Name: "Fixture", ProfileId: Guid.NewGuid(), ReadOnly: true);
        var Dialog = new ConnectionDialog(Profile, [Profile], StartupError: "Could not reconnect.");
        try
        {
            Program.Check(Dialog.ProfileInput.SelectedIndex == 1 && Dialog.ReadRequest()?.Preferences.ProfileId == Profile.ProfileId,
                "The dialog must open on the saved profile and retain its ID.");
            Program.Check(Dialog.ProfileNamePlaceholder.Visibility == Visibility.Collapsed,
                "A saved profile name must hide the placeholder.");
            Dialog.PasswordInput.Password = "synthetic smoke value";
            Dialog.RememberPasswordInput.IsChecked = true;

            Dialog.ProfileInput.SelectedIndex = 0;
            Program.Check(Dialog.ProfileInput.Text == "New profile" && Dialog.ProfileNameInput.Text.Length == 0 &&
                Dialog.HostInput.Text == "localhost" && Dialog.PortInput.Text == "3306" && Dialog.UserInput.Text.Length == 0 &&
                Dialog.PasswordInput.Password.Length == 0 && Dialog.DatabaseInput.Text.Length == 0 && Dialog.TlsInput.SelectedIndex == 0 &&
                Dialog.RememberPasswordInput.IsChecked == false && Dialog.ReadOnlyInput.IsChecked == false &&
                Dialog.ValidationText.Visibility == Visibility.Collapsed,
                "New profile must clear the previous connection and restore defaults.");
            Dialog.UserInput.Text = "fixture";
            Program.Check(Dialog.ReadRequest()?.Preferences is { ProfileId: null, Name: null },
                "A new connection can be used without saving a profile.");
            Program.Check(Dialog.ProfileNamePlaceholder.Visibility == Visibility.Visible &&
                Dialog.ProfileNamePlaceholder.Text == DatabaseProviders.NameFor(DatabaseEngine.MySql),
                "An empty profile name must display the selected engine as its placeholder.");
            Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.PostgreSql);
            Program.Check(Dialog.ProfileNamePlaceholder.Text == DatabaseProviders.NameFor(DatabaseEngine.PostgreSql) &&
                Dialog.ReadRequest()?.Preferences is { ProfileId: null, Name: null },
                "Switching engines must update the placeholder without filling in a profile name.");
            Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.MySql);
            Dialog.ProfileNameInput.Text = Profile.Name!;
            Program.Check(Dialog.ProfileNamePlaceholder.Visibility == Visibility.Collapsed &&
                Dialog.ReadRequest()?.Preferences.ProfileId is { } NewId && NewId != Profile.ProfileId,
                "A new profile must get its own ID even when it uses an existing name.");

            Dialog.ProfileInput.SelectedIndex = 1;
            Program.Check(Dialog.ReadRequest()?.Preferences.ProfileId == Profile.ProfileId && Dialog.HostInput.Text == Profile.Host,
                "Selecting the saved profile again must restore its settings.");
        }
        finally
        {
            Dialog.Close();
        }

        var Previous = new ConnectionDialog(Profile with { ProfileId = null, Name = null }, SelectedEngine: DatabaseEngine.PostgreSql);
        try
        {
            Program.Check(Previous.ProfileInput.Text == "Previous connection" && Previous.HostInput.Text == Profile.Host,
                "An unnamed previous connection must still be prefilled.");
            Previous.ProfileInput.SelectedIndex = 0;
            Program.Check(Previous.HostInput.Text == "localhost" && Previous.PortInput.Text == "5432",
                "New profile must also be available with no saved profiles and use the selected engine's defaults.");
        }
        finally
        {
            Previous.Close();
        }
        Console.WriteLine("PASS new profile resets the connection, shows the engine placeholder, and keeps saved profiles available");
    }

    private static async Task CheckStartupConnectionsAsync(string DirectoryPath)
    {
        string Workspace = Directory.CreateDirectory(Path.Combine(DirectoryPath, "startup-connections")).FullName;
        string SettingsPath = Path.Combine(Workspace, "connection.json");
        string FirstPath = Program.WriteSqliteFixture(Directory.CreateDirectory(Path.Combine(Workspace, "first")).FullName);
        string SecondPath = Program.WriteSqliteFixture(Directory.CreateDirectory(Path.Combine(Workspace, "second")).FullName);
        Guid ActiveDocument;

        var Window = CreateWindow(SettingsPath);
        try
        {
            Window.Show();
            var ExplorerConnect = Find<Button>(Window, "ExplorerConnectButton");
            foreach (string FilePath in new[] { FirstPath, SecondPath })
            {
                await WaitUntilAsync(() => ExplorerConnect.IsVisible && ExplorerConnect.IsEnabled,
                    "The Object Explorer Connect button must be available to open a database.");
                await OpenConnectDialogAsync(Window, Dialog =>
                {
                    Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.Sqlite);
                    Dialog.FileInput.Text = FilePath;
                    Click(Dialog.SubmitButton);
                }, Open: () => InvokeButton(ExplorerConnect));
                await WaitUntilAsync(() => GetActiveQuery(Window).Server?.Preferences.FilePath == FilePath &&
                    MainWindow.ExecuteQueryCommand.CanExecute(null, Window), "The selected SQLite file did not finish opening.");
            }
            var Active = GetActiveQuery(Window);
            Active.Editor.Text = "SELECT 2;";
            ActiveDocument = Active.DocumentId;
        }
        finally
        {
            await CloseAsync(Window);
        }

        await CheckReopenedAsync([FirstPath, SecondPath], async Reopened =>
        {
            var Active = GetActiveQuery(Reopened);
            Program.Check(Active.Server?.Preferences.FilePath == SecondPath && MainWindow.ExecuteQueryCommand.CanExecute(null, Reopened),
                "Startup must reconnect the active query tab to its database.");
            await ExecuteAsync(Reopened, Active, "SELECT 42 AS restored;");
            Program.Check(((ResultGridRow)Active.ResultsGrid.Items[0])[0] == "42", "The restored connection must be ready to run queries.");
            MainWindow.DisconnectCommand.Execute(null, Reopened);
            await WaitUntilAsync(() => Active.Server is null && MainWindow.ConnectCommand.CanExecute(null, Reopened),
                "The explicit disconnect did not finish.");
        });

        await CheckReopenedAsync([FirstPath], Reopened =>
        {
            Program.Check(GetActiveQuery(Reopened).Server is null, "Startup must honor an explicit disconnect while restoring other open databases.");
            return Task.CompletedTask;
        });

        File.Move(FirstPath, FirstPath + ".moved");
        var Fallback = CreateWindow(SettingsPath, OpenConnectionOnLoad: true);
        ConnectionDialog? Retry = null;
        try
        {
            Fallback.Show();
            await WaitUntilAsync(() => (Retry = Application.Current.Windows.OfType<ConnectionDialog>()
                .SingleOrDefault(Candidate => Candidate.Owner == Fallback && Candidate.IsVisible)) is not null,
                "Startup must offer the connection dialog when the saved database cannot open.");
            Program.Check(Retry!.FileInput.Text == FirstPath && Retry.ValidationText.Text.Contains("Could not reconnect", StringComparison.Ordinal),
                "The fallback dialog must show the failed target and its connection error.");
        }
        finally
        {
            Retry?.Close();
            await CloseAsync(Fallback);
        }
        Console.WriteLine("PASS startup reconnects open databases, respects explicit disconnects, and offers a retry after failure");

        async Task CheckReopenedAsync(string[] ExpectedPaths, Func<MainWindow, Task> Check)
        {
            var Reopened = CreateWindow(SettingsPath, OpenConnectionOnLoad: true);
            ConnectionDialog? Dialog = null;
            try
            {
                Reopened.Show();
                var Tree = Find<TreeView>(Reopened, "ObjectTree");
                await WaitUntilAsync(() => (Tree.Items.Count == ExpectedPaths.Length && MainWindow.ConnectCommand.CanExecute(null, Reopened)) ||
                    (Dialog = Application.Current.Windows.OfType<ConnectionDialog>()
                        .SingleOrDefault(Candidate => Candidate.Owner == Reopened && Candidate.IsVisible)) is not null,
                    "Startup must restore the open databases.");
                Program.Check(Dialog is null && Tree.Items.OfType<ExplorerNode>().Select(Node => Node.Server?.Preferences.FilePath)
                    .SequenceEqual(ExpectedPaths) && GetActiveQuery(Reopened).DocumentId == ActiveDocument,
                    "Startup must restore the open databases and active tab without a connection dialog.");
                await Check(Reopened);
            }
            finally
            {
                Dialog?.Close();
                await CloseAsync(Reopened);
            }
        }
    }

    private static async Task CheckRememberedMySqlStartupAsync(MySqlConnectionOptions Options, string DirectoryPath)
    {
        string Workspace = Directory.CreateDirectory(Path.Combine(DirectoryPath, "remembered-startup")).FullName;
        string SettingsPath = Path.Combine(Workspace, "connection.json");
        Guid ProfileIdValue = Guid.NewGuid();
        var Saved = MySqlPreferences(Options) with
        {
            Name = "Startup smoke fixture",
            ProfileId = ProfileIdValue,
            RememberPassword = true
        };
        await new ConnectionPreferencesFile(SettingsPath).SaveAsync(Saved, CancellationToken.None);
        await new LocalJsonFile<ConnectionPreferences[]>(Path.Combine(Workspace, UserDataDirectory.ProfilesFile),
            ConnectionPreferencesFile.JsonOptions).SaveAsync([Saved], CancellationToken.None);
        WindowsCredentials.Save(ProfileIdValue, Saved.User, Options.Password);
        try
        {
            for (int Launch = 0; Launch < 2; Launch++)
            {
                var Window = CreateWindow(SettingsPath, OpenConnectionOnLoad: true);
                ConnectionDialog? Dialog = null;
                try
                {
                    Window.Show();
                    var Query = GetActiveQuery(Window);
                    await WaitUntilAsync(() => (Query.Session is { IsConnected: true } && MainWindow.ExecuteQueryCommand.CanExecute(null, Window)) ||
                        (Dialog = Application.Current.Windows.OfType<ConnectionDialog>()
                            .SingleOrDefault(Candidate => Candidate.Owner == Window && Candidate.IsVisible)) is not null,
                        "Startup must attempt the saved MySQL connection.");
                    Program.Check(Dialog is null && Query.Server?.Preferences.ProfileId == ProfileIdValue,
                        "Startup must reuse the saved MySQL password and connect without opening the modal.");
                    if (Launch == 0)
                    {
                        const string Missing = "`sqlworkbay_missing_delete_target`";
                        Query.Editor.Text = $"DELETE FROM `information_schema`.{Missing}";
                        await WaitUntilAsync(() => Query.Editor.SyntaxErrorRange == new SqlTextSpan(Query.Editor.Text.IndexOf(Missing, StringComparison.Ordinal), Missing.Length) &&
                            Query.Editor.SyntaxDiagnostic?.Message.Contains("information_schema", StringComparison.Ordinal) == true,
                            "A missing MySQL table should be underlined using the live catalog before execution.");
                        Program.Check(Query.Operation is null && !Query.IsOutputVisible &&
                            await Query.Server!.Completion!.FindMissingTableAsync(new("information_schema", "COLUMNS", default), null, default) is null,
                            "The catalog should recognize visible objects without executing the editor's DELETE.");
                        Console.WriteLine("PASS MySQL catalog diagnostics underline missing DELETE targets without executing the query");
                    }
                    await ExecuteAsync(Window, Query, "SELECT 42 AS restored;");
                    Program.Check(((ResultGridRow)Query.ResultsGrid.Items[0])[0] == "42",
                        "The remembered MySQL connection must be ready to run queries.");
                }
                finally
                {
                    Dialog?.Close();
                    await CloseAsync(Window);
                }
            }
        }
        finally
        {
            WindowsCredentials.Save(ProfileIdValue, Saved.User, null);
        }
        Console.WriteLine("PASS startup reuses a saved MySQL password from Windows Credential Manager");
    }
}
