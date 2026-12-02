using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckMySqlRoutinesAsync(MySqlCatalog Catalog, MySqlConnectionOptions Options, CancellationToken Token)
    {
        await using var Session = await MySqlSession.ConnectAsync(Options, Token);
        string Suffix = Guid.NewGuid().ToString("N")[..8];
        string ProcedureName = $"Report`_{Suffix}";
        string FunctionName = $"increment_{Suffix}";
        string CallerName = $"run_report_{Suffix}";
        string ViewName = $"report_view_{Suffix}";
        string TableName = $"report_data_{Suffix}";
        string CteName = $"report_cte_{Suffix}";
        string Procedure = MySqlStatements.QualifiedName(Options.Database, ProcedureName);
        string Function = MySqlStatements.QualifiedName(Options.Database, FunctionName);
        string Caller = MySqlStatements.QualifiedName(Options.Database, CallerName);
        string View = MySqlStatements.QualifiedName(Options.Database, ViewName);
        string Table = MySqlStatements.QualifiedName(Options.Database, TableName);
        string Cte = MySqlStatements.QualifiedName(Options.Database, CteName);
        try
        {
            await ExecuteAsync(Session, $"""
                CREATE TABLE {Table} (id INT);
                CREATE TABLE {Cte} (id INT);
                INSERT INTO {Table} VALUES (6);
                CREATE FUNCTION {Function}(n INT) RETURNS INT DETERMINISTIC NO SQL RETURN n + 1;
                CREATE VIEW {View} AS SELECT {Function}(2) AS n;
                SET SESSION sql_mode = 'ANSI_QUOTES,NO_BACKSLASH_ESCAPES';
                CREATE PROCEDURE {Procedure}()
                BEGIN
                    WITH {CteName} AS (SELECT id FROM "{TableName}")
                    SELECT "{FunctionName}"(id) AS n FROM {CteName}
                    WHERE 'FROM {CteName}' <> 'ignored';
                END;
                CREATE PROCEDURE {Caller}() CALL {Procedure}();
                """, Token);
            var Procedures = await Catalog.ListRoutinesAsync(Options.Database, DatabaseObjectKind.Procedure, Token);
            var Functions = await Catalog.ListRoutinesAsync(Options.Database, DatabaseObjectKind.Function, Token);
            var Routine = Procedures.Single(Item => Item.Name == ProcedureName);
            var Scalar = Functions.Single(Item => Item.Name == FunctionName);
            Check(Procedures.All(Item => Item.Kind == DatabaseObjectKind.Procedure) &&
                (await Catalog.ListObjectsAsync(Options.Database, Token)).All(Item => Item.Name != ProcedureName),
                "The routine catalog must keep procedures separate from table and view completion.");

            var Definition = await Catalog.ReadRoutineDefinitionAsync(Routine, ScriptChanges: false, Token);
            Check(Definition.Sql?.Contains($"FROM \"{TableName}\"", StringComparison.Ordinal) == true &&
                Definition.Note?.Contains("ANSI_QUOTES", StringComparison.Ordinal) == true,
                $"Read the full server definition and its original SQL mode. {Definition.Note}");
            var Dependencies = await Catalog.ReadRoutineDependenciesAsync(Routine, Token);
            Check(Dependencies.Entries.Any(Item => Item.Name == TableName && Item.Type == "TABLE" && !Item.ReferencedBy) &&
                Dependencies.Entries.Any(Item => Item.Name == FunctionName && Item.Type == "FUNCTION" && !Item.ReferencedBy) &&
                Dependencies.Entries.Any(Item => Item.Name == CallerName && Item.Type == "PROCEDURE" && Item.ReferencedBy) &&
                Dependencies.Entries.All(Item => Item.Name != CteName),
                $"Dependencies must resolve quoted routine and table references, skip CTEs, and find callers. " +
                $"{Dependencies.Note} Returned: {string.Join(", ", Dependencies.Entries)}");
            Check((await Catalog.ReadRoutineDependenciesAsync(Scalar, Token)).Entries.Any(Item => Item.Name == ViewName && Item.ReferencedBy),
                "MySQL must show views that use the selected function.");

            string Draft = (await Catalog.ReadRoutineDefinitionAsync(Routine, ScriptChanges: true, Token)).Sql!;
            Check(Draft.Contains($"\n-- DROP PROCEDURE {Procedure};", StringComparison.Ordinal) &&
                Draft.Contains("\n-- SET SESSION sql_mode", StringComparison.Ordinal), "MySQL must leave DROP and the mode change disabled in the draft.");
            string Change = Draft.Replace("\n-- DROP PROCEDURE", "\nDROP PROCEDURE", StringComparison.Ordinal)
                .Replace("\n-- SET SESSION sql_mode", "\nSET SESSION sql_mode", StringComparison.Ordinal)
                .Replace("(id) AS n", "(id) + 10 AS n", StringComparison.Ordinal);
            await ExecuteAsync(Session, Change, Token);
            await CheckScalarAsync(Session, $"CALL {Procedure}();", "17", Token);
            Console.WriteLine("PASS MySQL routine listing, definitions, dependencies, and edited body script");
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ExecuteAsync(Session, $"""
                DROP VIEW IF EXISTS {View};
                DROP PROCEDURE IF EXISTS {Caller};
                DROP PROCEDURE IF EXISTS {Procedure};
                DROP FUNCTION IF EXISTS {Function};
                DROP TABLE IF EXISTS {Table}, {Cte};
                """, Cleanup.Token);
        }
    }

    private static async Task CheckSqlServerRoutinesAsync(SqlServerCatalog Catalog, SqlServerSession Session, string TargetDatabase,
        DatabaseObject Table, CancellationToken Token)
    {
        await ExecuteAsync(Session, $"""
            SET QUOTED_IDENTIFIER OFF;
            GO
            CREATE OR ALTER FUNCTION [sales].[Calculate](@value int) RETURNS int AS
            BEGIN RETURN @value + 1; END;
            GO
            CREATE OR ALTER PROC [sales].[BeforeRename] AS
            BEGIN
                SELECT [sales].[Calculate](id) AS answer FROM {SqlServerLanguage.QualifiedName(Table with { Database = null })};
            END;
            """, Token);
        var Original = new DatabaseObject("sales", "BeforeRename", DatabaseObjectKind.Procedure, TargetDatabase);
        var SavedDefinition = await Catalog.ReadRoutineDefinitionAsync(Original, ScriptChanges: false, Token);
        await ExecuteAsync(Session, """
            EXEC sys.sp_rename N'sales.BeforeRename', N'Report]Now', N'OBJECT';
            GO
            CREATE PROCEDURE [dbo].[ReportCaller] AS EXEC [sales].[Report]]Now];
            GO
            CREATE PROCEDURE [sales].[HiddenRoutine] WITH ENCRYPTION AS SELECT 1;
            """, Token);

        var Procedures = await Catalog.ListRoutinesAsync(TargetDatabase, "sales", DatabaseObjectKind.Procedure, Token);
        var Routine = Procedures.Single(Item => Item.Name == "Report]Now");
        var Function = (await Catalog.ListRoutinesAsync(TargetDatabase, "sales", DatabaseObjectKind.Function, Token)).Single();
        Check(Routine.Database == TargetDatabase && Routine.Schema == "sales" && Function.Name == "Calculate" &&
            Procedures.All(Item => Item.Name != "ReportCaller" && Item.Kind == DatabaseObjectKind.Procedure),
            "Routine folders must keep SQL Server databases, schemas, and kinds separate.");
        var Definition = await Catalog.ReadRoutineDefinitionAsync(Routine, ScriptChanges: false, Token);
        Check(Definition.Sql?.Contains("[sales].[BeforeRename]", StringComparison.Ordinal) == true && Definition == SavedDefinition,
            "View Definition must show the exact saved SQL even after a rename.");
        var Hidden = await Catalog.ReadRoutineDefinitionAsync(Procedures.Single(Item => Item.Name == "HiddenRoutine"), ScriptChanges: false, Token);
        Check(Hidden.Sql is null && Hidden.Note?.Contains("encrypted", StringComparison.Ordinal) == true,
            "Encrypted routines must explain why the definition is unavailable.");

        var Dependencies = await Catalog.ReadRoutineDependenciesAsync(Routine, Token);
        Check(Dependencies.Entries.Any(Item => Item.Name == Table.Name && Item.Schema == "sales" && !Item.ReferencedBy) &&
            Dependencies.Entries.Any(Item => Item.Name == Function.Name && !Item.ReferencedBy) &&
            Dependencies.Entries.Any(Item => Item.Name == "ReportCaller" && Item.Schema == "dbo" && Item.ReferencedBy),
            $"SQL Server must report outgoing and incoming dependencies. {Dependencies.Note}");

        string Script = (await Catalog.ReadRoutineDefinitionAsync(Routine, ScriptChanges: true, Token)).Sql!;
        Check(Script.Contains($"USE [{TargetDatabase}];", StringComparison.Ordinal) &&
            Script.Contains("SET QUOTED_IDENTIFIER OFF;", StringComparison.Ordinal) &&
            Script.Contains("ALTER PROC [sales].[Report]]Now]", StringComparison.Ordinal) &&
            !Script.Contains("BeforeRename", StringComparison.Ordinal), "The ALTER script must preserve settings and use the current quoted catalog name.");
        await ExecuteAsync(Session, Script.Replace("AS answer", "+ 10 AS answer", StringComparison.Ordinal), Token);
        await CheckScalarAsync(Session, "EXEC [sales].[Report]]Now];", "12", Token);

        string FunctionScript = (await Catalog.ReadRoutineDefinitionAsync(Function, ScriptChanges: true, Token)).Sql!;
        await ExecuteAsync(Session, FunctionScript.Replace("@value + 1", "@value + 2", StringComparison.Ordinal), Token);
        await CheckScalarAsync(Session, "EXEC [sales].[Report]]Now];", "13", Token);
        Console.WriteLine("PASS SQL Server routine listing, definitions, dependencies, and ALTER scripts");
    }
}

