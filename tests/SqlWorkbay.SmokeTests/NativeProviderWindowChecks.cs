using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Npgsql;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.PostgreSql;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static void CheckPostgreSqlConfirmation()
    {
        string[] Guarded =
        [
            "DELETE FROM ONLY t USING u;",
            "WITH c AS (SELECT * FROM t WHERE k = 1) DELETE FROM t;",
            "WITH deleted AS (DELETE FROM t RETURNING k) SELECT * FROM deleted;",
            "TRUNCATE t RESTART IDENTITY;",
            "SELECT $$DROP TABLE ignored$$; DROP TABLE t CASCADE;",
            "EXPLAIN ANALYZE UPDATE t SET k = 1;",
            "EXPLAIN (VERBOSE, ANALYZE) DELETE FROM t;",
            "WITH RECURSIVE c(id) AS (SELECT 1 UNION ALL SELECT id + 1 FROM c WHERE id < 3) " +
                "SEARCH DEPTH FIRST BY id SET visit_order CYCLE id SET is_cycle USING path DELETE FROM t;",
        ];
        string[] Allowed =
        [
            "DELETE FROM ONLY t USING u WHERE u.k = t.k RETURNING t.k;",
            "WITH c AS MATERIALIZED (SELECT 1) DELETE FROM t WHERE k = 1;",
            "WITH deleted AS (DELETE FROM t WHERE k = 1 RETURNING k) SELECT * FROM deleted;",
            "WITH delete AS (SELECT 1) SELECT * FROM delete;",
            "/* DELETE FROM t; */ SELECT $$DROP TABLE ignored$$;",
            "EXPLAIN (ANALYZE FALSE) DELETE FROM t;",
        ];
        foreach (string Sql in Guarded)
        {
            Check(PostgreSqlEditorLanguage.RequiresConfirmation(Sql), $"A destructive PostgreSQL statement escaped confirmation: {Sql}");
        }
        foreach (string Sql in Allowed)
        {
            Check(!PostgreSqlEditorLanguage.RequiresConfirmation(Sql), $"An unrelated or filtered PostgreSQL statement triggered confirmation: {Sql}");
        }
        var Connection = DatabaseProviders.Get(DatabaseEngine.PostgreSql).CreateConnection(new(
            new("localhost", 5432, "fixture", "fixture", ConnectionTlsMode.VerifyIdentity, "", DatabaseEngine.PostgreSql), ""));
        Check(Connection.BoundedPreviewSql("SELECT ';' AS value -- comment\n;", 3, 1) ==
            "SELECT ';' AS value LIMIT 3 -- comment\n;" &&
            Connection.BoundedPreviewSql("SELECT id FROM t FOR UPDATE;", 3, 1) is null &&
            Connection.BoundedPreviewSql("SELECT id INTO copy FROM t;", 3, 1) is null &&
            Connection.BoundedPreviewSql("SELECT 1; SELECT 2;", 3, 1) is null &&
            Connection.BoundedPreviewSql("SELECT 1 LIMIT 10;", 3, 1) is null,
            "PostgreSQL Run Preview must preserve comments and accept only a standalone eligible SELECT.");
        Console.WriteLine("PASS PostgreSQL SAFE UPDATES SQL analysis");
    }

    private static async Task CheckPostgreSqlAsync()
    {
        string ConnectionString = Environment.GetEnvironmentVariable("SQLWORKBAY_POSTGRESQL_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException("Set SQLWORKBAY_POSTGRESQL_TEST_CONNECTION_STRING to a disposable PostgreSQL fixture.");
        var Fixture = new NpgsqlConnectionStringBuilder(ConnectionString);
        string? OtherDatabase = Environment.GetEnvironmentVariable("SQLWORKBAY_POSTGRESQL_TEST_OTHER_DATABASE");
        using var Timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var Connection = new NpgsqlConnection(ConnectionString);
        await Connection.OpenAsync(Timeout.Token);
        string Schema = "sqlworkbay_smoke_" + Guid.NewGuid().ToString("N");
        await using (var Setup = Connection.CreateCommand())
        {
            Setup.CommandText = $"""
                CREATE SCHEMA "{Schema}";
                CREATE TABLE "{Schema}"."Order Items" ("Item ID" bigint, label text);
                CREATE INDEX "Workbay idx label" ON "{Schema}"."Order Items" (label);
                INSERT INTO "{Schema}"."Order Items" VALUES (42, 'first');
                CREATE VIEW "{Schema}"."Recent Orders" AS SELECT label FROM "{Schema}"."Order Items";
                """;
            await Setup.ExecuteNonQueryAsync(Timeout.Token);
        }

        try
        {
            Fixture.Database = Connection.Database;
            await WindowChecks.CheckPostgreSqlWindowAsync(Fixture, Schema, OtherDatabase);
        }
        finally
        {
            await using var Cleanup = Connection.CreateCommand();
            Cleanup.CommandText = $"""DROP SCHEMA IF EXISTS "{Schema}" CASCADE;""";
            await Cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}

internal static partial class WindowChecks
{
    private static async Task CheckSqliteWindowAsync(string DirectoryPath)
    {
        string Workspace = Directory.CreateDirectory(Path.Combine(DirectoryPath, "sqlite-window")).FullName;
        string FilePath = Program.WriteSqliteFixture(Workspace);
        string InvalidPath = Path.Combine(Workspace, "invalid.db");
        await File.WriteAllTextAsync(InvalidPath, "This file does not contain a SQLite database.");
        string SettingsPath = Path.Combine(Workspace, "connection.json");
        int Confirmations = 0;
        bool ApproveSql = false;
        bool ApproveTransaction = false;
        bool AllowRelease = false;
        int ReleaseWarnings = 0;
        var Window = CreateWindow(SettingsPath, () =>
        {
            Confirmations++;
            return ApproveSql;
        }, ConfirmEndTransaction: _ => ApproveTransaction, ConfirmReleaseTransactions: _ =>
        {
            ReleaseWarnings++;
            return AllowRelease;
        });
        try
        {
            Window.Show();
            await OpenConnectDialogAsync(Window, async Dialog =>
            {
                Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.Sqlite);
                Program.Check(Dialog.FileInput.IsVisible && !Dialog.HostInput.IsVisible, "SQLite should open through the file picker.");
                Dialog.FileInput.Text = InvalidPath;
                Click(Dialog.SubmitButton);
                await WaitUntilAsync(() => !Dialog.IsVisible || Dialog.SubmitButton.IsEnabled, "The invalid SQLite file did not finish opening.");
                Program.Check(Dialog.IsVisible && Dialog.ValidationText.IsVisible &&
                    Dialog.ValidationText.Text.Contains("not a database", StringComparison.OrdinalIgnoreCase) &&
                    Dialog.FileInput.Text == InvalidPath && Dialog.FileInput.IsEnabled && !File.Exists(SettingsPath),
                    "A failed connection should display the database error, retain the input, and allow retrying in the same dialog.");
                Dialog.FileInput.Text = FilePath;
                Click(Dialog.SubmitButton);
            });
            var Query = GetActiveQuery(Window);
            await WaitUntilAsync(() => Query.Server?.Engine == DatabaseEngine.Sqlite &&
                MainWindow.ExecuteQueryCommand.CanExecute(null, Window), "The SQLite file did not open.");
            await CheckExplorerSearchAsync(Window, Query, FilePath);
            var Tree = Find<TreeView>(Window, "ObjectTree");
            var Root = GetChildContainer(Window, Tree, 0);
            var Databases = GetChildContainer(Window, Root, 0);
            var Database = GetChildContainer(Window, Databases, 0);
            Database.IsExpanded = true;
            await WaitUntilAsync(() => Database.DataContext is ExplorerNode { NeedsLoad: false }, "SQLite objects did not load.");
            Program.Check(Database.Items.OfType<ExplorerNode>().Select(Node => Node.Kind).SequenceEqual(
                [ExplorerNodeKind.TablesFolder, ExplorerNodeKind.ViewsFolder]), "SQLite should list tables and views under its file.");
            var Tables = GetChildContainer(Window, Database, 0);
            Tables.IsExpanded = true;
            var Table = GetChildContainer(Window, Tables, 0);
            var Row = GetNodeRow(Window, Table);
            var Menu = Row.ContextMenu!;
            var Action = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Tag, "TablePreview"));
            await ClickContextActionAsync(Window, Row, Menu, Menu.Items.IndexOf(Action));
            var Preview = GetActiveQuery(Window);
            await WaitUntilAsync(() => Preview.Operation is null && Preview.HasResults, "SQLite preview did not reach the grid.");
            var Result = (ResultView)GetResultTabs(Preview).Single().Tag;
            Program.Check(Preview != Query && Preview.Editor.Text == "SELECT * FROM \"main\".\"Order \"\"Items\" LIMIT 100;" &&
                Result.FirstPage.Count == 2, "SQLite should preview the selected table with the correct identifier quoting and limit.");

            Preview.Editor.Text = "SELECT * FROM main.\"Order \"\"Items\" WHERE ";
            Preview.Editor.CaretIndex = Preview.Editor.Text.Length;
            await Preview.Editor.RequestCompletionAsync();
            Program.Check(Preview.Editor.Suggestions.Any(Item => Item.InsertText == "\"Label\""),
                "SQLite should complete columns for a table qualified with main.");
            Preview.Editor.ResetCompletion();

            const string Script = "SELECT 'before; skipped';\nSELECT 42 AS current_statement;\nSELECT 'after; skipped';";
            Preview.Editor.Text = Script;
            Preview.Editor.CaretIndex = Script.IndexOf("42", StringComparison.Ordinal);
            Program.Check(MainWindow.RunCurrentStatementCommand.CanExecute(null, Window),
                "The connected SQLite tab should support Run Current Statement.");
            MainWindow.RunCurrentStatementCommand.Execute(null, Window);
            await WaitUntilAsync(() => Preview.Operation is null && GetResultTabs(Preview) is [{ Tag: ResultView Current }] &&
                Current != Result && Current.FirstPage.Count == 1, "The current statement did not finish in the grid.");
            var StatementResult = (ResultView)GetResultTabs(Preview).Single().Tag;
            Program.Check(StatementResult.FirstPage[0][0] == "42",
                "Run Current Statement should execute only the statement at the caret.");
            Preview.Editor.Text = "SELECT 12 AS bounded;";
            MainWindow.RunPreviewCommand.Execute(null, Window);
            await WaitUntilAsync(() => Preview.Operation is null && Preview.Messages.Text.Contains("Run Preview applied", StringComparison.Ordinal),
                "The SQLite preview command must execute a bounded SELECT.");
            Program.Check(((ResultGridRow)Preview.ResultsGrid.Items[0])[0] == "12" && Preview.Editor.Text == "SELECT 12 AS bounded;",
                "Run Preview must leave the user's editor text in place.");

            const string InvalidSelection = "SELECT 'before'; SELECT '😀';\r\nSELECT 42 + FROM fixture;";
            Preview.Editor.Text = InvalidSelection;
            int SelectionStart = InvalidSelection.IndexOf("SELECT '😀'", StringComparison.Ordinal);
            Preview.Editor.Select(SelectionStart, InvalidSelection.Length - SelectionStart);
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Preview.Operation is null && Preview.Messages.Text.Contains("syntax error", StringComparison.Ordinal),
                "The selected SQLite script did not report its syntax error.");
            Program.Check(Preview.Editor.SyntaxErrorRange == new SqlTextSpan(InvalidSelection.IndexOf("FROM", StringComparison.Ordinal), 4) &&
                Preview.Editor.SelectionStart == SelectionStart && Preview.HasResults,
                "A later SQLite statement must underline the offending token in the original selection and retain earlier results.");
            var ExecutionDiagnostic = Preview.Editor.SyntaxDiagnostic!.Value;
            Program.Check(ExecutionDiagnostic.Message.Contains("syntax error", StringComparison.Ordinal) &&
                Preview.Messages.Text.Contains(ExecutionDiagnostic.Message, StringComparison.Ordinal),
                "An executed query should expose the database error text on the underline.");
            await CheckSyntaxHoverAsync(Preview.Editor, ExecutionDiagnostic.Message);
            await WaitUntilAsync(() => AdornerLayer.GetAdornerLayer(Preview.Editor)?.GetAdorners(Preview.Editor)?.Any(Adorner =>
                VisualTreeHelper.GetChildrenCount(Adorner) == 1 && VisualTreeHelper.GetChild(Adorner, 0) is DrawingVisual Visual &&
                Visual.Drawing.Children.OfType<DrawingGroup>().SelectMany(Group => Group.Children).OfType<GeometryDrawing>().Any(Drawing =>
                    Drawing.Pen?.Brush is SolidColorBrush ErrorBrush && ErrorBrush.Color == ((SolidColorBrush)Preview.FindResource("Danger")).Color)) == true,
                "The syntax adorner did not draw an error underline.");
            Preview.Editor.Text = "SELECT missing_column;";
            Program.Check(Preview.Editor.SyntaxErrorRange is null, "Editing SQL must clear its error underline.");
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Preview.Operation is null && Preview.Messages.Text.Contains("no such column", StringComparison.Ordinal),
                "SQLite did not report the missing column.");
            Program.Check(Preview.Editor.SyntaxErrorRange is null, "A missing column should not be highlighted as a syntax error.");

            await ExecuteAsync(Window, Preview, "CREATE TEMP TABLE guarded (id int); INSERT INTO guarded VALUES (1), (2);");
            await ExecuteAsync(Window, Preview, "DELETE FROM `guarded` WHERE id = 1 RETURNING id;");
            Program.Check(Confirmations == 0, "A filtered SQLite DELETE should run directly.");

            Preview.Editor.Text = "SELECT 1; DELETE FROM `guarded`;";
            Preview.Editor.CaretIndex = Preview.Editor.Text.IndexOf("DELETE", StringComparison.Ordinal);
            MainWindow.RunCurrentStatementCommand.Execute(null, Window);
            await WaitUntilAsync(() => Confirmations == 1 && Preview.Activity == "Execution cancelled",
                "Run Current Statement must ask before deleting all rows.");

            Preview.Editor.Text = "SELECT id FROM `guarded`; DROP TABLE `guarded`;";
            Preview.Editor.Select(0, "SELECT id FROM `guarded`;".Length);
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Preview.Operation is null && Preview.Activity == "Completed",
                "Executing a selection must check only the submitted SQL.");
            Program.Check(Confirmations == 1 && ((ResultGridRow)Preview.ResultsGrid.Items[0])[0] == "2",
                "Declining a DELETE must leave the row available to the selected SELECT.");

            Preview.Editor.Select(0, 0);
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Confirmations == 2 && Preview.Activity == "Execution cancelled",
                "A batch with a DROP after a backtick-quoted identifier must prompt before execution.");
            await ExecuteAsync(Window, Preview, "SELECT COUNT(*) FROM guarded;");
            Program.Check(((ResultGridRow)Preview.ResultsGrid.Items[0])[0] == "1", "Declining DROP must preserve the table.");

            ApproveSql = true;
            await ExecuteAsync(Window, Preview, "DROP TABLE guarded;");
            await ExecuteAsync(Window, Preview, "SELECT COUNT(*) FROM sqlite_temp_master WHERE name = 'guarded';");
            Program.Check(Confirmations == 3 && ((ResultGridRow)Preview.ResultsGrid.Items[0])[0] == "0",
                "Approving a DROP must let the statement execute.");

            await ExecuteAsync(Window, Preview, "CREATE TEMP TABLE tx_test (id int); SAVEPOINT starting; INSERT INTO tx_test VALUES (1); SELECT id FROM tx_test;");
            Program.Check(Preview.TransactionStatus.Text == "Transaction open" &&
                MainWindow.CommitTransactionCommand.CanExecute(null, Window) && MainWindow.RollbackTransactionCommand.CanExecute(null, Window),
                "A SQLite savepoint must open a transaction and enable both actions.");
            string Sql = Preview.Editor.Text;
            var BeforeRollback = GetResultTabs(Preview).Single().Tag;
            MainWindow.CloseQueryCommand.Execute(null, Window);
            Program.Check(ReleaseWarnings == 1 && Preview.Transaction == TransactionState.Open,
                "Closing must offer to keep the tab and its open transaction.");
            MainWindow.RollbackTransactionCommand.Execute(null, Window);
            Program.Check(Preview.Transaction == TransactionState.Open, "Declining rollback must leave the transaction open.");

            var Tabs = Find<TabControl>(Window, "QueryTabs");
            Tabs.SelectedItem = Tabs.Items.OfType<TabItem>().Single(Tab => ReferenceEquals(Tab.Content, Query));
            Program.Check(Query.TransactionStatus.Text == "No open transaction" &&
                !MainWindow.RollbackTransactionCommand.CanExecute(null, Window), "The other tab must keep its own transaction state.");
            Tabs.SelectedItem = Tabs.Items.OfType<TabItem>().Single(Tab => ReferenceEquals(Tab.Content, Preview));

            ApproveTransaction = true;
            MainWindow.RollbackTransactionCommand.Execute(null, Window);
            await WaitUntilAsync(() => Preview.Operation is null && Preview.Activity == "Rollback completed", "SQLite UI rollback did not finish.");
            Program.Check(Preview.TransactionStatus.Text == "No open transaction" && Preview.Editor.Text == Sql &&
                ReferenceEquals(GetResultTabs(Preview).Single().Tag, BeforeRollback) &&
                ((ResultView)BeforeRollback).StaleNotice == "Transaction rolled back.",
                "Rolling back must label existing results as stale while preserving the query.");
            await ExecuteAsync(Window, Preview, "SELECT COUNT(*) FROM tx_test;");
            Program.Check(((ResultGridRow)Preview.ResultsGrid.Items[0])[0] == "0", "Rollback must remove the pending row.");
            await ExecuteAsync(Window, Preview, "SELECT COUNT(*) FROM tx_test; BEGIN; INSERT INTO tx_test VALUES (9); SELECT id FROM tx_test; ROLLBACK; SELECT COUNT(*) FROM tx_test;");
            var ScriptResults = GetResultTabs(Preview).Select(Tab => (ResultView)Tab.Tag).ToArray();
            Program.Check(ScriptResults is [var Before, var RolledBack, var Afterwards] && !Before.EditsRequireRefresh &&
                RolledBack.FirstPage.Single()[0] == "9" &&
                RolledBack.EditsRequireRefresh && RolledBack.StaleNotice is not null &&
                Afterwards.FirstPage.Single()[0] == "0" && !Afterwards.EditsRequireRefresh,
                "Only result sets preceding a SQLite script rollback should require a refresh.");
            await ExecuteAsync(Window, Preview, "BEGIN; INSERT INTO tx_test VALUES (2);");
            Preview.Editor.Text = "SELECT id FROM missing_transaction_table;";
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Preview.Operation is null && Preview.Activity == "Operation failed", "The invalid SQLite query did not fail.");
            Program.Check(Preview.TransactionStatus.Text == "Transaction open", "A failed SQLite statement can leave the transaction open.");
            MainWindow.CommitTransactionCommand.Execute(null, Window);
            await WaitUntilAsync(() => Preview.Operation is null && Preview.Activity == "Commit completed", "SQLite UI commit did not finish.");
            Program.Check(Preview.TransactionStatus.Text == "No open transaction" &&
                !MainWindow.CommitTransactionCommand.CanExecute(null, Window), "Commit must close the transaction and disable its actions.");
            await ExecuteAsync(Window, Preview, "SELECT id FROM tx_test;");
            Program.Check(((ResultGridRow)Preview.ResultsGrid.Items[0])[0] == "2", "Commit must preserve the pending row.");
        }
        finally
        {
            AllowRelease = true;
            await CloseAsync(Window);
        }
        Console.WriteLine("PASS SQLite file picker, Object Explorer, preview, completion, current statements, SAFE UPDATES, and transaction controls");
    }

    internal static async Task CheckPostgreSqlWindowAsync(NpgsqlConnectionStringBuilder Fixture, string Schema, string? OtherDatabase)
    {
        var DirectoryPath = Directory.CreateTempSubdirectory("sqlworkbay-postgresql-window-");
        var Window = CreateWindow(Path.Combine(DirectoryPath.FullName, "connection.json"), ConfirmEndTransaction: _ => true);
        try
        {
            Window.Show();
            await OpenConnectDialogAsync(Window, Dialog =>
            {
                Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.PostgreSql);
                Program.Check(Dialog.PortInput.Text == "5432" && Dialog.DisableTlsOption.Visibility == Visibility.Visible,
                    "The PostgreSQL picker should expose the default port and its TLS options.");
                Dialog.HostInput.Text = Fixture.Host;
                Dialog.PortInput.Text = Fixture.Port.ToString(CultureInfo.InvariantCulture);
                Dialog.UserInput.Text = Fixture.Username;
                Dialog.PasswordInput.Password = Fixture.Password;
                Dialog.DatabaseInput.Text = Fixture.Database;
                Dialog.CaInput.Text = Fixture.RootCertificate;
                Dialog.TlsInput.SelectedIndex = Fixture.SslMode switch
                {
                    SslMode.VerifyFull => 0,
                    SslMode.Require => 1,
                    SslMode.Disable => 2,
                    _ => throw new InvalidOperationException("Use SslMode=VerifyFull, Require, or Disable for the PostgreSQL fixture.")
                };
                Click(Dialog.SubmitButton);
            });
            var Query = GetActiveQuery(Window);
            await WaitUntilAsync(() => Query.Server?.Engine == DatabaseEngine.PostgreSql &&
                MainWindow.ExecuteQueryCommand.CanExecute(null, Window), "PostgreSQL connection did not reach the query tab.");
            Program.Check(Query.Database == Fixture.Database && !MainWindow.ExplainQueryCommand.CanExecute(null, Window),
                "The PostgreSQL connection should select the configured database and expose only basic tools.");

            var Tree = Find<TreeView>(Window, "ObjectTree");
            var Root = GetChildContainer(Window, Tree, 0);
            var Databases = GetChildContainer(Window, Root, 0);
            var Database = FindDatabase(Window, Databases, Fixture.Database!);
            Database.IsExpanded = true;
            await WaitUntilAsync(() => Database.DataContext is ExplorerNode { NeedsLoad: false }, "PostgreSQL schemas did not load.");
            var SchemaNode = ((ExplorerNode)Database.DataContext).Children.Single(Node => Node.Name == Schema);
            Program.Check(SchemaNode.Children.SelectMany(Node => Node.Children).Select(Node => Node.Name)
                .Order(StringComparer.Ordinal).SequenceEqual(["Order Items", "Recent Orders"]),
                "PostgreSQL should show the fixture table and view under their schema.");

            var Search = Find<TextBox>(Window, "ExplorerSearchInput");
            Search.Text = "AY IdX l";
            await WaitUntilAsync(() => Find<TextBlock>(Window, "ExplorerSearchStatus").Text == "1 match",
                "Object Explorer did not find the PostgreSQL index by a case-insensitive substring.");
            Search.Clear();

            Query.Editor.Text = "SELECT * FROM ";
            Query.Editor.CaretIndex = Query.Editor.Text.Length;
            await Query.Editor.RequestCompletionAsync();
            Program.Check(Query.Editor.Suggestions.Any(Item => Item.InsertText == $"\"{Schema}\".\"Order Items\"") &&
                Query.Editor.Suggestions.All(Item => Item.Detail != "Database"),
                "PostgreSQL should complete table names within the tab's database.");
            Query.Editor.ResetCompletion();

            string Table = PostgreSqlEditorLanguage.QualifiedName(new DatabaseObject(Schema, "Order Items", DatabaseObjectKind.Table));
            Query.Editor.Text = $"SELECT * FROM {Table} WHERE ";
            Query.Editor.CaretIndex = Query.Editor.Text.Length;
            await Query.Editor.RequestCompletionAsync();
            Program.Check(Query.Editor.Suggestions.Any(Item => Item.InsertText == "\"Item ID\""),
                "PostgreSQL should offer columns for a schema-qualified table.");
            Query.Editor.ResetCompletion();
            Query.Editor.Text = $"SELECT * FROM {Table};";
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Query.Operation is null && Query.HasResults, "PostgreSQL results did not reach the grid.");
            var Result = (ResultView)GetResultTabs(Query).Single().Tag;
            Program.Check(Result.FirstPage.Count == 1 && Result.FirstPage[0][0] == "42",
                "The query tab should display the PostgreSQL result.");

            await ExecuteAsync(Window, Query, "BEGIN ISOLATION LEVEL REPEATABLE READ;");
            Program.Check(Query.Transaction == TransactionState.Open, "PostgreSQL must report a transaction before it reads any rows.");
            await ExecuteAsync(Window, Query, "SET TRANSACTION READ ONLY;");
            Query.Editor.Text = "SELECT 1 / 0;";
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Query.Operation is null && Query.Transaction == TransactionState.RollbackOnly,
                "PostgreSQL must report a failed transaction.");
            Program.Check(!MainWindow.CommitTransactionCommand.CanExecute(null, Window) &&
                MainWindow.RollbackTransactionCommand.CanExecute(null, Window), "Only rollback should be available on a failed transaction.");
            MainWindow.RollbackTransactionCommand.Execute(null, Window);
            await WaitUntilAsync(() => Query.Operation is null && Query.Transaction == TransactionState.None,
                "PostgreSQL rollback must clear the failed transaction state.");

            if (!string.IsNullOrWhiteSpace(OtherDatabase))
            {
                var Previous = Query.Session!;
                Find<ComboBox>(Window, "ActiveDatabaseBox").SelectedItem = OtherDatabase;
                await WaitUntilAsync(() => Query.Operation is null && Query.Database == OtherDatabase,
                    "Switching PostgreSQL databases did not open the target database.");
                Program.Check(Query.Session != Previous && !Previous.IsConnected,
                    "Switching PostgreSQL databases should replace the tab's session.");
            }
        }
        finally
        {
            if (Window.IsVisible)
            {
                await CloseAsync(Window);
            }
            DirectoryPath.Delete(recursive: true);
        }
        Console.WriteLine("PASS PostgreSQL connection, schemas, index search, completion, result grid, and configured database switch");
    }
}
