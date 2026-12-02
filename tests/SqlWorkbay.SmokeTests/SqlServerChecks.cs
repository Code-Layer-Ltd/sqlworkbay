using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static void CheckSqlServerLanguage()
    {
        string script = "SELECT N'a\nGO\nb';\n/* comment /*nested*/\nGO\n*/\nGO 2 -- repeat\nSELECT [has]]bracket] FROM [dbo].[orders];";
        var batches = SqlServerLanguage.SplitBatches(script);
        Check(batches is [{ FirstLine: 1, Repeat: 2 }, { FirstLine: 8, Repeat: 1 }],
            "GO must split outside strings, comments and quoted identifiers with correct source lines and repeat counts.");
        Check(SqlServerLanguage.RequiresConfirmation("WITH c AS (SELECT * FROM dbo.t WHERE k = 1) UPDATE c SET v = N'WHERE';") &&
            SqlServerLanguage.RequiresConfirmation("EXEC sys.sp_executesql @statement;") &&
            !SqlServerLanguage.RequiresConfirmation("UPDATE dbo.t SET v = N'UPDATE' WHERE k = 1;\nGO\nSELECT 1;"),
            "SAFE UPDATES must inspect outer predicates and opaque dynamic SQL.");
        foreach (string sql in new[]
        {
            "SELECT 1;\nGO\nDELETE FROM dbo.t;",
            "WITH c AS (SELECT * FROM dbo.t WHERE k = 1) DELETE FROM c;",
            "IF 1 = 1 BEGIN TRUNCATE TABLE dbo.t; END;",
            "DROP DATABASE IF EXISTS example;",
            "DROP INDEX ix ON dbo.t;",
            "DROP ROLE [example];",
        })
        {
            Check(SqlServerLanguage.RequiresConfirmation(sql), $"A destructive T-SQL statement escaped confirmation: {sql}");
        }
        foreach (string sql in new[]
        {
            "DELETE t FROM dbo.t AS t WHERE t.k = 1;",
            "WITH c AS (SELECT * FROM dbo.t) DELETE FROM c WHERE k = 1;",
            "/* DELETE FROM dbo.t; */ SELECT N'TRUNCATE TABLE dbo.t', [DROP] FROM dbo.t;",
        })
        {
            Check(!SqlServerLanguage.RequiresConfirmation(sql), $"An unrelated or filtered T-SQL statement triggered confirmation: {sql}");
        }
        Check(!SqlServerLanguage.IsExplainable("SET SHOWPLAN_XML OFF;\nGO\nDELETE FROM dbo.t;"), "Explain must accept only a parsed data statement.");
        var item = new DatabaseObject("s]", "t'", DatabaseObjectKind.Table, "db");
        Check(SqlServerLanguage.Preview(item) == "SELECT TOP (100) * FROM [db].[s]]].[t'];", "Preview must quote each SQL Server qualifier.");
        const string editor = "WITH c AS (SELECT x.[Bar]]Name] FROM [Test Db].[dbo].[Target] AS x) SELECT c.Ba FROM c";
        var tokens = SqlServerEditorLanguage.Tokenize(editor);
        var completion = SqlCompletionAnalyzer.FindCompletionContext(editor, editor.IndexOf("Ba FROM", StringComparison.Ordinal) + 2,
            tokens, supportsDatabaseQualifier: true);
        Check(tokens.Any(token => token.Kind == SqlTokenKind.QuotedIdentifier && editor[token.Start..token.End] == "[Bar]]Name]") &&
            completion?.Sources.SingleOrDefault()?.ProjectedColumns is ["Bar]Name"], "T-SQL completion must preserve qualified names and CTE columns.");
        const string predicate = "SELECT * FROM [Logging].[dbo].[APILogs] WHERE ";
        var predicateContext = SqlCompletionAnalyzer.FindCompletionContext(predicate, predicate.Length,
            SqlServerEditorLanguage.Tokenize(predicate), supportsDatabaseQualifier: true);
        Check(predicateContext is { StartsPredicate: true, Prefix: "", Sources: [{ Database: "Logging", Schema: "dbo", Table: "APILogs" }] },
            "T-SQL completion must keep the database and schema when looking up columns after WHERE.");
        Console.WriteLine("PASS SQL Server batches, editing language, safety analysis, and identifier quoting");
    }

    private static SqlServerConnectionOptions ReadSqlServerSettings()
    {
        string host = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_HOST") ?? "localhost";
        string? port = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_PORT");
        string? user = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_USER");
        return new SqlServerConnectionOptions(host, port is null ? null : ushort.Parse(port, CultureInfo.InvariantCulture), user ?? "",
            Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_PASSWORD") ?? "")
        {
            Database = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DATABASE") ?? "master",
            IntegratedSecurity = user is null,
            TrustServerCertificate = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_TRUST_CERTIFICATE") == "1",
            CertificateHostName = Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_CERTIFICATE_HOST") ?? ""
        };
    }

    private static async Task CheckSqlServerAsync(SqlServerConnectionOptions options)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        await using var session = await SqlServerSession.ConnectAsync(options, null, token);
        if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_VERSION_PREFIX") is { } version)
        {
            Check(session.ServerVersion.StartsWith(version, StringComparison.Ordinal), $"Expected SQL Server {version}.");
        }
        Console.WriteLine($"Testing SQL Server {session.ServerVersion}");
        string missingDatabase = "SqlWorkbayMissing_" + Guid.NewGuid().ToString("N");
        try
        {
            await using var missing = await SqlServerSession.ConnectAsync(options, missingDatabase, token);
            throw new InvalidOperationException("The connection opened without the explicitly requested database.");
        }
        catch (InvalidOperationException exception) when (exception.InnerException is Microsoft.Data.SqlClient.SqlException)
        {
            Check(exception.Message.Contains(missingDatabase, StringComparison.Ordinal) &&
                exception.Message.Contains("clear Database", StringComparison.Ordinal),
                "The SQL Server login error must identify the unavailable database and show how to recover.");
        }
        if (options.TrustServerCertificate)
        {
            await ExpectAsync<Microsoft.Data.SqlClient.SqlException>(() => SqlServerSession.ConnectAsync(
                options with { TrustServerCertificate = false, CertificateHostName = "sqlworkbay-certificate-mismatch.invalid" }, null, token));
        }
        var catalog = new SqlServerCatalog(options);
        Check((await catalog.ListDatabasesAsync(token)).Contains(options.Database), "SQL Server must list the fixture database.");
        await ExecuteAsync(session, "CREATE TABLE #tab_state (value int NOT NULL);\nGO\nINSERT #tab_state VALUES (1);\nGO 2", token);
        await CheckScalarAsync(session, "SELECT COUNT(*) FROM #tab_state;", "2", token);
        await using (var other = await SqlServerSession.ConnectAsync(options, null, token))
        {
            await CheckScalarAsync(other, "SELECT IIF(OBJECT_ID('tempdb..#tab_state') IS NULL, 1, 0);", "1", token);
        }
        var (summary, updates) = await ExecuteAsync(session,
            "PRINT N'batch message';\nGO\nSELECT value FROM #tab_state;\nGO\nSELECT TOP (2) value FROM #tab_state;", token, 1);
        Check(summary is { RowsRead: 4, RowsRetained: 3, ResultSetCount: 2 } &&
            updates.OfType<ResultFinished>().Select(result => result.RowsRetained).SequenceEqual(new long?[] { 1, null }) &&
            updates.OfType<QueryMessage>().Any(message => message.Text == "batch message"),
            "The preview cap must retain explicit TOP results, count rows, and pass informational messages through.");
        var (_, typed) = await ExecuteAsync(session, """
            SELECT CAST(999999999999999999999999999999999999.99 AS decimal(38,2)),
                   CAST(N'' AS nvarchar(max)), CAST(NULL AS nvarchar(10)), CAST(0x01A2 AS varbinary(8)),
                   CAST(N'<a>test</a>' AS xml), CAST(REPLICATE(CAST(N'界' AS nvarchar(max)), 3000) AS nvarchar(max));
            """, token);
        var row = typed.OfType<RowsReceived>().Single().Rows.Single();
        Check(row[0] == "999999999999999999999999999999999999.99" && row[1] == "" && row[2] is null &&
            row[3] == "0x01A2" && row[4] == "<a>test</a>" && row[5]!.Length == 2048 && row.IsTruncated(5),
            "SQL Server must preserve 38-digit values, NULL, empty text, binary, XML, and clipped Unicode.");
        if (session.ServerVersion.StartsWith("17.", StringComparison.Ordinal))
        {
            var (_, modern) = await ExecuteAsync(session,
                """SELECT CAST(N'{"id":42}' AS json), CAST('[1,2,3]' AS vector(3));""", token);
            var modernRow = modern.OfType<RowsReceived>().Single().Rows.Single();
            Check(modernRow[0]?.Contains("\"id\":42", StringComparison.Ordinal) == true &&
                modernRow[1] == "[1,2,3]", "SQL Server 2025 JSON and vector values must have readable representations.");
        }
        Check(await session.ReadTransactionStateAsync(token) == TransactionState.None, "SQL Server must report no transaction while idle.");
        await ExecuteAsync(session, "BEGIN TRANSACTION; BEGIN TRANSACTION;\nGO\nINSERT #tab_state VALUES (2), (3);", token);
        Check(await session.ReadTransactionStateAsync(token) == TransactionState.Open, "SQL Server must report a nested transaction.");
        await CheckScalarAsync(session, "SELECT @@ROWCOUNT;", "2", token);
        await session.EndTransactionAsync(commit: true, token);
        await CheckScalarAsync(session, "SELECT @@TRANCOUNT;", "1", token);
        Check(await session.ReadTransactionStateAsync(token) == TransactionState.Open, "One commit must leave the outer SQL Server transaction open.");
        await session.EndTransactionAsync(commit: false, token);
        Check(await session.ReadTransactionStateAsync(token) == TransactionState.None, "SQL Server rollback must close the transaction.");
        await ExecuteAsync(session, "SET IMPLICIT_TRANSACTIONS ON;", token);
        Check(await session.ReadTransactionStateAsync(token) == TransactionState.None, "Reading transaction status must not start an implicit transaction.");
        await CheckScalarAsync(session, "SELECT COUNT(*) FROM #tab_state;", "2", token);
        Check(await session.ReadTransactionStateAsync(token) == TransactionState.Open, "SQL Server must report implicit transactions.");
        await session.EndTransactionAsync(commit: false, token);
        await ExecuteAsync(session, "SET IMPLICIT_TRANSACTIONS OFF;", token);
        await CheckScalarAsync(session, "SELECT COUNT(*) FROM #tab_state;", "2", token);
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
            await ExpectAsync<OperationCanceledException>(() => ExecuteAsync(session,
                "WAITFOR DELAY '00:00:10';\nGO\nINSERT #tab_state VALUES (3);", cancel.Token));
        }
        await CheckScalarAsync(session, "SELECT COUNT(*) FROM #tab_state;", "2", token);
        var plan = await session.ExplainAsync("DELETE FROM #tab_state;", token);
        Check(plan is { Format: "XML", Root: not null } && plan.Raw.Contains("ShowPlanXML", StringComparison.Ordinal), "Expected an estimated XML plan.");
        await CheckScalarAsync(session, "SELECT COUNT(*) FROM #tab_state;", "2", token);
        await CheckSqlServerActualPlanAsync(session, token);
        var processes = await catalog.ListProcessesAsync(token);
        Check(processes.Processes.Count > 0 || processes.Visibility is not null, "Process List must show sessions or explain permission limits.");
        Console.WriteLine("PASS SQL Server streaming, precision, session isolation, rollback, cancellation, plans, and Process List");

        if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DESIGN") == "1")
        {
            await CheckSqlServerDesignAsync(options, session, token);
        }
        await WindowChecks.CheckSqlServerWindowAsync(options);
    }

    private static async Task CheckSqlServerDesignAsync(SqlServerConnectionOptions options, SqlServerSession session, CancellationToken token)
    {
        string database = "SqlWorkbaySmoke_" + Guid.NewGuid().ToString("N");
        string quoted = SqlServerLanguage.QuoteIdentifier(database);
        string previous = session.CurrentDatabase!;
        await ExecuteAsync(session, $"CREATE DATABASE {quoted};", token);
        try
        {
            await session.ChangeDatabaseAsync(database, token);
            await ExecuteAsync(session, "CREATE SCHEMA [sales];", token);
            var catalog = new SqlServerCatalog(options);
            var creation = await catalog.ReadNewTableDesignAsync(database, "sales", token);
            var id = creation.BuildColumn("id", new DesignColumnParts("INT", "", true, "IDENTITY(1,1)"));
            var label = creation.BuildColumn("label", new DesignColumnParts("NVARCHAR", "80", false, "DEFAULT (N'new')"));
            var score = creation.BuildColumn("score", new DesignColumnParts("DECIMAL", "38,2", true, "DEFAULT (0)"));
            var revision = creation.BuildColumn("rev", new DesignColumnParts("ROWVERSION", "", false, ""));
            const string tableName = "Order]Items";
            await ExecuteAsync(session, creation.BuildCreate(tableName, [id, label, score, revision], ["id"],
                [new DesignIndex("IX_label", "INDEX", "([label] DESC) INCLUDE ([score]) WHERE [label] IS NOT NULL")]), token);
            var table = (await catalog.ListObjectsAsync(database, token)).Single(item => item.Name == tableName);
            Check(table.Schema == "sales" && (await catalog.ListTableMembersAsync(table, CatalogPart.Keys, token)).Count == 1,
                "The catalog must distinguish database, schema, table and primary key.");
            string target = SqlServerLanguage.QualifiedName(table);
            await ExecuteAsync(session, $"INSERT {target} ([label], [score]) VALUES (N'before', 1);", token);
            await ExecuteAsync(session, $"CREATE TRIGGER [sales].[normalize] ON {target} AFTER UPDATE AS " +
                $"UPDATE t SET label = UPPER(new.label) FROM {target} AS t INNER JOIN inserted AS new ON new.id = t.id;", token);
            var searchMembers = (await catalog.ListMemberPathsAsync(database, token)).Where(member => member.Item == table).ToArray();
            Check(searchMembers.Any(member => member is { Part: CatalogPart.Columns, Name: "label" }) &&
                searchMembers.Any(member => member is { Part: CatalogPart.Indexes, Name: "IX_label" }) &&
                searchMembers.Any(member => member is { Part: CatalogPart.Triggers, Name: "normalize" }) &&
                searchMembers.Any(member => member.Part == CatalogPart.Keys) &&
                searchMembers.Any(member => member.Part == CatalogPart.Constraints),
                "SQL Server object search should include named table members and preserve their parent table.");
            var design = await catalog.ReadTableDesignAsync(table, token);
            Check(design.Indexes.Single().Definition.Contains("INCLUDE", StringComparison.Ordinal) &&
                design.PrimaryKey?.Contains("[id]", StringComparison.Ordinal) == true, "The designer must read filtered and included indexes.");
            var status = design.BuildColumn("status", new DesignColumnParts("INT", "", false, "DEFAULT (2)"));
            await ExecuteAsync(session, design.BuildAlter([.. design.Columns.Select(column => ((DesignColumn?)column, (DesignColumn?)column)),
                (null, status)], design.Indexes.Select(index => ((DesignIndex?)index, (DesignIndex?)index))), token);
            string select = $"SELECT id, label, score, rev FROM {target};";
            var (_, snapshot) = await ExecuteAsync(session, select, token);
            var origins = snapshot.OfType<ResultStarted>().Single().Origins!;
            var data = snapshot.OfType<RowsReceived>().Single().Rows.Single();
            var labelEdit = await session.PrepareResultEditAsync(origins, data, 1, token);
            var scoreEdit = await session.PrepareResultEditAsync(origins, data, 2, token);
            var edits = SqlServerResultEdit.BuildUpdates([new(labelEdit, "updated"), new(scoreEdit, "9007199254740993.25")]);
            ResultRow? stored = null;
            await session.ApplyResultUpdatesAsync(edits, _ => { }, token, (_, current) => stored = current);
            Check(edits.Count == 1 && stored?[0] == "UPDATED" && stored[1] == "9007199254740993.25",
                "A grouped grid update must preserve numeric precision and read back AFTER trigger results.");
            await ExpectAsync<InvalidOperationException>(() => session.ApplyResultUpdatesAsync(edits, _ => { }, token, (_, _) => { }));
            await CheckSqlServerRoutinesAsync(catalog, session, database, table, token);
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_SECURITY") == "1")
            {
                await CheckSqlServerSecurityAsync(catalog, session, database, table, token);
            }

            var profiler = new SqlServerProfiler(options);
            await ExecuteAsync(session, $"ALTER DATABASE {quoted} SET QUERY_STORE = ON (QUERY_CAPTURE_MODE = ALL);", token);
            await CheckScalarAsync(session, $"SELECT COUNT(*) FROM {target};", "1", token);
            await ExecuteAsync(session, "EXEC sys.sp_query_store_flush_db;", token);
            var top = await profiler.ReadAsync(ProfileMode.TopStatements, database, token);
            Check(top.Rows.Any(row => row.Statement.Contains(tableName.Replace("]", "]]"), StringComparison.Ordinal)),
                $"Query Store must return the fixture workload. {top.UnavailableReason}");
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DIAGNOSTICS") == "1")
            {
                await CheckSqlServerDiagnosticsAsync(catalog, options, session, database, tableName.Replace("]", "]]"), token);
            }
            var recent = await profiler.ReadAsync(ProfileMode.RecentStatements, database, token);
            Check(recent.Rows.Count > 0 || recent.UnavailableReason is not null, "Recent statements must show a capture or explain setup.");
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_EXTENDED_EVENTS") == "1")
            {
                await CheckRecentSqlServerStatementsAsync(catalog, profiler, session, database, target, "SqlWorkbay_RecentStatements", token);
                await CheckRecentSqlServerStatementsAsync(catalog, profiler, session, database, target, "OpenSQL_RecentStatements", token);
            }
            Console.WriteLine("PASS SQL Server Explorer metadata, designer DDL, trigger read-back, edit conflicts, and Query Store");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await session.ChangeDatabaseAsync(previous, cleanup.Token);
            await ExecuteAsync(session, $"DROP DATABASE {quoted};", cleanup.Token);
        }
    }

    private static async Task CheckRecentSqlServerStatementsAsync(SqlServerCatalog catalog, SqlServerProfiler profiler, SqlServerSession session,
        string database, string target, string captureName, CancellationToken token)
    {
        string capture = SqlServerLanguage.QuoteIdentifier(captureName);
        await CheckScalarAsync(session, $"SELECT COUNT(*) FROM sys.server_event_sessions WHERE name = N'{captureName}';", "0", token);
        var (_, identity) = await ExecuteAsync(session, "SELECT DB_ID();", token);
        int databaseId = int.Parse(identity.OfType<RowsReceived>().Single().Rows.Single()[0]!, CultureInfo.InvariantCulture);
        await ExecuteAsync(session, $"""
            CREATE EVENT SESSION {capture} ON SERVER
            ADD EVENT sqlserver.sql_statement_completed
            (
                ACTION (sqlserver.database_name, sqlserver.session_id, sqlserver.client_app_name)
                WHERE ([sqlserver].[database_id] = ({databaseId}))
            )
            ADD TARGET package0.ring_buffer (SET MAX_MEMORY = (1024), MAX_EVENTS_LIMIT = (100))
            WITH (MAX_DISPATCH_LATENCY = 1 SECONDS);
            """, token);
        try
        {
            await ExecuteAsync(session, $"ALTER EVENT SESSION {capture} ON SERVER STATE = START;", token);
            string marker = $"sqlworkbay_{Guid.NewGuid():N}";
            await CheckScalarAsync(session, $"SELECT COUNT(*) AS [{marker}] FROM {target};", "1", token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (true)
            {
                var recent = await profiler.ReadAsync(ProfileMode.RecentStatements, database, timeout.Token);
                if (recent.Rows.Any(row => row.Database == database && row.Statement.Contains(marker, StringComparison.Ordinal) &&
                    row.ThreadId is not null && row.TotalMilliseconds is not null))
                {
                    Check(recent.Source.StartsWith($"Extended Events · {captureName}", StringComparison.Ordinal),
                        "The profiler must identify the active Extended Events capture.");
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(400), timeout.Token);
            }
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DIAGNOSTICS") == "1")
            {
                var sessions = await catalog.ListEventSessionsAsync(token);
                var events = await catalog.ReadSessionEventsAsync(captureName, token);
                Check(sessions.Rows.Any(item => item.Name == captureName && item.Targets.Contains("ring_buffer", StringComparison.Ordinal)) &&
                    events.Rows.Any(item => item.Timestamp is not null && item.Session is > 0 &&
                        item.Message?.Contains(marker, StringComparison.Ordinal) == true && item.Detail.Contains("<event", StringComparison.Ordinal)),
                    $"The Extended Events browser must show the active session, event, and retained payload. {events.Note}");
            }
            Console.WriteLine($"PASS SQL Server recent statements from {captureName}");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ExecuteAsync(session, $"DROP EVENT SESSION {capture} ON SERVER;", cleanup.Token);
        }
    }
}

