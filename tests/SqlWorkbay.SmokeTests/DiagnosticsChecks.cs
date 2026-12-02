using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckMySqlDiagnosticsAsync(MySqlCatalog catalog, MySqlConnectionOptions options, CancellationToken token)
    {
        var health = await catalog.ReadServerHealthAsync(token);
        Check(health.UptimeSeconds is >= 0 && health.ActivityCount is > 0 &&
            health.Metrics.Any(metric => metric.Name == "Connected threads"), "MySQL diagnostics must expose global status and an activity counter.");
        var waits = await catalog.ReadServerWaitsAsync(token);
        Check(waits.Rows.Count > 0 && waits.Rows.All(wait => wait.TotalMs >= 0 && wait.Name != "idle"),
            $"MySQL diagnostics must expose non-idle Performance Schema wait summaries. {waits.Note}");
        string tableName = "sw_diag_" + Guid.NewGuid().ToString("N")[..8];
        string table = MySqlStatements.QualifiedName(options.Database, tableName);
        await using var control = await MySqlSession.ConnectAsync(options, token);
        try
        {
            await ExecuteAsync(control, $"CREATE TABLE {table} (id INT PRIMARY KEY, n INT) ENGINE=InnoDB; INSERT INTO {table} VALUES (1, 0), (2, 0);", token);
            await CheckScalarAsync(control, $"SELECT COUNT(*) FROM {table};", "2", token);
            var workload = await catalog.ReadWorkloadAsync(options.Database, token);
            Check(workload.Rows.Any(row => row.Statement.Contains(tableName, StringComparison.OrdinalIgnoreCase) &&
                row.Executions > 0 && row.FirstSeen is not null && row.LastSeen is not null),
                $"MySQL diagnostics must expose retained digest timings and observation dates. {workload.Note}");

            await using var left = await MySqlSession.ConnectAsync(options, token);
            await using var right = await MySqlSession.ConnectAsync(options, token);
            await ExerciseBlockingAsync(left, right, table, DatabaseEngine.MySql, catalog.ReadBlockingAsync,
                exception => exception is MySqlException { Number: 1213 }, token);
            var deadlocks = await catalog.ReadDeadlocksAsync(token);
            Check(deadlocks.Rows.Any(row => row.Detail.Contains(tableName, StringComparison.OrdinalIgnoreCase) &&
                row.Detail.Contains("LATEST DETECTED DEADLOCK", StringComparison.Ordinal) &&
                !row.Detail.Contains("\nTRANSACTIONS\n", StringComparison.Ordinal)),
                $"MySQL must show the latest InnoDB deadlock without the rest of the status report. {deadlocks.Note}");
            Console.WriteLine("PASS MySQL health, wait counters, digest history, live blockers, and the InnoDB deadlock report");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ExecuteAsync(control, $"DROP TABLE IF EXISTS {table};", cleanup.Token);
        }
    }

    private static async Task CheckSqlServerDiagnosticsAsync(SqlServerCatalog catalog, SqlServerConnectionOptions options,
        SqlServerSession control, string database, string existingTable, CancellationToken token)
    {
        var health = await catalog.ReadServerHealthAsync(token);
        Check(health.UptimeSeconds is >= 0 && health.ActivityCount is > 0 &&
            health.Metrics.Any(metric => metric.Name == "SQL Server process memory"),
            $"SQL Server diagnostics must expose server activity and health metrics. {health.Note}");
        var waits = await catalog.ReadServerWaitsAsync(token);
        Check(waits.Rows.Count > 0 && waits.Rows.All(wait => wait.TotalMs >= wait.SignalMs),
            $"SQL Server diagnostics must expose wait and signal time. {waits.Note}");
        var workload = await catalog.ReadWorkloadAsync(database, 6, WorkloadRanking.TotalTime, token);
        var query = workload.Rows.FirstOrDefault(row => row.Statement.Contains(existingTable, StringComparison.Ordinal));
        Check(query is { Executions: > 0, CpuMs: not null, LogicalReads: not null },
            $"Query Store diagnostics must return the fixture workload with CPU and reads. {workload.Note}");
        var detail = await catalog.ReadWorkloadDetailAsync(database, long.Parse(query!.Key, CultureInfo.InvariantCulture), 6, token);
        Check(detail.Intervals.Count > 0 && detail.Intervals.Sum(interval => (decimal)interval.Executions) >= query.Executions,
            $"Query Store diagnostics must expose the selected query's runtime intervals. {detail.Note}");
        var regressions = await catalog.ReadWorkloadAsync(database, 1, WorkloadRanking.Regressions, token);
        Check(regressions.Note?.Contains("preceding window", StringComparison.Ordinal) == true &&
            regressions.Rows.All(row => row.ChangePercent > 0), "Regressions must compare preceding intervals and return only slowdowns.");
        await CheckRetainedDeadlockFileAsync(catalog, options, token);

        string tableName = "sw_diag_" + Guid.NewGuid().ToString("N")[..8];
        string table = $"[sales].{SqlServerLanguage.QuoteIdentifier(tableName)}";
        await ExecuteAsync(control, $"CREATE TABLE {table} (id INT PRIMARY KEY, n INT); INSERT INTO {table} VALUES (1, 0), (2, 0);", token);
        string captureName = "SqlWorkbay_Deadlocks_" + Guid.NewGuid().ToString("N")[..8];
        string capture = SqlServerLanguage.QuoteIdentifier(captureName);
        await ExecuteAsync(control, $"""
            CREATE EVENT SESSION {capture} ON SERVER
            ADD EVENT sqlserver.xml_deadlock_report
            ADD TARGET package0.ring_buffer (SET MAX_MEMORY = (1024), MAX_EVENTS_LIMIT = (20))
            WITH (MAX_DISPATCH_LATENCY = 1 SECONDS);
            """, token);
        try
        {
            await ExecuteAsync(control, $"ALTER EVENT SESSION {capture} ON SERVER STATE = START;", token);
            await CheckSqlServerDeadlockAsync(catalog, options, database, table, tableName, captureName, token);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ExecuteAsync(control, $"DROP EVENT SESSION {capture} ON SERVER;", cleanup.Token);
        }
    }

    private static async Task CheckRetainedDeadlockFileAsync(SqlServerCatalog catalog, SqlServerConnectionOptions options, CancellationToken token)
    {
        await using var connection = await SqlServerSession.ConnectAsync(options, "master", token);
        var (_, updates) = await ExecuteAsync(connection, """
            SET QUOTED_IDENTIFIER ON;
            DECLARE @target xml = (
                SELECT TRY_CAST(t.target_data AS xml)
                FROM sys.dm_xe_sessions AS s JOIN sys.dm_xe_session_targets AS t ON s.address = t.event_session_address
                WHERE s.name = N'system_health' AND t.target_name = N'event_file'
            );
            DECLARE @active nvarchar(4000) = @target.value('(//File/@name)[1]', 'nvarchar(4000)');
            IF @active IS NOT NULL AND @active NOT LIKE N'http%' AND LEFT(@active, 2) NOT IN (N'\\', N'//')
            BEGIN
                DECLARE @separator int = PATINDEX(N'%[\/]%', REVERSE(@active));
                DECLARE @path nvarchar(4000) = LEFT(@active, CASE WHEN @separator = 0 THEN 0
                    ELSE LEN(@active) - @separator + 1 END) + N'system_health_*.xel';
                SELECT TOP (1) DATALENGTH(event_data) AS report_bytes
                FROM sys.fn_xe_file_target_read_file(@path, NULL, NULL, NULL)
                WHERE object_name = N'xml_deadlock_report' ORDER BY timestamp_utc DESC;
            END;
            """, token);
        var retained = await catalog.ReadDeadlocksAsync(token);
        if (updates.OfType<RowsReceived>().SelectMany(batch => batch.Rows).FirstOrDefault()?[0] is { } bytes &&
            int.Parse(bytes, CultureInfo.InvariantCulture) <= 524288)
        {
            Check(retained.Rows.Any(report => report.Timestamp is not null && report.Summary.Contains("Victim session", StringComparison.Ordinal)),
                $"A retained deadlock file report must appear in diagnostics. {retained.Note}");
            Console.WriteLine("PASS SQL Server retained system_health event-file report");
        }
    }

    private static async Task CheckSqlServerDeadlockAsync(SqlServerCatalog catalog, SqlServerConnectionOptions options,
        string database, string table, string tableName, string captureName, CancellationToken token)
    {
        await using var left = await SqlServerSession.ConnectAsync(options, database, token);
        await using var right = await SqlServerSession.ConnectAsync(options, database, token);
        await ExerciseBlockingAsync(left, right, table, DatabaseEngine.SqlServer, catalog.ReadBlockingAsync,
            exception => exception is SqlServerQueryException { InnerException: SqlException { Number: 1205 } }, token);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        DiagnosticResult<DeadlockReport>? latest = null;
        try
        {
            while (true)
            {
                latest = await catalog.ReadDeadlocksAsync(deadline.Token, captureName);
                if (latest.Rows.Any(report => report.Detail.Contains(tableName, StringComparison.OrdinalIgnoreCase) &&
                    report.Timestamp is not null && report.Summary.Contains("Victim session", StringComparison.Ordinal)))
                {
                    Console.WriteLine($"PASS SQL Server health, wait counters, Query Store history, live blockers, and deadlocks from {latest.Source}");
                    break;
                }
                await Task.Delay(250, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException($"The test deadlock did not appear in {latest?.Source}. " +
                $"Returned {latest?.Rows.Count ?? 0} reports. {latest?.Note}");
        }
    }

    private static async Task ExerciseBlockingAsync(IDatabaseSession left, IDatabaseSession right, string table, DatabaseEngine engine,
        Func<CancellationToken, Task<DiagnosticResult<BlockingWait>>> readBlocking, Func<Exception, bool> isDeadlock, CancellationToken token)
    {
        bool mySql = engine == DatabaseEngine.MySql;
        string begin = mySql ? "START TRANSACTION" : "BEGIN TRANSACTION";
        string hint = mySql ? "" : " WITH (ROWLOCK)";
        long waiter = await SessionNumber(left);
        long blocker = await SessionNumber(right);
        await ExecuteAsync(left, $"{begin}; UPDATE {table}{hint} SET n = n + 1 WHERE id = 1;", token);
        await ExecuteAsync(right, $"{begin}; UPDATE {table}{hint} SET n = n + 1 WHERE id = 2;", token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var waiting = TryUpdate(left, 2);
        Task<bool>? competing = null;
        try
        {
            while (true)
            {
                var snapshot = await readBlocking(deadline.Token);
                var relationship = snapshot.Rows.FirstOrDefault(wait => wait.WaitingSession == waiter && wait.BlockingSession == blocker);
                if (relationship is not null)
                {
                    Check(relationship.Resource.Length > 0 && relationship.WaitingStatement?.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) == true,
                        "Blocking diagnostics must link the waiter and blocker to the resource and waiting statement.");
                    break;
                }
                await Task.Delay(100, deadline.Token);
            }
            competing = TryUpdate(right, 1);
            var results = await Task.WhenAll(waiting, competing);
            Check(results.Count(result => result) == 1, "The fixture must generate one deadlock victim.");
        }
        finally
        {
            await deadline.CancelAsync();
            try
            {
                await Task.WhenAll(waiting, competing ?? Task.FromResult(false));
            }
            catch
            {
                // Preserve the original failure while releasing both fixture connections.
            }
        }

        async Task<long> SessionNumber(IDatabaseSession session)
        {
            var (_, updates) = await ExecuteAsync(session, mySql ? "SELECT CONNECTION_ID();" : "SELECT @@SPID;", token);
            return long.Parse(updates.OfType<RowsReceived>().Single().Rows.Single()[0]!, CultureInfo.InvariantCulture);
        }

        async Task<bool> TryUpdate(IDatabaseSession session, int id)
        {
            try
            {
                await ExecuteAsync(session, $"UPDATE {table}{hint} SET n = n + 1 WHERE id = {id};", deadline.Token);
                return false;
            }
            catch (Exception exception) when (isDeadlock(exception))
            {
                return true;
            }
        }
    }
}

internal static partial class WindowChecks
{
    private static async Task CheckDiagnosticsExplorerAsync(MainWindow window, QueryPane original, bool mySql)
    {
        string marker = "sw_diagnostic_ui_" + Guid.NewGuid().ToString("N")[..8];
        if (mySql)
        {
            await ExecuteAsync(window, original, $"SELECT SLEEP(0.01) AS {marker};");
        }
        var tree = Find<TreeView>(window, "ObjectTree");
        var server = GetChildContainer(window, tree, tree.Items.IndexOf(original.Server!.Root));
        var row = GetNodeRow(window, server);
        var menu = row.ContextMenu!;
        int menuIndex = menu.Items.IndexOf(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Server _Diagnostics…")));
        var tabs = Find<TabControl>(window, "QueryTabs");
        var originalTab = (TabItem)tabs.SelectedItem;
        await ClickContextActionAsync(window, row, menu, menuIndex);
        await WaitUntilAsync(() => (tabs.SelectedItem as TabItem)?.Content is ServerDiagnosticsPane, "The diagnostics tab did not open.");
        var tab = (TabItem)tabs.SelectedItem;
        var pane = (ServerDiagnosticsPane)tab.Content;
        try
        {
            await WaitUntilAsync(() => pane.HealthGrid.Items.Count > 0 && pane.RefreshButton.IsEnabled,
                $"The health metrics did not load. {pane.StatusText.Text}");
            await Task.Delay(100);
            Click(pane.RefreshButton);
            await WaitUntilAsync(() => pane.ActivityChart.Children.Count > 0 && pane.RefreshButton.IsEnabled,
                "Two health snapshots must produce a visible activity sample.");
            pane.Views.SelectedItem = pane.WaitsTab;
            await WaitUntilAsync(() => pane.RefreshButton.IsEnabled && pane.WaitsGrid.Items.Count > 0,
                "The diagnostics workspace did not load wait statistics.");
            pane.Views.SelectedItem = pane.WorkloadTab;
            await WaitUntilAsync(() => pane.RefreshButton.IsEnabled, "The workload view did not return.");
            if (mySql)
            {
                pane.DatabasePicker.SelectedIndex = 0;
                await WaitUntilAsync(() => pane.RefreshButton.IsEnabled &&
                    pane.WorkloadGrid.Items.OfType<WorkloadQuery>().Any(item => item.Statement.Contains(marker, StringComparison.OrdinalIgnoreCase)),
                    $"The workload view did not show the MySQL fixture digest. {pane.StatusText.Text}");
                ulong previousExecutions = pane.WorkloadGrid.Items.OfType<WorkloadQuery>()
                    .Single(item => item.Statement.Contains(marker, StringComparison.OrdinalIgnoreCase)).Executions;
                tabs.SelectedItem = originalTab;
                await ExecuteAsync(window, original, $"SELECT SLEEP(0.01) AS {marker};");
                tabs.SelectedItem = tab;
                await WaitUntilAsync(() => pane.IsLoaded && pane.RefreshButton.IsEnabled, "The diagnostics tab did not resume.");
                Click(pane.RefreshButton);
                await WaitUntilAsync(() => pane.RefreshButton.IsEnabled && pane.WorkloadGrid.Items.OfType<WorkloadQuery>()
                    .Any(item => item.Statement.Contains(marker, StringComparison.OrdinalIgnoreCase) && item.Executions > previousExecutions),
                    $"The observed digest did not refresh. {pane.StatusText.Text}");
                pane.WorkloadGrid.SelectedItem = pane.WorkloadGrid.Items.OfType<WorkloadQuery>()
                    .Single(item => item.Statement.Contains(marker, StringComparison.OrdinalIgnoreCase));
                var interaction = window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = Application.Current.Windows.OfType<QueryWorkloadDialog>().Single();
                    try
                    {
                        Program.Check(dialog.RuntimeGrid.Items.Count > 0 && dialog.WaitTab.Visibility == Visibility.Collapsed,
                            "The MySQL history dialog must show intervals sampled in this tab.");
                    }
                    finally
                    {
                        dialog.Close();
                    }
                }, DispatcherPriority.Background);
                Click(pane.ShowHistoryButton);
                await interaction;
            }
            else
            {
                Program.Check(pane.WindowPicker.IsVisible && pane.RankingPicker.IsVisible, "SQL Server history must offer Query Store window and ranking choices.");
                pane.Views.SelectedItem = pane.EventsTab;
                await WaitUntilAsync(() => pane.RefreshButton.IsEnabled && pane.SessionPicker.Items.Count > 0,
                    $"The diagnostics workspace did not list Extended Events sessions. {pane.StatusText.Text}");
            }
        }
        finally
        {
            MainWindow.CloseQueryCommand.Execute(tab, window);
            await WaitUntilAsync(() => !tabs.Items.Contains(tab), "The diagnostics workspace tab did not close.");
            tabs.SelectedItem = originalTab;
        }
        Console.WriteLine($"PASS {(mySql ? "MySQL" : "SQL Server")} Server Diagnostics workspace");
    }
}
