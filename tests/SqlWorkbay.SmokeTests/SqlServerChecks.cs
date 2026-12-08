using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static void CheckSqlServerLanguage()
    {
        string Script = "SELECT N'a\nGO\nb';\n/* comment /*nested*/\nGO\n*/\nGO 2 -- repeat\nSELECT [has]]bracket] FROM [dbo].[orders];";
        var Batches = SqlServerLanguage.SplitBatches(Script);
        Check(Batches is [{ FirstLine: 1, Repeat: 2 }, { FirstLine: 8, Repeat: 1 }],
            "GO must split outside strings, comments and quoted identifiers with correct source lines and repeat counts.");
        Check(SqlServerLanguage.RequiresConfirmation("WITH c AS (SELECT * FROM dbo.t WHERE k = 1) UPDATE c SET v = N'WHERE';") &&
            SqlServerLanguage.RequiresConfirmation("EXEC sys.sp_executesql @statement;") &&
            !SqlServerLanguage.RequiresConfirmation("UPDATE dbo.t SET v = N'UPDATE' WHERE k = 1;\nGO\nSELECT 1;"),
            "SAFE UPDATES must inspect outer predicates and opaque dynamic SQL.");
        foreach (string Sql in new[]
        {
            "SELECT 1;\nGO\nDELETE FROM dbo.t;",
            "WITH c AS (SELECT * FROM dbo.t WHERE k = 1) DELETE FROM c;",
            "IF 1 = 1 BEGIN TRUNCATE TABLE dbo.t; END;",
            "DROP DATABASE IF EXISTS example;",
            "DROP INDEX ix ON dbo.t;",
            "DROP ROLE [example];",
        })
        {
            Check(SqlServerLanguage.RequiresConfirmation(Sql), $"A destructive T-SQL statement escaped confirmation: {Sql}");
        }
        foreach (string Sql in new[]
        {
            "DELETE t FROM dbo.t AS t WHERE t.k = 1;",
            "WITH c AS (SELECT * FROM dbo.t) DELETE FROM c WHERE k = 1;",
            "/* DELETE FROM dbo.t; */ SELECT N'TRUNCATE TABLE dbo.t', [DROP] FROM dbo.t;",
        })
        {
            Check(!SqlServerLanguage.RequiresConfirmation(Sql), $"An unrelated or filtered T-SQL statement triggered confirmation: {Sql}");
        }
        Check(!SqlServerLanguage.IsExplainable("SET SHOWPLAN_XML OFF;\nGO\nDELETE FROM dbo.t;"), "Explain must accept only a parsed data statement.");
        var Item = new DatabaseObject("s]", "t'", DatabaseObjectKind.Table, "db");
        Check(SqlServerLanguage.Preview(Item) == "SELECT TOP (100) * FROM [db].[s]]].[t'];", "Preview must quote each SQL Server qualifier.");
        var Connection = DatabaseProviders.Get(DatabaseEngine.SqlServer).CreateConnection(new(
            new("localhost", 0, "", "", ConnectionTlsMode.VerifyIdentity, "", DatabaseEngine.SqlServer, IntegratedSecurity: true), ""));
        Check(Connection.BoundedPreviewSql("SELECT DISTINCT id FROM dbo.t;", 4, 1) == "SELECT DISTINCT TOP (4) id FROM dbo.t;" &&
            Connection.BoundedPreviewSql("SELECT id FROM dbo.t ORDER BY id OFFSET 9 ROWS;", 4, 1) ==
                "SELECT id FROM dbo.t ORDER BY id OFFSET 9 ROWS FETCH NEXT 4 ROWS ONLY;" &&
            Connection.BoundedPreviewSql("SELECT 1;\nGO 2", 4, 1) is null &&
            Connection.BoundedPreviewSql("SELECT 1 INTO dbo.t;", 4, 1) is null &&
            Connection.BoundedPreviewSql("SELECT TOP (10) WITH TIES id FROM dbo.t ORDER BY id;", 4, 1) is null,
            "Run Preview must bound a supported SELECT and reject batches, writes, and existing limits.");
        const string Editor = "WITH c AS (SELECT x.[Bar]]Name] FROM [Test Db].[dbo].[Target] AS x) SELECT c.Ba FROM c";
        var Tokens = SqlServerEditorLanguage.Tokenize(Editor);
        var Completion = SqlCompletionAnalyzer.FindCompletionContext(Editor, Editor.IndexOf("Ba FROM", StringComparison.Ordinal) + 2,
            Tokens, SupportsDatabaseQualifier: true);
        Check(Tokens.Any(Token => Token.Kind == SqlTokenKind.QuotedIdentifier && Editor[Token.Start..Token.End] == "[Bar]]Name]") &&
            Completion?.Sources.SingleOrDefault()?.ProjectedColumns is ["Bar]Name"], "T-SQL completion must preserve qualified names and CTE columns.");
        const string Predicate = "SELECT * FROM [Logging].[dbo].[APILogs] WHERE ";
        var PredicateContext = SqlCompletionAnalyzer.FindCompletionContext(Predicate, Predicate.Length,
            SqlServerEditorLanguage.Tokenize(Predicate), SupportsDatabaseQualifier: true);
        Check(PredicateContext is { StartsPredicate: true, Prefix: "", Sources: [{ Database: "Logging", Schema: "dbo", Table: "APILogs" }] },
            "T-SQL completion must keep the database and schema when looking up columns after WHERE.");
        var Provider = DatabaseProviders.Get(DatabaseEngine.SqlServer);
        var HostOptions = Provider.HostOptions!;
        Check(HostOptions.ValidateHostAndPort(@"local\instance", 1433) is not null &&
            HostOptions.ValidateHostAndPort("tcp:local", 1433) is not null &&
            HostOptions.ValidateHostAndPort(@"local\instance", 0) is null &&
            HostOptions.ValidateHostAndPort("local", 1433) is null,
            "The SQL Server provider must validate named instances and explicit ports.");
        Check(Provider.Diagnostics is { EventSource: "Extended Events", HistoryTitle: "Query Store History" },
            "The SQL Server provider must supply labels for diagnostic events and query history.");
        Console.WriteLine("PASS SQL Server batches, editing language, safety analysis, identifier quoting, and connection options");
    }

    private static SqlServerConnectionOptions ReadSqlServerSettings()
    {
        string Host = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_HOST") ?? "localhost";
        string? Port = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_PORT");
        string? User = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_USER");
        return new SqlServerConnectionOptions(Host, Port is null ? null : ushort.Parse(Port, CultureInfo.InvariantCulture), User ?? "",
            Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_PASSWORD") ?? "")
        {
            Database = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DATABASE") ?? "master",
            IntegratedSecurity = User is null,
            TrustServerCertificate = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_TRUST_CERTIFICATE") == "1",
            CertificateHostName = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_CERTIFICATE_HOST") ?? ""
        };
    }

    private static async Task CheckSqlServerAsync(SqlServerConnectionOptions Options)
    {
        using var Timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var Token = Timeout.Token;
        await using var Session = await SqlServerSession.ConnectAsync(Options, null, Token);
        if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_VERSION_PREFIX") is { } Version)
        {
            Check(Session.ServerVersion.StartsWith(Version, StringComparison.Ordinal), $"Expected SQL Server {Version}.");
        }
        Console.WriteLine($"Testing SQL Server {Session.ServerVersion}");
        await CheckServerPreviewPerformanceAsync(Session, Token);
        string MissingDatabase = "SqlWorkbayMissing_" + Guid.NewGuid().ToString("N");
        try
        {
            await using var Missing = await SqlServerSession.ConnectAsync(Options, MissingDatabase, Token);
            throw new InvalidOperationException("The connection opened without the explicitly requested database.");
        }
        catch (InvalidOperationException Exception) when (Exception.InnerException is Microsoft.Data.SqlClient.SqlException)
        {
            Check(Exception.Message.Contains(MissingDatabase, StringComparison.Ordinal) &&
                Exception.Message.Contains("clear Database", StringComparison.Ordinal),
                "The SQL Server login error must identify the unavailable database and show how to recover.");
        }
        if (Options.TrustServerCertificate)
        {
            await ExpectAsync<Microsoft.Data.SqlClient.SqlException>(() => SqlServerSession.ConnectAsync(
                Options with { TrustServerCertificate = false, CertificateHostName = "sqlworkbay-certificate-mismatch.invalid" }, null, Token));
        }
        var Catalog = new SqlServerCatalog(Options);
        Check((await Catalog.ListDatabasesAsync(Token)).Contains(Options.Database), "SQL Server must list the fixture database.");
        await ExecuteAsync(Session, "CREATE TABLE #tab_state (value int NOT NULL);\nGO\nINSERT #tab_state VALUES (1);\nGO 2", Token);
        await CheckScalarAsync(Session, "SELECT COUNT(*) FROM #tab_state;", "2", Token);
        await using (var Other = await SqlServerSession.ConnectAsync(Options, null, Token))
        {
            await CheckScalarAsync(Other, "SELECT IIF(OBJECT_ID('tempdb..#tab_state') IS NULL, 1, 0);", "1", Token);
        }
        var (Summary, Updates) = await ExecuteAsync(Session,
            "PRINT N'batch message';\nGO\nSELECT value FROM #tab_state;\nGO\nSELECT TOP (2) value FROM #tab_state;", Token, 1);
        Check(Summary is { RowsRead: 4, RowsRetained: 3, ResultSetCount: 2 } &&
            Updates.OfType<ResultFinished>().Select(Result => Result.RowsRetained).SequenceEqual([1, null]) &&
            Updates.OfType<QueryMessage>().Any(Message => Message.Text == "batch message"),
            "The preview cap must retain explicit TOP results, count rows, and pass informational messages through.");

        const string InvalidBatch = "SELECT 1;\r\nGO\r\n-- next batch\r\nSELECT 42 + FROM #tab_state;";
        var SyntaxUpdates = new List<QueryUpdate>();
        await ExpectAsync<SqlServerQueryException>(() => Session.ExecuteScriptAsync(InvalidBatch, Update =>
        {
            SyntaxUpdates.Add(Update);
            return ValueTask.CompletedTask;
        }, Token, DefaultSelectLimit: null, FirstLine: 7));
        Check(SyntaxUpdates.OfType<QuerySyntaxError>().Single().Range == new SqlTextSpan(InvalidBatch.IndexOf("FROM", StringComparison.Ordinal), 4) &&
            SyntaxUpdates.OfType<ResultFinished>().Count() == 1,
            "SQL Server syntax errors must point to the token in the submitted script across GO batches and retain prior results.");

        var (_, Typed) = await ExecuteAsync(Session, """
            SELECT CAST(999999999999999999999999999999999999.99 AS decimal(38,2)),
                   CAST(N'' AS nvarchar(max)), CAST(NULL AS nvarchar(10)), CAST(0x01A2 AS varbinary(8)),
                   CAST(N'<a>test</a>' AS xml), CAST(REPLICATE(CAST(N'界' AS nvarchar(max)), 3000) AS nvarchar(max));
            """, Token);
        var Row = Typed.OfType<RowsReceived>().Single().Rows.Single();
        Check(Row[0] == "999999999999999999999999999999999999.99" && Row[1] is { Length: 0 } && Row[2] is null &&
            Row[3] == "0x01A2" && Row[4] == "<a>test</a>" && Row[5]!.Length == 2048 && Row.IsTruncated(5),
            "SQL Server must preserve 38-digit values, NULL, empty text, binary, XML, and clipped Unicode.");
        using (var Values = new StructuredValueStore(new StructuredValueBudget(128 * 1024)))
        {
            ResultRow? Streamed = null;
            await Session.ExecuteScriptAsync("""
                SELECT N'{"data":"' + REPLICATE(CONVERT(nvarchar(max), N'界'), 5000) + N'"}',
                       CONVERT(xml, N'<a>' + REPLICATE(CONVERT(nvarchar(max), N'😀'), 5000) + N'</a>');
                """, Update =>
            {
                if (Update is RowsReceived Received)
                {
                    Streamed = Received.Rows.Single();
                }
                return ValueTask.CompletedTask;
            }, Token, null, 1, Values);
            Check(Streamed?.GetStoredValue(0) is { } Json && Json.Read().Length == 5011 &&
                Streamed.GetStoredValue(1) is { } Xml && Xml.Read().Length == 10007,
                "SQL Server must stream both long text and XML to the shared result store.");
        }
        if (Session.ServerVersion.StartsWith("17.", StringComparison.Ordinal))
        {
            var (_, Modern) = await ExecuteAsync(Session,
                """SELECT CAST(N'{"id":42}' AS json), CAST('[1,2,3]' AS vector(3));""", Token);
            var ModernRow = Modern.OfType<RowsReceived>().Single().Rows.Single();
            Check(ModernRow[0]?.Contains("\"id\":42", StringComparison.Ordinal) == true &&
                ModernRow[1] == "[1,2,3]", "SQL Server 2025 JSON and vector values must have readable representations.");
        }
        Check(await Session.ReadTransactionStateAsync(Token) == TransactionState.None, "SQL Server must report no transaction while idle.");
        await ExecuteAsync(Session, "BEGIN TRANSACTION; BEGIN TRANSACTION;\nGO\nINSERT #tab_state VALUES (2), (3);", Token);
        Check(await Session.ReadTransactionStateAsync(Token) == TransactionState.Open, "SQL Server must report a nested transaction.");
        await CheckScalarAsync(Session, "SELECT @@ROWCOUNT;", "2", Token);
        await Session.EndTransactionAsync(Commit: true, Token);
        await CheckScalarAsync(Session, "SELECT @@TRANCOUNT;", "1", Token);
        Check(await Session.ReadTransactionStateAsync(Token) == TransactionState.Open, "One commit must leave the outer SQL Server transaction open.");
        await Session.EndTransactionAsync(Commit: false, Token);
        Check(await Session.ReadTransactionStateAsync(Token) == TransactionState.None, "SQL Server rollback must close the transaction.");
        await ExecuteAsync(Session, "SET IMPLICIT_TRANSACTIONS ON;", Token);
        Check(await Session.ReadTransactionStateAsync(Token) == TransactionState.None, "Reading transaction status must not start an implicit transaction.");
        await CheckScalarAsync(Session, "SELECT COUNT(*) FROM #tab_state;", "2", Token);
        Check(await Session.ReadTransactionStateAsync(Token) == TransactionState.Open, "SQL Server must report implicit transactions.");
        await Session.EndTransactionAsync(Commit: false, Token);
        await ExecuteAsync(Session, "SET IMPLICIT_TRANSACTIONS OFF;", Token);
        await CheckScalarAsync(Session, "SELECT COUNT(*) FROM #tab_state;", "2", Token);
        using (var Cancel = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            Cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
            await ExpectAsync<OperationCanceledException>(() => ExecuteAsync(Session,
                "WAITFOR DELAY '00:00:10';\nGO\nINSERT #tab_state VALUES (3);", Cancel.Token));
        }
        await CheckScalarAsync(Session, "SELECT COUNT(*) FROM #tab_state;", "2", Token);
        var Plan = await Session.ExplainAsync("DELETE FROM #tab_state;", Token);
        Check(Plan is { Format: "XML", Root: not null } && Plan.Raw.Contains("ShowPlanXML", StringComparison.Ordinal), "Expected an estimated XML plan.");
        await CheckScalarAsync(Session, "SELECT COUNT(*) FROM #tab_state;", "2", Token);
        await CheckSqlServerActualPlanAsync(Session, Token);
        var Processes = await Catalog.ListProcessesAsync(Token);
        Check(Processes.Processes.Count > 0 || Processes.Visibility is not null, "Process List must show sessions or explain permission limits.");
        Console.WriteLine("PASS SQL Server streaming, precision, session isolation, rollback, cancellation, plans, and Process List");

        if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DESIGN") == "1")
        {
            await CheckSqlServerDesignAsync(Options, Session, Token);
        }
        await WindowChecks.CheckSqlServerWindowAsync(Options);
    }

    private static async Task CheckServerPreviewPerformanceAsync(SqlServerSession Session, CancellationToken Token)
    {
        const string Sql = """
            WITH n AS (SELECT value FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS digits(value))
            SELECT REPLICATE(CONVERT(varchar(128), 'x'), 128) AS payload FROM n a, n b, n c, n d, n e;
            """;
        const int Limit = 5000;
        var Connection = DatabaseProviders.Get(DatabaseEngine.SqlServer).CreateConnection(new(
            new("localhost", 0, "", "", ConnectionTlsMode.VerifyIdentity, "", DatabaseEngine.SqlServer, IntegratedSecurity: true), ""));
        var BoundedSql = Connection.BoundedPreviewSql(Sql, Limit, 1)!;
        await Session.ExecuteAsync("SELECT 1;", _ => ValueTask.CompletedTask, Token);
        var Timer = Stopwatch.StartNew();
        var Normal = await Session.ExecuteAsync(Sql, _ => ValueTask.CompletedTask, Token, Limit);
        double NormalTime = Timer.Elapsed.TotalMilliseconds;
        Timer.Restart();
        var Preview = await Session.ExecuteAsync(BoundedSql, _ => ValueTask.CompletedTask, Token, Limit);
        Check(Normal is { RowsRead: 100000, RowsRetained: Limit } && Preview is { RowsRead: Limit, RowsRetained: null },
            "A bounded SQL Server preview must request only the displayed rows from the server.");
        Console.WriteLine($"PASS SQL Server preview returns {Preview.RowsRead:N0} instead of {Normal.RowsRead:N0} rows " +
            $"({Timer.Elapsed.TotalMilliseconds:F0} ms preview, {NormalTime:F0} ms regular execution on this fixture)");
    }

    private static async Task CheckSqlServerDesignAsync(SqlServerConnectionOptions Options, SqlServerSession Session, CancellationToken Token)
    {
        string Database = "SqlWorkbaySmoke_" + Guid.NewGuid().ToString("N");
        string Quoted = SqlServerLanguage.QuoteIdentifier(Database);
        string Previous = Session.CurrentDatabase!;
        await ExecuteAsync(Session, $"CREATE DATABASE {Quoted};", Token);
        try
        {
            await Session.ChangeDatabaseAsync(Database, Token);
            await ExecuteAsync(Session, "CREATE SCHEMA [sales];", Token);
            var Catalog = new SqlServerCatalog(Options);
            var Creation = await Catalog.ReadNewTableDesignAsync(Database, "sales", Token);
            var Id = Creation.BuildColumn("id", new DesignColumnParts("INT", "", true, "IDENTITY(1,1)"));
            var Label = Creation.BuildColumn("label", new DesignColumnParts("NVARCHAR", "80", false, "DEFAULT (N'new')"));
            var Score = Creation.BuildColumn("score", new DesignColumnParts("DECIMAL", "38,2", true, "DEFAULT (0)"));
            var Revision = Creation.BuildColumn("rev", new DesignColumnParts("ROWVERSION", "", false, ""));
            const string TableName = "Order]Items";
            await ExecuteAsync(Session, Creation.BuildCreate(TableName, [Id, Label, Score, Revision], ["id"],
                [new DesignIndex("IX_label", "INDEX", "([label] DESC) INCLUDE ([score]) WHERE [label] IS NOT NULL")]), Token);
            var Table = (await Catalog.ListObjectsAsync(Database, Token)).Single(Item => Item.Name == TableName);
            Check(Table.Schema == "sales" && (await Catalog.ListTableMembersAsync(Table, CatalogPart.Keys, Token)).Count == 1,
                "The catalog must distinguish database, schema, table and primary key.");
            string Target = SqlServerLanguage.QualifiedName(Table);
            await ExecuteAsync(Session, $"INSERT {Target} ([label], [score]) VALUES (N'before', 1);", Token);
            await ExecuteAsync(Session, $"CREATE TRIGGER [sales].[normalize] ON {Target} AFTER UPDATE AS " +
                $"UPDATE t SET label = UPPER(new.label) FROM {Target} AS t INNER JOIN inserted AS new ON new.id = t.id;", Token);
            var SearchMembers = (await Catalog.ListMemberPathsAsync(Database, Token)).Where(Member => Member.Item == Table).ToArray();
            Check(SearchMembers.Any(Member => Member is { Part: CatalogPart.Columns, Name: "label" }) &&
                SearchMembers.Any(Member => Member is { Part: CatalogPart.Indexes, Name: "IX_label" }) &&
                SearchMembers.Any(Member => Member is { Part: CatalogPart.Triggers, Name: "normalize" }) &&
                SearchMembers.Any(Member => Member.Part == CatalogPart.Keys) &&
                SearchMembers.Any(Member => Member.Part == CatalogPart.Constraints),
                "SQL Server object search should include named table members and preserve their parent table.");
            var Design = await Catalog.ReadTableDesignAsync(Table, Token);
            Check(Design.Indexes.Single().Definition.Contains("INCLUDE", StringComparison.Ordinal) &&
                Design.PrimaryKey?.Contains("[id]", StringComparison.Ordinal) == true, "The designer must read filtered and included indexes.");
            var Status = Design.BuildColumn("status", new DesignColumnParts("INT", "", false, "DEFAULT (2)"));
            await ExecuteAsync(Session, Design.BuildAlter([.. Design.Columns.Select(Column => ((DesignColumn?)Column, (DesignColumn?)Column)),
                (null, Status)], Design.Indexes.Select(Index => ((DesignIndex?)Index, (DesignIndex?)Index))), Token);
            string Select = $"SELECT id, label, score, rev FROM {Target};";
            var (_, Snapshot) = await ExecuteAsync(Session, Select, Token);
            var Origins = Snapshot.OfType<ResultStarted>().Single().Origins!;
            var Data = Snapshot.OfType<RowsReceived>().Single().Rows.Single();
            var LabelEdit = await Session.PrepareResultEditAsync(Origins, Data, 1, Token);
            var ScoreEdit = await Session.PrepareResultEditAsync(Origins, Data, 2, Token);
            var Edits = SqlServerResultEdit.BuildUpdates([new(LabelEdit, "updated"), new(ScoreEdit, "9007199254740993.25")]);
            ResultRow? Stored = null;
            await Session.ApplyResultUpdatesAsync(Edits, _ => { }, Token, (_, Current) => Stored = Current);
            Check(Edits.Count == 1 && Stored?[0] == "UPDATED" && Stored[1] == "9007199254740993.25",
                "A grouped grid update must preserve numeric precision and read back AFTER trigger results.");
            await ExpectAsync<InvalidOperationException>(() => Session.ApplyResultUpdatesAsync(Edits, _ => { }, Token, (_, _) => { }));
            await CheckSqlServerRoutinesAsync(Catalog, Session, Database, Table, Token);
            await CheckSqlServerScriptingAsync(Options, Session, Database, Token);
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_SECURITY") == "1")
            {
                await CheckSqlServerSecurityAsync(Catalog, Session, Database, Table, Token);
            }

            var Profiler = new SqlServerProfiler(Options);
            await ExecuteAsync(Session, $"ALTER DATABASE {Quoted} SET QUERY_STORE = ON (QUERY_CAPTURE_MODE = ALL);", Token);
            await CheckScalarAsync(Session, $"SELECT COUNT(*) FROM {Target};", "1", Token);
            await ExecuteAsync(Session, "EXEC sys.sp_query_store_flush_db;", Token);
            var Top = await Profiler.ReadAsync(ProfileMode.TopStatements, Database, Token);
            Check(Top.Rows.Any(Row => Row.Statement.Contains(TableName.Replace("]", "]]"), StringComparison.Ordinal)),
                $"Query Store must return the fixture workload. {Top.UnavailableReason}");
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DIAGNOSTICS") == "1")
            {
                await CheckSqlServerDiagnosticsAsync(Catalog, Options, Session, Database, TableName.Replace("]", "]]"), Token);
            }
            var Recent = await Profiler.ReadAsync(ProfileMode.RecentStatements, Database, Token);
            Check(Recent.Rows.Count > 0 || Recent.UnavailableReason is not null, "Recent statements must show a capture or explain setup.");
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_EXTENDED_EVENTS") == "1")
            {
                await CheckRecentSqlServerStatementsAsync(Catalog, Profiler, Session, Database, Target, "SqlWorkbay_RecentStatements", Token);
                await CheckRecentSqlServerStatementsAsync(Catalog, Profiler, Session, Database, Target, "OpenSQL_RecentStatements", Token);
            }
            Console.WriteLine("PASS SQL Server Explorer metadata, designer DDL, trigger read-back, edit conflicts, and Query Store");
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await Session.ChangeDatabaseAsync(Previous, Cleanup.Token);
            await ExecuteAsync(Session, $"DROP DATABASE {Quoted};", Cleanup.Token);
        }
    }

    private static async Task CheckRecentSqlServerStatementsAsync(SqlServerCatalog Catalog, SqlServerProfiler Profiler, SqlServerSession Session,
        string Database, string Target, string CaptureName, CancellationToken Token)
    {
        string Capture = SqlServerLanguage.QuoteIdentifier(CaptureName);
        await CheckScalarAsync(Session, $"SELECT COUNT(*) FROM sys.server_event_sessions WHERE name = N'{CaptureName}';", "0", Token);
        var (_, Identity) = await ExecuteAsync(Session, "SELECT DB_ID();", Token);
        int DatabaseId = int.Parse(Identity.OfType<RowsReceived>().Single().Rows.Single()[0]!, CultureInfo.InvariantCulture);
        await ExecuteAsync(Session, $"""
            CREATE EVENT SESSION {Capture} ON SERVER
            ADD EVENT sqlserver.sql_statement_completed
            (
                ACTION (sqlserver.database_name, sqlserver.session_id, sqlserver.client_app_name)
                WHERE ([sqlserver].[database_id] = ({DatabaseId}))
            )
            ADD TARGET package0.ring_buffer (SET MAX_MEMORY = (1024), MAX_EVENTS_LIMIT = (100))
            WITH (MAX_DISPATCH_LATENCY = 1 SECONDS);
            """, Token);
        try
        {
            await ExecuteAsync(Session, $"ALTER EVENT SESSION {Capture} ON SERVER STATE = START;", Token);
            string Marker = $"sqlworkbay_{Guid.NewGuid():N}";
            await CheckScalarAsync(Session, $"SELECT COUNT(*) AS [{Marker}] FROM {Target};", "1", Token);
            using var Timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            Timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (true)
            {
                var Recent = await Profiler.ReadAsync(ProfileMode.RecentStatements, Database, Timeout.Token);
                if (Recent.Rows.Any(Row => Row.Database == Database && Row.Statement.Contains(Marker, StringComparison.Ordinal) &&
                    Row.ThreadId is not null && Row.TotalMilliseconds is not null))
                {
                    Check(Recent.Source.StartsWith($"Extended Events · {CaptureName}", StringComparison.Ordinal),
                        "The profiler must identify the active Extended Events capture.");
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(400), Timeout.Token);
            }
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DIAGNOSTICS") == "1")
            {
                var Sessions = await Catalog.ListEventSessionsAsync(Token);
                var Events = await Catalog.ReadSessionEventsAsync(CaptureName, Token);
                Check(Sessions.Rows.Any(Item => Item.Name == CaptureName && Item.Targets.Contains("ring_buffer", StringComparison.Ordinal)) &&
                    Events.Rows.Any(Item => Item.Timestamp is not null && Item.Session is > 0 &&
                        Item.Message?.Contains(Marker, StringComparison.Ordinal) == true && Item.Detail.Contains("<event", StringComparison.Ordinal)),
                    $"The Extended Events browser must show the active session, event, and retained payload. {Events.Note}");
            }
            Console.WriteLine($"PASS SQL Server recent statements from {CaptureName}");
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ExecuteAsync(Session, $"DROP EVENT SESSION {Capture} ON SERVER;", Cleanup.Token);
        }
    }
}

