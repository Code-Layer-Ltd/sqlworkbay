using MySqlConnector;
using System.Windows;
using System.Windows.Threading;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static void CheckPlanComparison()
    {
        const string baseline = """
            -> Table scan on accounts  (cost=2 rows=10) (actual time=0.11..0.24 rows=5 loops=1)
            """;
        const string changed = """
            -> Filter: (accounts.active = 1)  (cost=3 rows=9) (actual time=6.9e-4..0.15 rows=5 loops=1)
                -> Table scan on accounts  (cost=2.00 rows=10.0) (actual time=0.10..0.20 rows=5 loops=1)
                -> Index lookup on shadow using ix  (cost=0.2 rows=1) (never executed)
            """;
        var left = MySqlActualPlan.Read(baseline);
        var right = MySqlActualPlan.Read(changed);
        Check(right.Root is { Name: "Filter", Runtime.FirstRowMilliseconds: 0.00069M, Children: [_, { Runtime.WasSkipped: true }] },
            "MySQL TREE must retain inputs, scientific notation, and skipped iterators.");
        var comparison = ExecutionPlanComparison.Compare(left, right);
        Check(comparison.Count == 3 && comparison[0] is { Change: PlanChange.Changed, Before.Path: "1", After.Path: "1.1" } &&
            comparison[0].Description == "Position, Runtime metrics" && comparison.Skip(1).All(row => row.Change == PlanChange.Added),
            "Comparison must match a moved operator, compare numeric estimates, and find new operators.");
        Check(ExecutionPlanComparison.Compare(right, left).Count(row => row.Change == PlanChange.Removed) == 2,
            "Swapping baseline and comparison must reverse additions and removals.");

        var json = MySqlExecutionPlan.FromJson("""
            {"query_block":{"select_id":1,"table":{"table_name":"accounts","access_type":"ALL","rows_examined_per_scan":10,
              "cost_info":{"prefix_cost":"2.00"}}}}
            """).ToExecutionPlan();
        Check(ExecutionPlanComparison.Compare(json, left) is [{ Change: PlanChange.Unchanged, After.Operator.Runtime.Rows: 5 }],
            "Compare should align estimated and actual MySQL scans while retaining the actual counters.");
        var repeat = MySqlActualPlan.Read(baseline.Replace("0.24", "0.29", StringComparison.Ordinal));
        Check(ExecutionPlanComparison.Compare(left, repeat) is [{ Change: PlanChange.RuntimeChanged }],
            "A timing-only change must be distinct from a change to the plan.");

        var parallel = SqlServerPlan.Read(["""
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
              <QueryPlan><RelOp PhysicalOp="Index Seek" EstimateRows="10">
                <RunTimeInformation>
                  <RunTimeCountersPerThread Thread="1" ActualRows="6" ActualExecutions="1" ActualElapsedms="2" ActualCPUms="1" ActualRowsRead="10" />
                  <RunTimeCountersPerThread Thread="2" ActualRows="4" ActualExecutions="2" ActualElapsedms="3" ActualCPUms="2" ActualRowsRead="12" />
                </RunTimeInformation>
              </RelOp></QueryPlan>
            </ShowPlanXML>
            """], isActual: true);
        Check(parallel.Root?.Runtime is { Rows: 10, Executions: 3, ElapsedMilliseconds: 3, CpuMilliseconds: 3, RowsRead: 22 },
            "SQL Server parallel operators must sum worker counts and use the longest elapsed time.");
        Console.WriteLine("PASS actual plan parsing, estimated and actual pairing, and operator and runtime differences");
    }

    private static async Task CheckMySqlActualPlanAsync(MySqlSession session, CancellationToken token)
    {
        const string sql = "WITH sample AS (SELECT id FROM sqlworkbay_test_row) SELECT id FROM sample;";
        var plan = await session.CaptureActualPlanAsync(sql, token);
        Check(plan is { IsActual: true, Format: "TREE", Root: not null } &&
            PlanOperators(plan.Root).Any(node => node.Table == "sqlworkbay_test_row" && node.Runtime is { Rows: 1, Executions: 1 }),
            $"Expected a timed MySQL table scan in the tab's temporary schema. {plan.Raw}");
        await ExpectAsync<InvalidOperationException>(() => session.CaptureActualPlanAsync(
            "SELECT id FROM sqlworkbay_test_row; DELETE FROM sqlworkbay_test_row;", token));
        await ExpectAsync<InvalidOperationException>(() => session.CaptureActualPlanAsync(
            "SELECT id INTO @sample FROM sqlworkbay_test_row;", token));
        await ExpectAsync<MySqlException>(() => session.CaptureActualPlanAsync("SELECT missing_plan_column;", token));
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));
            await ExpectAsync<OperationCanceledException>(() => session.CaptureActualPlanAsync(
                "SELECT id FROM sqlworkbay_test_row WHERE SLEEP(10) = 0;", cancellation.Token));
        }
        await CheckScalarAsync(session, "SELECT id FROM sqlworkbay_test_row", "5", token);
        Console.WriteLine("PASS MySQL actual plan runtime, single statement validation, and session reuse");
    }

    private static async Task CheckSqlServerActualPlanAsync(SqlServerSession session, CancellationToken token)
    {
        var updates = new List<QueryUpdate>();
        const string select = "SELECT * FROM #tab_state;";
        var (summary, plan, notice) = await session.ExecuteWithActualPlanAsync(select, Publish, token, defaultSelectLimit: 1);
        Check(summary is { ResultSetCount: 1, RowsRead: 2, RowsRetained: 1 } && notice is null &&
            updates.OfType<ResultStarted>().Count() == 1, "Actual plan capture must preserve ordinary query output and its preview limit.");
        Check(plan is { IsActual: true, Format: "XML", Root: not null } &&
            PlanOperators(plan.Root).Any(node => node.Runtime is { Rows: 2, Executions: 1, ElapsedMilliseconds: not null }),
            $"Expected SQL Server actual rows, elapsed time, and execution count. {plan?.Raw}");

        updates.Clear();
        var script = await session.ExecuteWithActualPlanAsync($"PRINT N'plan batch';\nGO\n{select}\nGO 2", Publish, token);
        Check(script is { Summary.ResultSetCount: 2, Summary.RowsRead: 4, Plan.Root.Children.Count: 2 } &&
            updates.OfType<QueryMessage>().Any(message => message.Text == "plan batch"),
            "Actual plan capture must honor GO counts and preserve query messages.");

        updates.Clear();
        var named = await session.ExecuteWithActualPlanAsync(
            "SELECT CAST(N'ordinary result' AS nvarchar(max)) AS [Microsoft SQL Server 2005 XML Showplan] FROM #tab_state;", Publish, token);
        Check(named is { Summary.ResultSetCount: 1, Plan: not null } &&
            updates.OfType<RowsReceived>().Sum(update => update.Rows.Count) == 2 &&
            updates.OfType<RowsReceived>().SelectMany(update => update.Rows).All(row => row[0] == "ordinary result"),
            $"A user result with a showplan column name must remain visible. Result sets: {named.Summary.ResultSetCount}. Plan: {named.Plan is not null}.");
        await ExecuteAsync(session, "BEGIN TRANSACTION;", token);
        try
        {
            var write = await session.ExecuteWithActualPlanAsync("INSERT #tab_state VALUES (3);", Publish, token);
            Check(write is { Summary.RowsAffected: 1, Summary.ResultSetCount: 0, Plan.IsActual: true },
                "Actual plan capture must execute DML once and report the affected rows.");
            await CheckScalarAsync(session, "SELECT COUNT(*) FROM #tab_state;", "3", token);
        }
        finally
        {
            await ExecuteAsync(session, "ROLLBACK;", token);
        }

        await ExpectAsync<SqlServerQueryException>(() => session.ExecuteWithActualPlanAsync("SELECT missing_plan_column;",
            Publish, token));
        await ExpectAsync<InvalidOperationException>(() => session.ExecuteWithActualPlanAsync(
            $"SET STATISTICS XML OFF;\nGO\n{select}", Publish, token));
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));
            await ExpectAsync<OperationCanceledException>(() => session.ExecuteWithActualPlanAsync(
                "WAITFOR DELAY '00:00:10';\nGO\nINSERT #tab_state VALUES (3);", Publish, cancellation.Token));
        }
        var normal = await ExecuteAsync(session, select, token);
        Check(normal.Summary is { ResultSetCount: 1, RowsRead: 2 }, "Actual plan settings must be reset after errors and cancellation.");

        await ExecuteAsync(session, "SET STATISTICS XML ON;", token);
        try
        {
            var withExistingMode = await session.ExecuteWithActualPlanAsync(select, Publish, token);
            Check(withExistingMode.Plan is { IsActual: true }, "Actual capture must work when STATISTICS XML is already enabled.");
            var manual = await ExecuteAsync(session, select, token);
            Check(manual.Summary.ResultSetCount == 2, "Capture must preserve an explicitly enabled STATISTICS XML setting.");
        }
        finally
        {
            await ExecuteAsync(session, "SET STATISTICS XML OFF;", token);
        }
        Console.WriteLine("PASS SQL Server actual plan counters, ordinary result sets, DML, and session-mode restoration");

        ValueTask Publish(QueryUpdate update)
        {
            updates.Add(update);
            return ValueTask.CompletedTask;
        }
    }

    private static IEnumerable<PlanOperator> PlanOperators(PlanOperator node) =>
        new[] { node }.Concat(node.Children.SelectMany(PlanOperators));
}

