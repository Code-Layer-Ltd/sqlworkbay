using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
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
        string[] guarded =
        [
            "DELETE FROM ONLY t USING u;",
            "WITH c AS (SELECT * FROM t WHERE k = 1) DELETE FROM t;",
            "WITH deleted AS (DELETE FROM t RETURNING k) SELECT * FROM deleted;",
            "TRUNCATE t RESTART IDENTITY;",
            "SELECT $$DROP TABLE ignored$$; DROP TABLE t CASCADE;",
            "EXPLAIN ANALYZE UPDATE t SET k = 1;",
            "EXPLAIN (VERBOSE, ANALYZE) DELETE FROM t;",
        ];
        string[] allowed =
        [
            "DELETE FROM ONLY t USING u WHERE u.k = t.k RETURNING t.k;",
            "WITH c AS MATERIALIZED (SELECT 1) DELETE FROM t WHERE k = 1;",
            "WITH deleted AS (DELETE FROM t WHERE k = 1 RETURNING k) SELECT * FROM deleted;",
            "WITH delete AS (SELECT 1) SELECT * FROM delete;",
            "/* DELETE FROM t; */ SELECT $$DROP TABLE ignored$$;",
            "EXPLAIN (ANALYZE FALSE) DELETE FROM t;",
        ];
        foreach (string sql in guarded)
        {
            Check(PostgreSqlEditorLanguage.RequiresConfirmation(sql), $"A destructive PostgreSQL statement escaped confirmation: {sql}");
        }
        foreach (string sql in allowed)
        {
            Check(!PostgreSqlEditorLanguage.RequiresConfirmation(sql), $"An unrelated or filtered PostgreSQL statement triggered confirmation: {sql}");
        }
        Console.WriteLine("PASS PostgreSQL SAFE UPDATES SQL analysis");
    }

    private static async Task CheckPostgreSqlAsync()
    {
        string connectionString = Environment.GetEnvironmentVariable("SQLWORKBAY_POSTGRESQL_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException("Set SQLWORKBAY_POSTGRESQL_TEST_CONNECTION_STRING to a disposable PostgreSQL fixture.");
        var fixture = new NpgsqlConnectionStringBuilder(connectionString);
        string? otherDatabase = Environment.GetEnvironmentVariable("SQLWORKBAY_POSTGRESQL_TEST_OTHER_DATABASE");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(timeout.Token);
        string schema = "sqlworkbay_smoke_" + Guid.NewGuid().ToString("N");
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = $"""
                CREATE SCHEMA "{schema}";
                CREATE TABLE "{schema}"."Order Items" ("Item ID" bigint, label text);
                CREATE INDEX "Workbay idx label" ON "{schema}"."Order Items" (label);
                INSERT INTO "{schema}"."Order Items" VALUES (42, 'first');
                CREATE VIEW "{schema}"."Recent Orders" AS SELECT label FROM "{schema}"."Order Items";
                """;
            await setup.ExecuteNonQueryAsync(timeout.Token);
        }

        try
        {
            fixture.Database = connection.Database;
            await WindowChecks.CheckPostgreSqlWindowAsync(fixture, schema, otherDatabase);
        }
        finally
        {
            await using var cleanup = connection.CreateCommand();
            cleanup.CommandText = $"""DROP SCHEMA IF EXISTS "{schema}" CASCADE;""";
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}

internal static partial class WindowChecks
{
    private static async Task CheckSqliteWindowAsync(string directory)
    {
        string workspace = Directory.CreateDirectory(Path.Combine(directory, "sqlite-window")).FullName;
        string path = Program.WriteSqliteFixture(workspace);
        string invalidPath = Path.Combine(workspace, "invalid.db");
        await File.WriteAllTextAsync(invalidPath, "This file does not contain a SQLite database.");
        string settingsPath = Path.Combine(workspace, "connection.json");
        int confirmations = 0;
        bool approveSql = false;
        bool approveTransaction = false;
        var window = CreateWindow(settingsPath, () =>
        {
            confirmations++;
            return approveSql;
        }, confirmEndTransaction: _ => approveTransaction);
        try
        {
            window.Show();
            await OpenConnectDialogAsync(window, async dialog =>
            {
                dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.Sqlite);
                Program.Check(dialog.FileInput.IsVisible && !dialog.HostInput.IsVisible, "SQLite should open through the file picker.");
                dialog.FileInput.Text = invalidPath;
                Click(dialog.SubmitButton);
                await WaitUntilAsync(() => !dialog.IsVisible || dialog.SubmitButton.IsEnabled, "The invalid SQLite file did not finish opening.");
                Program.Check(dialog.IsVisible && dialog.ValidationText.IsVisible &&
                    dialog.ValidationText.Text.Contains("not a database", StringComparison.OrdinalIgnoreCase) &&
                    dialog.FileInput.Text == invalidPath && dialog.FileInput.IsEnabled && !File.Exists(settingsPath),
                    "A failed connection should display the database error, retain the input, and allow retrying in the same dialog.");
                dialog.FileInput.Text = path;
                Click(dialog.SubmitButton);
            });
            var query = GetActiveQuery(window);
            await WaitUntilAsync(() => query.Server?.Engine == DatabaseEngine.Sqlite &&
                MainWindow.ExecuteQueryCommand.CanExecute(null, window), "The SQLite file did not open.");
            await CheckExplorerSearchAsync(window, query, path);
            var tree = Find<TreeView>(window, "ObjectTree");
            var root = GetChildContainer(window, tree, 0);
            var databases = GetChildContainer(window, root, 0);
            var database = GetChildContainer(window, databases, 0);
            database.IsExpanded = true;
            await WaitUntilAsync(() => database.DataContext is ExplorerNode { NeedsLoad: false }, "SQLite objects did not load.");
            Program.Check(database.Items.OfType<ExplorerNode>().Select(node => node.Kind).SequenceEqual(
                [ExplorerNodeKind.TablesFolder, ExplorerNodeKind.ViewsFolder]), "SQLite should list tables and views under its file.");
            var tables = GetChildContainer(window, database, 0);
            tables.IsExpanded = true;
            var table = GetChildContainer(window, tables, 0);
            var row = GetNodeRow(window, table);
            var menu = row.ContextMenu!;
            var action = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "TablePreview"));
            await ClickContextActionAsync(window, row, menu, menu.Items.IndexOf(action));
            var preview = GetActiveQuery(window);
            await WaitUntilAsync(() => preview.Operation is null && preview.HasResults, "SQLite preview did not reach the grid.");
            var result = (ResultView)GetResultTabs(preview).Single().Tag;
            Program.Check(preview != query && preview.Editor.Text == "SELECT * FROM \"main\".\"Order \"\"Items\" LIMIT 100;" &&
                result.FirstPage.Count == 2, "SQLite should preview the selected table with the correct identifier quoting and limit.");

            preview.Editor.Text = "SELECT * FROM main.\"Order \"\"Items\" WHERE ";
            preview.Editor.CaretIndex = preview.Editor.Text.Length;
            await preview.Editor.RequestCompletionAsync();
            Program.Check(preview.Editor.Suggestions.Any(item => item.InsertText == "\"Label\""),
                "SQLite should complete columns for a table qualified with main.");
            preview.Editor.ResetCompletion();

            const string script = "SELECT 'before; skipped';\nSELECT 42 AS current_statement;\nSELECT 'after; skipped';";
            preview.Editor.Text = script;
            preview.Editor.CaretIndex = script.IndexOf("42", StringComparison.Ordinal);
            Program.Check(MainWindow.RunCurrentStatementCommand.CanExecute(null, window),
                "The connected SQLite tab should support Run Current Statement.");
            MainWindow.RunCurrentStatementCommand.Execute(null, window);
            await WaitUntilAsync(() => preview.Operation is null && GetResultTabs(preview) is [{ Tag: ResultView current }] &&
                current != result && current.FirstPage.Count == 1, "The current statement did not finish in the grid.");
            var statementResult = (ResultView)GetResultTabs(preview).Single().Tag;
            Program.Check(statementResult.FirstPage[0][0] == "42",
                "Run Current Statement should execute only the statement at the caret.");

            await ExecuteAsync(window, preview, "CREATE TEMP TABLE guarded (id int); INSERT INTO guarded VALUES (1), (2);");
            await ExecuteAsync(window, preview, "DELETE FROM `guarded` WHERE id = 1 RETURNING id;");
            Program.Check(confirmations == 0, "A filtered SQLite DELETE should run directly.");

            preview.Editor.Text = "SELECT 1; DELETE FROM `guarded`;";
            preview.Editor.CaretIndex = preview.Editor.Text.IndexOf("DELETE", StringComparison.Ordinal);
            MainWindow.RunCurrentStatementCommand.Execute(null, window);
            await WaitUntilAsync(() => confirmations == 1 && preview.Activity == "Execution cancelled",
                "Run Current Statement must ask before deleting all rows.");

            preview.Editor.Text = "SELECT id FROM `guarded`; DROP TABLE `guarded`;";
            preview.Editor.Select(0, "SELECT id FROM `guarded`;".Length);
            MainWindow.ExecuteQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => preview.Operation is null && preview.Activity == "Completed",
                "Executing a selection must check only the submitted SQL.");
            Program.Check(confirmations == 1 && ((ResultGridRow)preview.ResultsGrid.Items[0])[0] == "2",
                "Declining a DELETE must leave the row available to the selected SELECT.");

            preview.Editor.Select(0, 0);
            MainWindow.ExecuteQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => confirmations == 2 && preview.Activity == "Execution cancelled",
                "A batch with a DROP after a backtick-quoted identifier must prompt before execution.");
            await ExecuteAsync(window, preview, "SELECT COUNT(*) FROM guarded;");
            Program.Check(((ResultGridRow)preview.ResultsGrid.Items[0])[0] == "1", "Declining DROP must preserve the table.");

            approveSql = true;
            await ExecuteAsync(window, preview, "DROP TABLE guarded;");
            await ExecuteAsync(window, preview, "SELECT COUNT(*) FROM sqlite_temp_master WHERE name = 'guarded';");
            Program.Check(confirmations == 3 && ((ResultGridRow)preview.ResultsGrid.Items[0])[0] == "0",
                "Approving a DROP must let the statement execute.");

            await ExecuteAsync(window, preview, "CREATE TEMP TABLE tx_test (id int); SAVEPOINT starting; INSERT INTO tx_test VALUES (1); SELECT id FROM tx_test;");
            Program.Check(preview.TransactionStatus.Text == "Transaction open" &&
                MainWindow.CommitTransactionCommand.CanExecute(null, window) && MainWindow.RollbackTransactionCommand.CanExecute(null, window),
                "A SQLite savepoint must open a transaction and enable both actions.");
            string sql = preview.Editor.Text;
            var beforeRollback = GetResultTabs(preview).Single().Tag;
            MainWindow.RollbackTransactionCommand.Execute(null, window);
            Program.Check(preview.Transaction == TransactionState.Open, "Declining rollback must leave the transaction open.");

            var tabs = Find<TabControl>(window, "QueryTabs");
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => ReferenceEquals(tab.Content, query));
            Program.Check(query.TransactionStatus.Text == "No open transaction" &&
                !MainWindow.RollbackTransactionCommand.CanExecute(null, window), "The other tab must keep its own transaction state.");
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => ReferenceEquals(tab.Content, preview));

            approveTransaction = true;
            MainWindow.RollbackTransactionCommand.Execute(null, window);
            await WaitUntilAsync(() => preview.Operation is null && preview.Activity == "Rollback completed", "SQLite UI rollback did not finish.");
            Program.Check(preview.TransactionStatus.Text == "No open transaction" && preview.Editor.Text == sql &&
                ReferenceEquals(GetResultTabs(preview).Single().Tag, beforeRollback), "Rolling back must preserve the editor and results.");
            await ExecuteAsync(window, preview, "SELECT COUNT(*) FROM tx_test;");
            Program.Check(((ResultGridRow)preview.ResultsGrid.Items[0])[0] == "0", "Rollback must remove the pending row.");
            await ExecuteAsync(window, preview, "BEGIN; INSERT INTO tx_test VALUES (2);");
            preview.Editor.Text = "SELECT id FROM missing_transaction_table;";
            MainWindow.ExecuteQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => preview.Operation is null && preview.Activity == "Operation failed", "The invalid SQLite query did not fail.");
            Program.Check(preview.TransactionStatus.Text == "Transaction open", "A failed SQLite statement can leave the transaction open.");
            MainWindow.CommitTransactionCommand.Execute(null, window);
            await WaitUntilAsync(() => preview.Operation is null && preview.Activity == "Commit completed", "SQLite UI commit did not finish.");
            Program.Check(preview.TransactionStatus.Text == "No open transaction" &&
                !MainWindow.CommitTransactionCommand.CanExecute(null, window), "Commit must close the transaction and disable its actions.");
            await ExecuteAsync(window, preview, "SELECT id FROM tx_test;");
            Program.Check(((ResultGridRow)preview.ResultsGrid.Items[0])[0] == "2", "Commit must preserve the pending row.");
        }
        finally
        {
            await CloseAsync(window);
        }
        Console.WriteLine("PASS SQLite file picker, Object Explorer, preview, completion, current statements, SAFE UPDATES, and transaction controls");
    }

    internal static async Task CheckPostgreSqlWindowAsync(NpgsqlConnectionStringBuilder fixture, string schema, string? otherDatabase)
    {
        var directory = Directory.CreateTempSubdirectory("sqlworkbay-postgresql-window-");
        var window = CreateWindow(Path.Combine(directory.FullName, "connection.json"), confirmEndTransaction: _ => true);
        try
        {
            window.Show();
            await OpenConnectDialogAsync(window, dialog =>
            {
                dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.PostgreSql);
                Program.Check(dialog.PortInput.Text == "5432" && dialog.DisableTlsOption.Visibility == Visibility.Visible,
                    "The PostgreSQL picker should expose the default port and its TLS options.");
                dialog.HostInput.Text = fixture.Host;
                dialog.PortInput.Text = fixture.Port.ToString(CultureInfo.InvariantCulture);
                dialog.UserInput.Text = fixture.Username;
                dialog.PasswordInput.Password = fixture.Password;
                dialog.DatabaseInput.Text = fixture.Database;
                dialog.CaInput.Text = fixture.RootCertificate;
                dialog.TlsInput.SelectedIndex = fixture.SslMode switch
                {
                    SslMode.VerifyFull => 0,
                    SslMode.Require => 1,
                    SslMode.Disable => 2,
                    _ => throw new InvalidOperationException("Use SslMode=VerifyFull, Require, or Disable for the PostgreSQL fixture.")
                };
                Click(dialog.SubmitButton);
            });
            var query = GetActiveQuery(window);
            await WaitUntilAsync(() => query.Server?.Engine == DatabaseEngine.PostgreSql &&
                MainWindow.ExecuteQueryCommand.CanExecute(null, window), "PostgreSQL connection did not reach the query tab.");
            Program.Check(query.Database == fixture.Database && !MainWindow.ExplainQueryCommand.CanExecute(null, window),
                "The PostgreSQL connection should select the configured database and expose only basic tools.");

            var tree = Find<TreeView>(window, "ObjectTree");
            var root = GetChildContainer(window, tree, 0);
            var databases = GetChildContainer(window, root, 0);
            var database = FindDatabase(window, databases, fixture.Database!);
            database.IsExpanded = true;
            await WaitUntilAsync(() => database.DataContext is ExplorerNode { NeedsLoad: false }, "PostgreSQL schemas did not load.");
            var schemaNode = ((ExplorerNode)database.DataContext).Children.Single(node => node.Name == schema);
            Program.Check(schemaNode.Children.SelectMany(node => node.Children).Select(node => node.Name)
                .Order(StringComparer.Ordinal).SequenceEqual(["Order Items", "Recent Orders"]),
                "PostgreSQL should show the fixture table and view under their schema.");

            var search = Find<TextBox>(window, "ExplorerSearchInput");
            search.Text = "AY IdX l";
            await WaitUntilAsync(() => Find<TextBlock>(window, "ExplorerSearchStatus").Text == "1 match",
                "Object Explorer did not find the PostgreSQL index by a case-insensitive substring.");
            search.Clear();

            query.Editor.Text = "SELECT * FROM ";
            query.Editor.CaretIndex = query.Editor.Text.Length;
            await query.Editor.RequestCompletionAsync();
            Program.Check(query.Editor.Suggestions.Any(item => item.InsertText == $"\"{schema}\".\"Order Items\"") &&
                query.Editor.Suggestions.All(item => item.Detail != "Database"),
                "PostgreSQL should complete table names within the tab's database.");
            query.Editor.ResetCompletion();

            string table = PostgreSqlEditorLanguage.QualifiedName(new DatabaseObject(schema, "Order Items", DatabaseObjectKind.Table));
            query.Editor.Text = $"SELECT * FROM {table} WHERE ";
            query.Editor.CaretIndex = query.Editor.Text.Length;
            await query.Editor.RequestCompletionAsync();
            Program.Check(query.Editor.Suggestions.Any(item => item.InsertText == "\"Item ID\""),
                "PostgreSQL should offer columns for a schema-qualified table.");
            query.Editor.ResetCompletion();
            query.Editor.Text = $"SELECT * FROM {table};";
            MainWindow.ExecuteQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => query.Operation is null && query.HasResults, "PostgreSQL results did not reach the grid.");
            var result = (ResultView)GetResultTabs(query).Single().Tag;
            Program.Check(result.FirstPage.Count == 1 && result.FirstPage[0][0] == "42",
                "The query tab should display the PostgreSQL result.");

            await ExecuteAsync(window, query, "BEGIN ISOLATION LEVEL REPEATABLE READ;");
            Program.Check(query.Transaction == TransactionState.Open, "PostgreSQL must report a transaction before it reads any rows.");
            await ExecuteAsync(window, query, "SET TRANSACTION READ ONLY;");
            query.Editor.Text = "SELECT 1 / 0;";
            MainWindow.ExecuteQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => query.Operation is null && query.Transaction == TransactionState.RollbackOnly,
                "PostgreSQL must report a failed transaction.");
            Program.Check(!MainWindow.CommitTransactionCommand.CanExecute(null, window) &&
                MainWindow.RollbackTransactionCommand.CanExecute(null, window), "Only rollback should be available on a failed transaction.");
            MainWindow.RollbackTransactionCommand.Execute(null, window);
            await WaitUntilAsync(() => query.Operation is null && query.Transaction == TransactionState.None,
                "PostgreSQL rollback must clear the failed transaction state.");

            if (!string.IsNullOrWhiteSpace(otherDatabase))
            {
                var previous = query.Session!;
                Find<ComboBox>(window, "ActiveDatabaseBox").SelectedItem = otherDatabase;
                await WaitUntilAsync(() => query.Operation is null && query.Database == otherDatabase,
                    "Switching PostgreSQL databases did not open the target database.");
                Program.Check(query.Session != previous && !previous.IsConnected,
                    "Switching PostgreSQL databases should replace the tab's session.");
            }
        }
        finally
        {
            if (window.IsVisible)
            {
                await CloseAsync(window);
            }
            directory.Delete(recursive: true);
        }
        Console.WriteLine("PASS PostgreSQL connection, schemas, index search, completion, result grid, and configured database switch");
    }
}