internal static partial class WindowChecks
{
    internal static async Task CheckSqlServerWindowAsync(SqlServerConnectionOptions Options, MySqlConnectionOptions? Mysql = null)
    {
        var DirectoryPath = Directory.CreateTempSubdirectory("sqlworkbay-sqlserver-window-");
        try
        {
            string SettingsPath = Path.Combine(DirectoryPath.FullName, "connection.json");
            string? MissingDraftDatabase = Options.Database == "master" ? "SqlWorkbayMissing_" + Guid.NewGuid().ToString("N") : null;
            if (MissingDraftDatabase is not null)
            {
                var Previous = new ConnectionPreferences(Options.Host, Options.Port ?? 0, Options.User, "",
                    Options.TrustServerCertificate ? ConnectionTlsMode.RequireEncryption : ConnectionTlsMode.VerifyIdentity, "",
                    DatabaseEngine.SqlServer, Options.IntegratedSecurity, Options.CertificateHostName);
                await new ConnectionPreferencesFile(SettingsPath).SaveAsync(Previous, CancellationToken.None);
                using var Drafts = new QueryDraftStore(Path.Combine(DirectoryPath.FullName, "query-drafts"));
                var Draft = new QueryDraft(Guid.NewGuid(), 1, "SELECT 1;", Engine: DatabaseEngine.SqlServer,
                    Target: Previous.Endpoint, Database: MissingDraftDatabase);
                await Drafts.SaveAsync(new QueryWorkspace(Draft.Id, [Draft]));
            }

            var Window = CreateWindow(SettingsPath);
            try
            {
                Window.Show();
                await OpenConnectDialogAsync(Window, Dialog =>
                {
                    Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.SqlServer);
                    Dialog.AuthenticationInput.SelectedIndex = Options.IntegratedSecurity ? 1 : 0;
                    Dialog.HostInput.Text = Options.Host;
                    Dialog.PortInput.Text = Options.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
                    Dialog.UserInput.Text = Options.User;
                    Dialog.PasswordInput.Password = Options.Password;
                    if (MissingDraftDatabase is not null)
                    {
                        Check(Dialog.DatabaseInput.Text == MissingDraftDatabase,
                            "A restored query's database should be visible before connecting.");
                        Dialog.DatabaseInput.Clear();
                    }
                    else
                    {
                        Dialog.DatabaseInput.Text = Options.Database;
                    }
                    Dialog.TlsInput.SelectedIndex = Options.TrustServerCertificate ? 1 : 0;
                    Dialog.CertificateNameInput.Text = Options.CertificateHostName;
                    Dialog.ProfileNameInput.Text = "SQL Server smoke";
                    Check(Dialog.WindowsAccountHint.IsVisible == Options.IntegratedSecurity &&
                        Dialog.UserInput.IsVisible != Options.IntegratedSecurity,
                        "Windows authentication should identify the current account and hide the SQL login fields.");
                    Dialog.SubmitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                var Query = GetActiveQuery(Window);
                await WaitUntilAsync(() => Query.Session is SqlServerSession && MainWindow.ExecuteQueryCommand.CanExecute(null, Window),
                    $"SQL Server connection did not reach the workspace. {Query.Messages.Text}");
                if (MissingDraftDatabase is not null)
                {
                    Check(Query.Database != MissingDraftDatabase,
                        "Clearing Database must use the login default rather than the restored database.");
                }
                await CheckDatabaseMenusAsync(Window, Query, "tempdb",
                    Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DESIGN") == "1");
                if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DESIGN") == "1")
                {
                    await CheckExplorerBranchRefreshAsync(Window, Query, "tempdb");
                }
                if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_SECURITY") == "1")
                {
                    await CheckSecurityExplorerAsync(Window, Query, MySql: false);
                }
                if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DIAGNOSTICS") == "1")
                {
                    await CheckDiagnosticsExplorerAsync(Window, Query, MySql: false);
                }
                Query.Editor.Text = "PRINT N'hello';\nGO\nSELECT 42 AS answer;";
                MainWindow.ExecuteQueryCommand.Execute(null, Window);
                await WaitUntilAsync(() => Query.Operation is null && Query.Activity == "Completed", "SQL Server execution did not reach the grid.");
                Check(Query.Messages.Text.Contains("hello", StringComparison.Ordinal) &&
                    ((ResultView)GetResultTabs(Query).Single().Tag).FirstPage[0][0] == "42",
                    "The SQL Server window must display Messages and separate results.");
                await ExecuteAsync(Window, Query, "BEGIN TRANSACTION; SELECT 99 AS pending; ROLLBACK TRANSACTION;");
                Check(GetResultTabs(Query) is [{ Tag: ResultView { EditsRequireRefresh: true, StaleNotice: not null } }] &&
                    Query.Transaction == TransactionState.None, "SQL Server script rollbacks must mark the batch's results stale.");
                await CheckActualPlanWindowAsync(Window, Query);
                if (Mysql is not null)
                {
                    await OpenConnectDialogAsync(Window, Dialog =>
                    {
                        Dialog.EngineInput.SelectedIndex = 0;
                        Dialog.HostInput.Text = Mysql.Host;
                        Dialog.PortInput.Text = Mysql.Port.ToString(CultureInfo.InvariantCulture);
                        Dialog.UserInput.Text = Mysql.User;
                        Dialog.PasswordInput.Password = Mysql.Password;
                        Dialog.DatabaseInput.Text = Mysql.Database;
                        Dialog.CaInput.Text = Mysql.CaCertificateFile;
                        Dialog.ProfileNameInput.Text = "";
                        Dialog.SubmitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    });
                    await WaitUntilAsync(() => GetActiveQuery(Window).Session is MySqlSession,
                        "A MySQL connection must open alongside the SQL Server query.");
                    var MysqlQuery = GetActiveQuery(Window);
                    Check(Query.Session is SqlServerSession { IsConnected: true } &&
                        Find<TreeView>(Window, "ObjectTree").Items.Count == 2, "Both connections must remain visible and usable.");
                    var Tabs = Find<TabControl>(Window, "QueryTabs");
                    var ServerPicker = Find<ComboBox>(Window, "ActiveServerBox");
                    var MysqlServer = MysqlQuery.Server;
                    var SqlServer = Query.Server;
                    var OriginalSession = Query.Session;
                    int TabCount = Tabs.Items.Count;
                    MysqlQuery.Editor.Text = "SELECT 53;";
                    CheckStatusEngineIcon(Window, DatabaseEngine.MySql);
                    ServerPicker.SelectedValue = SqlServer;
                    await WaitUntilAsync(() => MysqlQuery.Session is SqlServerSession && ServerPicker.IsEnabled,
                        "The server picker did not switch the active query to SQL Server.");
                    Check(GetActiveQuery(Window) == MysqlQuery && Tabs.Items.Count == TabCount &&
                        MysqlQuery.Editor.Text == "SELECT 53;" && MysqlQuery.Database == SqlServer!.Database &&
                        Query.Session == OriginalSession && MysqlQuery.Session != OriginalSession,
                        "Switching engines must open an independent session and preserve the query tab and its SQL.");
                    CheckStatusEngineIcon(Window, DatabaseEngine.SqlServer);
                    ServerPicker.SelectedValue = MysqlServer;
                    await WaitUntilAsync(() => MysqlQuery.Session is MySqlSession && ServerPicker.IsEnabled,
                        "The server picker did not switch the query back to MySQL.");
                    CheckStatusEngineIcon(Window, DatabaseEngine.MySql);
                    MainWindow.DisconnectCommand.Execute(null, Window);
                    await WaitUntilAsync(() => MysqlQuery.Session is null && Find<TreeView>(Window, "ObjectTree").Items.Count == 1,
                        "Disconnect must remove only the target connection.");
                    Tabs.SelectedItem = Tabs.Items.OfType<TabItem>().Single(Tab => Tab.Content == Query);
                    Query.Editor.Text = "SELECT 53;";
                    MainWindow.ExecuteQueryCommand.Execute(null, Window);
                    await WaitUntilAsync(() => Query.Operation is null && Query.Activity == "Completed" &&
                        GetResultTabs(Query).SingleOrDefault()?.Tag is ResultView { FirstPage.Count: > 0 } Result && Result.FirstPage[0][0] == "53",
                        "SQL Server must remain usable after disconnecting MySQL.");
                    Console.WriteLine("PASS mixed-engine tabs, server switching, status icons, and targeted disconnect");
                }
                if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DESIGN") == "1")
                {
                    await CheckSqlServerResultEditingAsync(Window, Query);
                }
                Console.WriteLine("PASS SQL Server connection dialog, profile, and query workspace");
            }
            finally
            {
                await CloseAsync(Window);
            }
        }
        finally
        {
            DirectoryPath.Delete(recursive: true);
        }

        static void Check(bool Condition, string Message) => Program.Check(Condition, Message);
    }

    private static async Task CheckSqlServerResultEditingAsync(MainWindow Window, QueryPane Query)
    {
        var Session = Query.Session!;
        string Table = $"[tempdb].[dbo].[SqlWorkbayNull_{Guid.NewGuid():N}]";
        string Select = $"SELECT id, label, notes, required, entry_date FROM {Table};";
        try
        {
            await ExecuteAsync(Window, Query, $"""
                CREATE TABLE {Table} (id int PRIMARY KEY, label text NULL, notes ntext NULL,
                    required varchar(10) NOT NULL, entry_date date NOT NULL);
                INSERT {Table} VALUES (1, 'sample', N'שדה', 'required', '20260101');
                """);
            await ExecuteAsync(Window, Query, Select);
            var Result = (ResultView)GetResultTabs(Query).Single().Tag;
            var Grid = Query.ResultsGrid;
            var Menu = Grid.ContextMenu;
            var SetNull = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "Set to _NULL"));
            var EditValue = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "_Edit Value"));
            var Row = Result.FirstPage[0];

