using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckObjectPropertiesAsync(MainWindow Window, QueryPane Query, TreeViewItem Database,
        TreeViewItem Table, TreeViewItem View, string IndexName, string QualifiedTable, CancellationToken Token)
    {
        var Tabs = Find<TabControl>(Window, "QueryTabs");
        var OriginalTab = (TabItem)Tabs.SelectedItem;
        var Opened = new List<TabItem>();
        var Catalog = Query.Server!;
        var TableObject = ((ExplorerNode)Table.DataContext).Item!;
        bool Mysql = Catalog.Engine == DatabaseEngine.MySql;
        string StatisticsAction = Mysql ? "Analyze Table" : "Update Statistics";
        string StatisticsSql = $"{(Mysql ? "ANALYZE TABLE" : "UPDATE STATISTICS")} {QualifiedTable};";
        string StatisticsHeader = $"_{StatisticsAction}…";
        try
        {
            var DatabasePane = await OpenPropertiesAsync(Database);
            var DatabaseTab = (TabItem)Tabs.SelectedItem;
            var Size = DatabasePane.TablesGrid.Items.OfType<TableSpace>().Single(Row => Row.Object == TableObject);
            Program.Check(Size.Space is { EstimatedRows: not null, DataBytes: > 0, IndexBytes: > 0, TotalBytes: > 0 } &&
                (Mysql || DatabasePane.FilesGrid.Items.OfType<DatabaseStorageFile>().Any(File => File.Type == "LOG" && File.AllocatedBytes > 0)),
                $"Database properties must show table estimates, data and index usage, and SQL Server files. {Size.Space}");
            Program.Check(DatabasePane.MaintenanceTab.Visibility == Visibility.Collapsed, "Maintenance must target a table.");

            DatabasePane.Sections.SelectedItem = DatabasePane.TablesTab;
            var Grid = DatabasePane.TablesGrid;
            Grid.ScrollIntoView(Size);
            Window.UpdateLayout();
            var Row = (DataGridRow)Grid.ItemContainerGenerator.ContainerFromItem(Size);
            var RowMenu = Row.ContextMenu;
            Program.Check(ReferenceEquals(RowMenu, GetNodeRow(Window, Table).ContextMenu),
                "The Properties table row must use the Object Explorer table menu.");
            var RowStatistics = RowMenu.Items.OfType<MenuItem>().Single(Entry => Equals(Entry.Tag, "TableStatistics"));
            await ClickContextActionAsync(Window, Row, RowMenu, RowMenu.Items.IndexOf(RowStatistics));
            var TablePane = await WaitForPropertiesAsync();
            Program.Check(TablePane.Target.Object == TableObject && TablePane.CountRowsButton.IsVisible &&
                TablePane.CountText.Visibility == Visibility.Collapsed &&
                TablePane.PartitionsGrid.Items.Count == (Mysql ? 2 : 1),
                "Table properties must show partitions and wait for an explicit count request.");
            CheckStatisticsPreview(TablePane, "Tables");

            var TableTab = (TabItem)Tabs.SelectedItem;
            Tabs.SelectedItem = DatabaseTab;
            Grid.SelectedItem = Size;
            Click(DatabasePane.InspectTableButton);
            Program.Check(ReferenceEquals(Tabs.SelectedItem, TableTab), "Inspect Table must reuse the existing properties tab.");
            await ClickPropertiesAsync(Table);
            Program.Check(ReferenceEquals(Tabs.SelectedItem, Opened[^1]), "Opening the same table in Explorer must reuse its properties tab.");
            Click(TablePane.CountRowsButton);
            await WaitUntilAsync(() => TablePane.CountRowsButton.IsEnabled && TablePane.CountText.Text.StartsWith("Exact rows · 3 ·", StringComparison.Ordinal),
                "Count Rows must return the exact count without replacing the catalog snapshot.");
            Program.Check(TablePane.CatalogReadText.IsVisible, "The catalog read time and exact count must be shown together.");

            await using (var Locked = await Catalog.ConnectAsync(TableObject.DatabaseName, Token))
            {
                string LockSql = Mysql ? $"LOCK TABLES {QualifiedTable} WRITE;" :
                    $"BEGIN TRANSACTION; SELECT id FROM {QualifiedTable} WITH (TABLOCKX, HOLDLOCK);";
                await Locked.ExecuteAsync(LockSql, _ => ValueTask.CompletedTask, Token);
                Click(TablePane.CountRowsButton);
                await Task.Delay(200, Token);
                Program.Check(TablePane.CancelButton.IsEnabled, "An in-flight row count must be cancellable.");
                Click(TablePane.CancelButton);
                await WaitUntilAsync(() => TablePane.CountRowsButton.IsEnabled && TablePane.StatusText.Text == "Cancelled.",
                    "Cancelling a blocked count must return control to the properties tab.");
            }

            TablePane.MaintenanceActionInput.SelectedIndex = 1;
            TablePane.Sections.SelectedItem = TablePane.OverviewTab;
            var ExplorerRow = GetNodeRow(Window, Table);
            var ExplorerMenu = ExplorerRow.ContextMenu!;
            var ExplorerStatistics = ExplorerMenu.Items.OfType<MenuItem>().Single(Entry => Equals(Entry.Tag, "TableStatistics"));
            await ClickContextActionAsync(Window, ExplorerRow, ExplorerMenu, ExplorerMenu.Items.IndexOf(ExplorerStatistics));
            Program.Check(Equals(ExplorerStatistics.Header, StatisticsHeader) && ExplorerStatistics.Visibility == Visibility.Visible &&
                ReferenceEquals(Tabs.SelectedItem, TableTab), "The Explorer shortcut must reuse the table's properties.");
            CheckStatisticsPreview(TablePane, "Object Explorer");

            await RunMaintenanceAsync(TablePane, StatisticsAction, StatisticsSql);
            if (Mysql)
            {
                TablePane.MaintenanceActionInput.SelectedIndex = 1;
                await RunMaintenanceAsync(TablePane, "Optimize Table", $"OPTIMIZE TABLE {QualifiedTable};");
            }
            else
            {
                TablePane.MaintenanceActionInput.SelectedIndex = 1;
                Program.Check(TablePane.MaintenanceIndexInput.IsVisible && TablePane.MaintenanceSql.Text.Length == 0 &&
                    !TablePane.RunMaintenanceButton.IsEnabled, "An index operation must wait for an index selection.");
                TablePane.MaintenanceIndexInput.SelectedValue = IndexName;
                string Alter = $"ALTER INDEX {Catalog.Quote(IndexName)} ON {QualifiedTable}";
                await RunMaintenanceAsync(TablePane, "Reorganize Index", $"{Alter} REORGANIZE;");
                TablePane.MaintenanceActionInput.SelectedIndex = 2;
                Program.Check(Equals(TablePane.MaintenanceIndexInput.SelectedValue, IndexName),
                    "The index selection must survive refreshing properties and changing actions.");
                await RunMaintenanceAsync(TablePane, "Rebuild Index", $"{Alter} REBUILD;");
            }

            TablePane.Sections.SelectedItem = TablePane.IndexesTab;
            var Index = TablePane.IndexesGrid.Items.OfType<ObjectIndex>().Single(Entry => Entry.Name == IndexName);
            Program.Check(Index.SizeBytes > 0 && !Index.IsUnique && Index.Columns is
                [{ Name: "extra_column", KeyPosition: 1, Order: "Descending" }, { Name: "id", KeyPosition: 2 }],
                "Index metadata must retain key order, sort direction, uniqueness, and its own allocation.");
            TablePane.IndexesGrid.ScrollIntoView(Index);
            Window.UpdateLayout();
            var IndexRow = (DataGridRow)TablePane.IndexesGrid.ItemContainerGenerator.ContainerFromItem(Index);
            var IndexMenu = IndexRow.ContextMenu;
            var ScriptIndex = IndexMenu.Items.OfType<MenuItem>().Single(Entry => Equals(Entry.Tag, "ScriptCreate"));
            await ClickContextActionAsync(Window, IndexRow, IndexMenu, IndexMenu.Items.IndexOf(ScriptIndex));
            await WaitUntilAsync(() => Tabs.SelectedItem is TabItem { Content: QueryPane }, "Script as CREATE did not open a query.");
            var ScriptTab = (TabItem)Tabs.SelectedItem;
            Opened.Add(ScriptTab);
            var Draft = (QueryPane)ScriptTab.Content;
            Program.Check(Draft.Server == Catalog && Draft.Database == TableObject.DatabaseName &&
                Draft.Editor.Text.Contains(Catalog.Quote(IndexName), StringComparison.Ordinal) &&
                Draft.Editor.Text.Contains(Catalog.Quote("extra_column") + " DESC", StringComparison.Ordinal),
                "The index draft must target the clicked row and retain descending index keys.");

            Tabs.SelectedItem = TableTab;
            TablePane.IndexesGrid.ScrollIntoView(Index);
            Window.UpdateLayout();
            IndexRow = (DataGridRow)TablePane.IndexesGrid.ItemContainerGenerator.ContainerFromItem(Index);
            var RowProperties = IndexMenu.Items.OfType<MenuItem>().Single(Entry => Equals(Entry.Tag, "Properties"));
            await ClickContextActionAsync(Window, IndexRow, IndexMenu, IndexMenu.Items.IndexOf(RowProperties));
            var IndexPane = await WaitForPropertiesAsync();
            Program.Check(IndexPane.Target.Index == IndexName && IndexPane.IndexColumnsGrid.Items.Count == 2 &&
                IndexPane.CountRowsButton.Visibility == Visibility.Collapsed && IndexPane.MaintenanceTab.Visibility == Visibility.Collapsed,
                "Index properties must show the selected index's columns.");

            var TableNode = (ExplorerNode)Table.DataContext;
            var Indexes = GetChildContainer(Window, Table, TableNode.Children.IndexOf(TableNode.Children.Single(Node => Node.TablePart == CatalogPart.Indexes)));
            Indexes.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var IndexFolder = (ExplorerNode)Indexes.DataContext;
            await WaitUntilAsync(() => !IndexFolder.NeedsLoad, "The Indexes folder did not load.");
            var IndexItem = GetChildContainer(Window, Indexes, IndexFolder.Children.IndexOf(IndexFolder.Children.Single(Node => Node.Member?.Name == IndexName)));
            Program.Check(ReferenceEquals(IndexMenu, GetNodeRow(Window, IndexItem).ContextMenu),
                "The Properties index row must use the Object Explorer index menu.");
            await ClickPropertiesAsync(IndexItem);
            Program.Check(ReferenceEquals(Tabs.SelectedItem, Opened[^1]), "An index's Explorer menu must open the same properties tab as its table.");

            var ViewPane = await OpenPropertiesAsync(View);
            Program.Check(ViewPane.DefinitionText is { IsReadOnly: true } &&
                ViewPane.DefinitionText.Text.Contains("VIEW", StringComparison.OrdinalIgnoreCase) &&
                ViewPane.ColumnsGrid.Items.OfType<CatalogColumn>().Single().Name == "id" &&
                ViewPane.MaintenanceTab.Visibility == Visibility.Collapsed,
                "View properties must display a read-only definition and column metadata.");
            Program.Check(Mysql || ViewPane.IndexesGrid.Items.OfType<ObjectIndex>().Single() is
            { Name: "ix_view_storage", SizeBytes: > 0, IsUnique: true }, "Indexed views must show their SQL Server storage.");
        }
        finally
        {
            foreach (var Tab in Opened.AsEnumerable().Reverse())
            {
                MainWindow.CloseQueryCommand.Execute(Tab, Window);
                await WaitUntilAsync(() => !Tabs.Items.Contains(Tab), "The Properties tab did not close.");
            }
            Tabs.SelectedItem = OriginalTab;
        }
        Console.WriteLine($"PASS {Catalog.Name} properties, exact row count, cancellation, and maintenance actions");

        void CheckStatisticsPreview(ObjectPropertiesPane Pane, string EntryPoint)
        {
            Program.Check(ReferenceEquals(Pane.Sections.SelectedItem, Pane.MaintenanceTab) &&
                Pane.MaintenanceActionInput.Text == StatisticsAction &&
                Pane.MaintenanceSql.IsReadOnly && Pane.MaintenanceSql.Text == StatisticsSql &&
                Pane.MaintenanceOutput.Visibility == Visibility.Collapsed && Pane.RunMaintenanceButton.IsEnabled,
                $"{EntryPoint} must open the {StatisticsAction} preview for the clicked table and wait for Run.");
        }

        async Task RunMaintenanceAsync(ObjectPropertiesPane Pane, string Action, string Sql)
        {
            Program.Check(Pane.MaintenanceSql.IsReadOnly && Pane.MaintenanceSql.Text == Sql && Pane.RunMaintenanceButton.IsEnabled,
                $"{Action} must preview the exact SQL before Run.");
            Click(Pane.RunMaintenanceButton);
            await WaitUntilAsync(() => Pane.RefreshButton.IsEnabled, $"Properties did not finish {Action}.");
            Program.Check(Pane.MaintenanceOutput.IsVisible &&
                Pane.MaintenanceOutput.Text.StartsWith($"{Action} completed", StringComparison.Ordinal) &&
                (!Mysql || Pane.MaintenanceOutput.Text.Contains("status:", StringComparison.Ordinal)) &&
                Pane.StatusText.Visibility == Visibility.Collapsed,
                $"Maintenance must report the outcome and reload properties. {Pane.MaintenanceOutput.Text} {Pane.StatusText.Text}");
        }

        async Task ClickPropertiesAsync(TreeViewItem Item)
        {
            var Row = GetNodeRow(Window, Item);
            var Menu = Row.ContextMenu!;
            var Action = Menu.Items.OfType<MenuItem>().Single(Entry => Equals(Entry.Tag, "Properties"));
            await ClickContextActionAsync(Window, Row, Menu, Menu.Items.IndexOf(Action));
        }

        async Task<ObjectPropertiesPane> OpenPropertiesAsync(TreeViewItem Item)
        {
            await ClickPropertiesAsync(Item);
            return await WaitForPropertiesAsync();
        }

        async Task<ObjectPropertiesPane> WaitForPropertiesAsync()
        {
            var Selected = (TabItem)Tabs.SelectedItem;
            var Pane = Selected.Content as ObjectPropertiesPane ?? throw new InvalidOperationException("Properties did not open a workspace tab.");
            Opened.Add(Selected);
            await WaitUntilAsync(() => Pane.RefreshButton.IsEnabled && (Pane.CatalogReadText.Text.Length > 0 || Pane.StatusText.Text.Length > 0),
                "The Properties tab did not finish its catalog read.");
            Program.Check(Pane.CatalogReadText.Text.Length > 0, $"Properties did not load. {Pane.StatusText.Text}");
            return Pane;
        }
    }
}
