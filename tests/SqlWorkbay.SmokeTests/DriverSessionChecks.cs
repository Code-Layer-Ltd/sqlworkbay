using System.Data.Common;
using SqlWorkbay.Core;
using SqlWorkbay.Drivers;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckDriverSessionsAsync()
    {
        const string privateValue = "private-fixture-token";
        Func<DbConnection>[] factories =
        [
            () => DriverConnections.CreateOdbc($"Driver={{SqlWorkbayMissingDriver}};PWD={privateValue};"),
            () => DriverConnections.CreateOleDb($"Provider=SqlWorkbayMissingProvider;Password={privateValue};"),
            () => throw new ArgumentException($"Unsupported setting: {privateValue}")
        ];
        foreach (var create in factories)
        {
            try
            {
                await using var unexpected = await DriverSession.ConnectAsync(create, null, CancellationToken.None);
                throw new InvalidOperationException("An invalid driver connection opened.");
            }
            catch (InvalidOperationException exception)
            {
                Check(exception.Message.Contains("Check the connection string", StringComparison.Ordinal) &&
                    !exception.ToString().Contains(privateValue, StringComparison.Ordinal),
                    "Driver connection failures must guide recovery without exposing connection-string data.");
            }
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => DriverSession.ConnectAsync(
            () => throw new InvalidOperationException("The cancelled connection attempted to open."), null, cancelled.Token));
        Console.WriteLine("PASS OLE DB and ODBC connection error redaction and cancellation");
    }

    private static async Task CheckDriverQueriesAsync(string odbc, string oleDb)
    {
        await CheckAsync("ODBC", () => DriverConnections.CreateOdbc(odbc));
        await CheckAsync("OLE DB", () => DriverConnections.CreateOleDb(oleDb));

        static async Task CheckAsync(string label, Func<DbConnection> create)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await using var session = await DriverSession.ConnectAsync(create, null, timeout.Token);
            Check(session.IsConnected && !string.IsNullOrEmpty(session.CurrentDatabase), $"{label} did not report an open database.");
            await session.ChangeDatabaseAsync(session.CurrentDatabase!, timeout.Token);

            var updates = new List<QueryUpdate>();
            var summary = await ExecuteAsync("""
                SELECT CAST(NULL AS int) AS missing, CAST(N'' AS nvarchar(10)) AS empty_value,
                       CAST(0x01A2 AS varbinary(8)) AS binary_value, CAST(9007199254740993.25 AS decimal(18,2)) AS precise_value,
                       REPLICATE(CAST(N'界' AS nvarchar(max)), 3000) AS long_value;
                SELECT value FROM (VALUES (1), (2), (3)) AS data(value) ORDER BY value;
                """, timeout.Token, 2);
            var rows = updates.OfType<RowsReceived>().SelectMany(batch => batch.Rows).ToArray();
            var ends = updates.OfType<ResultFinished>().ToArray();
            Check(summary is { RowsRead: 4, RowsRetained: 3, ResultSetCount: 2, PreviewLimited: true } &&
                ends is [{ RowsRead: 1, RowsRetained: null }, { RowsRead: 3, RowsRetained: 2 }] &&
                rows.Length == 3 && rows[0][0] is null && rows[0][1] == "" && rows[0][2] == "0x01A2" &&
                rows[0][3] == "9007199254740993.25" && rows[0].IsTruncated(4) && rows[1][0] == "1" && rows[2][0] == "2",
                $"{label} must preserve result sets and typed cells while limiting retained rows.");

            await ExecuteAsync("CREATE TABLE #SqlWorkbayDriverSmoke (id int);", timeout.Token);
            var insert = await ExecuteAsync("INSERT INTO #SqlWorkbayDriverSmoke VALUES (3), (4);", timeout.Token);
            Check(insert is { RowsAffected: 2, ResultSetCount: 0 }, $"{label} must report affected rows for a command without a result set.");

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
            await ExpectAsync<OperationCanceledException>(() => ExecuteAsync("WAITFOR DELAY '00:00:05'; SELECT 1;", cancel.Token));
            var afterCancellation = await ExecuteAsync("SELECT id FROM #SqlWorkbayDriverSmoke;", timeout.Token);
            Check(afterCancellation.RowsRead == 2, $"{label} must retain the session after cancelling a statement.");
            Console.WriteLine($"PASS {label} result sets, data conversion, row limits, affected rows, and cancellation");

            Task<QuerySummary> ExecuteAsync(string sql, CancellationToken token, int? limit = null) =>
                session.ExecuteAsync(sql, update =>
                {
                    updates.Add(update);
                    return ValueTask.CompletedTask;
                }, token, limit);
        }
    }
}
