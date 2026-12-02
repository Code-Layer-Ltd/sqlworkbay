using System.Windows;
using System.Windows.Threading;
using MySqlConnector;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static void CheckPlanComparison()
    {
        const string Baseline = """
            -> Table scan on `accounts`  (cost=2 rows=10) (actual time=0.11..0.24 rows=5 loops=1)
            """;
        const string Changed = """
            -> Filter: (accounts.active = 1)  (cost=3 rows=9) (actual time=6.9e-4..0.15 rows=5 loops=1)
                -> Table scan on `accounts`  (cost=2.00 rows=10.0) (actual time=0.10..0.20 rows=5 loops=1)
                -> Index lookup on shadow using ix  (cost=0.2 rows=1) (never executed)
            """;
        var Left = MySqlActualPlan.Read(Baseline);
        var Right = MySqlActualPlan.Read(Changed);
        Check(Right.Root is { Name: "Filter", Runtime.FirstRowMilliseconds: 0.00069M, Children: [_, { Runtime.WasSkipped: true }] },
            "MySQL TREE must retain inputs, scientific notation, and skipped iterators.");
        Check(PlanDisplay.Runtime(Left.Root!, Left.RuntimeLabels).Contains("rows/loop", StringComparison.Ordinal) &&
            PlanDisplay.Describe(Left.Root!, Left.RuntimeLabels).Contains("Time to first row per loop (ms)", StringComparison.Ordinal),
            "MySQL plans must supply per-loop labels for runtime metrics.");
        var Comparison = ExecutionPlanComparison.Compare(Left, Right);
        Check(Comparison.Count == 3 && Comparison[0] is { Change: PlanChange.Changed, Before.Path: "1", After.Path: "1.1" } &&
            Comparison[0].Description == "Position, Runtime metrics" && Comparison.Skip(1).All(Row => Row.Change == PlanChange.Added),
            "Comparison must match a moved operator, compare numeric estimates, and find new operators.");
        Check(ExecutionPlanComparison.Compare(Right, Left).Count(Row => Row.Change == PlanChange.Removed) == 2,
            "Swapping baseline and comparison must reverse additions and removals.");

        var Json = MySqlExecutionPlan.FromJson("""
            {"query_block":{"select_id":1,"table":{"table_name":"accounts","access_type":"ALL","rows_examined_per_scan":10,
              "cost_info":{"prefix_cost":"2.00"}}}}
            """).ToExecutionPlan();
        Check(ExecutionPlanComparison.Compare(Json, Left) is [{ Change: PlanChange.Unchanged, After.Operator.Runtime.Rows: 5 }],
            "Compare should align estimated and actual MySQL scans while retaining the actual counters.");
        var Repeat = MySqlActualPlan.Read(Baseline.Replace("0.24", "0.29", StringComparison.Ordinal));
        Check(ExecutionPlanComparison.Compare(Left, Repeat) is [{ Change: PlanChange.RuntimeChanged }],
            "A timing-only change must be distinct from a change to the plan.");

        var Parallel = SqlServerPlan.Read(["""
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
              <QueryPlan><RelOp PhysicalOp="Index Seek" EstimateRows="10">
                <RunTimeInformation>
                  <RunTimeCountersPerThread Thread="1" ActualRows="6" ActualExecutions="1" ActualElapsedms="2" ActualCPUms="1" ActualRowsRead="10" />
                  <RunTimeCountersPerThread Thread="2" ActualRows="4" ActualExecutions="2" ActualElapsedms="3" ActualCPUms="2" ActualRowsRead="12" />
                </RunTimeInformation>
              </RelOp></QueryPlan>
            </ShowPlanXML>
            """], IsActual: true);
        Check(Parallel.Root?.Runtime is { Rows: 10, Executions: 3, ElapsedMilliseconds: 3, CpuMilliseconds: 3, RowsRead: 22 },
            "SQL Server parallel operators must sum worker counts and use the longest elapsed time.");
        Check(PlanDisplay.Describe(Parallel.Root!, Parallel.RuntimeLabels).Contains("Longest worker elapsed (ms)", StringComparison.Ordinal),
            "SQL Server plans must supply labels for aggregated worker metrics.");
        var Combined = SqlServerPlan.Read([Parallel.Raw, Parallel.Raw], IsActual: true);
        Check(ExecutionPlanComparison.Compare(Parallel, Combined) is
            [{ Change: PlanChange.Unchanged }, { Change: PlanChange.Added }],
            "SQL Server statement groups must match their individual statements.");
        Console.WriteLine("PASS plan parsing, runtime labels, estimated and actual pairing, and operator and runtime differences");
    }

    private static async Task CheckMySqlActualPlanAsync(MySqlSession Session, CancellationToken Token)
    {
        const string Sql = "WITH sample AS (SELECT id FROM sqlworkbay_test_row) SELECT id FROM sample;";
        var Plan = await Session.CaptureActualPlanAsync(Sql, Token);
        Check(Plan is { IsActual: true, Format: "TREE", Root: not null } &&
            PlanOperators(Plan.Root).Any(Node => Node.Table == "sqlworkbay_test_row" && Node.Runtime is { Rows: 1, Executions: 1 }),
            $"Expected a timed MySQL table scan in the tab's temporary schema. {Plan.Raw}");
        await ExpectAsync<InvalidOperationException>(() => Session.CaptureActualPlanAsync(
            "SELECT id FROM sqlworkbay_test_row; DELETE FROM sqlworkbay_test_row;", Token));
        await ExpectAsync<InvalidOperationException>(() => Session.CaptureActualPlanAsync(
            "SELECT id INTO @sample FROM sqlworkbay_test_row;", Token));
        await ExpectAsync<MySqlException>(() => Session.CaptureActualPlanAsync("SELECT missing_plan_column;", Token));
        using (var Cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            Cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));
            await ExpectAsync<OperationCanceledException>(() => Session.CaptureActualPlanAsync(
                "SELECT id FROM sqlworkbay_test_row WHERE SLEEP(10) = 0;", Cancellation.Token));
        }
        await CheckScalarAsync(Session, "SELECT id FROM sqlworkbay_test_row", "5", Token);
        Console.WriteLine("PASS MySQL actual plan runtime, single statement validation, and session reuse");
    }

    private static async Task CheckSqlServerActualPlanAsync(SqlServerSession Session, CancellationToken Token)
    {
        var Updates = new List<QueryUpdate>();
        const string Select = "SELECT * FROM #tab_state;";
        var (SummaryValue, PlanValue, Notice) = await Session.ExecuteWithActualPlanAsync(Select, Publish, Token, DefaultSelectLimit: 1);
        Check(SummaryValue is { ResultSetCount: 1, RowsRead: 2, RowsRetained: 1 } && Notice is null &&
            Updates.OfType<ResultStarted>().Count() == 1, "Actual plan capture must preserve ordinary query output and its preview limit.");
        Check(PlanValue is { IsActual: true, Format: "XML", Root: not null } &&
            PlanOperators(PlanValue.Root).Any(Node => Node.Runtime is { Rows: 2, Executions: 1, ElapsedMilliseconds: not null }),
            $"Expected SQL Server actual rows, elapsed time, and execution count. {PlanValue?.Raw}");

        Updates.Clear();
        var Script = await Session.ExecuteWithActualPlanAsync($"PRINT N'plan batch';\nGO\n{Select}\nGO 2", Publish, Token);
        Check(Script is { Summary.ResultSetCount: 2, Summary.RowsRead: 4, Plan.Root.Children.Count: 2 } &&
            Updates.OfType<QueryMessage>().Any(Message => Message.Text == "plan batch"),
            "Actual plan capture must honor GO counts and preserve query messages.");

        Updates.Clear();
        var Named = await Session.ExecuteWithActualPlanAsync(
            "SELECT CAST(N'ordinary result' AS nvarchar(max)) AS [Microsoft SQL Server 2005 XML Showplan] FROM #tab_state;", Publish, Token);
        Check(Named is { Summary.ResultSetCount: 1, Plan: not null } &&
            Updates.OfType<RowsReceived>().Sum(Update => Update.Rows.Count) == 2 &&
            Updates.OfType<RowsReceived>().SelectMany(Update => Update.Rows).All(Row => Row[0] == "ordinary result"),
            $"A user result with a showplan column name must remain visible. Result sets: {Named.Summary.ResultSetCount}. Plan: {Named.Plan is not null}.");
        await ExecuteAsync(Session, "BEGIN TRANSACTION;", Token);
        try
        {
            var Write = await Session.ExecuteWithActualPlanAsync("INSERT #tab_state VALUES (3);", Publish, Token);
            Check(Write is { Summary.RowsAffected: 1, Summary.ResultSetCount: 0, Plan.IsActual: true },
                "Actual plan capture must execute DML once and report the affected rows.");
            await CheckScalarAsync(Session, "SELECT COUNT(*) FROM #tab_state;", "3", Token);
        }
        finally
        {
            await ExecuteAsync(Session, "ROLLBACK;", Token);
        }

        await ExpectAsync<SqlServerQueryException>(() => Session.ExecuteWithActualPlanAsync("SELECT missing_plan_column;",
            Publish, Token));
        await ExpectAsync<InvalidOperationException>(() => Session.ExecuteWithActualPlanAsync(
            $"SET STATISTICS XML OFF;\nGO\n{Select}", Publish, Token));
        using (var Cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            Cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));
            await ExpectAsync<OperationCanceledException>(() => Session.ExecuteWithActualPlanAsync(
                "WAITFOR DELAY '00:00:10';\nGO\nINSERT #tab_state VALUES (3);", Publish, Cancellation.Token));
        }
        var Normal = await ExecuteAsync(Session, Select, Token);
        Check(Normal.Summary is { ResultSetCount: 1, RowsRead: 2 }, "Actual plan settings must be reset after errors and cancellation.");

        await ExecuteAsync(Session, "SET STATISTICS XML ON;", Token);
        try
        {
            var WithExistingMode = await Session.ExecuteWithActualPlanAsync(Select, Publish, Token);
            Check(WithExistingMode.Plan is { IsActual: true }, "Actual capture must work when STATISTICS XML is already enabled.");
            var Manual = await ExecuteAsync(Session, Select, Token);
            Check(Manual.Summary.ResultSetCount == 2, "Capture must preserve an explicitly enabled STATISTICS XML setting.");
        }
        finally
        {
            await ExecuteAsync(Session, "SET STATISTICS XML OFF;", Token);
        }
        Console.WriteLine("PASS SQL Server actual plan counters, ordinary result sets, DML, and session-mode restoration");

        ValueTask Publish(QueryUpdate Update)
        {
            Updates.Add(Update);
            return ValueTask.CompletedTask;
        }
    }

    private static IEnumerable<PlanOperator> PlanOperators(PlanOperator Node) =>
        new[] { Node }.Concat(Node.Children.SelectMany(PlanOperators));
}

