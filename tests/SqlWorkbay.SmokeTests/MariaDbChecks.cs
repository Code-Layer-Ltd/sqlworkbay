using System.Globalization;
using System.IO;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckMariaDbProviderAsync()
    {
        var Provider = DatabaseProviders.Get(DatabaseEngine.MariaDb);
        var Adapter = Provider.CreateConnection(new(new("localhost", 3306, "fixture", "", default, "", Provider.Engine), ""));
        const string Version = "5.5.5-11.8.6-MariaDB";
        const string Executable = "/*M!110800 DELETE FROM t */;";
        Check(Provider.Name == "MariaDB" && Provider.Supports(DatabaseFeatures.ExecutionPlans) &&
            await Adapter.RequiresConfirmationAsync(Executable, Version, 1) &&
            await Adapter.RequiresConfirmationAsync("ANALYZE FORMAT=JSON DELETE FROM t;", Version, 1) &&
            await Adapter.RequiresConfirmationAsync("UPDATE t SET x = 1 /*M!120000 WHERE id = 2 */;", Version, 1) &&
            !await Adapter.RequiresConfirmationAsync("/*!80000 DELETE FROM t */;", Version, 1) &&
            !await Adapter.RequiresConfirmationAsync("ANALYZE FORMAT=JSON DELETE FROM t WHERE id = 1;", Version, 1),
            "MariaDB must confirm unfiltered writes, honoring its executable comment rules and ANALYZE syntax.");
        Check(Provider.Dialect.FindCurrentStatement!(Executable, 17, default) is null &&
            Provider.FormatSql(Executable, 0, 0) is null &&
            Provider.Dialect.MayChangeSchema("/*M!110800 DROP TABLE t */;"),
            "MariaDB executable comments must be treated conservatively by the editor and Object Explorer.");
        Check(Adapter.ActualPlanHistorySql("SELECT 1;", Version) == "ANALYZE FORMAT=JSON\nSELECT 1;",
            "MariaDB must build the correct SQL for actual plans and history.");
        Console.WriteLine("PASS MariaDB provider, SQL safety, and editor dialect");
    }

    private static async Task CheckMariaDbAsync()
    {
        string Host = Environment.GetEnvironmentVariable("SQLWORKBAY_MARIADB_TEST_HOST") ?? "127.0.0.1";
        ushort Port = ushort.Parse(Environment.GetEnvironmentVariable("SQLWORKBAY_MARIADB_TEST_PORT") ?? "3306", CultureInfo.InvariantCulture);
        string User = Environment.GetEnvironmentVariable("SQLWORKBAY_MARIADB_TEST_USER")
            ?? throw new InvalidOperationException("Set SQLWORKBAY_MARIADB_TEST_USER for a disposable MariaDB fixture.");
        string Password = Environment.GetEnvironmentVariable("SQLWORKBAY_MARIADB_TEST_PASSWORD")
            ?? throw new InvalidOperationException("Set SQLWORKBAY_MARIADB_TEST_PASSWORD for a disposable MariaDB fixture.");
        var Provider = DatabaseProviders.Get(DatabaseEngine.MariaDb);
        var Preferences = new ConnectionPreferences(Host, Port, User, "", ConnectionTlsMode.RequireEncryption, "", Provider.Engine);
        var Adapter = Provider.CreateConnection(new(Preferences, Password));
        using var Timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var Token = Timeout.Token;
        await using var Server = await Adapter.ConnectAsync(null, Token);
        Console.WriteLine($"Testing MariaDB {Server.ServerVersion}");
        string Database = "sqlworkbay_mariadb_" + Guid.NewGuid().ToString("N");
        string Qualified = Provider.Dialect.Quote(Database);
        await Server.ExecuteAsync($"CREATE DATABASE {Qualified};", _ => ValueTask.CompletedTask, Token);
        try
        {
            await using var Session = await Adapter.ConnectAsync(Database, Token);
            await Session.ExecuteAsync("""
                CREATE TABLE samples (id int NOT NULL PRIMARY KEY, label varchar(50) NOT NULL, KEY ix_label (label));
                INSERT INTO samples VALUES (1, 'first'), (2, 'second'), (3, 'third');
                CREATE VIEW sample_view AS SELECT id FROM samples;
                """, _ => ValueTask.CompletedTask, Token);
            var Databases = await Adapter.ListDatabasesAsync(Token);
            var Objects = await Adapter.ListObjectsAsync(Database, Token);
            var Table = Objects.Single(Item => Item.Name == "samples");
            var Indexes = await Adapter.ListTableMembersAsync(Table, CatalogPart.Indexes, Token);
            var Columns = await Adapter.ListCompletionColumnsAsync(Database, null, "samples", Token);
            Check(Session.CurrentDatabase == Database && Databases.Contains(Database) && Table.Kind == DatabaseObjectKind.Table &&
                Objects.Any(Item => Item is { Name: "sample_view", Kind: DatabaseObjectKind.View }) &&
                Indexes.Any(Item => Item.Name == "ix_label") && Columns.Select(Item => Item.Name).SequenceEqual(["id", "label"]) &&
                (await Adapter.ListProcessesAsync(Token)).Processes.Any(Process => Process.Database == Database),
                "MariaDB must expose its databases, tables, views, indexes, columns and active sessions.");

            var Summary = await Session.ExecuteAsync("SELECT label FROM samples ORDER BY id;", _ => ValueTask.CompletedTask, Token, 2);
            Check(Summary.RowsRead == 2, "MariaDB must apply the query tab's default SELECT limit.");
            const string Select = "SELECT label FROM samples LIMIT 3;";
            var Estimated = await Adapter.ExplainAsync(Session, Select, 100, Token);
            var Actual = (await Adapter.CaptureActualPlanAsync(Session, Select, _ => ValueTask.CompletedTask, 100, 1, Token)).Plan;
            Check(Estimated is { Format: "JSON", Root: not null } &&
                PlanOperators(Estimated.Root).Any(Node => Node is { Table: "samples", EstimatedRows: not null }) &&
                Actual is { Format: "JSON", IsActual: true, Root: not null } &&
                PlanOperators(Actual.Root).Any(Node => Node is { Table: "samples", Runtime: { Rows: 3, Executions: 1 } }),
                "MariaDB must display estimated row counts and actual iterator metrics in its JSON plans.");
            await ExpectAsync<InvalidOperationException>(() => Adapter.CaptureActualPlanAsync(Session,
                "SELECT 1; DELETE FROM samples;", _ => ValueTask.CompletedTask, 100, 1, Token));

            await Session.ExecuteAsync("START TRANSACTION; UPDATE samples SET label = 'pending' WHERE id = 1;",
                _ => ValueTask.CompletedTask, Token);
            await ((ITransactionSession)Session).EndTransactionAsync(Commit: false, Token);
            await CheckScalarAsync(Session, "SELECT label FROM samples WHERE id = 1;", "first", Token);
            using var Cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            Cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
            await ExpectAsync<OperationCanceledException>(() => Session.ExecuteAsync("SELECT SLEEP(5);", _ => ValueTask.CompletedTask, Cancel.Token));
            await CheckScalarAsync(Session, "SELECT 42;", "42", Token);
            await CheckMySqlStyleScriptingAsync(Adapter, Session, Database, Token);
            await WindowChecks.CheckMariaDbWindowAsync(Preferences with { Database = Database }, Password);
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await Server.ExecuteAsync($"DROP DATABASE {Qualified};", _ => ValueTask.CompletedTask, Cleanup.Token);
        }
        Console.WriteLine("PASS MariaDB metadata, queries, plans, rollback, and cancellation");
    }
}