internal static partial class WindowChecks
{
    private static async Task CheckActualPlanWindowAsync(MainWindow window, QueryPane query)
    {
        bool mysql = query.Engine == DatabaseEngine.MySql;
        string sql = mysql ? "SELECT id FROM (SELECT 1 AS id UNION ALL SELECT 2) AS sample;" :
            "SELECT id FROM (VALUES (1), (2)) AS sample(id);";
        const string prefix = "SELECT missing_plan_column; ";
        query.Editor.Text = prefix + sql;
        query.Editor.Select(prefix.Length, sql.Length);
        MainWindow.ExplainQueryCommand.Execute(null, window);
        await WaitUntilAsync(() => query.Operation is null && query.Activity == "Execution plan ready", "The baseline plan did not appear.");
        MainWindow.ExecuteActualPlanCommand.Execute(null, window);
        await WaitUntilAsync(() => query.Operation is null && query.Activity == "Actual execution plan ready", "The actual plan did not appear.");
        var pane = (ExecutionPlanPane)query.PlanHost.Content;
        Program.Check(query.OutputTabs.SelectedItem == query.ExecutionPlanTab && pane.Plan.IsActual && pane.Graph.Children.Count > 0 &&
            (mysql || GetResultTabs(query).Count() == 1), "Actual capture must show the operator graph beside any ordinary result tabs.");
        pane.PlanViews.SelectedItem = pane.RawTab;
        Program.Check(pane.RawJson.Text.Contains(mysql ? "actual time=" : "RunTimeCountersPerThread", StringComparison.Ordinal),
            "The raw execution plan view must retain runtime counters.");

        await ExecuteAsync(window, query, "SELECT 52;");
        Program.Check(MainWindow.ComparePlansCommand.CanExecute(null, window), "Plans must remain available for comparison after executing again.");
        var interaction = window.Dispatcher.InvokeAsync(() =>
        {
            var dialog = Application.Current.Windows.OfType<PlanComparisonDialog>().Single();
            try
            {
                var comparison = (CapturedPlan)dialog.ComparisonPlan.SelectedItem;
                var baseline = (CapturedPlan)dialog.BaselinePlan.SelectedItem;
                Program.Check(comparison.Plan.IsActual && !baseline.Plan.IsActual && dialog.DifferencesGrid.Items.Count > 0 &&
                    dialog.BaselineDetails.Text.Length > 0, "Compare must open the two recent plans with their operator details.");
                dialog.BaselinePlan.SelectedItem = comparison;
                dialog.ChangesOnly.IsChecked = true;
                Program.Check(dialog.DifferencesGrid.Items.Count == 0, "The changes filter must hide identical operator pairs.");
                dialog.BaselinePlan.SelectedItem = baseline;
                dialog.ChangesOnly.IsChecked = false;
                bool hasComparisonDetails = false;
                for (int index = 0; index < dialog.DifferencesGrid.Items.Count && !hasComparisonDetails; index++)
                {
                    dialog.DifferencesGrid.SelectedIndex = index;
                    hasComparisonDetails = dialog.ComparisonDetails.Text.Length > 0;
                }
                Program.Check(hasComparisonDetails, "The sides must refresh when a capture or filter changes.");
            }
            finally
            {
                dialog.Close();
            }
        }, DispatcherPriority.Background);
        MainWindow.ComparePlansCommand.Execute(null, window);
        await interaction;
        Console.WriteLine($"PASS {query.EngineName} actual-plan command, raw plan, and side-by-side comparison after continued execution");
    }
}
