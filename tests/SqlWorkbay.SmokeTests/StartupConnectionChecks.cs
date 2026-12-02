using System.IO;
using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckStartupConnectionsAsync(string directory)
    {
        string workspace = Directory.CreateDirectory(Path.Combine(directory, "startup-connections")).FullName;
        string settingsPath = Path.Combine(workspace, "connection.json");
        string firstPath = Program.WriteSqliteFixture(Directory.CreateDirectory(Path.Combine(workspace, "first")).FullName);
        string secondPath = Program.WriteSqliteFixture(Directory.CreateDirectory(Path.Combine(workspace, "second")).FullName);
        Guid activeDocument;

        var window = CreateWindow(settingsPath);
        try
        {
            window.Show();
            foreach (string path in new[] { firstPath, secondPath })
            {
                await OpenConnectDialogAsync(window, dialog =>
                {
                    dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.Sqlite);
                    dialog.FileInput.Text = path;
                    Click(dialog.SubmitButton);
                });
                await WaitUntilAsync(() => GetActiveQuery(window).Server?.Preferences.FilePath == path &&
                    MainWindow.ExecuteQueryCommand.CanExecute(null, window), "The selected SQLite file did not finish opening.");
            }
            activeDocument = GetActiveQuery(window).DocumentId;
        }
        finally
        {
            await CloseAsync(window);
        }

        await CheckReopenedAsync([firstPath, secondPath], async reopened =>
        {
            var active = GetActiveQuery(reopened);
            Program.Check(active.Server?.Preferences.FilePath == secondPath && MainWindow.ExecuteQueryCommand.CanExecute(null, reopened),
                "Startup must reconnect the active query tab to its database.");
            await ExecuteAsync(reopened, active, "SELECT 42 AS restored;");
            Program.Check(((ResultGridRow)active.ResultsGrid.Items[0])[0] == "42", "The restored connection must be ready to run queries.");
            MainWindow.DisconnectCommand.Execute(null, reopened);
            await WaitUntilAsync(() => active.Server is null && MainWindow.ConnectCommand.CanExecute(null, reopened),
                "The explicit disconnect did not finish.");
        });

        await CheckReopenedAsync([firstPath], reopened =>
        {
            Program.Check(GetActiveQuery(reopened).Server is null, "Startup must honor an explicit disconnect while restoring other open databases.");
            return Task.CompletedTask;
        });

        File.Move(firstPath, firstPath + ".moved");
        var fallback = CreateWindow(settingsPath, openConnectionOnLoad: true);
        ConnectionDialog? retry = null;
        try
        {
            fallback.Show();
            await WaitUntilAsync(() => (retry = Application.Current.Windows.OfType<ConnectionDialog>()
                .SingleOrDefault(candidate => candidate.Owner == fallback && candidate.IsVisible)) is not null,
                "Startup must offer the connection dialog when the saved database cannot open.");
            Program.Check(retry!.FileInput.Text == firstPath && retry.ValidationText.Text.Contains("Could not reconnect", StringComparison.Ordinal),
                "The fallback dialog must show the failed target and its connection error.");
        }
        finally
        {
            retry?.Close();
            await CloseAsync(fallback);
        }
        Console.WriteLine("PASS startup reconnects open databases, respects explicit disconnects, and offers a retry after failure");

        async Task CheckReopenedAsync(string[] expectedPaths, Func<MainWindow, Task> check)
        {
            var reopened = CreateWindow(settingsPath, openConnectionOnLoad: true);
            ConnectionDialog? dialog = null;
            try
            {
                reopened.Show();
                var tree = Find<TreeView>(reopened, "ObjectTree");
                await WaitUntilAsync(() => tree.Items.Count == expectedPaths.Length && MainWindow.ConnectCommand.CanExecute(null, reopened) ||
                    (dialog = Application.Current.Windows.OfType<ConnectionDialog>()
                        .SingleOrDefault(candidate => candidate.Owner == reopened && candidate.IsVisible)) is not null,
                    "Startup must restore the open databases.");
                Program.Check(dialog is null && tree.Items.OfType<ExplorerNode>().Select(node => node.Server?.Preferences.FilePath)
                    .SequenceEqual(expectedPaths) && GetActiveQuery(reopened).DocumentId == activeDocument,
                    "Startup must restore the open databases and active tab without a connection dialog.");
                await check(reopened);
            }
            finally
            {
                dialog?.Close();
                await CloseAsync(reopened);
            }
        }
    }

    private static async Task CheckRememberedMySqlStartupAsync(MySqlConnectionOptions options, string directory)
    {
        string workspace = Directory.CreateDirectory(Path.Combine(directory, "remembered-startup")).FullName;
        string settingsPath = Path.Combine(workspace, "connection.json");
        Guid profileId = Guid.NewGuid();
        var saved = ConnectionPreferences.FromConnection(options) with
        {
            Name = "Startup smoke fixture",
            ProfileId = profileId,
            RememberPassword = true
        };
        await new ConnectionPreferencesFile(settingsPath).SaveAsync(saved, CancellationToken.None);
        await new LocalJsonFile<ConnectionPreferences[]>(Path.Combine(workspace, UserDataDirectory.ProfilesFile),
            ConnectionPreferencesFile.JsonOptions).SaveAsync([saved], CancellationToken.None);
        WindowsCredentials.Save(profileId, saved.User, options.Password);
        try
        {
            for (int launch = 0; launch < 2; launch++)
            {
                var window = CreateWindow(settingsPath, openConnectionOnLoad: true);
                ConnectionDialog? dialog = null;
                try
                {
                    window.Show();
                    var query = GetActiveQuery(window);
                    await WaitUntilAsync(() => query.Session is { IsConnected: true } && MainWindow.ExecuteQueryCommand.CanExecute(null, window) ||
                        (dialog = Application.Current.Windows.OfType<ConnectionDialog>()
                            .SingleOrDefault(candidate => candidate.Owner == window && candidate.IsVisible)) is not null,
                        "Startup must attempt the saved MySQL connection.");
                    Program.Check(dialog is null && query.Server?.Preferences.ProfileId == profileId,
                        "Startup must reuse the saved MySQL password and connect without opening the modal.");
                    await ExecuteAsync(window, query, "SELECT 42 AS restored;");
                    Program.Check(((ResultGridRow)query.ResultsGrid.Items[0])[0] == "42",
                        "The remembered MySQL connection must be ready to run queries.");
                }
                finally
                {
                    dialog?.Close();
                    await CloseAsync(window);
                }
            }
        }
        finally
        {
            WindowsCredentials.Save(profileId, saved.User, null);
        }
        Console.WriteLine("PASS startup reuses a saved MySQL password from Windows Credential Manager");
    }
}