internal static partial class WindowChecks
{
    private static async Task CheckMySqlRoutineExplorerAsync(MainWindow Window, QueryPane Original, string Database)
    {
        string Suffix = Guid.NewGuid().ToString("N")[..8];
        string ProcedureName = $"routine_ui_{Suffix}";
        string FunctionName = $"routine_fn_{Suffix}";
        string Procedure = MySqlStatements.QualifiedName(Database, ProcedureName);
        string Function = MySqlStatements.QualifiedName(Database, FunctionName);
        try
        {
            await ExecuteAsync(Window, Original, $"""
                CREATE FUNCTION {Function}() RETURNS INT DETERMINISTIC NO SQL RETURN 7;
                CREATE PROCEDURE {Procedure}() SELECT {Function}() AS value;
                """);
            var Tree = Find<TreeView>(Window, "ObjectTree");
            var Server = GetChildContainer(Window, Tree, 0);
            var Databases = GetChildContainer(Window, Server, 0);
            var Schema = FindDatabase(Window, Databases, Database);
            Schema.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var SchemaNode = (ExplorerNode)Schema.DataContext;
            await WaitUntilAsync(() => !SchemaNode.NeedsLoad, "The routine fixture database did not load.");
            var ProcedureFolder = await ExpandRoutineFolderAsync(DatabaseObjectKind.Procedure);
            var FunctionFolder = await ExpandRoutineFolderAsync(DatabaseObjectKind.Function);
            Program.Check(((ExplorerNode)FunctionFolder.DataContext).Children.Any(Child => Child.Item?.Name == FunctionName),
                "Functions must browse separately from stored procedures.");

            var Items = (ExplorerNode)ProcedureFolder.DataContext;
            int Index = Items.Children.IndexOf(Items.Children.Single(Child => Child.Item?.Name == ProcedureName));
            var Row = GetNodeRow(Window, GetChildContainer(Window, ProcedureFolder, Index));
            var Menu = Row.ContextMenu!;
            var Tabs = Find<TabControl>(Window, "QueryTabs");
            var OriginalTab = (TabItem)Tabs.SelectedItem;
            var Opened = new List<TabItem>();
            try
            {
                await ClickContextActionAsync(Window, Row, Menu, 0);
                await WaitUntilAsync(() => (Tabs.SelectedItem as TabItem)?.Content is RoutineInspectorPane,
                    "View Definition did not open a routine inspector.");
                var DefinitionTab = (TabItem)Tabs.SelectedItem;
                Opened.Add(DefinitionTab);
                var Definition = (RoutineInspectorPane)DefinitionTab.Content;
                Program.Check(Definition.Definition.IsReadOnly && Definition.Definition.Text.Contains(ProcedureName, StringComparison.Ordinal),
                    "View Definition must display the stored SQL in a read-only workspace tab.");

                await ClickContextActionAsync(Window, Row, Menu, 2);
                await WaitUntilAsync(() => !ReferenceEquals(Tabs.SelectedItem, DefinitionTab),
                    "View Dependencies did not open a workspace tab.");
                var DependencyTab = (TabItem)Tabs.SelectedItem;
                Opened.Add(DependencyTab);
                var Dependencies = (RoutineInspectorPane)DependencyTab.Content;
                Program.Check(Dependencies.Dependencies.IsReadOnly && Dependencies.Dependencies.Items.Count == 1,
                    "The dependency tab must show the function referenced by the procedure.");

                await ClickContextActionAsync(Window, Row, Menu, 1);
                await WaitUntilAsync(() => (Tabs.SelectedItem as TabItem)?.Content is QueryPane,
                    "Script Changes did not open an editable query.");
                var ScriptTab = (TabItem)Tabs.SelectedItem;
                Opened.Add(ScriptTab);
                var Query = (QueryPane)ScriptTab.Content;
                Program.Check(Query.Database == Database && Query.Server == Original.Server && !Query.Editor.IsReadOnly &&
                    Query.Editor.Text.Contains("-- DROP PROCEDURE", StringComparison.Ordinal),
                    "The draft must target the routine's server and schema and leave DROP disabled.");
            }
            finally
            {
                Tabs.SelectedItem = OriginalTab;
                foreach (var Tab in Opened)
                {
                    MainWindow.CloseQueryCommand.Execute(Tab, Window);
                    await WaitUntilAsync(() => !Tabs.Items.Contains(Tab), "The routine workspace tab did not close.");
                }
                Tabs.SelectedItem = OriginalTab;
            }
            Console.WriteLine("PASS Explorer routine folders, definition, dependencies, and script changes");

            async Task<TreeViewItem> ExpandRoutineFolderAsync(DatabaseObjectKind Kind)
            {
                var Node = SchemaNode.Children.Single(Child => Child.RoutineKind == Kind);
                var Folder = GetChildContainer(Window, Schema, SchemaNode.Children.IndexOf(Node));
                Program.Check(Node.NeedsLoad, "Routine metadata must load on expansion.");
                Folder.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
                await WaitUntilAsync(() => !Node.NeedsLoad, $"The {Kind} folder did not load.");
                return Folder;
            }
        }
        finally
        {
            await ExecuteAsync(Window, Original, $"DROP PROCEDURE IF EXISTS {Procedure}; DROP FUNCTION IF EXISTS {Function};");
        }
    }
}
