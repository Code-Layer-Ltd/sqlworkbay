using SqlWorkbay.Core;
using SqlWorkbay.Drivers;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckDriverSessionsAsync()
    {
        await CheckDriverDialectsAsync();

        const string PrivateValue = "private-fixture-token";
        (DatabaseEngine Engine, string ConnectionString)[] InvalidConnections =
        [
            (DatabaseEngine.Odbc, $"Driver={{SqlWorkbayMissingDriver}};PWD={PrivateValue};"),
            (DatabaseEngine.OleDb, $"Provider=SqlWorkbayMissingProvider;Password={PrivateValue};"),
            (DatabaseEngine.Odbc, PrivateValue)
        ];
        foreach (var (Engine, ConnectionString) in InvalidConnections)
        {
            try
            {
                await using var Unexpected = await CreateDriverConnection(Engine, ConnectionString).ConnectAsync(null, CancellationToken.None);
                throw new InvalidOperationException("An invalid driver connection opened.");
            }
            catch (DriverConnectionException Exception)
            {
                Check(Exception.Message.Contains("Check the connection string", StringComparison.Ordinal) &&
                    !Exception.ToString().Contains(PrivateValue, StringComparison.Ordinal),
                    "Driver connection failures must guide recovery without exposing connection-string data.");
            }
        }

        using var Cancelled = new CancellationTokenSource();
        await Cancelled.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => CreateDriverConnection(DatabaseEngine.Odbc, PrivateValue)
            .ConnectAsync(null, Cancelled.Token));
        Console.WriteLine("PASS OLE DB and ODBC connection error redaction and cancellation");
    }

    private static DatabaseConnection CreateDriverConnection(DatabaseEngine Engine, string ConnectionString) =>
        DatabaseProviders.Get(Engine).CreateConnection(new(new("", 0, "", "", default, "", Engine), ConnectionString));

    private static async Task CheckDriverDialectsAsync()
    {
        var Odbc = DatabaseProviders.Get(DatabaseEngine.Odbc);
        var OleDb = DatabaseProviders.Get(DatabaseEngine.OleDb);
        const string Escape = "SELECT {fn UCASE(name)}, fn FROM t";
        Check(Odbc.Dialect.Tokenize(Escape, default).Where(Token => Escape.AsSpan(Token.Start, Token.Length).SequenceEqual("fn"))
                .Select(Token => Token.Kind).SequenceEqual([SqlTokenKind.Keyword, SqlTokenKind.Identifier]) &&
            OleDb.Dialect.Tokenize(Escape, default).Where(Token => Escape.AsSpan(Token.Start, Token.Length).SequenceEqual("fn"))
                .All(Token => Token.Kind == SqlTokenKind.Identifier),
            "Only the ODBC dialect should highlight ODBC escape markers.");

        string[] ToConfirm =
        [
            "UPDATE t SET v = 1\nSELECT * FROM t WHERE id = 2;",
            "WITH q AS (SELECT id FROM t WHERE id = 2) DELETE FROM t;",
            "UPDATE t SET v = (SELECT v FROM t WHERE id = 2);",
            "UPDATE t SET t.where = 1;",
            "DROP TABLE t;",
            "EXEC sys.[sp_executesql] N'DELETE FROM t';",
            "EXEC (N'DELETE FROM t');",
            "{call CalculateTotals}"
        ];
        string[] ToAllow =
        [
            "UPDATE t SET v = 'DELETE' WHERE id = ?;",
            "DELETE FROM t WHERE id = 2;",
            "SELECT 'DROP', [truncate] FROM t; -- DELETE",
            "EXEC @result = dbo.ReadTotals;"
        ];
        foreach (var Provider in new[] { Odbc, OleDb })
        {
            var Connection = CreateDriverConnection(Provider.Engine, "");
            foreach (string Sql in ToConfirm)
            {
                Check(await Connection.RequiresConfirmationAsync(Sql, "", 1), $"{Provider.Name} must confirm {Sql}");
            }
            foreach (string Sql in ToAllow)
            {
                Check(!await Connection.RequiresConfirmationAsync(Sql, "", 1), $"{Provider.Name} must allow {Sql}");
            }
            Check(Provider.Dialect.MayChangeSchema("ALTER TABLE t ADD v int;") &&
                Provider.Dialect.MayChangeSchema("EXEC sys.sp_rename N't', N'new_name';") &&
                !Provider.Dialect.MayChangeSchema("SELECT 'ALTER TABLE t', [DROP] FROM t;"),
                $"{Provider.Name} must detect schema commands in SQL code.");
        }
        Console.WriteLine("PASS ODBC and OLE DB dialect tokens, schema changes, and SAFE UPDATES");
    }

    private static async Task CheckDriverQueriesAsync(string Odbc, string OleDb)
    {
        await CheckAsync(DatabaseEngine.Odbc, Odbc);
        await CheckAsync(DatabaseEngine.OleDb, OleDb);

        static async Task CheckAsync(DatabaseEngine Engine, string ConnectionString)
        {
            string Label = DatabaseProviders.NameFor(Engine);
            var Connection = CreateDriverConnection(Engine, ConnectionString);
            using var Timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await using var Session = await Connection.ConnectAsync(null, Timeout.Token);
            Check(Session.IsConnected && !string.IsNullOrEmpty(Session.CurrentDatabase), $"{Label} did not report an open database.");
            await Session.ChangeDatabaseAsync(Session.CurrentDatabase!, Timeout.Token);

            var Columns = await Connection.ListColumnsAsync(Session.CurrentDatabase!, "sys", "objects", Timeout.Token);
            Check(Columns.Any(Column => Column.Name == "object_id" && Column.Definition != "Column"),
                $"{Label} must expose the type of catalog columns.");

            const string Alias = "missing]\" value";
            string? QuotedAlias = Connection.QuoteIdentifier(Alias);
            var Updates = new List<QueryUpdate>();
            var Summary = await ExecuteAsync($"""
                SELECT CAST(NULL AS int) AS {QuotedAlias}, CAST(N'' AS nvarchar(10)) AS empty_value,
                       CAST(0x01A2 AS varbinary(8)) AS binary_value, CAST(9007199254740993.25 AS decimal(18,2)) AS precise_value,
                       REPLICATE(CAST(N'界' AS nvarchar(max)), 3000) AS long_value;
                SELECT value FROM (VALUES (1), (2), (3)) AS data(value) ORDER BY value;
                """, Timeout.Token, 2);
            var Rows = Updates.OfType<RowsReceived>().SelectMany(Batch => Batch.Rows).ToArray();
            var Ends = Updates.OfType<ResultFinished>().ToArray();
            Check(Summary is { RowsRead: 4, RowsRetained: 3, ResultSetCount: 2, PreviewLimited: true } &&
                Ends is [{ RowsRead: 1, RowsRetained: null }, { RowsRead: 3, RowsRetained: 2 }] &&
                Rows.Length == 3 && Rows[0][0] is null && Rows[0][1] is { Length: 0 } && Rows[0][2] == "0x01A2" &&
                Rows[0][3] == "9007199254740993.25" && Rows[0].IsTruncated(4) && Rows[1][0] == "1" && Rows[2][0] == "2",
                $"{Label} must preserve result sets and typed cells while limiting retained rows.");
            Check(Updates.OfType<ResultStarted>().First().Columns[0] == Alias,
                $"{Label} must preserve quoted identifiers containing delimiters.");

            await ExecuteAsync("CREATE TABLE #SqlWorkbayDriverSmoke (id int);", Timeout.Token);
            var Insert = await ExecuteAsync("INSERT INTO #SqlWorkbayDriverSmoke VALUES (3), (4);", Timeout.Token);
            Check(Insert is { RowsAffected: 2, ResultSetCount: 0 }, $"{Label} must report affected rows for a command without a result set.");

            using var Cancel = CancellationTokenSource.CreateLinkedTokenSource(Timeout.Token);
            Cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
            await ExpectAsync<OperationCanceledException>(() => ExecuteAsync("WAITFOR DELAY '00:00:05'; SELECT 1;", Cancel.Token));
            var AfterCancellation = await ExecuteAsync("SELECT id FROM #SqlWorkbayDriverSmoke;", Timeout.Token);
            Check(AfterCancellation.RowsRead == 2, $"{Label} must retain the session after cancelling a statement.");
            Console.WriteLine($"PASS {Label} metadata, identifier quoting, result sets, data conversion, row limits, affected rows, and cancellation");

            Task<QuerySummary> ExecuteAsync(string Sql, CancellationToken Token, int? Limit = null) =>
                Session.ExecuteAsync(Sql, Update =>
                {
                    Updates.Add(Update);
                    return ValueTask.CompletedTask;
                }, Token, Limit);
        }
    }
}
