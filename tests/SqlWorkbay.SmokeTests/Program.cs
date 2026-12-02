using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using MySqlConnector;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    internal const string LargeSelect = """
        WITH digits AS (SELECT 0 AS n UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4
                        UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9)
        SELECT a.n + b.n * 10 + c.n * 100 + d.n * 1000 AS row_number_value
        FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits d
        ORDER BY row_number_value
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        var application = new Application
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown
        };
        application.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SqlWorkbay;component/WorkbayTheme.xaml")
        });
        application.Startup += async (_, _) =>
        {
            try
            {
                CheckIdentifierQuoting();
                CheckSafeUpdates();
                CheckEditorLanguage();
                CheckEditorFormatting();
                CheckSqlServerLanguage();
                CheckPostgreSqlConfirmation();
                await CheckMdbAsync();
                await CheckSqliteAsync();
                CheckCurrentStatements();
                await CheckDriverSessionsAsync();
                CheckDesignerColumnParts();
                await CheckExplainParsingAsync();
                CheckPlanComparison();
                CheckResultStorage();
                await CheckCsvAndHistoryAsync();
                await WindowChecks.RunAsync();

                if (args is ["--mysql"])
                {
                    var options = ReadFixtureSettings();
                    await CheckMySqlAsync(options);
                    await WindowChecks.RunAsync(options);
                    if (Environment.GetEnvironmentVariable("SQLWORKBAY_MIXED_TEST") == "1")
                    {
                        await WindowChecks.CheckSqlServerWindowAsync(ReadSqlServerSettings(), options);
                    }
                }
                else if (args is ["--sqlserver"])
                {
                    await CheckSqlServerAsync(ReadSqlServerSettings());
                }
                else if (args is ["--drivers"])
                {
                    string odbc = ReadDriverFixture("SQLWORKBAY_TEST_ODBC");
                    string oleDb = ReadDriverFixture("SQLWORKBAY_TEST_OLEDB");
                    await CheckDriverQueriesAsync(odbc, oleDb);
                    await WindowChecks.CheckDriverWindowAsync(DatabaseEngine.Odbc, odbc);
                    await WindowChecks.CheckDriverWindowAsync(DatabaseEngine.OleDb, oleDb);
                }
                else if (args is ["--postgresql"])
                {
                    await CheckPostgreSqlAsync();
                }
                else if (args.Length != 0)
                {
                    throw new ArgumentException("Use --mysql, --sqlserver, --drivers, or --postgresql to run live checks.");
                }

                application.Shutdown(0);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception);
                application.Shutdown(1);
            }
        };

        return application.Run();
    }

    private static string ReadDriverFixture(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Set {variable} to a SQL Server fixture connection string.");

    private static void CheckIdentifierQuoting()
    {
        var item = new DatabaseObject("schema name", "amount`total", DatabaseObjectKind.Table);
        Check(MySqlStatements.Preview(item) == "SELECT * FROM `schema name`.`amount``total` LIMIT 100;",
            "Generated SQL must quote MySQL identifiers and preserve embedded backticks.");
        Console.WriteLine("PASS MySQL identifier quoting");
    }

    private static void CheckSafeUpdates()
    {
        string[] requiresConfirmation =
        [
            "UPDATE example SET label = 'WHERE id=1'",
            "SELECT 1; -- comment\n UPDATE example SET label = (SELECT 'x' WHERE true);",
            "WITH subset AS (SELECT 1 WHERE true) UPDATE example SET label = 'x'",
            "UPDATE example SET example.where = 1",
            "UPDATE example SET label = @where LIMIT 1",
            "UPDATE example SET label = 'x' /*!99999 WHERE id = 1 */",
            "/*!80000 UPDATE example SET label = 'x' */",
            "EXPLAIN ANALYZE UPDATE example JOIN other USING (id) SET example.label = 'x'",
            "DELETE FROM example",
            "DELETE example FROM example JOIN other ON example.id = other.id;",
            "WITH subset AS (SELECT id FROM example WHERE id = 1) DELETE FROM example;",
            "DELETE FROM example PARTITION (p1) LIMIT 1;",
            "SELECT 'WHERE'; DELETE FROM example /* WHERE id = 1 */;",
            "TRUNCATE example",
            "SELECT 1; truncate TABLE example;",
            "DROP TEMPORARY TABLE IF EXISTS example",
            "/*!80000 DROP VIEW example */;",
        ];
        string[] filteredOrReadOnly =
        [
            "UPDATE example SET label = 'x' WHERE id = 1",
            "WITH subset AS (SELECT 1) UPDATE example SET label = 'x' WHERE id = 1",
            "UPDATE example SET label = 'it\\'s a string' WHERE id = 1",
            "UPDATE example SET label = 'x' /*!80000 WHERE id = 1 */",
            "UPDATE example SET label = 'x' WHERE id = 1; SELECT 'UPDATE example SET label = 5;' ",
            "EXPLAIN UPDATE example SET label = 'x'",
            "INSERT INTO example VALUES (1) ON DUPLICATE KEY UPDATE label = 'x'",
            "# UPDATE example SET label = 'x'\r\n SELECT 1;",
            "/* UPDATE example SET label = 'x'; */ SELECT 1",
            "DELETE FROM example WHERE id = 1;",
            "WITH subset AS (SELECT 1) DELETE FROM example WHERE id = 1;",
            "EXPLAIN DELETE FROM example;",
            "-- TRUNCATE TABLE example;\nSELECT 'DROP TABLE example', `DELETE` FROM example;",
            "/*!99999 DROP TABLE example */; SELECT 1;",
            "SELECT TRUNCATE(1.234, 2);",
        ];

        foreach (var sql in requiresConfirmation)
        {
            Check(MySqlUpdateGuard.RequiresConfirmation(sql, "8.4.9"), $"A destructive MySQL statement escaped confirmation: {sql}");
        }
        foreach (var sql in filteredOrReadOnly)
        {
            Check(!MySqlUpdateGuard.RequiresConfirmation(sql, "8.0.46"), $"An unrelated or filtered statement triggered confirmation: {sql}");
        }

        Console.WriteLine("PASS SAFE UPDATES SQL analysis");
    }

    private static void CheckEditorLanguage()
    {
        const string example = """
            SELECT COUNT(t.\u0060a\u0060\u0060b\u0060), 0xFF, 1.2e+3, @name, 'escaped'' value'
            FROM example t /* this spans
            two lines */ WHERE t.id = 1; -- keep me
            """;
        string sql = example.Replace(@"\u0060", "\u0060");
        var tokens = MySqlEditorLanguage.Tokenize(sql);
        Check(tokens.Any(t => t.Kind == MySqlTokenKind.Keyword && sql[t.Start..t.End] == "SELECT") &&
            tokens.Any(t => t.Kind == MySqlTokenKind.Function && sql[t.Start..t.End] == "COUNT") &&
            tokens.Any(t => t.Kind == MySqlTokenKind.QuotedIdentifier && sql[t.Start..t.End].Contains("\u0060\u0060")) &&
            tokens.Count(t => t.Kind == MySqlTokenKind.Number) == 3 &&
            tokens.Count(t => t.Kind == MySqlTokenKind.Comment) == 2 &&
            tokens.Any(t => t.Kind == MySqlTokenKind.Variable) && tokens.Any(t => t.Kind == MySqlTokenKind.String),
            "SQL highlighting must classify keywords, functions, quotes, comments, variables, and numeric literals.");

        var qualified = Context("SELECT e.la| FROM demo.example AS e;");
        Check(qualified is { Prefix: "la", Length: 2, TablePosition: false } && qualified.Qualifiers.SequenceEqual(["e"]) &&
            qualified.Sources.Single() is { Schema: "demo", Table: "example", Alias: "e" },
            "Completion must resolve an alias even when FROM follows the caret.");
        var table = Context("SELECT * FROM \u0060demo db\u0060.\u0060exa|");
        Check(table is { Prefix: "exa", TablePosition: true, Length: 4 } && table.Qualifiers.SequenceEqual(["demo db"]),
            "Completion must handle an unfinished quoted identifier after a database.");
        var cte = Context("WITH recent (output_id) AS (SELECT id FROM example) SELECT t.out| FROM recent t;");
        Check(cte?.Sources.Single() is { Alias: "t", Table: "recent", ProjectedColumns: ["output_id"] },
            "CTE aliases must expose their projected column names.");
        var derived = Context("SELECT d.la| FROM (SELECT e.label AS last_label FROM example e) d;");
        Check(derived?.Sources.Single() is { Alias: "d", ProjectedColumns: ["last_label"] },
            "Derived table completion must use projected names.");
        var nested = Context("SELECT o.id FROM outer_table o WHERE EXISTS (SELECT i.| FROM inner_table i WHERE i.id = o.id)");
        Check(nested?.Sources.Select(source => source.Alias).SequenceEqual(["i", "o"]) == true,
            "Nested queries must expose their own source first and retain correlated outer aliases.");
        Check(Context("SELECT 'text he|re';") is null && Context("SELECT 1; -- disab|led") is null &&
            Context("SELECT 1; SELE|CT") is { Start: 10, Length: 6, Prefix: "SELE" } &&
            Context("USE de|") is { SchemaPosition: true }, "Completion must respect quote, comment, and statement boundaries.");
        Check(MySqlEditorLanguage.MayChangeSchema("SELECT 1; -- review\r\nCREATE TABLE t (id INT);") &&
            !MySqlEditorLanguage.MayChangeSchema("SELECT 'CREATE TABLE t'"), "Schema invalidation must recognize DDL without treating literals as DDL.");
        Console.WriteLine("PASS SQL token spans, qualified names, aliases, CTEs, and nested editor scopes");

        static MySqlCompletionContext? Context(string text)
        {
            int caret = text.IndexOf('|');
            return MySqlEditorLanguage.FindCompletionContext(text.Remove(caret, 1), caret);
        }
    }

    private static void CheckDesignerColumnParts()
    {
        var design = MySqlTableDesign.ForNewTable("fixture", "NO_BACKSLASH_ESCAPES");
        var choice = design.ReadColumnParts(new MySqlColumnDefinition("choice",
            "enum('one, two','x)') NOT NULL DEFAULT 'x)' COMMENT 'quoted NOT NULL'"));
        Check(choice == new MySqlColumnParts("ENUM", "'one, two','x)'", true, "DEFAULT 'x)' COMMENT 'quoted NOT NULL'"),
            "Column controls must handle commas and parentheses inside ENUM values and remarks.");
        var label = design.ReadColumnParts(new MySqlColumnDefinition("label", "varchar(80) DEFAULT NULL COMMENT 'preserved'"));
        string changed = design.BuildColumn("label", label with { Size = "120", IsNotNull = true }).Definition;
        Check(!label.IsNotNull && changed == "VARCHAR(120) COMMENT 'preserved' NOT NULL",
            "Changing size and nullability must preserve column attributes and remove an incompatible NULL default.");
        var generated = design.ReadColumnParts(new MySqlColumnDefinition("total",
            "decimal(14,4) GENERATED ALWAYS AS (if(a is not null, a + b, 0)) STORED"));
        Check(!generated.IsNotNull && generated.Size == "14,4" && generated.Attributes.Contains("a is not null"),
            "NULL comparisons in generated expressions must stay inside their expression.");
        Console.WriteLine("PASS structured column types, sizes, nullability, and attributes");
    }

    private static async Task CheckExplainParsingAsync()
    {
        string valid = "-- estimated plan\nSELECT 'semicolon; inside a value' UNION ALL SELECT 'ok'; -- trailing";
        Check(MySqlStatements.Explain(valid) == $"EXPLAIN FORMAT=JSON\n{valid}", "Explain must keep a single selected statement intact.");
        foreach (string invalid in new[]
        {
            "SELECT 1; UPDATE a SET value = 2;",
            "SELECT 1; (SELECT 2)",
            "SELECT 1 /*!80000 ; UPDATE a SET value = 2 */",
            "EXPLAIN ANALYZE SELECT 1",
            "; UPDATE a SET value = 2",
            "SELECT 1 --\u00A0 2; UPDATE a SET value = 2"
        })
        {
            await ExpectAsync<InvalidOperationException>(() => Task.FromResult(MySqlStatements.Explain(invalid)));
        }

        const string classic = """
            {"query_block":{"select_id":1,"cost_info":{"query_cost":"2.00"},"ordering_operation":{
              "using_filesort":true,"table":{"table_name":"accounts","access_type":"range","key":"PRIMARY",
              "rows_examined_per_scan":9,"rows_produced_per_join":4}}}}
            """;
        var oldPlan = MySqlExecutionPlan.FromJson(classic);
        var access = oldPlan.Root?.Children.Single().Children.Single();
        Check(oldPlan.Root?.Cost == "2.00" && access is { Name: "Index range scan", Table: "accounts", Index: "PRIMARY", EstimatedRows: "4" },
            "The classic plan must preserve sort inputs, index choice, cost, and row estimates.");

        const string paths = """
            {"operation":"Filter: active = 1", "estimated_total_cost":2.4, "inputs":[
              {"operation":"Table scan on accounts","table_name":"accounts","estimated_rows":20}]}
            """;
        var newer = MySqlExecutionPlan.FromJson(paths);
        Check(newer.Root is { Name: "Filter: active = 1", Cost: "2.4" } && newer.Root.Children.Single().EstimatedRows == "20",
            "Access-path plans must retain MySQL's actual operator names and child nodes.");
        var invalidJson = MySqlExecutionPlan.FromJson("{ invalid");
        Check(invalidJson.Root is null && invalidJson.Json == "{ invalid", "Unsupported JSON must remain available as raw text.");
        Console.WriteLine("PASS single-statement EXPLAIN and both JSON plan formats");
    }

    private static void CheckResultStorage()
    {
        using var store = new ResultPageStore(3);
        var rows = Enumerable.Range(0, 1101).Select(index =>
            new ResultRow([index.ToString(CultureInfo.InvariantCulture), null, index == 500 ? "😀" : ""],
                index == 500 ? [false, false, true] : null)).ToArray();
        var head = store.Append(rows[..600]);
        var tail = store.Append(rows[600..]);
        store.Flush();
        var middlePage = store.ReadPage(1);
        var lastPage = store.ReadPage(2);
        Check(head is { FirstPageRows: 500, TotalRows: 600, PageCount: 2 } &&
            tail is { FirstPageRows: 0, TotalRows: 1101, PageCount: 3 }, "Result paging must account for every appended row.");
        Check(middlePage.FirstRow == 500 && middlePage.Rows.Count == 500 && middlePage.Rows[0][0] == "500" &&
            middlePage.Rows[0][1] is null && middlePage.Rows[0][2] == "😀" && middlePage.Rows[0].IsTruncated(2),
            "A stored page must preserve the offset, nulls, Unicode, and truncation markers.");
        Check(lastPage.FirstRow == 1000 && lastPage.Rows.Count == 101 && lastPage.Rows[^1][0] == "1100" &&
            lastPage.Rows[^1][2] == "", "The last page must include every remaining row and preserve empty strings.");
        Console.WriteLine("PASS bounded result storage and page retrieval");
    }

    private static async Task CheckCsvAndHistoryAsync()
    {
        var directory = Directory.CreateTempSubdirectory("sqlworkbay-output-");
        string csv = Path.Combine(directory.FullName, "result.csv");
        string historyPath = Path.Combine(directory.FullName, "history.json");
        try
        {
            var result = new ResultView(["value", "notes, quoted"]);
            using var storage = result.Pages;
            var first = Enumerable.Repeat(new ResultRow(["α", "a,\"b\"\r\nc"]), 500).ToArray();
            var write = storage.Append(first.Append(new ResultRow([null, ""])).ToArray());
            result.PageCount = write.PageCount;
            await ResultCsv.ExportAsync(csv, result, first, CancellationToken.None);
            string exported = await File.ReadAllTextAsync(csv);
            Check(exported.StartsWith("value,\"notes, quoted\"\r\nα,\"a,\"\"b\"\"\r\nc\"\r\n", StringComparison.Ordinal) &&
                exported.EndsWith(",\"\"\r\n", StringComparison.Ordinal), "CSV must retain Unicode, escaped fields and all stored pages.");

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await ExpectAsync<OperationCanceledException>(() => ResultCsv.ExportAsync(csv, result, first, cancelled.Token));
            Check(await File.ReadAllTextAsync(csv) == exported, "A cancelled export must preserve the previous file.");

            var history = new QueryHistory(historyPath);
            history.Record("localhost:3306", "app", "SELECT 12;\r\nSELECT 34;");
            history.Record("localhost:3307", "app2", "SELECT 56;");
            await history.PendingWrites;
            var reopened = new QueryHistory(historyPath);
            Check(reopened.Entries.Count == 2 && reopened.Entries[0].Sql == "SELECT 56;" &&
                reopened.Entries[1].Sql == "SELECT 12;\r\nSELECT 34;", "Query history must reload exact SQL in newest-first order.");
            reopened.Clear();
            await reopened.PendingWrites;
            Check(new QueryHistory(historyPath).Entries.Count == 0, "Clearing history must persist.");
        }
        finally
        {
            File.Delete(csv);
            File.Delete(historyPath);
            directory.Delete();
        }
        Console.WriteLine("PASS CSV paging, escaping, cancellation, and persisted query history");
    }

    private static async Task CheckMySqlAsync(MySqlConnectionOptions options)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        if (options.CaCertificateFile.Length > 0)
        {
            var untrusted = new MySqlConnectionOptions(options.Host, options.Port, options.User, options.Password);
            await ExpectAsync<MySqlException>(async () =>
            {
                await using var unexpectedConnection = await MySqlSession.ConnectAsync(untrusted, token);
            });
        }

        await using var session = await MySqlSession.ConnectAsync(options, token);
        string versionPrefix = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_VERSION_PREFIX") ?? "8.";
        Check(session.ServerVersion.StartsWith(versionPrefix, StringComparison.Ordinal), $"Expected MySQL {versionPrefix}, got {session.ServerVersion}.");
        Console.WriteLine($"PASS TLS and authentication on MySQL {session.ServerVersion}");

        var catalog = new MySqlCatalog(options);
        var schemas = await catalog.ListSchemasAsync(token);
        Check(schemas.Contains("information_schema"), "Schema discovery must include information_schema.");
        var objects = await catalog.ListObjectsAsync("information_schema", token);
        Check(objects.Any(item => item is { Name: "COLUMNS", Kind: DatabaseObjectKind.View }), "The explorer must include the COLUMNS view.");
        var members = await catalog.ListMemberPathsAsync("information_schema", token);
        Check(members.Any(member => member is
            { Item: { Name: "COLUMNS", Kind: DatabaseObjectKind.View }, Part: CatalogPart.Columns, Name: "COLUMN_NAME" }),
            "MySQL object search should include the columns of visible views.");
        Check((await catalog.ListObjectsAsync("not_a_schema' OR 1 = 1", token)).Count == 0, "Schema filters must match only the requested name.");

        var (batchSummary, batch) = await ExecuteAsync(session, """
            USE information_schema;
            SET @opena = 42;
            SELECT NULL AS repeated, '' AS repeated, CAST('18446744073709551615' AS UNSIGNED) AS uint64,
                   CAST('1234567890123456789012345678901234567890.1234567890' AS DECIMAL(50, 10)) AS wide_decimal,
                   X'00FF' AS bytes, CAST('2026-01-02 03:04:05.012345' AS DATETIME(6)) AS precise_date;
            SELECT @opena AS remembered;
            """, token);
        Check(batchSummary is { ResultSetCount: 2, RowsRead: 2, PreviewLimited: false }, "Both result sets must be returned in order.");
        var names = batch.OfType<ResultStarted>().First().Columns;
        var rows = batch.OfType<RowsReceived>().SelectMany(batch => batch.Rows).ToArray();
        Check(names[0] == names[1], "Duplicate column names must be preserved.");
        Check(rows[0][0] is null && rows[0][1] == "", "NULL must be distinct from an empty string.");
        Check(rows[0][2] == "18446744073709551615", "Unsigned BIGINT must retain all digits.");
        Check(rows[0][3] == "1234567890123456789012345678901234567890.1234567890", "DECIMAL must retain precision beyond .NET decimal.");
        Check(rows[0][4] == "0x00FF" && rows[0][5] == "2026-01-02 03:04:05.012345", "Binary and fractional date values must display faithfully.");
        Check(rows[1][0] == "42", "The batch must share one session.");
        Check(session.CurrentDatabase == "information_schema", "The status bar must reflect USE.");

        await catalog.ListSchemasAsync(token);
        await CheckScalarAsync(session, "SELECT @opena", "42", token);
        Console.WriteLine("PASS lazy metadata, session state, and multiple typed results");

        if (options.Database.Length != 0)
        {
            string schema = "`" + options.Database.Replace("`", "``", StringComparison.Ordinal) + "`";
            await ExecuteAsync(session, $"USE {schema}; CREATE TEMPORARY TABLE sqlworkbay_test_row (id INT) ENGINE=InnoDB;", token);
            await ExecuteAsync(session, "START TRANSACTION;", token);
            var (insert, _) = await ExecuteAsync(session, "INSERT INTO sqlworkbay_test_row VALUES (1), (2);", token);
            Check(insert.RowsAffected == 2, "DML must report affected rows.");
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_TRANSACTION_STATUS") == "1")
            {
                Check(await session.ReadTransactionStateAsync(token) == TransactionState.Open, "MySQL must report the open transaction.");
                await CheckScalarAsync(session, "SELECT ROW_COUNT();", "2", token);
            }
            await ExecuteAsync(session, "SET SESSION completion_type = 1;", token);
            await session.EndTransactionAsync(commit: false, token);
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_TRANSACTION_STATUS") == "1")
            {
                Check(await session.ReadTransactionStateAsync(token) == TransactionState.None,
                    "MySQL transaction actions must close the transaction even when the session defaults to chaining.");
            }
            await ExecuteAsync(session, "SET SESSION completion_type = 0;", token);
            await CheckScalarAsync(session, "SELECT COUNT(*) FROM sqlworkbay_test_row", "0", token);
            await CheckLiveExplainAsync(session, token);
            await CheckMySqlActualPlanAsync(session, token);
            Console.WriteLine("PASS temporary table, affected rows, and rollback across executions");
            await CheckResultEditsAsync(session, token);
            await CheckResultUpdateBatchAsync(session, token);
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DESIGN") == "1")
            {
                await CheckNewTableDesignAsync(catalog, session, options.Database, token);
                await CheckTableDesignerAsync(catalog, session, options.Database, token);
            }
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_ROUTINES") == "1")
            {
                await CheckMySqlRoutinesAsync(catalog, options, token);
            }
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_SECURITY") == "1")
            {
                await CheckMySqlSecurityAsync(catalog, options, token);
            }
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DIAGNOSTICS") == "1")
            {
                await CheckMySqlDiagnosticsAsync(catalog, options, token);
            }
        }

        var (limited, limitedUpdates) = await ExecuteAsync(session, LargeSelect, token, defaultSelectLimit: 37);
        Check(limited is { RowsRead: 37, PreviewLimited: false } &&
            limitedUpdates.OfType<RowsReceived>().Sum(update => update.Rows.Count) == 37,
            "MySQL must return the configured number of rows when SELECT has no LIMIT.");
        var (large, largeUpdates) = await ExecuteAsync(session, LargeSelect + " LIMIT 6250", token, defaultSelectLimit: 37);
        Check(large is { RowsRead: 6_250, PreviewLimited: false } &&
            largeUpdates.OfType<RowsReceived>().Sum(update => update.Rows.Count) == 6_250,
            "An explicit LIMIT must override the default and deliver every row past the former preview cap.");
        var (union, _) = await ExecuteAsync(session, "SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3", token, defaultSelectLimit: 2);
        Check(union.RowsRead == 2, $"Changing the limit on an open session must apply to the next query, including a UNION. Got {union.RowsRead} rows.");

        string manySets = string.Join("; ", Enumerable.Range(0, 18).Select(value => $"SELECT {value}"));
        var (sets, setUpdates) = await ExecuteAsync(session, manySets, token);
        Check(sets.ResultSetCount == 18 && setUpdates.OfType<ResultStarted>().Count() == 18,
            "Every result set must be published past the former 16-set cap.");

        var (wide, cells) = await ExecuteAsync(session, "SELECT REPEAT(_utf8mb4 '😀', 1200), CAST(REPEAT('x', 129) AS BINARY);", token);
        var cell = cells.OfType<RowsReceived>().Single().Rows.Single();
        Check(wide.PreviewLimited && cell[0]!.EndsWith('…') && cell[1]!.EndsWith('…') &&
            cell.IsTruncated(0) && cell.IsTruncated(1), "Large text and binary cells must be visibly clipped.");
        Console.WriteLine("PASS server-side default row limit, explicit LIMIT, and complete result-set streaming");

        var priorOutput = new List<QueryUpdate>();
        await ExpectAsync<MySqlException>(() => session.ExecuteAsync("SELECT 1; SELECT no_such_column;", update =>
        {
            priorOutput.Add(update);
            return ValueTask.CompletedTask;
        }, token));
        Check(priorOutput.OfType<RowsReceived>().Any(), "A following SQL error must preserve earlier results.");
        await CheckScalarAsync(session, "SELECT 7", "7", token);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var timer = Stopwatch.StartNew();
        await ExpectAsync<OperationCanceledException>(() => session.ExecuteAsync(
            "SELECT 11; SELECT n FROM (SELECT 1 AS n UNION ALL SELECT 2) AS numbers WHERE SLEEP(15) = 0;", update =>
        {
            if (update is RowsReceived)
            {
                cancel.CancelAfter(250);
            }

            return ValueTask.CompletedTask;
        }, cancel.Token));
        Check(timer.Elapsed < TimeSpan.FromSeconds(5), $"Cancellation took {timer.Elapsed.TotalSeconds:F2} seconds.");
        await CheckScalarAsync(session, "SELECT 42", "42", token);
        Console.WriteLine("PASS SQL error recovery, cancellation, and session reuse");

        var (_, idUpdates) = await ExecuteAsync(session, "SELECT CONNECTION_ID()", token);
        string? idText = idUpdates.OfType<RowsReceived>().Single().Rows.Single()[0];
        Check(ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id), "Expected a numeric MySQL connection ID.");
        await using var control = await MySqlSession.ConnectAsync(options, token);
        await ExecuteAsync(control, FormattableString.Invariant($"KILL CONNECTION {id}"), token);
        await ExpectAsync<MySqlException>(() => ExecuteAsync(session, "SELECT 1", token));
        Check(!session.IsConnected, "The session must report a lost connection after a transport failure.");
        Console.WriteLine("PASS closed connection detection");
    }

    private static async Task CheckLiveExplainAsync(MySqlSession session, CancellationToken token)
    {
        await ExecuteAsync(session, "INSERT INTO sqlworkbay_test_row VALUES (5)", token);
        var select = await session.ExplainAsync("SELECT id FROM sqlworkbay_test_row WHERE id = 5;", token);
        Check(select.Root is not null && select.Json.Contains("sqlworkbay_test_row"),
            "Explain must see the current tab's temporary table.");
        var update = await session.ExplainAsync("UPDATE sqlworkbay_test_row SET id = 20 WHERE id = 5;", token);
        Check(update.Root is not null, "Explain must support an estimated UPDATE plan.");
        await CheckScalarAsync(session, "SELECT id FROM sqlworkbay_test_row", "5", token);
        if (session.ServerVersion.StartsWith("8.4.", StringComparison.Ordinal))
        {
            await ExecuteAsync(session, "SET SESSION explain_json_format_version = 2", token);
            var path = await session.ExplainAsync("SELECT id FROM sqlworkbay_test_row WHERE id = 5;", token);
            Check(path.Root is not null && path.Json.Contains("\"operation\""), "Visual EXPLAIN must also support the MySQL 8.4 access-path format.");
            await ExecuteAsync(session, "SET SESSION explain_json_format_version = 1", token);
        }
        Console.WriteLine("PASS live estimated EXPLAIN in the originating MySQL session");
    }

    private static async Task CheckResultEditsAsync(MySqlSession session, CancellationToken token)
    {
        await ExecuteAsync(session, """
            CREATE TEMPORARY TABLE sqlworkbay_edit_sample (
                tenant_id INT, row_id BIGINT UNSIGNED, label VARCHAR(100),
                PRIMARY KEY (tenant_id, row_id)
            );
            INSERT INTO sqlworkbay_edit_sample VALUES (1, 18446744073709551615, 'original'),
                (2, 18446744073709551615, 'original');
            """, token);
        const string select = "SELECT e.tenant_id AS tenant, e.row_id AS id, e.label AS value FROM sqlworkbay_edit_sample e WHERE tenant_id = 1";
        var (_, updates) = await ExecuteAsync(session, select, token);
        var origins = updates.OfType<ResultStarted>().Single().Origins!;
        var row = updates.OfType<RowsReceived>().Single().Rows.Single();
        var edit = await session.PrepareResultEditAsync(origins, row, 2, token);
        Check(edit.AllowsNull && edit.OriginalValue == "original" &&
            edit.BuildSql("It's updated").Contains("_utf8mb4'It''s updated'", StringComparison.Ordinal),
            "The proposal must preserve quoted text and identify the physical column.");

        const string changed = "O'Brien \\ 💾";
        Check(await session.ApplyResultEditAsync(edit, changed, token) == 1, "The complete composite key must target one row.");
        var (_, current) = await ExecuteAsync(session, select, token);
        var updatedRow = current.OfType<RowsReceived>().Single().Rows.Single();
        Check(updatedRow[2] == changed, "The update must preserve apostrophes, backslashes, and Unicode.");
        Check(await session.ApplyResultEditAsync(edit, "stale", token) == 0, "A stale editor must preserve the newer value.");
        await CheckScalarAsync(session, "SELECT label FROM sqlworkbay_edit_sample WHERE tenant_id = 2 AND row_id = 18446744073709551615",
            "original", token);
        var nullEdit = await session.PrepareResultEditAsync(origins, updatedRow, 2, token);
        Check(await session.ApplyResultEditAsync(nullEdit, null, token) == 1, "Nullable cells must support explicit NULL.");

        var (_, compound) = await ExecuteAsync(session, select + " UNION ALL SELECT 1, 2, 'computed'", token);
        Check(compound.OfType<ResultStarted>().Single().Origins is null, "Combined SELECT results must be ineligible for edits.");
        Console.WriteLine("PASS primary-key result updates, stale value checks, and compound-query exclusion");
    }

    private static async Task CheckResultUpdateBatchAsync(MySqlSession session, CancellationToken token)
    {
        await ExecuteAsync(session, """
            CREATE TEMPORARY TABLE sqlworkbay_batch_check (id INT PRIMARY KEY, label VARCHAR(100), score INT);
            INSERT INTO sqlworkbay_batch_check VALUES (1, 'one', 0), (2, 'two', 0), (3, 'three', 0);
            """, token);
        var (_, updates) = await ExecuteAsync(session, "SELECT id, label, score FROM sqlworkbay_batch_check ORDER BY id", token);
        var origins = updates.OfType<ResultStarted>().Single().Origins!;
        var rows = updates.OfType<RowsReceived>().SelectMany(batch => batch.Rows).ToArray();
        var firstLabel = await session.PrepareResultEditAsync(origins, rows[0], 1, token);
        var firstScore = await session.PrepareResultEditAsync(origins, rows[0], 2, token);
        var secondLabel = await session.PrepareResultEditAsync(origins, rows[1], 1, token);
        var thirdLabel = await session.PrepareResultEditAsync(origins, rows[2], 1, token);
        await ExpectAsync<InvalidOperationException>(() => Task.FromResult(
            MySqlResultEdit.BuildUpdates([new(firstLabel, "different"), new(firstLabel, "conflict")])));
        var batch = MySqlResultEdit.BuildUpdates([new(firstLabel, "first"), new(firstScore, "7"),
            new(secondLabel, "second"), new(thirdLabel, "third")]);
        Check(batch.Count == 3 && batch[0].Changes.Count == 2, "Changes to one row must share one guarded statement.");
        await ExecuteAsync(session, "UPDATE sqlworkbay_batch_check SET label = 'external' WHERE id = 2; START TRANSACTION;", token);
        var applied = new List<MySqlResultUpdate>();
        var readBack = new List<ResultRow>();
        await ExpectAsync<InvalidOperationException>(() => session.ApplyResultUpdatesAsync(batch, applied.Add, token,
            (_, row) => readBack.Add(row)));
        Check(applied.Count == 1 && ReferenceEquals(applied[0], batch[0]), "A stale row must stop the batch and report completed rows.");
        Check(readBack.Count == 1 && readBack[0][0] == "first" && readBack[0][1] == "7",
            "Partial batches must report the stored values of rows already applied.");
        await CheckScalarAsync(session, "SELECT CONCAT(label, ':', score) FROM sqlworkbay_batch_check WHERE id = 1", "first:7", token);
        await CheckScalarAsync(session, "SELECT label FROM sqlworkbay_batch_check WHERE id = 2", "external", token);
        await CheckScalarAsync(session, "SELECT label FROM sqlworkbay_batch_check WHERE id = 3", "three", token);
        await ExecuteAsync(session, "ROLLBACK;", token);
        await CheckScalarAsync(session, "SELECT CONCAT(label, ':', score) FROM sqlworkbay_batch_check WHERE id = 1", "one:0", token);
        Console.WriteLine("PASS grouped result updates, stale-row stopping, and the original transaction");
    }

    private static async Task CheckNewTableDesignAsync(MySqlCatalog catalog, MySqlSession session, string database, CancellationToken token)
    {
        string name = "sqlworkbay_create_" + Guid.NewGuid().ToString("N");
        var design = await catalog.ReadNewTableDesignAsync(database, token);
        var columns = new[]
        {
            new MySqlColumnDefinition("tenant", "INT NOT NULL"),
            new MySqlColumnDefinition("id", "INT NOT NULL"),
            new MySqlColumnDefinition("label", "VARCHAR(80) DEFAULT 'quoted, text'")
        };
        string sql = design.BuildCreate(name, columns,
            [new MySqlIndexDefinition("ix_label", "UNIQUE", "(`label`)")], ["tenant", "id"]);
        await ExecuteAsync(session, sql, token);
        try
        {
            var created = await catalog.ReadTableDesignAsync(new DatabaseObject(database, name, DatabaseObjectKind.Table), token);
            Check(created.Columns.Count == 3 && created.PrimaryKey == "PRIMARY KEY (`tenant`,`id`)" &&
                created.Indexes.Single() is { Name: "ix_label", Kind: "UNIQUE" },
                "The CREATE TABLE designer must create the columns, composite key, and secondary index.");
        }
        finally
        {
            await ExecuteAsync(session, $"DROP TABLE {MySqlStatements.QualifiedName(database, name)}", token);
        }
        Console.WriteLine("PASS new-table designer SQL on MySQL");
    }

    private static async Task CheckTableDesignerAsync(MySqlCatalog catalog, MySqlSession session, string database, CancellationToken token)
    {
        string name = "sqlworkbay_design_" + Guid.NewGuid().ToString("N");
        string qualified = MySqlStatements.QualifiedName(database, name);
        await ExecuteAsync(session, $"""
            CREATE TABLE {qualified} (id INT NOT NULL PRIMARY KEY, label VARCHAR(100) NOT NULL
                DEFAULT 'a,b' COMMENT 'keep (me)', INDEX ix_label (label), CONSTRAINT ck_id CHECK (id >= 0));
            INSERT INTO {qualified} (id, label) VALUES (1, 'source one'), (2, 'source two');
            """, token);
        try
        {
            var table = new DatabaseObject(database, name, DatabaseObjectKind.Table);
            var (_, settings) = await ExecuteAsync(session, "SELECT @@lower_case_table_names", token);
            bool ignoresIdentifierCase = settings.OfType<RowsReceived>().Single().Rows.Single()[0] != "0";
            var exactColumns = await catalog.ListCompletionColumnsAsync(database, name, token);
            var mixedCaseColumns = await catalog.ListCompletionColumnsAsync(database.ToUpperInvariant(), name.ToUpperInvariant(), token);
            Check(exactColumns.Select(column => column.Name).SequenceEqual(["id", "label"]) &&
                (ignoresIdentifierCase ? mixedCaseColumns.SequenceEqual(exactColumns) : mixedCaseColumns.Count == 0),
                "Completion must resolve database and table names using the server's identifier casing rules.");
            var design = await catalog.ReadTableDesignAsync(table, token);
            Check(design.Columns.Count == 2 && design.Indexes.Single().Name == "ix_label" && design.PrimaryKey is not null,
                "The designer must read complete columns, secondary indexes, and the primary key.");
            var label = design.Columns.Single(column => column.Name == "label");
            var labelParts = design.ReadColumnParts(label);
            var index = design.Indexes.Single();
            string alter = design.BuildAlter([
                (design.Columns[0], design.Columns[0]),
                (label, design.BuildColumn(label.Name, labelParts with { Size = "120" })),
                (null, new MySqlColumnDefinition("score", "INT NOT NULL DEFAULT 0"))
            ], [(index, index with { Kind = "UNIQUE" })]);
            await ExecuteAsync(session, alter, token);
            var changed = await catalog.ReadTableDesignAsync(table, token);
            var changedLabel = changed.Columns.Single(column => column.Name == "label").Definition;
            Check(changedLabel.Contains("varchar(120)", StringComparison.OrdinalIgnoreCase) &&
                changedLabel.Contains("DEFAULT 'a,b'", StringComparison.OrdinalIgnoreCase) && changedLabel.Contains("keep (me)") &&
                changed.Columns.Any(column => column.Name == "score") && changed.Indexes.Single().Kind == "UNIQUE",
                "ALTER TABLE must preserve existing column attributes and apply column and index changes.");
            Check((await catalog.ListTablePartsAsync(table, TablePartKind.Columns, token)).Count == 3 &&
                (await catalog.ListTablePartsAsync(table, TablePartKind.Keys, token)).Count >= 1 &&
                (await catalog.ListTablePartsAsync(table, TablePartKind.Constraints, token)).Any(item => item.StartsWith("ck_id")) &&
                (await catalog.ListTablePartsAsync(table, TablePartKind.Triggers, token)).Count == 0 &&
                (await catalog.ListTablePartsAsync(table, TablePartKind.Indexes, token)).Count == 2,
                "All five Object Explorer metadata queries must return the table's objects.");
            var (_, ambiguous) = await ExecuteAsync(session, $"""
                SELECT a.id, b.label FROM {qualified} a JOIN {qualified} b ON a.id <> b.id
                WHERE a.id = 1 AND b.id = 2
                """, token);
            await ExpectAsync<InvalidOperationException>(() => session.PrepareResultEditAsync(
                ambiguous.OfType<ResultStarted>().Single().Origins!, ambiguous.OfType<RowsReceived>().Single().Rows.Single(), 1, token));
        }
        finally
        {
            await ExecuteAsync(session, $"DROP TABLE {qualified}", token);
        }
        Console.WriteLine("PASS table design DDL, Object Explorer metadata, and safe self-join handling");
    }

    private static async Task CheckScalarAsync(IDatabaseSession session, string sql, string expected, CancellationToken token)
    {
        var (_, updates) = await ExecuteAsync(session, sql, token);
        Check(updates.OfType<RowsReceived>().Single().Rows.Single()[0] == expected, $"Expected scalar {expected} for {sql}.");
    }

    private static async Task<(QuerySummary Summary, List<QueryUpdate> Updates)> ExecuteAsync(
        IDatabaseSession session, string sql, CancellationToken token, int? defaultSelectLimit = null)
    {
        var updates = new List<QueryUpdate>();
        var summary = await session.ExecuteAsync(sql, update =>
        {
            updates.Add(update);
            return ValueTask.CompletedTask;
        }, token, defaultSelectLimit);
        return (summary, updates);
    }

    private static async Task ExpectAsync<TException>(Func<Task> test) where TException : Exception
    {
        try
        {
            await test();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    internal static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static MySqlConnectionOptions ReadFixtureSettings()
    {
        string host = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_HOST") ?? "localhost";
        string user = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_USER")
            ?? throw new InvalidOperationException("Set SQLWORKBAY_TEST_USER for a disposable MySQL test account.");
        string password = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_PASSWORD") ?? "";
        ushort port = ushort.Parse(Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_PORT") ?? "3306", CultureInfo.InvariantCulture);
        return new MySqlConnectionOptions(host, port, user, password)
        {
            Database = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DATABASE") ?? "",
            CaCertificateFile = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_CA_FILE") ?? ""
        };
    }
}
