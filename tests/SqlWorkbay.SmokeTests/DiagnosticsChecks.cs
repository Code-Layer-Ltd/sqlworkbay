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
    private static async Task CheckMySqlDiagnosticsAsync(MySqlCatalog Catalog, MySqlConnectionOptions Options, CancellationToken Token)
    {
        var Health = await Catalog.ReadServerHealthAsync(Token);
        Check(Health.UptimeSeconds is >= 0 && Health.ActivityCount is > 0 &&
            Health.Metrics.Any(Metric => Metric.Name == "Connected threads"), "MySQL diagnostics must expose global status and an activity counter.");
        var Waits = await Catalog.ReadServerWaitsAsync(Token);
        Check(Waits.Rows.Count > 0 && Waits.Rows.All(Wait => Wait.TotalMs >= 0 && Wait.Name != "idle"),
            $"MySQL diagnostics must expose non-idle Performance Schema wait summaries. {Waits.Note}");
        string TableName = "sw_diag_" + Guid.NewGuid().ToString("N")[..8];
        string Table = MySqlStatements.QualifiedName(Options.Database, TableName);
        await using var Control = await MySqlSession.ConnectAsync(Options, Token);
        try
        {
            await ExecuteAsync(Control, $"CREATE TABLE {Table} (id INT PRIMARY KEY, n INT) ENGINE=InnoDB; INSERT INTO {Table} VALUES (1, 0), (2, 0);", Token);
            await CheckScalarAsync(Control, $"SELECT COUNT(*) FROM {Table};", "2", Token);
            var Workload = await Catalog.ReadWorkloadAsync(Options.Database, Token);
            Check(Workload.Rows.Any(Row => Row.Statement.Contains(TableName, StringComparison.OrdinalIgnoreCase) &&
                Row.Executions > 0 && Row.FirstSeen is not null && Row.LastSeen is not null),
                $"MySQL diagnostics must expose retained digest timings and observation dates. {Workload.Note}");

            await using var Left = await MySqlSession.ConnectAsync(Options, Token);
            await using var Right = await MySqlSession.ConnectAsync(Options, Token);
            await ExerciseBlockingAsync(Left, Right, Table, DatabaseEngine.MySql, Catalog.ReadBlockingAsync,
                Exception => Exception is MySqlException { Number: 1213 }, Token);
            var Deadlocks = await Catalog.ReadDeadlocksAsync(Token);
            Check(Deadlocks.Rows.Any(Row => Row.Detail.Contains(TableName, StringComparison.OrdinalIgnoreCase) &&
                Row.Detail.Contains("LATEST DETECTED DEADLOCK", StringComparison.Ordinal) &&
                !Row.Detail.Contains("\nTRANSACTIONS\n", StringComparison.Ordinal)),
                $"MySQL must show the latest InnoDB deadlock without the rest of the status report. {Deadlocks.Note}");
            Console.WriteLine("PASS MySQL health, wait counters, digest history, live blockers, and the InnoDB deadlock report");
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ExecuteAsync(Control, $"DROP TABLE IF EXISTS {Table};", Cleanup.Token);
        }
    }

    private static async Task CheckSqlServerDiagnosticsAsync(SqlServerCatalog Catalog, SqlServerConnectionOptions Options,
        SqlServerSession Control, string Database, string ExistingTable, CancellationToken Token)
    {
        var Health = await Catalog.ReadServerHealthAsync(Token);
        Check(Health.UptimeSeconds is >= 0 && Health.ActivityCount is > 0 &&
            Health.Metrics.Any(Metric => Metric.Name == "SQL Server process memory"),
            $"SQL Server diagnostics must expose server activity and health metrics. {Health.Note}");
        var Waits = await Catalog.ReadServerWaitsAsync(Token);
        Check(Waits.Rows.Count > 0 && Waits.Rows.All(Wait => Wait.TotalMs >= Wait.SignalMs),
            $"SQL Server diagnostics must expose wait and signal time. {Waits.Note}");
        var Workload = await Catalog.ReadWorkloadAsync(Database, 6, WorkloadRanking.TotalTime, Token);
        var Query = Workload.Rows.FirstOrDefault(Row => Row.Statement.Contains(ExistingTable, StringComparison.Ordinal));
        Check(Query is { Executions: > 0, CpuMs: not null, LogicalReads: not null },
            $"Query Store diagnostics must return the fixture workload with CPU and reads. {Workload.Note}");
        var Detail = await Catalog.ReadWorkloadDetailAsync(Database, long.Parse(Query!.Key, CultureInfo.InvariantCulture), 6, Token);
        Check(Detail.Intervals.Count > 0 && Detail.Intervals.Sum(Interval => (decimal)Interval.Executions) >= Query.Executions,
            $"Query Store diagnostics must expose the selected query's runtime intervals. {Detail.Note}");
        var Regressions = await Catalog.ReadWorkloadAsync(Database, 1, WorkloadRanking.Regressions, Token);
        Check(Regressions.Note?.Contains("preceding window", StringComparison.Ordinal) == true &&
            Regressions.Rows.All(Row => Row.ChangePercent > 0), "Regressions must compare preceding intervals and return only slowdowns.");
        await CheckRetainedDeadlockFileAsync(Catalog, Options, Token);

        string TableName = "sw_diag_" + Guid.NewGuid().ToString("N")[..8];
        string Table = $"[sales].{SqlServerLanguage.QuoteIdentifier(TableName)}";
        await ExecuteAsync(Control, $"CREATE TABLE {Table} (id INT PRIMARY KEY, n INT); INSERT INTO {Table} VALUES (1, 0), (2, 0);", Token);
        string CaptureName = "SqlWorkbay_Deadlocks_" + Guid.NewGuid().ToString("N")[..8];
        string Capture = SqlServerLanguage.QuoteIdentifier(CaptureName);
        await ExecuteAsync(Control, $"""
            CREATE EVENT SESSION {Capture} ON SERVER
            ADD EVENT sqlserver.xml_deadlock_report
            ADD TARGET package0.ring_buffer (SET MAX_MEMORY = (1024), MAX_EVENTS_LIMIT = (20))
            WITH (MAX_DISPATCH_LATENCY = 1 SECONDS);
            """, Token);
        try
        {
            await ExecuteAsync(Control, $"ALTER EVENT SESSION {Capture} ON SERVER STATE = START;", Token);
            await CheckSqlServerDeadlockAsync(Catalog, Options, Database, Table, TableName, CaptureName, Token);
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ExecuteAsync(Control, $"DROP EVENT SESSION {Capture} ON SERVER;", Cleanup.Token);
        }
    }

    private static async Task CheckRetainedDeadlockFileAsync(SqlServerCatalog Catalog, SqlServerConnectionOptions Options, CancellationToken Token)
    {
        await using var Connection = await SqlServerSession.ConnectAsync(Options, "master", Token);
        var (_, Updates) = await ExecuteAsync(Connection, """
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
            """, Token);
        var Retained = await Catalog.ReadDeadlocksAsync(Token);
        if (Updates.OfType<RowsReceived>().SelectMany(Batch => Batch.Rows).FirstOrDefault()?[0] is { } Bytes &&
            int.Parse(Bytes, CultureInfo.InvariantCulture) <= 524288)
        {
            Check(Retained.Rows.Any(Report => Report.Timestamp is not null && Report.Summary.Contains("Victim session", StringComparison.Ordinal)),
                $"A retained deadlock file report must appear in diagnostics. {Retained.Note}");
            Console.WriteLine("PASS SQL Server retained system_health event-file report");
        }
    }

    private static async Task CheckSqlServerDeadlockAsync(SqlServerCatalog Catalog, SqlServerConnectionOptions Options,
        string Database, string Table, string TableName, string CaptureName, CancellationToken Token)
    {
        await using var Left = await SqlServerSession.ConnectAsync(Options, Database, Token);
        await using var Right = await SqlServerSession.ConnectAsync(Options, Database, Token);
        await ExerciseBlockingAsync(Left, Right, Table, DatabaseEngine.SqlServer, Catalog.ReadBlockingAsync,
            Exception => Exception is SqlServerQueryException { InnerException: SqlException { Number: 1205 } }, Token);

        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Deadline.CancelAfter(TimeSpan.FromSeconds(15));
        DiagnosticResult<DeadlockReport>? Latest = null;
        try
        {
            while (true)
            {
                Latest = await Catalog.ReadDeadlocksAsync(Deadline.Token, CaptureName);
                if (Latest.Rows.Any(Report => Report.Detail.Contains(TableName, StringComparison.OrdinalIgnoreCase) &&
                    Report.Timestamp is not null && Report.Summary.Contains("Victim session", StringComparison.Ordinal)))
                {
                    Console.WriteLine($"PASS SQL Server health, wait counters, Query Store history, live blockers, and deadlocks from {Latest.Source}");
                    break;
                }
                await Task.Delay(250, Deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!Token.IsCancellationRequested)
        {
            throw new InvalidOperationException($"The test deadlock did not appear in {Latest?.Source}. " +
                $"Returned {Latest?.Rows.Count ?? 0} reports. {Latest?.Note}");
        }
    }

    private static async Task ExerciseBlockingAsync(IDatabaseSession Left, IDatabaseSession Right, string Table, DatabaseEngine Engine,
        Func<CancellationToken, Task<DiagnosticResult<BlockingWait>>> ReadBlocking, Func<Exception, bool> IsDeadlock, CancellationToken Token)
    {
        bool MySql = Engine == DatabaseEngine.MySql;
        string Begin = MySql ? "START TRANSACTION" : "BEGIN TRANSACTION";
        string Hint = MySql ? "" : " WITH (ROWLOCK)";
        long Waiter = await SessionNumber(Left);
        long Blocker = await SessionNumber(Right);
        await ExecuteAsync(Left, $"{Begin}; UPDATE {Table}{Hint} SET n = n + 1 WHERE id = 1;", Token);
        await ExecuteAsync(Right, $"{Begin}; UPDATE {Table}{Hint} SET n = n + 1 WHERE id = 2;", Token);
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var Waiting = TryUpdate(Left, 2);
        Task<bool>? Competing = null;
        try
        {
            while (true)
            {
                var Snapshot = await ReadBlocking(Deadline.Token);
                var Relationship = Snapshot.Rows.FirstOrDefault(Wait => Wait.WaitingSession == Waiter && Wait.BlockingSession == Blocker);
                if (Relationship is not null)
                {
                    Check(Relationship.Resource.Length > 0 && Relationship.WaitingStatement?.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) == true,
                        "Blocking diagnostics must link the waiter and blocker to the resource and waiting statement.");
                    break;
                }
                await Task.Delay(100, Deadline.Token);
            }
            Competing = TryUpdate(Right, 1);
            var Results = await Task.WhenAll(Waiting, Competing);
            Check(Results.Count(Result => Result) == 1, "The fixture must generate one deadlock victim.");
        }
        finally
        {
            await Deadline.CancelAsync();
            try
            {
                await Task.WhenAll(Waiting, Competing ?? Task.FromResult(false));
            }
            catch
            {
                // Preserve the original failure while releasing both fixture connections.
            }
        }

        async Task<long> SessionNumber(IDatabaseSession Session)
        {
            var (_, Updates) = await ExecuteAsync(Session, MySql ? "SELECT CONNECTION_ID();" : "SELECT @@SPID;", Token);
            return long.Parse(Updates.OfType<RowsReceived>().Single().Rows.Single()[0]!, CultureInfo.InvariantCulture);
        }

        async Task<bool> TryUpdate(IDatabaseSession Session, int Id)
        {
            try
            {
                await ExecuteAsync(Session, $"UPDATE {Table}{Hint} SET n = n + 1 WHERE id = {Id};", Deadline.Token);
                return false;
            }
            catch (Exception Error) when (IsDeadlock(Error))
            {
                return true;
            }
        }
    }
}

