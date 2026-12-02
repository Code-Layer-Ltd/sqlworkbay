using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task ClickRefreshAsync(MainWindow window, TreeViewItem node)
    {
        var row = GetNodeRow(window, node);
        var menu = row.ContextMenu ?? throw new InvalidOperationException("The catalog node is missing its context menu.");
        var refresh = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_Refresh"));
        await ClickContextActionAsync(window, row, menu, menu.Items.IndexOf(refresh));
    }

    private static async Task CheckExplorerBranchRefreshAsync(MainWindow window, QueryPane query, string database)
    {
        var catalog = query.Server!;
        var tree = Find<TreeView>(window, "ObjectTree");
        var server = GetChildContainer(window, tree, tree.Items.IndexOf(catalog.Root));
        var databases = GetChildContainer(window, server, 0);
        var databaseItem = FindDatabase(window, databases, database);
        var databaseNode = (ExplorerNode)databaseItem.DataContext;
        databaseItem.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        await WaitUntilAsync(() => !databaseNode.NeedsLoad, "The database must load before refreshing its folders.");

        bool isSqlServer = catalog.Engine == DatabaseEngine.SqlServer;
        var container = isSqlServer ? FindChildNode(databaseItem, node => node.Name == "dbo") : databaseItem;
        container.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        var tables = FindChildNode(container, node => node.Kind == ExplorerNodeKind.TablesFolder);
        var views = FindChildNode(container, node => node.Kind == ExplorerNodeKind.ViewsFolder);
        var tablesNode = (ExplorerNode)tables.DataContext;
        var viewsNode = (ExplorerNode)views.DataContext;
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string tableName = $"refresh_table_{suffix}";
        string viewName = $"refresh_view_{suffix}";
        string schema = catalog.Quote(isSqlServer ? "dbo" : database);
        string table = $"{schema}.{catalog.Quote(tableName)}";
        string view = $"{schema}.{catalog.Quote(viewName)}";
        string? activeDatabase = query.Database;
        var session = query.Session;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        try
        {
            string partitioning = isSqlServer ? "" : " PARTITION BY HASH (id) PARTITIONS 2";
            await DdlAsync($"CREATE TABLE {table} (id int NOT NULL PRIMARY KEY){partitioning};", token);
            await ClickRefreshAsync(window, tables);
            await WaitUntilAsync(() => query.Activity == "Refreshed Tables" && tablesNode.Children.Any(node => node.Name == tableName),
                "Refreshing Tables must show a table created since the database was expanded.");
            tables.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var tableItem = FindChildNode(tables, node => node.Name == tableName);
            tableItem.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var columns = FindChildNode(tableItem, node => node.TablePart == CatalogPart.Columns);
            columns.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var columnsNode = (ExplorerNode)columns.DataContext;
            await WaitUntilAsync(() => !columnsNode.NeedsLoad, "The Columns folder must load before refreshing it.");
            await DdlAsync($"ALTER TABLE {table} ADD {catalog.Quote("extra_column")} int NULL;", token);
            await ClickRefreshAsync(window, columns);
            await WaitUntilAsync(() => query.Activity == "Refreshed Columns" &&
                columnsNode.Children.Any(node => node.Member?.Name == "extra_column"), "Refresh must reload table members.");

            string schemaBinding = isSqlServer ? " WITH SCHEMABINDING" : "";
            await DdlAsync($"CREATE VIEW {view}{schemaBinding} AS SELECT id FROM {table};", token);
            await ClickRefreshAsync(window, views);
            await WaitUntilAsync(() => query.Activity == "Refreshed Views" && viewsNode.Children.Any(node => node.Name == viewName),
                "Refreshing Views must show a newly created view.");
            views.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var viewItem = FindChildNode(views, node => node.Name == viewName);
            await DdlAsync($"INSERT INTO {table} (id, extra_column) VALUES (1, 10), (2, 20), (3, 30);", token);
            string indexName = "ix_refresh_" + suffix;
            await DdlAsync($"CREATE INDEX {catalog.Quote(indexName)} ON {table} (extra_column DESC, id ASC);", token);
            if (isSqlServer)
            {
                await DdlAsync($"""
                    SET ANSI_NULLS ON;
                    SET ANSI_PADDING ON;
                    SET ANSI_WARNINGS ON;
                    SET ARITHABORT ON;
                    SET CONCAT_NULL_YIELDS_NULL ON;
                    SET QUOTED_IDENTIFIER ON;
                    SET NUMERIC_ROUNDABORT OFF;
                    CREATE UNIQUE CLUSTERED INDEX [ix_view_storage] ON {view} (id);
                    """, token);
            }
            else
            {
                await DdlAsync($"ANALYZE TABLE {table};", token);
            }
            await CheckObjectPropertiesAsync(window, query, databaseItem, tableItem, viewItem, indexName, table, token);
            await DdlAsync($"DROP VIEW {view};", token);
            await ClickRefreshAsync(window, viewItem);
            await WaitUntilAsync(() => query.Activity == "Refreshed Views" && viewsNode.Children.All(node => node.Name != viewName),
                "Refreshing a stale view must remove it from the Views folder.");
            Program.Check(tableItem.IsExpanded && columns.IsExpanded && query.Session == session && query.Database == activeDatabase &&
                ReferenceEquals(tablesNode.Children.First(node => node.Name == tableName), tableItem.DataContext),
                "Refreshing a view must preserve the open table branches and active query session.");

            if (isSqlServer)
            {
                await DdlAsync($"DROP TABLE {table};", token);
                await ClickRefreshAsync(window, container);
                await WaitUntilAsync(() => query.Activity == "Refreshed dbo" && tablesNode.Children.All(node => node.Name != tableName),
                    "Refreshing a schema must update its existing Tables and Views folders.");
            }
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await DdlAsync($"DROP VIEW IF EXISTS {view};", cleanup.Token);
            await DdlAsync($"DROP TABLE IF EXISTS {table};", cleanup.Token);
        }
        Console.WriteLine($"PASS {catalog.Name} Explorer folder and view refresh with an open query");

        TreeViewItem FindChildNode(ItemsControl parent, Func<ExplorerNode, bool> matches)
        {
            var node = parent.Items.OfType<ExplorerNode>().Single(matches);
            return GetChildContainer(window, parent, parent.Items.IndexOf(node));
        }

        Task DdlAsync(string sql, CancellationToken cancellationToken) => catalog.SqlServer is { } sqlServer
            ? sqlServer.ExecuteDdlAsync(database, sql, cancellationToken)
            : catalog.MySql!.ExecuteDdlAsync(sql, cancellationToken);
    }
}
