using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckObjectPropertiesAsync(MainWindow window, QueryPane query, TreeViewItem database,
        TreeViewItem table, TreeViewItem view, string indexName, string qualifiedTable, CancellationToken token)
    {
        var tabs = Find<TabControl>(window, "QueryTabs");
        var originalTab = (TabItem)tabs.SelectedItem;
        var opened = new List<TabItem>();
        var catalog = query.Server!;
        var tableObject = ((ExplorerNode)table.DataContext).Item!;
        bool mysql = catalog.Engine == DatabaseEngine.MySql;
        string statisticsAction = mysql ? "Analyze Table" : "Update Statistics";
        string statisticsSql = $"{(mysql ? "ANALYZE TABLE" : "UPDATE STATISTICS")} {qualifiedTable};";
        string statisticsHeader = $"_{statisticsAction}…";
        try
        {
            var databasePane = await OpenPropertiesAsync(database);
            var databaseTab = (TabItem)tabs.SelectedItem;
            var size = databasePane.TablesGrid.Items.OfType<TableSpace>().Single(row => row.Object == tableObject);
            Program.Check(size.Space is { EstimatedRows: not null, DataBytes: > 0, IndexBytes: > 0, TotalBytes: > 0 } &&
                (mysql || databasePane.FilesGrid.Items.OfType<DatabaseStorageFile>().Any(file => file.Type == "LOG" && file.AllocatedBytes > 0)),
                $"Database properties must show table estimates, data and index usage, and SQL Server files. {size.Space}");
            Program.Check(databasePane.MaintenanceTab.Visibility == Visibility.Collapsed, "Maintenance must target a table.");

            databasePane.Sections.SelectedItem = databasePane.TablesTab;
            var grid = databasePane.TablesGrid;
            grid.ScrollIntoView(size);
            window.UpdateLayout();
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(size);
            var rowMenu = row.ContextMenu;
            var rowStatistics = rowMenu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, statisticsHeader));
            await ClickContextActionAsync(window, row, rowMenu, rowMenu.Items.IndexOf(rowStatistics));
            var tablePane = await WaitForPropertiesAsync();
            Program.Check(tablePane.Target.Object == tableObject && tablePane.CountRowsButton.IsVisible &&
                tablePane.CountText.Visibility == Visibility.Collapsed &&
                tablePane.PartitionsGrid.Items.Count == (mysql ? 2 : 1),
                "Table properties must show partitions and wait for an explicit count request.");
            CheckStatisticsPreview(tablePane, "Tables");

            var tableTab = (TabItem)tabs.SelectedItem;
            tabs.SelectedItem = databaseTab;
            grid.SelectedItem = size;
            Click(databasePane.InspectTableButton);
            Program.Check(ReferenceEquals(tabs.SelectedItem, tableTab), "Inspect Table must reuse the existing properties tab.");
            await ClickPropertiesAsync(table);
            Program.Check(ReferenceEquals(tabs.SelectedItem, opened[^1]), "Opening the same table in Explorer must reuse its properties tab.");
            Click(tablePane.CountRowsButton);
            await WaitUntilAsync(() => tablePane.CountRowsButton.IsEnabled && tablePane.CountText.Text.StartsWith("Exact rows · 3 ·", StringComparison.Ordinal),
                "Count Rows must return the exact count without replacing the catalog snapshot.");
            Program.Check(tablePane.CatalogReadText.IsVisible, "The catalog read time and exact count must be shown together.");

            await using (var locked = await catalog.ConnectAsync(tableObject.DatabaseName, token))
            {
                string lockSql = mysql ? $"LOCK TABLES {qualifiedTable} WRITE;" :
                    $"BEGIN TRANSACTION; SELECT id FROM {qualifiedTable} WITH (TABLOCKX, HOLDLOCK);";
                await locked.ExecuteAsync(lockSql, _ => ValueTask.CompletedTask, token);
                Click(tablePane.CountRowsButton);
                await Task.Delay(200, token);
                Program.Check(tablePane.CancelButton.IsEnabled, "An in-flight row count must be cancellable.");
                Click(tablePane.CancelButton);
                await WaitUntilAsync(() => tablePane.CountRowsButton.IsEnabled && tablePane.StatusText.Text == "Cancelled.",
                    "Cancelling a blocked count must return control to the properties tab.");
            }

            tablePane.MaintenanceActionInput.SelectedIndex = 1;
            tablePane.Sections.SelectedItem = tablePane.OverviewTab;
            var explorerRow = GetNodeRow(window, table);
            var explorerMenu = explorerRow.ContextMenu!;
            var explorerStatistics = explorerMenu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Tag, "TableStatistics"));
            await ClickContextActionAsync(window, explorerRow, explorerMenu, explorerMenu.Items.IndexOf(explorerStatistics));
            Program.Check(Equals(explorerStatistics.Header, statisticsHeader) && explorerStatistics.Visibility == Visibility.Visible &&
                ReferenceEquals(tabs.SelectedItem, tableTab), "The Explorer shortcut must reuse the table's properties.");
            CheckStatisticsPreview(tablePane, "Object Explorer");

            await RunMaintenanceAsync(tablePane, statisticsAction, statisticsSql);
            if (mysql)
            {
                tablePane.MaintenanceActionInput.SelectedIndex = 1;
                await RunMaintenanceAsync(tablePane, "Optimize Table", $"OPTIMIZE TABLE {qualifiedTable};");
            }
            else
            {
                tablePane.MaintenanceActionInput.SelectedIndex = 1;
                Program.Check(tablePane.MaintenanceIndexInput.IsVisible && tablePane.MaintenanceSql.Text.Length == 0 &&
                    !tablePane.RunMaintenanceButton.IsEnabled, "An index operation must wait for an index selection.");
                tablePane.MaintenanceIndexInput.SelectedValue = indexName;
                string alter = $"ALTER INDEX {catalog.Quote(indexName)} ON {qualifiedTable}";
                await RunMaintenanceAsync(tablePane, "Reorganize Index", $"{alter} REORGANIZE;");
                tablePane.MaintenanceActionInput.SelectedIndex = 2;
                Program.Check(Equals(tablePane.MaintenanceIndexInput.SelectedValue, indexName),
                    "The index selection must survive refreshing properties and changing actions.");
                await RunMaintenanceAsync(tablePane, "Rebuild Index", $"{alter} REBUILD;");
            }

            tablePane.Sections.SelectedItem = tablePane.IndexesTab;
            var index = tablePane.IndexesGrid.Items.OfType<ObjectIndex>().Single(entry => entry.Name == indexName);
            Program.Check(index.SizeBytes > 0 && !index.IsUnique && index.Columns is
                [{ Name: "extra_column", KeyPosition: 1, Order: "Descending" }, { Name: "id", KeyPosition: 2 }],
                "Index metadata must retain key order, sort direction, uniqueness, and its own allocation.");
            tablePane.IndexesGrid.SelectedItem = index;
            Click(tablePane.InspectIndexButton);
            var indexPane = await WaitForPropertiesAsync();
            Program.Check(indexPane.Target.Index == indexName && indexPane.IndexColumnsGrid.Items.Count == 2 &&
                indexPane.CountRowsButton.Visibility == Visibility.Collapsed && indexPane.MaintenanceTab.Visibility == Visibility.Collapsed,
                "Index properties must show the selected index's columns.");

            var tableNode = (ExplorerNode)table.DataContext;
            var indexes = GetChildContainer(window, table, tableNode.Children.IndexOf(tableNode.Children.Single(node => node.TablePart == CatalogPart.Indexes)));
            indexes.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var indexFolder = (ExplorerNode)indexes.DataContext;
            await WaitUntilAsync(() => !indexFolder.NeedsLoad, "The Indexes folder did not load.");
            var indexItem = GetChildContainer(window, indexes, indexFolder.Children.IndexOf(indexFolder.Children.Single(node => node.Member?.Name == indexName)));
            await ClickPropertiesAsync(indexItem);
            Program.Check(ReferenceEquals(tabs.SelectedItem, opened[^1]), "An index's Explorer menu must open the same properties tab as its table.");

            var viewPane = await OpenPropertiesAsync(view);
            Program.Check(viewPane.DefinitionText is { IsReadOnly: true } &&
                viewPane.DefinitionText.Text.Contains("VIEW", StringComparison.OrdinalIgnoreCase) &&
                viewPane.ColumnsGrid.Items.OfType<CatalogColumn>().Single().Name == "id" &&
                viewPane.MaintenanceTab.Visibility == Visibility.Collapsed,
                "View properties must display a read-only definition and column metadata.");
            Program.Check(mysql || viewPane.IndexesGrid.Items.OfType<ObjectIndex>().Single() is
                { Name: "ix_view_storage", SizeBytes: > 0, IsUnique: true }, "Indexed views must show their SQL Server storage.");
        }
        finally
        {
            foreach (var tab in opened.AsEnumerable().Reverse())
            {
                MainWindow.CloseQueryCommand.Execute(tab, window);
                await WaitUntilAsync(() => !tabs.Items.Contains(tab), "The Properties tab did not close.");
            }
            tabs.SelectedItem = originalTab;
        }
        Console.WriteLine($"PASS {catalog.Name} properties, exact row count, cancellation, and maintenance actions");

        void CheckStatisticsPreview(ObjectPropertiesPane pane, string entryPoint)
        {
            Program.Check(ReferenceEquals(pane.Sections.SelectedItem, pane.MaintenanceTab) &&
                pane.MaintenanceActionInput.Text == statisticsAction &&
                pane.MaintenanceSql.IsReadOnly && pane.MaintenanceSql.Text == statisticsSql &&
                pane.MaintenanceOutput.Visibility == Visibility.Collapsed && pane.RunMaintenanceButton.IsEnabled,
                $"{entryPoint} must open the {statisticsAction} preview for the clicked table and wait for Run.");
        }

        async Task RunMaintenanceAsync(ObjectPropertiesPane pane, string action, string sql)
        {
            Program.Check(pane.MaintenanceSql.IsReadOnly && pane.MaintenanceSql.Text == sql && pane.RunMaintenanceButton.IsEnabled,
                $"{action} must preview the exact SQL before Run.");
            Click(pane.RunMaintenanceButton);
            await WaitUntilAsync(() => pane.RefreshButton.IsEnabled, $"Properties did not finish {action}.");
            Program.Check(pane.MaintenanceOutput.IsVisible &&
                pane.MaintenanceOutput.Text.StartsWith($"{action} completed", StringComparison.Ordinal) &&
                (!mysql || pane.MaintenanceOutput.Text.Contains("status:", StringComparison.Ordinal)) &&
                pane.StatusText.Visibility == Visibility.Collapsed,
                $"Maintenance must report the outcome and reload properties. {pane.MaintenanceOutput.Text} {pane.StatusText.Text}");
        }

        async Task ClickPropertiesAsync(TreeViewItem item)
        {
            var row = GetNodeRow(window, item);
            var menu = row.ContextMenu!;
            var action = menu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Tag, "Properties"));
            await ClickContextActionAsync(window, row, menu, menu.Items.IndexOf(action));
        }

        async Task<ObjectPropertiesPane> OpenPropertiesAsync(TreeViewItem item)
        {
            await ClickPropertiesAsync(item);
            return await WaitForPropertiesAsync();
        }

        async Task<ObjectPropertiesPane> WaitForPropertiesAsync()
        {
            var selected = (TabItem)tabs.SelectedItem;
            var pane = selected.Content as ObjectPropertiesPane ?? throw new InvalidOperationException("Properties did not open a workspace tab.");
            opened.Add(selected);
            await WaitUntilAsync(() => pane.RefreshButton.IsEnabled && (pane.CatalogReadText.Text.Length > 0 || pane.StatusText.Text.Length > 0),
                "The Properties tab did not finish its catalog read.");
            Program.Check(pane.CatalogReadText.Text.Length > 0, $"Properties did not load. {pane.StatusText.Text}");
            return pane;
        }
    }
}
