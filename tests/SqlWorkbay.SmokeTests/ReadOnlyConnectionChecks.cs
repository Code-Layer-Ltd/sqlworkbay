using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckReadOnlyConnectionsAsync()
    {
        const string Select = """
            -- A read-only query
            WITH read_items AS (SELECT 'UPDATE; DELETE' AS label)
            SELECT COUNT(*) FROM read_items;
            """;
        string[] Blocked =
        [
            "INSERT INTO t VALUES (1);",
            "UPDATE t SET x = 1 WHERE id = 2;",
            "DELETE FROM t WHERE id = 2;",
            "CREATE TABLE t(x int);",
            "CALL update_totals();",
            "SELECT id INTO new_table FROM t;",
            "SELECT 1; DELETE FROM t;",
            "WITH removed AS (DELETE FROM t RETURNING x) SELECT x FROM removed;",
            "SELECT * FROM t FOR UPDATE;",
            "SELECT app.write_data(1);",
            "SELECT app.\"write_data\" /* comment */ (1);",
            "SELECT 1 /*!50000 INTO OUTFILE 'file' */;",
            "SELECT 1 /*M!100000 INTO OUTFILE 'file' */;",
            "SET TRANSACTION READ WRITE;"
        ];
        foreach (var Provider in DatabaseProviders.All)
        {
            if (Provider.Engine is DatabaseEngine.Mdb or DatabaseEngine.MongoDb)
            {
                var Intrinsic = new ReadOnlyFixtureConnection();
                var Definition = Provider with { OpenConnection = _ => Intrinsic };
                Check(ReferenceEquals(Definition.CreateConnection(ReadOnlyRequest(Provider.Engine)), Intrinsic),
                    $"{Provider.Name} must retain its already read-only query language.");
                continue;
            }

            var Inner = new ReadOnlyFixtureConnection();
            var ReadProvider = Provider with { OpenConnection = _ => Inner };
            using var Connection = (ReadOnlyConnection)ReadProvider.CreateConnection(ReadOnlyRequest(Provider.Engine));
            await using var Session = await Connection.ConnectAsync(null, default);
            Check(await Connection.ListDatabasesAsync(default) is ["example"], "Read-only must preserve catalog reads.");
            Check(ReadOnlySql.Allows(Select, Provider.Dialect.Tokenize, default) &&
                Provider.ValidateReadQuery?.Invoke(Select, default) != false, $"The read-only query guard rejected a CTE for {Provider.Name}.");
            await Connection.ExecuteAsync(Session, "SELECT 1;", Ignore, default, 100, 1);
            await Session.ExecuteAsync(Select, Ignore, default);
            if (!ReadProvider.UsesConnectionString)
            {
                await Session.ExecuteAsync(Provider.Sample, Ignore, default);
            }
            int Calls = Inner.Executions;
            foreach (string Sql in Blocked)
            {
                await ExpectAsync<InvalidOperationException>(() => Connection.ExecuteAsync(Session, Sql, Ignore, default, 100, 1));
                await ExpectAsync<InvalidOperationException>(() => Session.ExecuteAsync(Sql, Ignore, default));
            }
            if (Provider.Engine is DatabaseEngine.SqlServer or DatabaseEngine.Odbc or DatabaseEngine.OleDb)
            {
                await ExpectAsync<InvalidOperationException>(() => Session.ExecuteAsync("SELECT 1 WAITFOR DELAY '00:00:03'", Ignore, default));
            }
            await ExpectAsync<InvalidOperationException>(() =>
                Connection.CaptureActualPlanAsync(Session, "DELETE FROM t", Ignore, 100, 1, default));
            await ExpectAsync<NotSupportedException>(() => Connection.ExecuteDdlAsync(null, "DROP TABLE t", default));
            Check(Inner.Executions == Calls, $"{Provider.Name} must reject writes before reaching the provider.");
            var Writable = ReadOnlyRequest(Provider.Engine);
            Check(ReferenceEquals(ReadProvider.CreateConnection(Writable with
                { Preferences = Writable.Preferences with { ReadOnly = false } }), Inner),
                "Writable connections must keep their normal execution path.");
        }

        var Fixture = Directory.CreateTempSubdirectory("sqlworkbay-read-only-");
        try
        {
            string FilePath = WriteSqliteFixture(Fixture.FullName);
            var Dialog = new ConnectionDialog(null, SelectedEngine: DatabaseEngine.Sqlite);
            Dialog.ProfileNameInput.Text = "Reference database";
            Dialog.FileInput.Text = FilePath;
            Dialog.ReadOnlyInput.IsChecked = true;
            var Request = Dialog.ReadRequest() ?? throw new InvalidOperationException("The read-only SQLite profile must be valid.");
            Dialog.Close();
            var Options = ConnectionPreferencesFile.JsonOptions;
            var Preferences = JsonSerializer.Deserialize<ConnectionPreferences>(JsonSerializer.Serialize(Request.Preferences, Options), Options)!;
            var Reopened = new ConnectionDialog(Preferences);
            var Writable = Preferences with { ReadOnly = false };
            Check(Reopened.ReadOnlyInput.IsChecked == true && WindowsCredentials.SameTarget(Writable, Preferences) &&
                Writable.QueryTargetFingerprint != Preferences.QueryTargetFingerprint,
                "Read-only must persist in profiles and distinguish query targets while keeping saved credentials usable.");
            Reopened.Close();

            string? Db = null;
            var Server = new WorkbayServer(Request);
            await using (var Session = await Server.ConnectAsync(Db, default))
            {
                var Result = await Server.Connection.ExecuteAsync(Session, """SELECT * FROM "main"."Recent orders";""", Ignore, default, 100, 1);
                Check(Result is { ResultSetCount: 1, RowsRead: > 0 } && Server.ConnectionLabel.Contains("Read-only", StringComparison.Ordinal),
                    "A read-only SQLite connection must run real queries and display its mode.");
            }
            Server.DisposeConnection();

            var Native = DatabaseProviders.Get(DatabaseEngine.Sqlite).OpenConnection(Request);
            await using var NativeSession = await Native.ConnectAsync(Db, default);
            await ExpectAsync<SqliteException>(() => NativeSession.ExecuteAsync("CREATE TABLE forbidden(x INTEGER);", Ignore, default));
        }
        finally
        {
            Fixture.Delete(recursive: true);
        }

        var NativeProvider = DatabaseProviders.Get(DatabaseEngine.MySql);
        var Restricted = NativeProvider.RestrictWriteFeatures();
        Check(Restricted.ResultEdits is null && Restricted.Maintenance is null &&
            !Restricted.Supports(DatabaseFeatures.ResultEditing) && !Restricted.Supports(DatabaseFeatures.ObjectChanges) &&
            !Restricted.Supports(DatabaseFeatures.TableDesigner) && !Restricted.Supports(DatabaseFeatures.Security) &&
            Restricted.Supports(DatabaseFeatures.Views | DatabaseFeatures.ExecutionPlans),
            "Read-only connections must disable write actions and retain read features.");
        Console.WriteLine("PASS read-only profiles, provider query guards, write controls, and native SQLite protection");

        static ValueTask Ignore(QueryUpdate _) => ValueTask.CompletedTask;
    }

    private static ConnectionRequest ReadOnlyRequest(DatabaseEngine Engine) =>
        new(new("fixture", 0, "test", "example", default, "", Engine, ReadOnly: true), "");

    private sealed class ReadOnlyFixtureConnection : DatabaseConnection, IDatabaseSession
    {
        internal int Executions { get; private set; }
        public string ServerVersion => "1.0";
        public string CurrentDatabase => "example";
        public bool IsConnected => true;
        internal override Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) =>
            Task.FromResult<IDatabaseSession>(this);
        internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) =>
            Task.FromResult<IReadOnlyList<string>>(["example"]);
        internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
            Task.FromResult<IReadOnlyList<DatabaseObject>>([]);
        internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
            CancellationToken Token) => Task.FromResult<IReadOnlyList<CatalogColumn>>([]);

        public Task ChangeDatabaseAsync(string Database, CancellationToken Token) => Task.CompletedTask;
        public Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish, CancellationToken Token,
            int? DefaultSelectLimit = null)
        {
            Executions++;
            return Task.FromResult(new QuerySummary(0, 0, null, false));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
