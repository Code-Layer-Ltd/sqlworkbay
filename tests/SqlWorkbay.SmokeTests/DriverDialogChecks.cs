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
    internal static async Task CheckDriverWindowAsync(DatabaseEngine Engine, string ConnectionString)
    {
        var DirectoryPath = Directory.CreateTempSubdirectory("sqlworkbay-driver-window-");
        var Window = CreateWindow(Path.Combine(DirectoryPath.FullName, "connection.json"));
        try
        {
            Window.Show();
            await OpenConnectDialogAsync(Window, Dialog =>
            {
                Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(Engine);
                Dialog.ConnectionStringInput.Password = ConnectionString;
                Click(Dialog.SubmitButton);
            });
            var Query = GetActiveQuery(Window);
            await WaitUntilAsync(() => Query.Session is DriverSession && MainWindow.ExecuteQueryCommand.CanExecute(null, Window),
                "The driver connection did not reach the query tab.");
            var Tree = Find<TreeView>(Window, "ObjectTree");
            var Root = GetChildContainer(Window, Tree, 0);
            var Folder = GetChildContainer(Window, Root, 0);
            Program.Check(Root.Items.Count == 1 && Folder.Items.Count == 1 && Query.Database is not null &&
                !MainWindow.ExplainQueryCommand.CanExecute(null, Window),
                "A driver connection should expose its configured database with only basic tools.");

            var Database = GetChildContainer(Window, Folder, 0);
            Database.IsExpanded = true;
            await WaitUntilAsync(() => Database.DataContext is ExplorerNode { NeedsLoad: false },
                "The driver metadata did not reach Object Explorer.");

            Query.Editor.Text = "SELECT CAST(NULL AS int) AS missing, 42 AS answer;";
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Query.Operation is null && Query.HasResults, "The driver query did not reach the results grid.");
            var Result = (ResultView)GetResultTabs(Query).Single().Tag;
            Program.Check(Result.FirstPage.Count == 1 && Result.FirstPage[0][0] is null && Result.FirstPage[0][1] == "42",
                "The query tab should display the driver result.");
        }
        finally
        {
            if (Window.IsVisible)
            {
                await CloseAsync(Window);
            }
            DirectoryPath.Delete(recursive: true);
        }
        Console.WriteLine($"PASS {DatabaseProviders.NameFor(Engine)} connection, Object Explorer, and result grid");
    }

    private static async Task CheckDriverConnectionDialogAsync()
    {
        const string Input = "DSN=Fixture;PWD=private-driver-fixture;";
        const string MongoUri = "mongodb://user:private-driver-fixture@localhost/fixture";
        var Previous = new ConnectionPreferences("", 0, "", "", MySqlTlsMode.VerifyIdentity, "",
            DatabaseEngine.Odbc, DriverConnectionId: Guid.NewGuid());
        var Reopened = await SubmitAsync(DatabaseEngine.Odbc, Previous.Endpoint);
        var Separate = await SubmitAsync(DatabaseEngine.Odbc, null);
        var OleDb = await SubmitAsync(DatabaseEngine.OleDb, null);
        var MongoDb = await SubmitAsync(DatabaseEngine.MongoDb, null, MongoUri);
        Program.Check(Reopened.Preferences.DriverConnectionId == Previous.DriverConnectionId &&
            Separate.Preferences.DriverConnectionId != Previous.DriverConnectionId &&
            OleDb.Preferences.DriverConnectionId != Separate.Preferences.DriverConnectionId &&
            MongoDb.Preferences.DriverConnectionId != OleDb.Preferences.DriverConnectionId &&
            ConnectionPreferencesFile.IsValid(MongoDb.Preferences),
            "An explicit reconnect should preserve its target and separate driver connections should have distinct targets.");
        Console.WriteLine("PASS ODBC, OLE DB, and MongoDB connection forms, separate targets, and secret-free preferences");

        async Task<ConnectionRequest> SubmitAsync(DatabaseEngine Engine, string? ReconnectTarget, string Secret = Input)
        {
            var Dialog = new ConnectionDialog(Previous, SelectedEngine: Engine, ReconnectTargetArgument: ReconnectTarget)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10_000,
                Top = -10_000
            };
            var Interaction = Dialog.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(Engine);
                    Program.Check(Dialog.ConnectionStringInput.IsVisible && Dialog.TestButton.IsVisible &&
                        !Dialog.HostInput.IsVisible && !Dialog.PasswordInput.IsVisible && !Dialog.FileInput.IsVisible &&
                        Dialog.ConnectionStringInput.Password.Length == 0,
                        "A driver connection should show only a masked connection string and require it again when it was not saved.");
                    Dialog.ConnectionStringInput.Password = Secret;
                    return Dialog.ReadRequest();
                }
                finally
                {
                    if (Dialog.IsVisible)
                    {
                        Dialog.Close();
                    }
                }
            }, DispatcherPriority.Background);
            Dialog.ShowDialog();
            var Request = await Interaction ?? throw new InvalidOperationException("The driver connection form did not accept the string.");
            string Json = JsonSerializer.Serialize(Request.Preferences, ConnectionPreferencesFile.JsonOptions);
            Program.Check(Request.Secret == Secret && Request.Preferences.Engine == Engine && !Request.Preferences.RememberPassword &&
                !Json.Contains("private-driver-fixture", StringComparison.Ordinal) &&
                !Request.ToString().Contains("private-driver-fixture", StringComparison.Ordinal),
                "The driver receives the original input without exposing it through preferences or diagnostics.");
            return Request;
        }
    }
}
