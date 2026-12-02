using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task ClickRefreshAsync(MainWindow Window, TreeViewItem Node)
    {
        var Row = GetNodeRow(Window, Node);
        var Menu = Row.ContextMenu ?? throw new InvalidOperationException("The catalog node is missing its context menu.");
        var Refresh = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "_Refresh"));
        await ClickContextActionAsync(Window, Row, Menu, Menu.Items.IndexOf(Refresh));
    }

    private static async Task CheckExplorerBranchRefreshAsync(MainWindow Window, QueryPane Query, string Database)
    {
        var Catalog = Query.Server!;
        var Tree = Find<TreeView>(Window, "ObjectTree");
        var Server = GetChildContainer(Window, Tree, Tree.Items.IndexOf(Catalog.Root));
        var Databases = GetChildContainer(Window, Server, 0);
        var DatabaseItem = FindDatabase(Window, Databases, Database);
        var DatabaseNode = (ExplorerNode)DatabaseItem.DataContext;
        DatabaseItem.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        await WaitUntilAsync(() => !DatabaseNode.NeedsLoad, "The database must load before refreshing its folders.");

        bool IsSqlServer = Catalog.Engine == DatabaseEngine.SqlServer;
        var Container = IsSqlServer ? FindChildNode(DatabaseItem, Node => Node.Name == "dbo") : DatabaseItem;
        Container.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        var Tables = FindChildNode(Container, Node => Node.Kind == ExplorerNodeKind.TablesFolder);
        var Views = FindChildNode(Container, Node => Node.Kind == ExplorerNodeKind.ViewsFolder);
        var TablesNode = (ExplorerNode)Tables.DataContext;
        var ViewsNode = (ExplorerNode)Views.DataContext;
        string Suffix = Guid.NewGuid().ToString("N")[..8];
        string TableName = $"refresh_table_{Suffix}";
        string ViewName = $"refresh_view_{Suffix}";
        string Schema = Catalog.Quote(IsSqlServer ? "dbo" : Database);
        string Table = $"{Schema}.{Catalog.Quote(TableName)}";
        string View = $"{Schema}.{Catalog.Quote(ViewName)}";
        string? ActiveDatabase = Query.Database;
        var Session = Query.Session;
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var Token = Deadline.Token;
        try
        {
            string Partitioning = IsSqlServer ? "" : " PARTITION BY HASH (id) PARTITIONS 2";
            await DdlAsync($"CREATE TABLE {Table} (id int NOT NULL PRIMARY KEY){Partitioning};", Token);
            await ClickRefreshAsync(Window, Tables);
            await WaitUntilAsync(() => Query.Activity == "Refreshed Tables" && TablesNode.Children.Any(Node => Node.Name == TableName),
                "Refreshing Tables must show a table created since the database was expanded.");
            Tables.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var TableItem = FindChildNode(Tables, Node => Node.Name == TableName);
            TableItem.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var Columns = FindChildNode(TableItem, Node => Node.TablePart == CatalogPart.Columns);
            Columns.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var ColumnsNode = (ExplorerNode)Columns.DataContext;
            await WaitUntilAsync(() => !ColumnsNode.NeedsLoad, "The Columns folder must load before refreshing it.");
            await DdlAsync($"ALTER TABLE {Table} ADD {Catalog.Quote("extra_column")} int NULL;", Token);
            await ClickRefreshAsync(Window, Columns);
            await WaitUntilAsync(() => Query.Activity == "Refreshed Columns" &&
                ColumnsNode.Children.Any(Node => Node.Member?.Name == "extra_column"), "Refresh must reload table members.");

            string SchemaBinding = IsSqlServer ? " WITH SCHEMABINDING" : "";
            await DdlAsync($"CREATE VIEW {View}{SchemaBinding} AS SELECT id FROM {Table};", Token);
            await ClickRefreshAsync(Window, Views);
            await WaitUntilAsync(() => Query.Activity == "Refreshed Views" && ViewsNode.Children.Any(Node => Node.Name == ViewName),
                "Refreshing Views must show a newly created view.");
            Views.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var ViewItem = FindChildNode(Views, Node => Node.Name == ViewName);
            await DdlAsync($"INSERT INTO {Table} (id, extra_column) VALUES (1, 10), (2, 20), (3, 30);", Token);
            string IndexName = "ix_refresh_" + Suffix;
            await DdlAsync($"CREATE INDEX {Catalog.Quote(IndexName)} ON {Table} (extra_column DESC, id ASC);", Token);
            if (IsSqlServer)
            {
                await DdlAsync($"""
                    SET ANSI_NULLS ON;
                    SET ANSI_PADDING ON;
                    SET ANSI_WARNINGS ON;
                    SET ARITHABORT ON;
                    SET CONCAT_NULL_YIELDS_NULL ON;
                    SET QUOTED_IDENTIFIER ON;
                    SET NUMERIC_ROUNDABORT OFF;
                    CREATE UNIQUE CLUSTERED INDEX [ix_view_storage] ON {View} (id);
                    """, Token);
            }
            else
            {
                await DdlAsync($"ANALYZE TABLE {Table};", Token);
            }
            await CheckObjectPropertiesAsync(Window, Query, DatabaseItem, TableItem, ViewItem, IndexName, Table, Token);
            await DdlAsync($"DROP VIEW {View};", Token);
            await ClickRefreshAsync(Window, ViewItem);
            await WaitUntilAsync(() => Query.Activity == "Refreshed Views" && ViewsNode.Children.All(Node => Node.Name != ViewName),
                "Refreshing a stale view must remove it from the Views folder.");
            Program.Check(TableItem.IsExpanded && Columns.IsExpanded && Query.Session == Session && Query.Database == ActiveDatabase &&
                ReferenceEquals(TablesNode.Children.First(Node => Node.Name == TableName), TableItem.DataContext),
                "Refreshing a view must preserve the open table branches and active query session.");

            if (IsSqlServer)
            {
                await DdlAsync($"DROP TABLE {Table};", Token);
                await ClickRefreshAsync(Window, Container);
                await WaitUntilAsync(() => Query.Activity == "Refreshed dbo" && TablesNode.Children.All(Node => Node.Name != TableName),
                    "Refreshing a schema must update its existing Tables and Views folders.");
            }
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await DdlAsync($"DROP VIEW IF EXISTS {View};", Cleanup.Token);
            await DdlAsync($"DROP TABLE IF EXISTS {Table};", Cleanup.Token);
        }
        Console.WriteLine($"PASS {Catalog.Name} Explorer folder and view refresh with an open query");

        TreeViewItem FindChildNode(ItemsControl Parent, Func<ExplorerNode, bool> Matches)
        {
            var Node = Parent.Items.OfType<ExplorerNode>().Single(Matches);
            return GetChildContainer(Window, Parent, Parent.Items.IndexOf(Node));
        }

        Task DdlAsync(string Sql, CancellationToken Token) => Catalog.SqlServer is { } SqlServer
            ? SqlServer.ExecuteDdlAsync(Database, Sql, Token)
            : Catalog.MySql!.ExecuteDdlAsync(Sql, Token);
    }
}