internal static partial class WindowChecks
{
    internal static async Task CheckSqlServerWindowAsync(SqlServerConnectionOptions options, MySqlConnectionOptions? mysql = null)
    {
        var directory = Directory.CreateTempSubdirectory("sqlworkbay-sqlserver-window-");
        try
        {
            string settingsPath = Path.Combine(directory.FullName, "connection.json");
            string? missingDraftDatabase = options.Database == "master" ? "SqlWorkbayMissing_" + Guid.NewGuid().ToString("N") : null;
            if (missingDraftDatabase is not null)
            {
                var previous = new ConnectionPreferences(options.Host, options.Port ?? 0, options.User, "",
                    options.TrustServerCertificate ? MySqlTlsMode.RequireEncryption : MySqlTlsMode.VerifyIdentity, "",
                    DatabaseEngine.SqlServer, options.IntegratedSecurity, options.CertificateHostName);
                await new ConnectionPreferencesFile(settingsPath).SaveAsync(previous, CancellationToken.None);
                using var drafts = new QueryDraftStore(Path.Combine(directory.FullName, "query-drafts"));
                var draft = new QueryDraft(Guid.NewGuid(), 1, "SELECT 1;", Engine: DatabaseEngine.SqlServer,
                    Target: previous.Endpoint, Database: missingDraftDatabase);
                await drafts.SaveAsync(new QueryWorkspace(draft.Id, [draft]));
            }

            var window = CreateWindow(settingsPath);
            try
            {
                window.Show();
                await OpenConnectDialogAsync(window, dialog =>
                {
                    dialog.EngineInput.SelectedIndex = 1;
                    dialog.AuthenticationInput.SelectedIndex = options.IntegratedSecurity ? 1 : 0;
                    dialog.HostInput.Text = options.Host;
                    dialog.PortInput.Text = options.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
                    dialog.UserInput.Text = options.User;
                    dialog.PasswordInput.Password = options.Password;
                    if (missingDraftDatabase is not null)
                    {
                        Check(dialog.DatabaseInput.Text == missingDraftDatabase,
                            "A restored query's database should be visible before connecting.");
                        dialog.DatabaseInput.Clear();
                    }
                    else
                    {
                        dialog.DatabaseInput.Text = options.Database;
                    }
                    dialog.TlsInput.SelectedIndex = options.TrustServerCertificate ? 1 : 0;
                    dialog.CertificateNameInput.Text = options.CertificateHostName;
                    dialog.ProfileNameInput.Text = "SQL Server smoke";
                    Check(dialog.WindowsAccountHint.IsVisible == options.IntegratedSecurity &&
                        dialog.UserInput.IsVisible != options.IntegratedSecurity,
                        "Windows authentication should identify the current account and hide the SQL login fields.");
                    dialog.SubmitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                var query = GetActiveQuery(window);
                await WaitUntilAsync(() => query.Session is SqlServerSession && MainWindow.ExecuteQueryCommand.CanExecute(null, window),
                    $"SQL Server connection did not reach the workspace. {query.Messages.Text}");
                if (missingDraftDatabase is not null)
                {
                    Check(query.Database != missingDraftDatabase,
                        "Clearing Database must use the login default rather than the restored database.");
                }
                await CheckDatabaseMenusAsync(window, query, "tempdb",
                    Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DESIGN") == "1");
                if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DESIGN") == "1")
                {
                    await CheckExplorerBranchRefreshAsync(window, query, "tempdb");
                }
                if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_SECURITY") == "1")
                {
                    await CheckSecurityExplorerAsync(window, query, mySql: false);
                }
                if (Environment.GetEnvironmentVariable("SQLWORKBAY_SQLSERVER_TEST_DIAGNOSTICS") == "1")
                {
                    await CheckDiagnosticsExplorerAsync(window, query, mySql: false);
                }
                query.Editor.Text = "PRINT N'hello';\nGO\nSELECT 42 AS answer;";
                MainWindow.ExecuteQueryCommand.Execute(null, window);
                await WaitUntilAsync(() => query.Operation is null && query.Activity == "Completed", "SQL Server execution did not reach the grid.");
                Check(query.Messages.Text.Contains("hello", StringComparison.Ordinal) &&
                    ((ResultView)GetResultTabs(query).Single().Tag).FirstPage[0][0] == "42",
                    "The SQL Server window must display Messages and separate results.");
                await CheckActualPlanWindowAsync(window, query);
                if (mysql is not null)
                {
                    await OpenConnectDialogAsync(window, dialog =>
                    {
                        dialog.EngineInput.SelectedIndex = 0;
                        dialog.HostInput.Text = mysql.Host;
                        dialog.PortInput.Text = mysql.Port.ToString(CultureInfo.InvariantCulture);
                        dialog.UserInput.Text = mysql.User;
                        dialog.PasswordInput.Password = mysql.Password;
                        dialog.DatabaseInput.Text = mysql.Database;
                        dialog.CaInput.Text = mysql.CaCertificateFile;
                        dialog.ProfileNameInput.Text = "";
                        dialog.SubmitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    });
                    await WaitUntilAsync(() => GetActiveQuery(window).Session is MySqlSession,
                        "A MySQL connection must open alongside the SQL Server query.");
                    var mysqlQuery = GetActiveQuery(window);
                    Check(query.Session is SqlServerSession { IsConnected: true } &&
                        Find<TreeView>(window, "ObjectTree").Items.Count == 2, "Both connections must remain visible and usable.");
                    var tabs = Find<TabControl>(window, "QueryTabs");
                    var serverPicker = Find<ComboBox>(window, "ActiveServerBox");
                    var mysqlServer = mysqlQuery.Server;
                    var sqlServer = query.Server;
                    var originalSession = query.Session;
                    int tabCount = tabs.Items.Count;
                    mysqlQuery.Editor.Text = "SELECT 53;";
                    CheckStatusEngineIcon(window, DatabaseEngine.MySql);
                    serverPicker.SelectedValue = sqlServer;
                    await WaitUntilAsync(() => mysqlQuery.Session is SqlServerSession && serverPicker.IsEnabled,
                        "The server picker did not switch the active query to SQL Server.");
                    Check(GetActiveQuery(window) == mysqlQuery && tabs.Items.Count == tabCount &&
                        mysqlQuery.Editor.Text == "SELECT 53;" && mysqlQuery.Database == sqlServer!.Database &&
                        query.Session == originalSession && mysqlQuery.Session != originalSession,
                        "Switching engines must open an independent session and preserve the query tab and its SQL.");
                    CheckStatusEngineIcon(window, DatabaseEngine.SqlServer);
                    serverPicker.SelectedValue = mysqlServer;
                    await WaitUntilAsync(() => mysqlQuery.Session is MySqlSession && serverPicker.IsEnabled,
                        "The server picker did not switch the query back to MySQL.");
                    CheckStatusEngineIcon(window, DatabaseEngine.MySql);
                    MainWindow.DisconnectCommand.Execute(null, window);
                    await WaitUntilAsync(() => mysqlQuery.Session is null && Find<TreeView>(window, "ObjectTree").Items.Count == 1,
                        "Disconnect must remove only the target connection.");
                    tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => tab.Content == query);
                    query.Editor.Text = "SELECT 53;";
                    MainWindow.ExecuteQueryCommand.Execute(null, window);
                    await WaitUntilAsync(() => query.Operation is null && query.Activity == "Completed" &&
                        GetResultTabs(query).SingleOrDefault()?.Tag is ResultView { FirstPage.Count: > 0 } result && result.FirstPage[0][0] == "53",
                        "SQL Server must remain usable after disconnecting MySQL.");
                    Console.WriteLine("PASS mixed-engine tabs, server switching, status icons, and targeted disconnect");
                }
                Console.WriteLine("PASS SQL Server connection dialog, profile, and query workspace");
            }
            finally
            {
                await CloseAsync(window);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static void Check(bool condition, string message) => Program.Check(condition, message);
    }
}