internal static partial class WindowChecks
{
    private static async Task CheckActualPlanWindowAsync(MainWindow Window, QueryPane Query)
    {
        bool Mysql = Query.Engine == DatabaseEngine.MySql;
        string Sql = Mysql ? "SELECT id FROM (SELECT 1 AS id UNION ALL SELECT 2) AS sample;" :
            "SELECT id FROM (VALUES (1), (2)) AS sample(id);";
        const string Prefix = "SELECT missing_plan_column; ";
        Query.Editor.Text = Prefix + Sql;
        Query.Editor.Select(Prefix.Length, Sql.Length);
        MainWindow.ExplainQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => Query.Operation is null && Query.Activity == "Execution plan ready", "The baseline plan did not appear.");
        MainWindow.ExecuteActualPlanCommand.Execute(null, Window);
        await WaitUntilAsync(() => Query.Operation is null && Query.Activity == "Actual execution plan ready", "The actual plan did not appear.");
        var Pane = (ExecutionPlanPane)Query.PlanHost.Content;
        Program.Check(Query.OutputTabs.SelectedItem == Query.ExecutionPlanTab && Pane.Plan.IsActual && Pane.Graph.Children.Count > 0 &&
            (Mysql || GetResultTabs(Query).Length == 1), "Actual capture must show the operator graph beside any ordinary result tabs.");
        Pane.PlanViews.SelectedItem = Pane.RawTab;
        Program.Check(Pane.RawPlanText.Text.Contains(Mysql ? "actual time=" : "RunTimeCountersPerThread", StringComparison.Ordinal),
            "The raw execution plan view must retain runtime counters.");

