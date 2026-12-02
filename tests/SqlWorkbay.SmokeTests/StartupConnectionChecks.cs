using System.IO;
using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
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
            foreach (string FilePath in new[] { FirstPath, SecondPath })
            {
                await OpenConnectDialogAsync(Window, Dialog =>
                {
                    Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.Sqlite);
                    Dialog.FileInput.Text = FilePath;
                    Click(Dialog.SubmitButton);
                });
                await WaitUntilAsync(() => GetActiveQuery(Window).Server?.Preferences.FilePath == FilePath &&
                    MainWindow.ExecuteQueryCommand.CanExecute(null, Window), "The selected SQLite file did not finish opening.");
            }
            ActiveDocument = GetActiveQuery(Window).DocumentId;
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
        var Saved = ConnectionPreferences.FromConnection(Options) with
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
