using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckMySqlRoutinesAsync(MySqlCatalog catalog, MySqlConnectionOptions options, CancellationToken token)
    {
        await using var session = await MySqlSession.ConnectAsync(options, token);
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string procedureName = $"Report`_{suffix}";
        string functionName = $"increment_{suffix}";
        string callerName = $"run_report_{suffix}";
        string viewName = $"report_view_{suffix}";
        string tableName = $"report_data_{suffix}";
        string cteName = $"report_cte_{suffix}";
        string procedure = MySqlStatements.QualifiedName(options.Database, procedureName);
        string function = MySqlStatements.QualifiedName(options.Database, functionName);
        string caller = MySqlStatements.QualifiedName(options.Database, callerName);
        string view = MySqlStatements.QualifiedName(options.Database, viewName);
        string table = MySqlStatements.QualifiedName(options.Database, tableName);
        string cte = MySqlStatements.QualifiedName(options.Database, cteName);
        try
        {
            await ExecuteAsync(session, $"""
                CREATE TABLE {table} (id INT);
                CREATE TABLE {cte} (id INT);
                INSERT INTO {table} VALUES (6);
                CREATE FUNCTION {function}(n INT) RETURNS INT DETERMINISTIC NO SQL RETURN n + 1;
                CREATE VIEW {view} AS SELECT {function}(2) AS n;
                SET SESSION sql_mode = 'ANSI_QUOTES,NO_BACKSLASH_ESCAPES';
                CREATE PROCEDURE {procedure}()
                BEGIN
                    WITH {cteName} AS (SELECT id FROM "{tableName}")
                    SELECT "{functionName}"(id) AS n FROM {cteName}
                    WHERE 'FROM {cteName}' <> 'ignored';
                END;
                CREATE PROCEDURE {caller}() CALL {procedure}();
                """, token);
            var procedures = await catalog.ListRoutinesAsync(options.Database, DatabaseObjectKind.Procedure, token);
            var functions = await catalog.ListRoutinesAsync(options.Database, DatabaseObjectKind.Function, token);
            var routine = procedures.Single(item => item.Name == procedureName);
            var scalar = functions.Single(item => item.Name == functionName);
            Check(procedures.All(item => item.Kind == DatabaseObjectKind.Procedure) &&
                (await catalog.ListObjectsAsync(options.Database, token)).All(item => item.Name != procedureName),
                "The routine catalog must keep procedures separate from table and view completion.");

            var definition = await catalog.ReadRoutineDefinitionAsync(routine, scriptChanges: false, token);
            Check(definition.Sql?.Contains($"FROM \"{tableName}\"", StringComparison.Ordinal) == true &&
                definition.Note?.Contains("ANSI_QUOTES", StringComparison.Ordinal) == true,
                $"Read the full server definition and its original SQL mode. {definition.Note}");
            var dependencies = await catalog.ReadRoutineDependenciesAsync(routine, token);
            Check(dependencies.Entries.Any(item => item.Name == tableName && item.Type == "TABLE" && !item.ReferencedBy) &&
                dependencies.Entries.Any(item => item.Name == functionName && item.Type == "FUNCTION" && !item.ReferencedBy) &&
                dependencies.Entries.Any(item => item.Name == callerName && item.Type == "PROCEDURE" && item.ReferencedBy) &&
                dependencies.Entries.All(item => item.Name != cteName),
                $"Dependencies must resolve quoted routine and table references, skip CTEs, and find callers. " +
                $"{dependencies.Note} Returned: {string.Join(", ", dependencies.Entries)}");
            Check((await catalog.ReadRoutineDependenciesAsync(scalar, token)).Entries.Any(item => item.Name == viewName && item.ReferencedBy),
                "MySQL must show views that use the selected function.");

            string draft = (await catalog.ReadRoutineDefinitionAsync(routine, scriptChanges: true, token)).Sql!;
            Check(draft.Contains($"\n-- DROP PROCEDURE {procedure};", StringComparison.Ordinal) &&
                draft.Contains("\n-- SET SESSION sql_mode", StringComparison.Ordinal), "MySQL must leave DROP and the mode change disabled in the draft.");
            string change = draft.Replace("\n-- DROP PROCEDURE", "\nDROP PROCEDURE", StringComparison.Ordinal)
                .Replace("\n-- SET SESSION sql_mode", "\nSET SESSION sql_mode", StringComparison.Ordinal)
                .Replace("(id) AS n", "(id) + 10 AS n", StringComparison.Ordinal);
            await ExecuteAsync(session, change, token);
            await CheckScalarAsync(session, $"CALL {procedure}();", "17", token);
            Console.WriteLine("PASS MySQL routine listing, definitions, dependencies, and edited body script");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ExecuteAsync(session, $"""
                DROP VIEW IF EXISTS {view};
                DROP PROCEDURE IF EXISTS {caller};
                DROP PROCEDURE IF EXISTS {procedure};
                DROP FUNCTION IF EXISTS {function};
                DROP TABLE IF EXISTS {table}, {cte};
                """, cleanup.Token);
        }
    }

    private static async Task CheckSqlServerRoutinesAsync(SqlServerCatalog catalog, SqlServerSession session, string database,
        DatabaseObject table, CancellationToken token)
    {
        await ExecuteAsync(session, $"""
            SET QUOTED_IDENTIFIER OFF;
            GO
            CREATE OR ALTER FUNCTION [sales].[Calculate](@value int) RETURNS int AS
            BEGIN RETURN @value + 1; END;
            GO
            CREATE OR ALTER PROC [sales].[BeforeRename] AS
            BEGIN
                SELECT [sales].[Calculate](id) AS answer FROM {SqlServerLanguage.QualifiedName(table with { Database = null })};
            END;
            """, token);
        var original = new DatabaseObject("sales", "BeforeRename", DatabaseObjectKind.Procedure, database);
        var savedDefinition = await catalog.ReadRoutineDefinitionAsync(original, scriptChanges: false, token);
        await ExecuteAsync(session, """
            EXEC sys.sp_rename N'sales.BeforeRename', N'Report]Now', N'OBJECT';
            GO
            CREATE PROCEDURE [dbo].[ReportCaller] AS EXEC [sales].[Report]]Now];
            GO
            CREATE PROCEDURE [sales].[HiddenRoutine] WITH ENCRYPTION AS SELECT 1;
            """, token);

        var procedures = await catalog.ListRoutinesAsync(database, "sales", DatabaseObjectKind.Procedure, token);
        var routine = procedures.Single(item => item.Name == "Report]Now");
        var function = (await catalog.ListRoutinesAsync(database, "sales", DatabaseObjectKind.Function, token)).Single();
        Check(routine.Database == database && routine.Schema == "sales" && function.Name == "Calculate" &&
            procedures.All(item => item.Name != "ReportCaller" && item.Kind == DatabaseObjectKind.Procedure),
            "Routine folders must keep SQL Server databases, schemas, and kinds separate.");
        var definition = await catalog.ReadRoutineDefinitionAsync(routine, scriptChanges: false, token);
        Check(definition.Sql?.Contains("[sales].[BeforeRename]", StringComparison.Ordinal) == true && definition == savedDefinition,
            "View Definition must show the exact saved SQL even after a rename.");
        var hidden = await catalog.ReadRoutineDefinitionAsync(procedures.Single(item => item.Name == "HiddenRoutine"), scriptChanges: false, token);
        Check(hidden.Sql is null && hidden.Note?.Contains("encrypted", StringComparison.Ordinal) == true,
            "Encrypted routines must explain why the definition is unavailable.");

        var dependencies = await catalog.ReadRoutineDependenciesAsync(routine, token);
        Check(dependencies.Entries.Any(item => item.Name == table.Name && item.Schema == "sales" && !item.ReferencedBy) &&
            dependencies.Entries.Any(item => item.Name == function.Name && !item.ReferencedBy) &&
            dependencies.Entries.Any(item => item.Name == "ReportCaller" && item.Schema == "dbo" && item.ReferencedBy),
            $"SQL Server must report outgoing and incoming dependencies. {dependencies.Note}");

        string script = (await catalog.ReadRoutineDefinitionAsync(routine, scriptChanges: true, token)).Sql!;
        Check(script.Contains($"USE [{database}];", StringComparison.Ordinal) &&
            script.Contains("SET QUOTED_IDENTIFIER OFF;", StringComparison.Ordinal) &&
            script.Contains("ALTER PROC [sales].[Report]]Now]", StringComparison.Ordinal) &&
            !script.Contains("BeforeRename", StringComparison.Ordinal), "The ALTER script must preserve settings and use the current quoted catalog name.");
        await ExecuteAsync(session, script.Replace("AS answer", "+ 10 AS answer", StringComparison.Ordinal), token);
        await CheckScalarAsync(session, "EXEC [sales].[Report]]Now];", "12", token);

        string functionScript = (await catalog.ReadRoutineDefinitionAsync(function, scriptChanges: true, token)).Sql!;
        await ExecuteAsync(session, functionScript.Replace("@value + 1", "@value + 2", StringComparison.Ordinal), token);
        await CheckScalarAsync(session, "EXEC [sales].[Report]]Now];", "13", token);
        Console.WriteLine("PASS SQL Server routine listing, definitions, dependencies, and ALTER scripts");
    }
}

