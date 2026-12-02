using System.Data.Common;
using SqlWorkbay.Core;
using SqlWorkbay.Drivers;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckDriverSessionsAsync()
    {
        const string PrivateValue = "private-fixture-token";
        Func<DbConnection>[] Factories =
        [
            () => DriverConnections.CreateOdbc($"Driver={{SqlWorkbayMissingDriver}};PWD={PrivateValue};"),
            () => DriverConnections.CreateOleDb($"Provider=SqlWorkbayMissingProvider;Password={PrivateValue};"),
            () => throw new ArgumentException($"Unsupported setting: {PrivateValue}")
        ];
        foreach (var Create in Factories)
        {
            try
            {
                await using var Unexpected = await DriverSession.ConnectAsync(Create, null, CancellationToken.None);
                throw new InvalidOperationException("An invalid driver connection opened.");
            }
            catch (InvalidOperationException Exception)
            {
                Check(Exception.Message.Contains("Check the connection string", StringComparison.Ordinal) &&
                    !Exception.ToString().Contains(PrivateValue, StringComparison.Ordinal),
                    "Driver connection failures must guide recovery without exposing connection-string data.");
            }
        }

        using var Cancelled = new CancellationTokenSource();
        await Cancelled.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => DriverSession.ConnectAsync(
            () => throw new InvalidOperationException("The cancelled connection attempted to open."), null, Cancelled.Token));
        Console.WriteLine("PASS OLE DB and ODBC connection error redaction and cancellation");
    }

    private static async Task CheckDriverQueriesAsync(string Odbc, string OleDb)
    {
        await CheckAsync("ODBC", () => DriverConnections.CreateOdbc(Odbc));
        await CheckAsync("OLE DB", () => DriverConnections.CreateOleDb(OleDb));

        static async Task CheckAsync(string Label, Func<DbConnection> Create)
        {
            using var Timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await using var Session = await DriverSession.ConnectAsync(Create, null, Timeout.Token);
            Check(Session.IsConnected && !string.IsNullOrEmpty(Session.CurrentDatabase), $"{Label} did not report an open database.");
            await Session.ChangeDatabaseAsync(Session.CurrentDatabase!, Timeout.Token);

            var Updates = new List<QueryUpdate>();
            var Summary = await ExecuteAsync("""
                SELECT CAST(NULL AS int) AS missing, CAST(N'' AS nvarchar(10)) AS empty_value,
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

            await ExecuteAsync("CREATE TABLE #SqlWorkbayDriverSmoke (id int);", Timeout.Token);
            var Insert = await ExecuteAsync("INSERT INTO #SqlWorkbayDriverSmoke VALUES (3), (4);", Timeout.Token);
            Check(Insert is { RowsAffected: 2, ResultSetCount: 0 }, $"{Label} must report affected rows for a command without a result set.");

            using var Cancel = CancellationTokenSource.CreateLinkedTokenSource(Timeout.Token);
            Cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
            await ExpectAsync<OperationCanceledException>(() => ExecuteAsync("WAITFOR DELAY '00:00:05'; SELECT 1;", Cancel.Token));
            var AfterCancellation = await ExecuteAsync("SELECT id FROM #SqlWorkbayDriverSmoke;", Timeout.Token);
            Check(AfterCancellation.RowsRead == 2, $"{Label} must retain the session after cancelling a statement.");
            Console.WriteLine($"PASS {Label} result sets, data conversion, row limits, affected rows, and cancellation");

            Task<QuerySummary> ExecuteAsync(string Sql, CancellationToken Token, int? Limit = null) =>
                Session.ExecuteAsync(Sql, Update =>
                {
                    Updates.Add(Update);
                    return ValueTask.CompletedTask;
                }, Token, Limit);
        }
    }
}