            var DateEditor = await OpenEditorAsync(4);
            Program.Check(!DateEditor.AcceptsReturn, "The date cell editor must be single-line.");
            DateEditor.Text = "2026-01-03";
            DateEditor.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(DateEditor)!, 0, Key.Enter)
            {
                RoutedEvent = Keyboard.KeyDownEvent
            });
            Program.Check(Grid.Columns[4].GetCellContent(Row) is TextBlock && Row[4] == "2026-01-03",
                "Enter must finish the date edit without adding a line break.");
            Click(Query.DiscardEditsButton);

            var TextEditor = await OpenEditorAsync(2);
            Program.Check(TextEditor.AcceptsReturn, "Text cells must continue to accept line breaks.");
            Query.CommitActiveEdit();
            Console.WriteLine("PASS SQL Server single-line date editor and multiline text editor");

            await SetNullAsync(3);
            Program.Check(Result.PendingEdits.Count == 0 && Query.ResultCaption.Text == "required requires a value.",
                "Set to NULL must reject a required column.");
            await SetNullAsync(1);
            await SetNullAsync(2);
            Program.Check(Result.PendingEdits.Count == 2 && Row[1] is null && Row[2] is null,
                $"Set to NULL must stage both nullable legacy text values. {Query.ResultCaption.Text}");

            var Preview = Window.Dispatcher.InvokeAsync(() =>
            {
                var Dialog = Application.Current.Windows.OfType<ResultUpdatePreview>().Single(Item => Item.IsVisible);
                Click(Dialog.ExecuteUpdatesButton);
            }, DispatcherPriority.Background);
            Click(Query.PreviewEditsButton);
            await Preview;
            await WaitUntilAsync(() => Query.Operation is null && Result.PendingEdits.Count == 0,
                "The staged legacy text updates did not apply.");
            Program.Check(Row[1] is null && Row[2] is null, "The grid must show the stored NULL values after applying edits.");
            await ExecuteAsync(Window, Query, Select);
            var Stored = ((ResultView)GetResultTabs(Query).Single().Tag).FirstPage[0];
            Program.Check(Stored[1] is null && Stored[2] is null && Stored[3] == "required", "The database must store actual NULLs.");
            Console.WriteLine("PASS SQL Server Set to NULL for nullable text and ntext grid cells");

            async Task<TextBox> OpenEditorAsync(int Column)
            {
                Grid.CurrentCell = new DataGridCellInfo(Row, Grid.Columns[Column]);
                await ClickContextActionAsync(Window, Grid, Menu, Menu.Items.IndexOf(EditValue));
                await WaitUntilAsync(() => Grid.Columns[Column].GetCellContent(Row) is TextBox,
                    "Edit Value did not open the cell editor.");
                return (TextBox)Grid.Columns[Column].GetCellContent(Row);
            }

            async Task SetNullAsync(int Column)
            {
                Grid.CurrentCell = new DataGridCellInfo(Grid.Items[0], Grid.Columns[Column]);
                await ClickContextActionAsync(Window, Grid, Menu, Menu.Items.IndexOf(SetNull));
                await WaitUntilAsync(() => Query.Operation is null, "The grid did not finish checking the column.");
            }
        }
        finally
        {
            await Session.ExecuteAsync($"DROP TABLE IF EXISTS {Table};", _ => ValueTask.CompletedTask, CancellationToken.None);
        }
    }
}