internal static partial class WindowChecks
{
    private static async Task CheckMySqlRoutineExplorerAsync(MainWindow window, QueryPane original, string database)
    {
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string procedureName = $"routine_ui_{suffix}";
        string functionName = $"routine_fn_{suffix}";
        string procedure = MySqlStatements.QualifiedName(database, procedureName);
        string function = MySqlStatements.QualifiedName(database, functionName);
        try
        {
            await ExecuteAsync(window, original, $"""
                CREATE FUNCTION {function}() RETURNS INT DETERMINISTIC NO SQL RETURN 7;
                CREATE PROCEDURE {procedure}() SELECT {function}() AS value;
                """);
            var tree = Find<TreeView>(window, "ObjectTree");
            var server = GetChildContainer(window, tree, 0);
            var databases = GetChildContainer(window, server, 0);
            var schema = FindDatabase(window, databases, database);
            schema.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var schemaNode = (ExplorerNode)schema.DataContext;
            await WaitUntilAsync(() => !schemaNode.NeedsLoad, "The routine fixture database did not load.");
            var procedureFolder = await ExpandRoutineFolderAsync(DatabaseObjectKind.Procedure);
            var functionFolder = await ExpandRoutineFolderAsync(DatabaseObjectKind.Function);
            Program.Check(((ExplorerNode)functionFolder.DataContext).Children.Any(child => child.Item?.Name == functionName),
                "Functions must browse separately from stored procedures.");

            var items = (ExplorerNode)procedureFolder.DataContext;
            int index = items.Children.IndexOf(items.Children.Single(child => child.Item?.Name == procedureName));
            var row = GetNodeRow(window, GetChildContainer(window, procedureFolder, index));
            var menu = row.ContextMenu!;
            var tabs = Find<TabControl>(window, "QueryTabs");
            var originalTab = (TabItem)tabs.SelectedItem;
            var opened = new List<TabItem>();
            try
            {
                await ClickContextActionAsync(window, row, menu, 0);
                await WaitUntilAsync(() => (tabs.SelectedItem as TabItem)?.Content is RoutineInspectorPane,
                    "View Definition did not open a routine inspector.");
                var definitionTab = (TabItem)tabs.SelectedItem;
                opened.Add(definitionTab);
                var definition = (RoutineInspectorPane)definitionTab.Content;
                Program.Check(definition.Definition.IsReadOnly && definition.Definition.Text.Contains(procedureName, StringComparison.Ordinal),
                    "View Definition must display the stored SQL in a read-only workspace tab.");

                await ClickContextActionAsync(window, row, menu, 2);
                await WaitUntilAsync(() => !ReferenceEquals(tabs.SelectedItem, definitionTab),
                    "View Dependencies did not open a workspace tab.");
                var dependencyTab = (TabItem)tabs.SelectedItem;
                opened.Add(dependencyTab);
                var dependencies = (RoutineInspectorPane)dependencyTab.Content;
                Program.Check(dependencies.Dependencies.IsReadOnly && dependencies.Dependencies.Items.Count == 1,
                    "The dependency tab must show the function referenced by the procedure.");

                await ClickContextActionAsync(window, row, menu, 1);
                await WaitUntilAsync(() => (tabs.SelectedItem as TabItem)?.Content is QueryPane,
                    "Script Changes did not open an editable query.");
                var scriptTab = (TabItem)tabs.SelectedItem;
                opened.Add(scriptTab);
                var query = (QueryPane)scriptTab.Content;
                Program.Check(query.Database == database && query.Server == original.Server && !query.Editor.IsReadOnly &&
                    query.Editor.Text.Contains("-- DROP PROCEDURE", StringComparison.Ordinal),
                    "The draft must target the routine's server and schema and leave DROP disabled.");
            }
            finally
            {
                tabs.SelectedItem = originalTab;
                foreach (var tab in opened)
                {
                    MainWindow.CloseQueryCommand.Execute(tab, window);
                    await WaitUntilAsync(() => !tabs.Items.Contains(tab), "The routine workspace tab did not close.");
                }
                tabs.SelectedItem = originalTab;
            }
            Console.WriteLine("PASS Explorer routine folders, definition, dependencies, and script changes");

            async Task<TreeViewItem> ExpandRoutineFolderAsync(DatabaseObjectKind kind)
            {
                var node = schemaNode.Children.Single(child => child.RoutineKind == kind);
                var folder = GetChildContainer(window, schema, schemaNode.Children.IndexOf(node));
                Program.Check(node.NeedsLoad, "Routine metadata must load on expansion.");
                folder.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
                await WaitUntilAsync(() => !node.NeedsLoad, $"The {kind} folder did not load.");
                return folder;
            }
        }
        finally
        {
            await ExecuteAsync(window, original, $"DROP PROCEDURE IF EXISTS {procedure}; DROP FUNCTION IF EXISTS {function};");
        }
    }
}
