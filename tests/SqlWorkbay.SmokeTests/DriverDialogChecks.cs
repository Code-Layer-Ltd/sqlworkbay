using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.Drivers;
using SqlWorkbay.MySql;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    internal static async Task CheckDriverWindowAsync(DatabaseEngine engine, string connectionString)
    {
        var directory = Directory.CreateTempSubdirectory("sqlworkbay-driver-window-");
        var window = CreateWindow(Path.Combine(directory.FullName, "connection.json"));
        try
        {
            window.Show();
            await OpenConnectDialogAsync(window, dialog =>
            {
                dialog.EngineInput.SelectedItem = DatabaseProviders.Get(engine);
                dialog.ConnectionStringInput.Password = connectionString;
                Click(dialog.SubmitButton);
            });
            var query = GetActiveQuery(window);
            await WaitUntilAsync(() => query.Session is DriverSession && MainWindow.ExecuteQueryCommand.CanExecute(null, window),
                "The driver connection did not reach the query tab.");
            var tree = Find<TreeView>(window, "ObjectTree");
            var root = GetChildContainer(window, tree, 0);
            var folder = GetChildContainer(window, root, 0);
            Program.Check(root.Items.Count == 1 && folder.Items.Count == 1 && query.Database is not null &&
                !MainWindow.ExplainQueryCommand.CanExecute(null, window),
                "A driver connection should expose its configured database with only basic tools.");

            var database = GetChildContainer(window, folder, 0);
            database.IsExpanded = true;
            await WaitUntilAsync(() => database.DataContext is ExplorerNode { NeedsLoad: false },
                "The driver metadata did not reach Object Explorer.");

            query.Editor.Text = "SELECT CAST(NULL AS int) AS missing, 42 AS answer;";
            MainWindow.ExecuteQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => query.Operation is null && query.HasResults, "The driver query did not reach the results grid.");
            var result = (ResultView)GetResultTabs(query).Single().Tag;
            Program.Check(result.FirstPage.Count == 1 && result.FirstPage[0][0] is null && result.FirstPage[0][1] == "42",
                "The query tab should display the driver result.");
        }
        finally
        {
            if (window.IsVisible)
            {
                await CloseAsync(window);
            }
            directory.Delete(recursive: true);
        }
        Console.WriteLine($"PASS {DatabaseProviders.NameFor(engine)} connection, Object Explorer, and result grid");
    }

    private static async Task CheckDriverConnectionDialogAsync()
    {
        const string input = "DSN=Fixture;PWD=private-driver-fixture;";
        var previous = new ConnectionPreferences("", 0, "", "", MySqlTlsMode.VerifyIdentity, "",
            DatabaseEngine.Odbc, DriverConnectionId: Guid.NewGuid());
        var reopened = await SubmitAsync(DatabaseEngine.Odbc, previous.Endpoint);
        var separate = await SubmitAsync(DatabaseEngine.Odbc, null);
        var oleDb = await SubmitAsync(DatabaseEngine.OleDb, null);
        Program.Check(reopened.Preferences.DriverConnectionId == previous.DriverConnectionId &&
            separate.Preferences.DriverConnectionId != previous.DriverConnectionId &&
            oleDb.Preferences.DriverConnectionId != separate.Preferences.DriverConnectionId,
            "An explicit reconnect should preserve its target and separate driver connections should have distinct targets.");
        Console.WriteLine("PASS ODBC and OLE DB connection form, separate targets, and secret-free preferences");

        async Task<ConnectionRequest> SubmitAsync(DatabaseEngine engine, string? reconnectTarget)
        {
            var dialog = new ConnectionDialog(previous, selectedEngine: engine, reconnectTarget: reconnectTarget)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10_000,
                Top = -10_000
            };
            var interaction = dialog.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    dialog.EngineInput.SelectedItem = DatabaseProviders.Get(engine);
                    Program.Check(dialog.ConnectionStringInput.IsVisible && dialog.TestButton.IsVisible &&
                        !dialog.HostInput.IsVisible && !dialog.PasswordInput.IsVisible && !dialog.FileInput.IsVisible &&
                        dialog.ConnectionStringInput.Password.Length == 0,
                        "A driver connection should show only a masked connection string and require it again when it was not saved.");
                    dialog.ConnectionStringInput.Password = input;
                    return dialog.ReadRequest();
                }
                finally
                {
                    if (dialog.IsVisible)
                    {
                        dialog.Close();
                    }
                }
            }, DispatcherPriority.Background);
            dialog.ShowDialog();
            var request = await interaction ?? throw new InvalidOperationException("The driver connection form did not accept the string.");
            string json = JsonSerializer.Serialize(request.Preferences, ConnectionPreferencesFile.JsonOptions);
            Program.Check(request.Secret == input && request.Preferences.Engine == engine && !request.Preferences.RememberPassword &&
                !json.Contains("private-driver-fixture", StringComparison.Ordinal) &&
                !request.ToString().Contains("private-driver-fixture", StringComparison.Ordinal),
                "The driver receives the original input without exposing it through preferences or diagnostics.");
            return request;
        }
    }
}