        await ExecuteAsync(Window, Query, "SELECT 52;");
        Program.Check(MainWindow.ComparePlansCommand.CanExecute(null, Window), "Plans must remain available for comparison after executing again.");
        var Interaction = Window.Dispatcher.InvokeAsync(() =>
        {
            var Dialog = Application.Current.Windows.OfType<PlanComparisonDialog>().Single();
            try
            {
                var Comparison = (CapturedPlan)Dialog.ComparisonPlan.SelectedItem;
                var Baseline = (CapturedPlan)Dialog.BaselinePlan.SelectedItem;
                Program.Check(Comparison.Plan.IsActual && !Baseline.Plan.IsActual && Dialog.DifferencesGrid.Items.Count > 0 &&
                    Dialog.BaselineDetails.Text.Length > 0, "Compare must open the two recent plans with their operator details.");
                Dialog.BaselinePlan.SelectedItem = Comparison;
                Dialog.ChangesOnly.IsChecked = true;
                Program.Check(Dialog.DifferencesGrid.Items.Count == 0, "The changes filter must hide identical operator pairs.");
                Dialog.BaselinePlan.SelectedItem = Baseline;
                Dialog.ChangesOnly.IsChecked = false;
                bool HasComparisonDetails = false;
                for (int Index = 0; Index < Dialog.DifferencesGrid.Items.Count && !HasComparisonDetails; Index++)
                {
                    Dialog.DifferencesGrid.SelectedIndex = Index;
                    HasComparisonDetails = Dialog.ComparisonDetails.Text.Length > 0;
                }
                Program.Check(HasComparisonDetails, "The sides must refresh when a capture or filter changes.");
            }
            finally
            {
                Dialog.Close();
            }
        }, DispatcherPriority.Background);
        MainWindow.ComparePlansCommand.Execute(null, Window);
        await Interaction;
        Console.WriteLine($"PASS {Query.EngineName} actual-plan command, raw plan, and side-by-side comparison after continued execution");
    }
}