internal static partial class WindowChecks
{
    private static async Task CheckDiagnosticsExplorerAsync(MainWindow Window, QueryPane Original, bool MySql)
    {
        string Marker = "sw_diagnostic_ui_" + Guid.NewGuid().ToString("N")[..8];
        if (MySql)
        {
            await ExecuteAsync(Window, Original, $"SELECT SLEEP(0.01) AS {Marker};");
        }
        var Tree = Find<TreeView>(Window, "ObjectTree");
        var Server = GetChildContainer(Window, Tree, Tree.Items.IndexOf(Original.Server!.Root));
        var Row = GetNodeRow(Window, Server);
        var Menu = Row.ContextMenu!;
        int MenuIndex = Menu.Items.IndexOf(Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "Server _Diagnostics…")));
        var Tabs = Find<TabControl>(Window, "QueryTabs");
        var OriginalTab = (TabItem)Tabs.SelectedItem;
        await ClickContextActionAsync(Window, Row, Menu, MenuIndex);
        await WaitUntilAsync(() => (Tabs.SelectedItem as TabItem)?.Content is ServerDiagnosticsPane, "The diagnostics tab did not open.");
        var Tab = (TabItem)Tabs.SelectedItem;
        var Pane = (ServerDiagnosticsPane)Tab.Content;
        try
        {
            await WaitUntilAsync(() => Pane.HealthGrid.Items.Count > 0 && Pane.RefreshButton.IsEnabled,
                $"The health metrics did not load. {Pane.StatusText.Text}");
            await Task.Delay(100);
            Click(Pane.RefreshButton);
            await WaitUntilAsync(() => Pane.ActivityChart.Children.Count > 0 && Pane.RefreshButton.IsEnabled,
                "Two health snapshots must produce a visible activity sample.");
            Pane.Views.SelectedItem = Pane.WaitsTab;
            await WaitUntilAsync(() => Pane.RefreshButton.IsEnabled && Pane.WaitsGrid.Items.Count > 0,
                "The diagnostics workspace did not load wait statistics.");
            Pane.Views.SelectedItem = Pane.WorkloadTab;
            await WaitUntilAsync(() => Pane.RefreshButton.IsEnabled, "The workload view did not return.");
            if (MySql)
            {
                Pane.DatabasePicker.SelectedIndex = 0;
                await WaitUntilAsync(() => Pane.RefreshButton.IsEnabled &&
                    Pane.WorkloadGrid.Items.OfType<WorkloadQuery>().Any(Item => Item.Statement.Contains(Marker, StringComparison.OrdinalIgnoreCase)),
                    $"The workload view did not show the MySQL fixture digest. {Pane.StatusText.Text}");
                ulong PreviousExecutions = Pane.WorkloadGrid.Items.OfType<WorkloadQuery>()
                    .Single(Item => Item.Statement.Contains(Marker, StringComparison.OrdinalIgnoreCase)).Executions;
                Tabs.SelectedItem = OriginalTab;
                await ExecuteAsync(Window, Original, $"SELECT SLEEP(0.01) AS {Marker};");
                Tabs.SelectedItem = Tab;
                await WaitUntilAsync(() => Pane.IsLoaded && Pane.RefreshButton.IsEnabled, "The diagnostics tab did not resume.");
                Click(Pane.RefreshButton);
                await WaitUntilAsync(() => Pane.RefreshButton.IsEnabled && Pane.WorkloadGrid.Items.OfType<WorkloadQuery>()
                    .Any(Item => Item.Statement.Contains(Marker, StringComparison.OrdinalIgnoreCase) && Item.Executions > PreviousExecutions),
                    $"The observed digest did not refresh. {Pane.StatusText.Text}");
                Pane.WorkloadGrid.SelectedItem = Pane.WorkloadGrid.Items.OfType<WorkloadQuery>()
                    .Single(Item => Item.Statement.Contains(Marker, StringComparison.OrdinalIgnoreCase));
                var Interaction = Window.Dispatcher.InvokeAsync(() =>
                {
                    var Dialog = Application.Current.Windows.OfType<QueryWorkloadDialog>().Single();
                    try
                    {
                        Program.Check(Dialog.RuntimeGrid.Items.Count > 0 && Dialog.WaitTab.Visibility == Visibility.Collapsed,
                            "The MySQL history dialog must show intervals sampled in this tab.");
                    }
                    finally
                    {
                        Dialog.Close();
                    }
                }, DispatcherPriority.Background);
                Click(Pane.ShowHistoryButton);
                await Interaction;
            }
            else
            {
                Program.Check(Pane.WindowPicker.IsVisible && Pane.RankingPicker.IsVisible, "SQL Server history must offer Query Store window and ranking choices.");
                Pane.Views.SelectedItem = Pane.EventsTab;
                await WaitUntilAsync(() => Pane.RefreshButton.IsEnabled && Pane.SessionPicker.Items.Count > 0,
                    $"The diagnostics workspace did not list Extended Events sessions. {Pane.StatusText.Text}");
            }
        }
        finally
        {
            MainWindow.CloseQueryCommand.Execute(Tab, Window);
            await WaitUntilAsync(() => !Tabs.Items.Contains(Tab), "The diagnostics workspace tab did not close.");
            Tabs.SelectedItem = OriginalTab;
        }
        Console.WriteLine($"PASS {(MySql ? "MySQL" : "SQL Server")} Server Diagnostics workspace");
    }
}
