using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using MySqlConnector;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using WorkbayApp = SqlWorkbay.App.App;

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
    private static int Main(string[] Args)
    {
        WorkbayApp.ConfigureTextSelection();
        var ApplicationValue = new Application
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown
        };
        ApplicationValue.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SqlWorkbay;component/WorkbayTheme.xaml")
        });
        ApplicationValue.Startup += async (_, _) =>
        {
            try
            {
                CheckIdentifierQuoting();
                CheckSafeUpdates();
                CheckEditorLanguage();
                CheckEditorFormatting();
                await CheckSchemaExportFormattingAsync();
                CheckSqlServerLanguage();
                CheckPostgreSqlConfirmation();
                await CheckMariaDbProviderAsync();
                await CheckMdbAsync();
                await CheckSqliteAsync();
                CheckCurrentStatements();
                CheckLiveSyntax();
                await CheckDriverSessionsAsync();
                await CheckRdsDataAsync();
                await CheckReadOnlyConnectionsAsync();
                CheckDesignerColumnParts();
                await CheckExplainParsingAsync();
                CheckPlanComparison();
                CheckResultStorage();
                await CheckStructuredStorageAsync();
                await CheckCsvAndHistoryAsync();
                await WindowChecks.RunAsync();

                if (Args is ["--mysql"])
                {
                    var Options = ReadFixtureSettings();
                    await CheckMySqlAsync(Options);
                    await WindowChecks.RunAsync(Options);
                    if (Environment.GetEnvironmentVariable("SQLWORKBAY_MIXED_TEST") == "1")
                    {
                        await WindowChecks.CheckSqlServerWindowAsync(ReadSqlServerSettings(), Options);
                    }
                }
                else if (Args is ["--mariadb"])
                {
                    await CheckMariaDbAsync();
                }
                else if (Args is ["--sqlserver"])
                {
                    await CheckSqlServerAsync(ReadSqlServerSettings());
                }
                else if (Args is ["--drivers"])
                {
                    string Odbc = ReadDriverFixture("SQLWORKBAY_TEST_ODBC");
                    string OleDb = ReadDriverFixture("SQLWORKBAY_TEST_OLEDB");
                    await CheckDriverQueriesAsync(Odbc, OleDb);
                    await WindowChecks.CheckDriverWindowAsync(DatabaseEngine.Odbc, Odbc);
                    await WindowChecks.CheckDriverWindowAsync(DatabaseEngine.OleDb, OleDb);
                }
                else if (Args is ["--postgresql"])
                {
                    await CheckPostgreSqlAsync();
                }
                else if (Args is ["--mongodb"])
                {
                    await CheckMongoDbAsync();
                }
                else if (Args.Length != 0)
                {
                    throw new ArgumentException("Use --mysql, --mariadb, --sqlserver, --drivers, --postgresql, or --mongodb to run live checks.");
                }

                ApplicationValue.Shutdown(0);
            }
            catch (Exception Error)
            {
                Console.Error.WriteLine(Error);
                ApplicationValue.Shutdown(1);
            }
        };

        return ApplicationValue.Run();
    }

    private static string ReadDriverFixture(string Variable) => Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } Value
        ? Value : throw new InvalidOperationException($"Set {Variable} to a SQL Server fixture connection string.");

    private static void CheckIdentifierQuoting()
    {
        var Item = new DatabaseObject("schema name", "amount`total", DatabaseObjectKind.Table);
        Check(MySqlStatements.Preview(Item) == "SELECT * FROM `schema name`.`amount``total` LIMIT 100;",
            "Generated SQL must quote MySQL identifiers and preserve embedded backticks.");
        Console.WriteLine("PASS MySQL identifier quoting");
    }

    private static void CheckSafeUpdates()
    {
        string[] RequiresConfirmation =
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
        string[] FilteredOrReadOnly =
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

        foreach (var Sql in RequiresConfirmation)
        {
            Check(MySqlUpdateGuard.RequiresConfirmation(Sql, "8.4.9"), $"A destructive MySQL statement escaped confirmation: {Sql}");
        }
        foreach (var Sql in FilteredOrReadOnly)
        {
            Check(!MySqlUpdateGuard.RequiresConfirmation(Sql, "8.0.46"), $"An unrelated or filtered statement triggered confirmation: {Sql}");
        }

        Console.WriteLine("PASS SAFE UPDATES SQL analysis");
    }

    private static void CheckEditorLanguage()
    {
        const string Example = """
            SELECT COUNT(t.\u0060a\u0060\u0060b\u0060), 0xFF, 1.2e+3, @name, 'escaped'' value'
            FROM example t /* this spans
            two lines */ WHERE t.id = 1; -- keep me
            """;
        string Sql = Example.Replace(@"\u0060", "\u0060");
        var Tokens = MySqlEditorLanguage.Tokenize(Sql);
        Check(Tokens.Any(T => T.Kind == MySqlTokenKind.Keyword && Sql[T.Start..T.End] == "SELECT") &&
            Tokens.Any(T => T.Kind == MySqlTokenKind.Function && Sql[T.Start..T.End] == "COUNT") &&
            Tokens.Any(T => T.Kind == MySqlTokenKind.QuotedIdentifier && Sql[T.Start..T.End].Contains("\u0060\u0060")) &&
            Tokens.Count(T => T.Kind == MySqlTokenKind.Number) == 3 &&
            Tokens.Count(T => T.Kind == MySqlTokenKind.Comment) == 2 &&
            Tokens.Any(T => T.Kind == MySqlTokenKind.Variable) && Tokens.Any(T => T.Kind == MySqlTokenKind.String),
            "SQL highlighting must classify keywords, functions, quotes, comments, variables, and numeric literals.");

        var Qualified = Context("SELECT e.la| FROM demo.example AS e;");
        Check(Qualified is { Prefix: "la", Length: 2, TablePosition: false } && Qualified.Qualifiers.SequenceEqual(["e"]) &&
            Qualified.Sources.Single() is { Schema: "demo", Table: "example", Alias: "e" },
            "Completion must resolve an alias even when FROM follows the caret.");
        var Table = Context("SELECT * FROM \u0060demo db\u0060.\u0060exa|");
        Check(Table is { Prefix: "exa", TablePosition: true, Length: 4 } && Table.Qualifiers.SequenceEqual(["demo db"]),
            "Completion must handle an unfinished quoted identifier after a database.");
        Check(Context("SELECT * FROM orders o STRAIGHT_JOIN |") is { TablePosition: true } &&
            Context("SELECT u.na| FROM orders o STRAIGHT_JOIN users u ON u.id = o.user_id")?.Sources
                .Any(Source => Source is { Table: "users", Alias: "u" }) == true,
            "MySQL completion must find tables and aliases after its join keyword.");
        var Cte = Context("WITH recent (output_id) AS (SELECT id FROM example) SELECT t.out| FROM recent t;");
        Check(Cte?.Sources.Single() is { Alias: "t", Table: "recent", ProjectedColumns: ["output_id"] },
            "CTE aliases must expose their projected column names.");
        var Derived = Context("SELECT d.la| FROM (SELECT e.label AS last_label FROM example e) d;");
        Check(Derived?.Sources.Single() is { Alias: "d", ProjectedColumns: ["last_label"] },
            "Derived table completion must use projected names.");
        var Nested = Context("SELECT o.id FROM outer_table o WHERE EXISTS (SELECT i.| FROM inner_table i WHERE i.id = o.id)");
        Check(Nested?.Sources.Select(Source => Source.Alias).SequenceEqual(["i", "o"]) == true,
            "Nested queries must expose their own source first and retain correlated outer aliases.");
        Check(Context("SELECT 'text he|re';") is null && Context("SELECT 1; -- disab|led") is null &&
            Context("SELECT 1; SELE|CT") is { Start: 10, Length: 6, Prefix: "SELE" } &&
            Context("USE de|") is { SchemaPosition: true }, "Completion must respect quote, comment, and statement boundaries.");
        Check(MySqlEditorLanguage.MayChangeSchema("SELECT 1; -- review\r\nCREATE TABLE t (id INT);") &&
            !MySqlEditorLanguage.MayChangeSchema("SELECT 'CREATE TABLE t'"), "Schema invalidation must recognize DDL without treating literals as DDL.");
        Console.WriteLine("PASS SQL token spans, qualified names, aliases, CTEs, and nested editor scopes");

        static MySqlCompletionContext? Context(string Text)
        {
            int Caret = Text.IndexOf('|');
            return MySqlEditorLanguage.FindCompletionContext(Text.Remove(Caret, 1), Caret);
        }
    }

    private static void CheckDesignerColumnParts()
    {
        var Design = MySqlTableDesign.ForNewTable("fixture", "NO_BACKSLASH_ESCAPES");
        var Choice = Design.ReadColumnParts(new MySqlColumnDefinition("choice",
            "enum('one, two','x)') NOT NULL DEFAULT 'x)' COMMENT 'quoted NOT NULL'"));
        Check(Choice == new MySqlColumnParts("ENUM", "'one, two','x)'", true, "DEFAULT 'x)' COMMENT 'quoted NOT NULL'"),
            "Column controls must handle commas and parentheses inside ENUM values and remarks.");
        var Label = Design.ReadColumnParts(new MySqlColumnDefinition("label", "varchar(80) DEFAULT NULL COMMENT 'preserved'"));
        string Changed = Design.BuildColumn("label", Label with { Size = "120", IsNotNull = true }).Definition;
        Check(!Label.IsNotNull && Changed == "VARCHAR(120) COMMENT 'preserved' NOT NULL",
            "Changing size and nullability must preserve column attributes and remove an incompatible NULL default.");
        var Generated = Design.ReadColumnParts(new MySqlColumnDefinition("total",
            "decimal(14,4) GENERATED ALWAYS AS (if(a is not null, a + b, 0)) STORED"));
        Check(!Generated.IsNotNull && Generated.Size == "14,4" && Generated.Attributes.Contains("a is not null"),
            "NULL comparisons in generated expressions must stay inside their expression.");
        Console.WriteLine("PASS structured column types, sizes, nullability, and attributes");
    }

    private static async Task CheckExplainParsingAsync()
    {
        string Valid = "-- estimated plan\nSELECT 'semicolon; inside a value' UNION ALL SELECT 'ok'; -- trailing";
        Check(MySqlStatements.Explain(Valid) == $"EXPLAIN FORMAT=JSON\n{Valid}", "Explain must keep a single selected statement intact.");
        foreach (string Invalid in new[]
        {
            "SELECT 1; UPDATE a SET value = 2;",
            "SELECT 1; (SELECT 2)",
            "SELECT 1 /*!80000 ; UPDATE a SET value = 2 */",
            "EXPLAIN ANALYZE SELECT 1",
            "; UPDATE a SET value = 2",
            "SELECT 1 --\u00A0 2; UPDATE a SET value = 2"
        })
        {
            await ExpectAsync<InvalidOperationException>(() => Task.FromResult(MySqlStatements.Explain(Invalid)));
        }

        const string Classic = """
            {"query_block":{"select_id":1,"cost_info":{"query_cost":"2.00"},"ordering_operation":{
              "using_filesort":true,"table":{"table_name":"accounts","access_type":"range","key":"PRIMARY",
              "rows_examined_per_scan":9,"rows_produced_per_join":4}}}}
            """;
        var OldPlan = MySqlExecutionPlan.FromJson(Classic);
        var Access = OldPlan.Root?.Children.Single().Children.Single();
        Check(OldPlan.Root?.Cost == "2.00" && Access is { Name: "Index range scan", Table: "accounts", Index: "PRIMARY", EstimatedRows: "4" },
            "The classic plan must preserve sort inputs, index choice, cost, and row estimates.");

        const string Paths = """
            {"operation":"Filter: active = 1", "estimated_total_cost":2.4, "inputs":[
              {"operation":"Table scan on accounts","table_name":"accounts","estimated_rows":20}]}
            """;
        var Newer = MySqlExecutionPlan.FromJson(Paths);
        Check(Newer.Root is { Name: "Filter: active = 1", Cost: "2.4" } && Newer.Root.Children.Single().EstimatedRows == "20",
            "Access-path plans must retain MySQL's actual operator names and child nodes.");
        var InvalidJson = MySqlExecutionPlan.FromJson("{ invalid");
        Check(InvalidJson.Root is null && InvalidJson.Json == "{ invalid", "Unsupported JSON must remain available as raw text.");
        Console.WriteLine("PASS single-statement EXPLAIN and both JSON plan formats");
    }

    private static void CheckResultStorage()
    {
        using var Store = new ResultPageStore(3);
        var Rows = Enumerable.Range(0, 1101).Select(Index =>
            new ResultRow([Index.ToString(CultureInfo.InvariantCulture), null, Index == 500 ? "😀" : ""],
                Index == 500 ? [false, false, true] : null)).ToArray();
        var Head = Store.Append(Rows[..600]);
        var Tail = Store.Append(Rows[600..]);
        Store.Flush();
        var MiddlePage = Store.ReadPage(1);
        var LastPage = Store.ReadPage(2);
        Check(Head is { FirstPageRows: 500, TotalRows: 600, PageCount: 2 } &&
            Tail is { FirstPageRows: 0, TotalRows: 1101, PageCount: 3 }, "Result paging must account for every appended row.");
        Check(MiddlePage.FirstRow == 500 && MiddlePage.Rows.Count == 500 && MiddlePage.Rows[0][0] == "500" &&
            MiddlePage.Rows[0][1] is null && MiddlePage.Rows[0][2] == "😀" && MiddlePage.Rows[0].IsTruncated(2),
            "A stored page must preserve the offset, nulls, Unicode, and truncation markers.");
        Check(LastPage.FirstRow == 1000 && LastPage.Rows.Count == 101 && LastPage.Rows[^1][0] == "1100" &&
            LastPage.Rows[^1][2] is { Length: 0 }, "The last page must include every remaining row and preserve empty strings.");
        var Budget = new StructuredValueBudget(130);
        using (var Limited = new ResultPageStore(1, PreviewBudget: Budget))
        {
            Check(Limited.Append([new(["a"]), new(["b"]), new(["c"])]) is { TotalRows: 1, RetentionCapped: true } &&
                Limited.Append([new(["d"])]) is { TotalRows: 1, RetentionCapped: true },
                "The local storage limit must keep a contiguous prefix of the result.");
        }
        using var Reused = new ResultPageStore(1, PreviewBudget: Budget);
        Check(Reused.Append([new(["new"])]) is { TotalRows: 1, RetentionCapped: false }, "Closing results must release the preview budget.");
        var ValueBudget = new StructuredValueBudget(80);
        using var QueryStore = new StructuredValueStore(ValueBudget);
        using var OtherStore = new StructuredValueStore(ValueBudget);
        const string RetainedValue = "<x>kept</x>";
        const string BufferedValue = "{\"id\":1}";
        string DiscardedValue = new('x', 28);
        var FirstValue = QueryStore.Store(RetainedValue);
        var DroppedValue = QueryStore.Store(DiscardedValue);
        var Kept = new ResultRow(["<x>…", "{…"], [true, true], [null, BufferedValue], [FirstValue, null]);
        int PreviewBytes = Kept.EstimatedBytes + (Kept.EstimatedBytes / 2);
        using var LimitedWithValues = new ResultPageStore(2, QueryStore, new StructuredValueBudget(PreviewBytes));
        Check(DroppedValue is not null && LimitedWithValues.Append([Kept, new(["<x>…", null], [true, false], StoredValues: [DroppedValue, null])])
            is { TotalRows: 1, RetentionCapped: true } &&
            LimitedWithValues.ReadFullValue(0, 0) == RetainedValue && LimitedWithValues.ReadFullValue(0, 1) == BufferedValue &&
            OtherStore.Store("<x>other</x>") is not null, "Discarded rows must release spooled values without corrupting preceding values.");
        Console.WriteLine("PASS bounded result storage and page retrieval");
    }

    private static async Task CheckStructuredStorageAsync()
    {
        var Budget = new StructuredValueBudget(40);
        using var First = new StructuredValueStore(Budget);
        using var Second = new StructuredValueStore(Budget);
        const string Original = "<a>😀1234567890</a>";
        using var Source = new StringReader(Original[5..]);
        var (Full, Stored) = await StructuredValueWriter.ReadAsync(Source, Original.AsMemory(0, 5), First, CancellationToken.None);
        Check(Full is null && Stored?.Read() == Original && Second.Store("too long for the remaining budget") is null,
            "The streamed store must preserve Unicode and enforce the budget across result sets.");
        using var ExcessSource = new StringReader(new string('x', 64));
        using var Limited = new StructuredValueStore(new StructuredValueBudget(36));
        var Rejected = await StructuredValueWriter.ReadAsync(ExcessSource, "<a>😀".AsMemory(), Limited, CancellationToken.None);
        Check(Rejected is { Full: null, Stored: null } && Limited.Store("after abort")?.Read() == "after abort",
            "An oversized streamed value must release its reserved bytes.");
        First.Dispose();
        Check(Second.Store("after close")?.Read() == "after close", "Closing a result must release its temporary storage budget.");
        Console.WriteLine("PASS streamed full-value storage and shared byte budget");
    }

    private static async Task CheckCsvAndHistoryAsync()
    {
        var DirectoryPath = Directory.CreateTempSubdirectory("sqlworkbay-output-");
        string Csv = Path.Combine(DirectoryPath.FullName, "result.csv");
        string HistoryPath = Path.Combine(DirectoryPath.FullName, "history.json");
        try
        {
            var Result = new ResultView(["value", "notes, quoted"]);
            using var Storage = Result.Pages;
            var First = Enumerable.Repeat(new ResultRow(["α", "a,\"b\"\r\nc"]), 500).ToArray();
            var Write = Storage.Append(First.Append(new ResultRow([null, ""])).ToArray());
            Result.PageCount = Write.PageCount;
            await ResultCsv.ExportAsync(Csv, Result, First, CancellationToken.None);
            string Exported = await File.ReadAllTextAsync(Csv);
            Check(Exported.StartsWith("value,\"notes, quoted\"\r\nα,\"a,\"\"b\"\"\r\nc\"\r\n", StringComparison.Ordinal) &&
                Exported.EndsWith(",\"\"\r\n", StringComparison.Ordinal), "CSV must retain Unicode, escaped fields and all stored pages.");

            using var Cancelled = new CancellationTokenSource();
            await Cancelled.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => ResultCsv.ExportAsync(Csv, Result, First, Cancelled.Token));
            Check(await File.ReadAllTextAsync(Csv) == Exported, "A cancelled export must preserve the previous file.");

            var Formulas = new ResultView(["=1+1", "ordinary"]);
            using (Formulas.Pages)
            {
                await ResultCsv.ExportAsync(Csv, Formulas, [new ResultRow(["  @plain", "\ttext"])], CancellationToken.None, SpreadsheetSafe: true);
                Check(await File.ReadAllTextAsync(Csv) == "'=1+1,ordinary\r\n'  @plain,'\ttext\r\n",
                    "Spreadsheet-safe CSV must force both headers and fields with formula prefixes to text.");
            }

            var History = new QueryHistory(HistoryPath);
            History.Record("localhost:3306", "app", "SELECT 12;\r\nSELECT 34;");
            History.Record("localhost:3307", "app2", "SELECT 56;");
            await History.PendingWrites;
            var Reopened = new QueryHistory(HistoryPath);
            Check(Reopened.Entries.Count == 2 && Reopened.Entries[0].Sql == "SELECT 56;" &&
                Reopened.Entries[1].Sql == "SELECT 12;\r\nSELECT 34;", "Query history must reload exact SQL in newest-first order.");
            Reopened.Clear();
            await Reopened.PendingWrites;
            Check(new QueryHistory(HistoryPath).Entries.Count == 0, "Clearing history must persist.");
            History.Record("localhost:3306", "app", "SELECT 789;");
            await History.PendingWrites;
            Reopened.Record("localhost:3307", "app2", "SELECT 987;");
            await Reopened.PendingWrites;
            Check(new QueryHistory(HistoryPath).Entries.Select(Entry => Entry.Sql).SequenceEqual(["SELECT 987;", "SELECT 789;"]),
                "Another window must preserve new entries without restoring previously cleared history.");
        }
        finally
        {
            File.Delete(Csv);
            File.Delete(HistoryPath);
            DirectoryPath.Delete();
        }
        Console.WriteLine("PASS CSV paging, escaping, cancellation, and persisted query history");
    }

    private static async Task CheckMySqlAsync(MySqlConnectionOptions Options)
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var Token = Deadline.Token;
        if (Options.CaCertificateFile.Length > 0)
        {
            var Untrusted = new MySqlConnectionOptions(Options.Host, Options.Port, Options.User, Options.Password);
            await ExpectAsync<MySqlException>(async () =>
            {
                await using var UnexpectedConnection = await MySqlSession.ConnectAsync(Untrusted, Token);
            });
        }

        await using var Session = await MySqlSession.ConnectAsync(Options, Token);
        string VersionPrefix = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_VERSION_PREFIX") ?? "8.";
        Check(Session.ServerVersion.StartsWith(VersionPrefix, StringComparison.Ordinal), $"Expected MySQL {VersionPrefix}, got {Session.ServerVersion}.");
        Console.WriteLine($"PASS TLS and authentication on MySQL {Session.ServerVersion}");

        var Catalog = new MySqlCatalog(Options);
        var Schemas = await Catalog.ListSchemasAsync(Token);
        Check(Schemas.Contains("information_schema"), "Schema discovery must include information_schema.");
        var Objects = await Catalog.ListObjectsAsync("information_schema", Token);
        Check(Objects.Any(Item => Item is { Name: "COLUMNS", Kind: DatabaseObjectKind.View }), "The explorer must include the COLUMNS view.");
        var Members = await Catalog.ListMemberPathsAsync("information_schema", Token);
        Check(Members.Any(Member => Member is
        { Item: { Name: "COLUMNS", Kind: DatabaseObjectKind.View }, Part: CatalogPart.Columns, Name: "COLUMN_NAME" }),
            "MySQL object search should include the columns of visible views.");
        Check((await Catalog.ListObjectsAsync("not_a_schema' OR 1 = 1", Token)).Count == 0, "Schema filters must match only the requested name.");

        var (BatchSummary, Batch) = await ExecuteAsync(Session, """
            USE information_schema;
            SET @opena = 42;
            SELECT NULL AS repeated, '' AS repeated, CAST('18446744073709551615' AS UNSIGNED) AS uint64,
                   CAST('1234567890123456789012345678901234567890.1234567890' AS DECIMAL(50, 10)) AS wide_decimal,
                   X'00FF' AS bytes, CAST('2026-01-02 03:04:05.012345' AS DATETIME(6)) AS precise_date;
            SELECT @opena AS remembered;
            """, Token);
        Check(BatchSummary is { ResultSetCount: 2, RowsRead: 2, PreviewLimited: false }, "Both result sets must be returned in order.");
        var Names = Batch.OfType<ResultStarted>().First().Columns;
        var Rows = Batch.OfType<RowsReceived>().SelectMany(Batch => Batch.Rows).ToArray();
        Check(Names[0] == Names[1], "Duplicate column names must be preserved.");
        Check(Rows[0][0] is null && Rows[0][1] is { Length: 0 }, "NULL must be distinct from an empty string.");
        Check(Rows[0][2] == "18446744073709551615", "Unsigned BIGINT must retain all digits.");
        Check(Rows[0][3] == "1234567890123456789012345678901234567890.1234567890", "DECIMAL must retain precision beyond .NET decimal.");
        Check(Rows[0][4] == "0x00FF" && Rows[0][5] == "2026-01-02 03:04:05.012345", "Binary and fractional date values must display faithfully.");
        Check(Rows[1][0] == "42", "The batch must share one session.");
        Check(Session.CurrentDatabase == "information_schema", "The status bar must reflect USE.");

        await Catalog.ListSchemasAsync(Token);
        await CheckScalarAsync(Session, "SELECT @opena", "42", Token);
        Console.WriteLine("PASS lazy metadata, session state, and multiple typed results");

        if (Options.Database.Length != 0)
        {
            string Schema = "`" + Options.Database.Replace("`", "``", StringComparison.Ordinal) + "`";
            await ExecuteAsync(Session, $"USE {Schema}; CREATE TEMPORARY TABLE sqlworkbay_test_row (id INT) ENGINE=InnoDB;", Token);
            await ExecuteAsync(Session, "START TRANSACTION;", Token);
            var (Insert, _) = await ExecuteAsync(Session, "INSERT INTO sqlworkbay_test_row VALUES (1), (2);", Token);
            Check(Insert.RowsAffected == 2, "DML must report affected rows.");
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_TRANSACTION_STATUS") == "1")
            {
                Check(await Session.ReadTransactionStateAsync(Token) == TransactionState.Open, "MySQL must report the open transaction.");
                await CheckScalarAsync(Session, "SELECT ROW_COUNT();", "2", Token);
            }
            await ExecuteAsync(Session, "SET SESSION completion_type = 1;", Token);
            await Session.EndTransactionAsync(Commit: false, Token);
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_TRANSACTION_STATUS") == "1")
            {
                Check(await Session.ReadTransactionStateAsync(Token) == TransactionState.None,
                    "MySQL transaction actions must close the transaction even when the session defaults to chaining.");
            }
            await ExecuteAsync(Session, "SET SESSION completion_type = 0;", Token);
            await CheckScalarAsync(Session, "SELECT COUNT(*) FROM sqlworkbay_test_row", "0", Token);
            await CheckLiveExplainAsync(Session, Token);
            await CheckMySqlActualPlanAsync(Session, Token);
            Console.WriteLine("PASS temporary table, affected rows, and rollback across executions");
            await CheckResultEditsAsync(Session, Token);
            await CheckResultUpdateBatchAsync(Session, Token);
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DESIGN") == "1")
            {
                await CheckNewTableDesignAsync(Catalog, Session, Options.Database, Token);
                await CheckTableDesignerAsync(Catalog, Session, Options.Database, Token);
            }
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_ROUTINES") == "1")
            {
                await CheckMySqlRoutinesAsync(Catalog, Options, Token);
                var Preferences = new ConnectionPreferences(Options.Host, Options.Port, Options.User, Options.Database,
                    Options.TlsMode == MySqlTlsMode.VerifyIdentity ? ConnectionTlsMode.VerifyIdentity : ConnectionTlsMode.RequireEncryption,
                    Options.CaCertificateFile, DatabaseEngine.MySql);
                var Connection = DatabaseProviders.Get(DatabaseEngine.MySql).CreateConnection(new(Preferences, Options.Password));
                await CheckMySqlStyleScriptingAsync(Connection, Session, Options.Database, Token);
            }
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_SECURITY") == "1")
            {
                await CheckMySqlSecurityAsync(Catalog, Options, Token);
            }
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DIAGNOSTICS") == "1")
            {
                await CheckMySqlDiagnosticsAsync(Catalog, Options, Token);
            }
        }

        var (Limited, LimitedUpdates) = await ExecuteAsync(Session, LargeSelect, Token, DefaultSelectLimit: 37);
        Check(Limited is { RowsRead: 37, PreviewLimited: false } &&
            LimitedUpdates.OfType<RowsReceived>().Sum(Update => Update.Rows.Count) == 37,
            "MySQL must return the configured number of rows when SELECT has no LIMIT.");
        var (Large, LargeUpdates) = await ExecuteAsync(Session, LargeSelect + " LIMIT 6250", Token, DefaultSelectLimit: 37);
        Check(Large is { RowsRead: 6_250, PreviewLimited: false } &&
            LargeUpdates.OfType<RowsReceived>().Sum(Update => Update.Rows.Count) == 6_250,
            "An explicit LIMIT must override the default and deliver every row past the former preview cap.");
        var (Union, _) = await ExecuteAsync(Session, "SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3", Token, DefaultSelectLimit: 2);
        Check(Union.RowsRead == 2, $"Changing the limit on an open session must apply to the next query, including a UNION. Got {Union.RowsRead} rows.");

        string ManySets = string.Join("; ", Enumerable.Range(0, 18).Select(Value => $"SELECT {Value}"));
        var (Sets, SetUpdates) = await ExecuteAsync(Session, ManySets, Token);
        Check(Sets.ResultSetCount == 18 && SetUpdates.OfType<ResultStarted>().Count() == 18,
            "Every result set must be published past the former 16-set cap.");

        var (Wide, Cells) = await ExecuteAsync(Session, "SELECT REPEAT(_utf8mb4 '😀', 1200), CAST(REPEAT('x', 129) AS BINARY);", Token);
        var Cell = Cells.OfType<RowsReceived>().Single().Rows.Single();
        Check(Wide.PreviewLimited && Cell[0]!.EndsWith('…') && Cell[1]!.EndsWith('…') &&
            Cell.IsTruncated(0) && Cell.IsTruncated(1), "Large text and binary cells must be visibly clipped.");
        Console.WriteLine("PASS server-side default row limit, explicit LIMIT, and complete result-set streaming");

        var PriorOutput = new List<QueryUpdate>();
        await ExpectAsync<MySqlException>(() => Session.ExecuteAsync("SELECT 1; SELECT no_such_column;", Update =>
        {
            PriorOutput.Add(Update);
            return ValueTask.CompletedTask;
        }, Token));
        Check(PriorOutput.OfType<RowsReceived>().Any(), "A following SQL error must preserve earlier results.");
        await CheckScalarAsync(Session, "SELECT 7", "7", Token);

        using var Cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var Timer = Stopwatch.StartNew();
        await ExpectAsync<OperationCanceledException>(() => Session.ExecuteAsync(
            "SELECT 11; SELECT n FROM (SELECT 1 AS n UNION ALL SELECT 2) AS numbers WHERE SLEEP(15) = 0;", Update =>
        {
            if (Update is RowsReceived)
            {
                Cancel.CancelAfter(250);
            }

            return ValueTask.CompletedTask;
        }, Cancel.Token));
        Check(Timer.Elapsed < TimeSpan.FromSeconds(5), $"Cancellation took {Timer.Elapsed.TotalSeconds:F2} seconds.");
        await CheckScalarAsync(Session, "SELECT 42", "42", Token);
        Console.WriteLine("PASS SQL error recovery, cancellation, and session reuse");

        var (_, IdUpdates) = await ExecuteAsync(Session, "SELECT CONNECTION_ID()", Token);
        string? IdText = IdUpdates.OfType<RowsReceived>().Single().Rows.Single()[0];
        Check(ulong.TryParse(IdText, NumberStyles.None, CultureInfo.InvariantCulture, out ulong Id), "Expected a numeric MySQL connection ID.");
        await using var Control = await MySqlSession.ConnectAsync(Options, Token);
        await ExecuteAsync(Control, FormattableString.Invariant($"KILL CONNECTION {Id}"), Token);
        await ExpectAsync<MySqlException>(() => ExecuteAsync(Session, "SELECT 1", Token));
        Check(!Session.IsConnected, "The session must report a lost connection after a transport failure.");
        Console.WriteLine("PASS closed connection detection");
    }

    private static async Task CheckLiveExplainAsync(MySqlSession Session, CancellationToken Token)
    {
        await ExecuteAsync(Session, "INSERT INTO sqlworkbay_test_row VALUES (5)", Token);
        var Select = await Session.ExplainAsync("SELECT id FROM sqlworkbay_test_row WHERE id = 5;", Token);
        Check(Select.Root is not null && Select.Json.Contains("sqlworkbay_test_row"),
            "Explain must see the current tab's temporary table.");
        var Update = await Session.ExplainAsync("UPDATE sqlworkbay_test_row SET id = 20 WHERE id = 5;", Token);
        Check(Update.Root is not null, "Explain must support an estimated UPDATE plan.");
        await CheckScalarAsync(Session, "SELECT id FROM sqlworkbay_test_row", "5", Token);
        if (Session.ServerVersion.StartsWith("8.4.", StringComparison.Ordinal))
        {
            await ExecuteAsync(Session, "SET SESSION explain_json_format_version = 2", Token);
            var Path = await Session.ExplainAsync("SELECT id FROM sqlworkbay_test_row WHERE id = 5;", Token);
            Check(Path.Root is not null && Path.Json.Contains("\"operation\""), "Visual EXPLAIN must also support the MySQL 8.4 access-path format.");
            await ExecuteAsync(Session, "SET SESSION explain_json_format_version = 1", Token);
        }
        Console.WriteLine("PASS live estimated EXPLAIN in the originating MySQL session");
    }

    private static async Task CheckResultEditsAsync(MySqlSession Session, CancellationToken Token)
    {
        await ExecuteAsync(Session, """
            CREATE TEMPORARY TABLE sqlworkbay_edit_sample (
                tenant_id INT, row_id BIGINT UNSIGNED, label VARCHAR(100), next_attempt DATETIME,
                PRIMARY KEY (tenant_id, row_id)
            ) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci;
            INSERT INTO sqlworkbay_edit_sample VALUES (1, 18446744073709551615, 'original', '2026-01-02 03:04:05'),
                (2, 18446744073709551615, 'original', NULL);
            """, Token);
        const string Select = "SELECT e.tenant_id AS tenant, e.row_id AS id, e.label AS value, e.next_attempt FROM sqlworkbay_edit_sample e WHERE tenant_id = 1";
        var (_, Updates) = await ExecuteAsync(Session, Select, Token);
        var Origins = Updates.OfType<ResultStarted>().Single().Origins!;
        var Row = Updates.OfType<RowsReceived>().Single().Rows.Single();
        var Edit = await Session.PrepareResultEditAsync(Origins, Row, 2, Token);
        string TextSql = Edit.BuildSql("It's updated");
        Check(Edit.AllowsNull && Edit.OriginalValue == "original" &&
            TextSql.Contains("SET `label` = 'It''s updated'", StringComparison.Ordinal) &&
            TextSql.Contains("AND `label` <=> 'original'\r\n", StringComparison.Ordinal),
            "The proposal must quote ordinary text and compare the original value with the column's collation.");

        var DateEdit = await Session.PrepareResultEditAsync(Origins, Row, 3, Token);
        const string NextAttempt = "2026-01-02 03:05:06";
        string DateSql = DateEdit.BuildSql(NextAttempt);
        Check(DateSql.Contains($"SET `next_attempt` = '{NextAttempt}'", StringComparison.Ordinal) &&
            DateSql.Contains("`next_attempt` <=> '2026-01-02 03:04:05'", StringComparison.Ordinal),
            "The datetime assignment and stale-value predicate must use plain quoted literals.");
        Check(await Session.ApplyResultEditAsync(DateEdit, NextAttempt, Token) == 1, "The datetime proposal must update one row.");

        await ExecuteAsync(Session, "UPDATE sqlworkbay_edit_sample SET label = 'Original ' WHERE tenant_id = 1", Token);
        const string Changed = "O'Brien \\ 💾";
        Check(await Session.ApplyResultEditAsync(Edit, Changed, Token) == 1,
            "The complete composite key must target one row, and the original value must match under the column's collation.");
        var (_, Current) = await ExecuteAsync(Session, Select, Token);
        var UpdatedRow = Current.OfType<RowsReceived>().Single().Rows.Single();
        Check(UpdatedRow[2] == Changed, "The update must preserve apostrophes, backslashes, and Unicode.");
        Check(await Session.ApplyResultEditAsync(Edit, "stale", Token) == 0, "A stale editor must preserve the newer value.");
        await CheckScalarAsync(Session, "SELECT label FROM sqlworkbay_edit_sample WHERE tenant_id = 2 AND row_id = 18446744073709551615",
            "original", Token);
        var NullEdit = await Session.PrepareResultEditAsync(Origins, UpdatedRow, 2, Token);
        Check(await Session.ApplyResultEditAsync(NullEdit, null, Token) == 1, "Nullable cells must support explicit NULL.");

        await ExecuteAsync(Session, "SET SESSION character_set_connection = latin1", Token);
        try
        {
            const string Unicode = "שלום 💾";
            await ExpectAsync<InvalidOperationException>(() => Session.ApplyResultEditAsync(NullEdit, Unicode, Token));
            var (_, LegacyUpdates) = await ExecuteAsync(Session, Select, Token);
            var LegacyEdit = await Session.PrepareResultEditAsync(Origins, LegacyUpdates.OfType<RowsReceived>().Single().Rows.Single(), 2, Token);
            Check(LegacyEdit.BuildSql(Unicode).Contains($"SET `label` = _utf8mb4'{Unicode}'", StringComparison.Ordinal),
                "A non-UTF-8 connection character set must retain the introducer.");
            Check(await Session.ApplyResultEditAsync(LegacyEdit, Unicode, Token) == 1, "The introduced literal must update one row.");
            await CheckScalarAsync(Session, "SELECT label FROM sqlworkbay_edit_sample WHERE tenant_id = 1", Unicode, Token);
        }
        finally
        {
            await ExecuteAsync(Session, "SET SESSION character_set_connection = utf8mb4", Token);
        }

        var (_, Compound) = await ExecuteAsync(Session, Select + " UNION ALL SELECT 1, 2, 'computed', NULL", Token);
        Check(Compound.OfType<ResultStarted>().Single().Origins is null, "Combined SELECT results must be ineligible for edits.");
        Console.WriteLine("PASS primary-key result updates, datetime and Unicode literals, stale-value checks, and compound-query exclusion");
    }

    private static async Task CheckResultUpdateBatchAsync(MySqlSession Session, CancellationToken Token)
    {
        await ExecuteAsync(Session, """
            CREATE TEMPORARY TABLE sqlworkbay_batch_check (id INT PRIMARY KEY, label VARCHAR(100), score INT);
            INSERT INTO sqlworkbay_batch_check VALUES (1, 'one', 0), (2, 'two', 0), (3, 'three', 0);
            """, Token);
        var (_, Updates) = await ExecuteAsync(Session, "SELECT id, label, score FROM sqlworkbay_batch_check ORDER BY id", Token);
        var Origins = Updates.OfType<ResultStarted>().Single().Origins!;
        var Rows = Updates.OfType<RowsReceived>().SelectMany(Batch => Batch.Rows).ToArray();
        var FirstLabel = await Session.PrepareResultEditAsync(Origins, Rows[0], 1, Token);
        var FirstScore = await Session.PrepareResultEditAsync(Origins, Rows[0], 2, Token);
        var SecondLabel = await Session.PrepareResultEditAsync(Origins, Rows[1], 1, Token);
        var ThirdLabel = await Session.PrepareResultEditAsync(Origins, Rows[2], 1, Token);
        await ExpectAsync<InvalidOperationException>(() => Task.FromResult(
            MySqlResultEdit.BuildUpdates([new(FirstLabel, "different"), new(FirstLabel, "conflict")])));
        var Batch = MySqlResultEdit.BuildUpdates([new(FirstLabel, "first"), new(FirstScore, "7"),
            new(SecondLabel, "second"), new(ThirdLabel, "third")]);
        Check(Batch.Count == 3 && Batch[0].Changes.Count == 2, "Changes to one row must share one guarded statement.");
        await ExecuteAsync(Session, "UPDATE sqlworkbay_batch_check SET label = 'external' WHERE id = 2; START TRANSACTION;", Token);
        var Applied = new List<MySqlResultUpdate>();
        var ReadBack = new List<ResultRow>();
        await ExpectAsync<InvalidOperationException>(() => Session.ApplyResultUpdatesAsync(Batch, Applied.Add, Token,
            (_, Row) => ReadBack.Add(Row)));
        Check(Applied.Count == 1 && ReferenceEquals(Applied[0], Batch[0]), "A stale row must stop the batch and report completed rows.");
        Check(ReadBack.Count == 1 && ReadBack[0][0] == "first" && ReadBack[0][1] == "7",
            "Partial batches must report the stored values of rows already applied.");
        await CheckScalarAsync(Session, "SELECT CONCAT(label, ':', score) FROM sqlworkbay_batch_check WHERE id = 1", "first:7", Token);
        await CheckScalarAsync(Session, "SELECT label FROM sqlworkbay_batch_check WHERE id = 2", "external", Token);
        await CheckScalarAsync(Session, "SELECT label FROM sqlworkbay_batch_check WHERE id = 3", "three", Token);
        await ExecuteAsync(Session, "ROLLBACK;", Token);
        await CheckScalarAsync(Session, "SELECT CONCAT(label, ':', score) FROM sqlworkbay_batch_check WHERE id = 1", "one:0", Token);
        Console.WriteLine("PASS grouped result updates, stale-row stopping, and the original transaction");
    }

    private static async Task CheckNewTableDesignAsync(MySqlCatalog Catalog, MySqlSession Session, string Database, CancellationToken Token)
    {
        string Name = "sqlworkbay_create_" + Guid.NewGuid().ToString("N");
        var Design = await Catalog.ReadNewTableDesignAsync(Database, Token);
        var Columns = new[]
        {
            new MySqlColumnDefinition("tenant", "INT NOT NULL"),
            new MySqlColumnDefinition("id", "INT NOT NULL"),
            new MySqlColumnDefinition("label", "VARCHAR(80) DEFAULT 'quoted, text'")
        };
        string Sql = Design.BuildCreate(Name, Columns,
            [new MySqlIndexDefinition("ix_label", "UNIQUE", "(`label`)")], ["tenant", "id"]);
        await ExecuteAsync(Session, Sql, Token);
        try
        {
            var Created = await Catalog.ReadTableDesignAsync(new DatabaseObject(Database, Name, DatabaseObjectKind.Table), Token);
            Check(Created.Columns.Count == 3 && Created.PrimaryKey == "PRIMARY KEY (`tenant`,`id`)" &&
                Created.Indexes.Single() is { Name: "ix_label", Kind: "UNIQUE" },
                "The CREATE TABLE designer must create the columns, composite key, and secondary index.");
        }
        finally
        {
            await ExecuteAsync(Session, $"DROP TABLE {MySqlStatements.QualifiedName(Database, Name)}", Token);
        }
        Console.WriteLine("PASS new-table designer SQL on MySQL");
    }

    private static async Task CheckTableDesignerAsync(MySqlCatalog Catalog, MySqlSession Session, string Database, CancellationToken Token)
    {
        string Name = "sqlworkbay_design_" + Guid.NewGuid().ToString("N");
        string Qualified = MySqlStatements.QualifiedName(Database, Name);
        await ExecuteAsync(Session, $"""
            CREATE TABLE {Qualified} (id INT NOT NULL PRIMARY KEY, label VARCHAR(100) NOT NULL
                DEFAULT 'a,b' COMMENT 'keep (me)', INDEX ix_label (label), CONSTRAINT ck_id CHECK (id >= 0));
            INSERT INTO {Qualified} (id, label) VALUES (1, 'source one'), (2, 'source two');
            """, Token);
        try
        {
            var Table = new DatabaseObject(Database, Name, DatabaseObjectKind.Table);
            var (_, Settings) = await ExecuteAsync(Session, "SELECT @@lower_case_table_names", Token);
            bool IgnoresIdentifierCase = Settings.OfType<RowsReceived>().Single().Rows.Single()[0] != "0";
            var ExactColumns = await Catalog.ListCompletionColumnsAsync(Database, Name, Token);
            var MixedCaseColumns = await Catalog.ListCompletionColumnsAsync(Database.ToUpperInvariant(), Name.ToUpperInvariant(), Token);
            Check(ExactColumns.Select(Column => Column.Name).SequenceEqual(["id", "label"]) &&
                (IgnoresIdentifierCase ? MixedCaseColumns.SequenceEqual(ExactColumns) : MixedCaseColumns.Count == 0),
                "Completion must resolve database and table names using the server's identifier casing rules.");
            var Design = await Catalog.ReadTableDesignAsync(Table, Token);
            Check(Design.Columns.Count == 2 && Design.Indexes.Single().Name == "ix_label" && Design.PrimaryKey is not null,
                "The designer must read complete columns, secondary indexes, and the primary key.");
            var Label = Design.Columns.Single(Column => Column.Name == "label");
            var LabelParts = Design.ReadColumnParts(Label);
            var Index = Design.Indexes.Single();
            string Alter = Design.BuildAlter([
                (Design.Columns[0], Design.Columns[0]),
                (Label, Design.BuildColumn(Label.Name, LabelParts with { Size = "120" })),
                (null, new MySqlColumnDefinition("score", "INT NOT NULL DEFAULT 0"))
            ], [(Index, Index with { Kind = "UNIQUE" })]);
            await ExecuteAsync(Session, Alter, Token);
            var Changed = await Catalog.ReadTableDesignAsync(Table, Token);
            var ChangedLabel = Changed.Columns.Single(Column => Column.Name == "label").Definition;
            Check(ChangedLabel.Contains("varchar(120)", StringComparison.OrdinalIgnoreCase) &&
                ChangedLabel.Contains("DEFAULT 'a,b'", StringComparison.OrdinalIgnoreCase) && ChangedLabel.Contains("keep (me)") &&
                Changed.Columns.Any(Column => Column.Name == "score") && Changed.Indexes.Single().Kind == "UNIQUE",
                "ALTER TABLE must preserve existing column attributes and apply column and index changes.");
            Check((await Catalog.ListTablePartsAsync(Table, TablePartKind.Columns, Token)).Count == 3 &&
                (await Catalog.ListTablePartsAsync(Table, TablePartKind.Keys, Token)).Count >= 1 &&
                (await Catalog.ListTablePartsAsync(Table, TablePartKind.Constraints, Token)).Any(Item => Item.StartsWith("ck_id")) &&
                (await Catalog.ListTablePartsAsync(Table, TablePartKind.Triggers, Token)).Count == 0 &&
                (await Catalog.ListTablePartsAsync(Table, TablePartKind.Indexes, Token)).Count == 2,
                "All five Object Explorer metadata queries must return the table's objects.");
            var (_, Ambiguous) = await ExecuteAsync(Session, $"""
                SELECT a.id, b.label FROM {Qualified} a JOIN {Qualified} b ON a.id <> b.id
                WHERE a.id = 1 AND b.id = 2
                """, Token);
            await ExpectAsync<InvalidOperationException>(() => Session.PrepareResultEditAsync(
                Ambiguous.OfType<ResultStarted>().Single().Origins!, Ambiguous.OfType<RowsReceived>().Single().Rows.Single(), 1, Token));
        }
        finally
        {
            await ExecuteAsync(Session, $"DROP TABLE {Qualified}", Token);
        }
        Console.WriteLine("PASS table design DDL, Object Explorer metadata, and safe self-join handling");
    }

    private static async Task CheckScalarAsync(IDatabaseSession Session, string Sql, string Expected, CancellationToken Token)
    {
        var (_, Updates) = await ExecuteAsync(Session, Sql, Token);
        Check(Updates.OfType<RowsReceived>().Single().Rows.Single()[0] == Expected, $"Expected scalar {Expected} for {Sql}.");
    }

    private static async Task<(QuerySummary Summary, List<QueryUpdate> Updates)> ExecuteAsync(
        IDatabaseSession Session, string Sql, CancellationToken Token, int? DefaultSelectLimit = null)
    {
        var Updates = new List<QueryUpdate>();
        var Summary = await Session.ExecuteAsync(Sql, Update =>
        {
            Updates.Add(Update);
            return ValueTask.CompletedTask;
        }, Token, DefaultSelectLimit);
        return (Summary, Updates);
    }

    private static async Task ExpectAsync<TException>(Func<Task> Test) where TException : Exception
    {
        try
        {
            await Test();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    internal static void Check(bool Condition, string Message)
    {
        if (!Condition)
        {
            throw new InvalidOperationException(Message);
        }
    }

    private static MySqlConnectionOptions ReadFixtureSettings()
    {
        string Host = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_HOST") ?? "localhost";
        string User = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_USER")
            ?? throw new InvalidOperationException("Set SQLWORKBAY_TEST_USER for a disposable MySQL test account.");
        string Password = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_PASSWORD") ?? "";
        ushort Port = ushort.Parse(Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_PORT") ?? "3306", CultureInfo.InvariantCulture);
        return new MySqlConnectionOptions(Host, Port, User, Password)
        {
            Database = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DATABASE") ?? "",
            CaCertificateFile = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_CA_FILE") ?? ""
        };
    }
}