internal static partial class WindowChecks
{
    internal static async Task CheckMariaDbWindowAsync(ConnectionPreferences Preferences, string Password)
    {
        var Fixture = Directory.CreateTempSubdirectory("sqlworkbay-mariadb-window-");
        var Window = CreateWindow(Path.Combine(Fixture.FullName, "connection.json"));
        try
        {
            Window.Show();
            await OpenConnectDialogAsync(Window, Dialog =>
            {
                Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(Preferences.Engine);
                Dialog.HostInput.Text = Preferences.Host;
                Dialog.PortInput.Text = Preferences.Port.ToString(CultureInfo.InvariantCulture);
                Dialog.UserInput.Text = Preferences.User;
                Dialog.PasswordInput.Password = Password;
                Dialog.DatabaseInput.Text = Preferences.Database;
                Dialog.TlsInput.SelectedIndex = 1;
                Click(Dialog.SubmitButton);
            });
            var Query = GetActiveQuery(Window);
            await WaitUntilAsync(() => Query.Engine == DatabaseEngine.MariaDb && Query.Session is { IsConnected: true } &&
                MainWindow.ExecuteQueryCommand.CanExecute(null, Window), "MariaDB did not connect through its connection dialog entry.");
            Query.Editor.Text = "SELECT label FROM samples WHERE id = 1;";
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Query.Operation is null && Query.HasResults, "MariaDB did not show a query result.");
            var Result = (ResultView)GetResultTabs(Query).Single().Tag;
            Program.Check(Result.FirstPage.Single()[0] == "first", "MariaDB results must display in the normal query workspace.");
            MainWindow.ExecuteActualPlanCommand.Execute(null, Window);
            await WaitUntilAsync(() => Query.Operation is null && Query.PlanHost.Content is ExecutionPlanPane,
                "MariaDB did not show the actual plan from the query workspace.");
        }
        finally
        {
            if (Window.IsVisible)
            {
                await CloseAsync(Window);
            }
            Fixture.Delete(recursive: true);
        }
        Console.WriteLine("PASS MariaDB connection dialog, results grid, and actual plan");
    }
}
