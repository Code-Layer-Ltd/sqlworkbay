using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckCrashLogAsync(string directory)
    {
        var error = new InvalidOperationException("Test startup failure", new FormatException("Test inner exception"));
        string path = CrashReporter.WriteLog(directory, error, "Startup check");
        string log = await File.ReadAllTextAsync(path);
        Program.Check(Path.GetDirectoryName(path) == Path.Combine(directory, "SqlWorkbay", "CrashLogs") &&
            log.Contains("Startup check") && log.Contains("InvalidOperationException: Test startup failure") &&
            log.Contains("FormatException: Test inner exception"), "Crash logs must retain the failure context and nested exception.");
        Console.WriteLine("PASS local crash log diagnostics");
    }

    private static async Task CheckExplorerDdlPreviewAsync()
    {
        foreach (var (engine, name, expected) in new[]
        {
            (DatabaseEngine.MySql, "stock`levels", "CREATE DATABASE `stock``levels`;"),
            (DatabaseEngine.SqlServer, "stock]levels", "CREATE DATABASE [stock]]levels];")
        })
        {
            var create = new ExplorerDdlPreview("Test server", engine);
            Program.Check(!create.ApplyButton.IsEnabled, "New Database must wait for a valid name.");
            create.NewNameInput.Text = new string('x', engine == DatabaseEngine.MySql ? 65 : 129);
            Program.Check(!create.ApplyButton.IsEnabled, "New Database must enforce the selected engine’s identifier length.");
            create.NewNameInput.Text = name;
            Program.Check(create.ApplyButton.IsEnabled && create.Sql == expected,
                "New Database must preview the selected engine’s quoted SQL.");
            create.Close();
        }

        var table = new DatabaseObject("inventory", "Stock`Levels", DatabaseObjectKind.Table);
        var view = table with { Kind = DatabaseObjectKind.View };
        var column = new MySqlTableMember("Before", MySqlTableMemberKind.Column, "int");
        var index = new MySqlTableMember("old`index", MySqlTableMemberKind.Index, "BTREE");
        const string Qualified = "`inventory`.`Stock``Levels`";
        Program.Check(MySqlStatements.DropDatabase("inventory") == "DROP DATABASE `inventory`;" &&
            MySqlStatements.Drop(view) == $"DROP VIEW {Qualified};" &&
            MySqlStatements.Rename(view, "New View") == $"RENAME TABLE {Qualified} TO `inventory`.`New View`;" &&
            MySqlStatements.RenameTableMember(table, index, "new index") == $"ALTER TABLE {Qualified} RENAME INDEX `old``index` TO `new index`;",
            "Explorer commands must choose the correct statement and quote the original and new identifiers.");
        foreach (var (kind, expected) in new (MySqlTableMemberKind, string)[]
        {
            (MySqlTableMemberKind.Column, $"ALTER TABLE {Qualified} DROP COLUMN `Before`;"),
            (MySqlTableMemberKind.PrimaryKey, $"ALTER TABLE {Qualified} DROP PRIMARY KEY;"),
            (MySqlTableMemberKind.ForeignKey, $"ALTER TABLE {Qualified} DROP FOREIGN KEY `Before`;"),
            (MySqlTableMemberKind.CheckConstraint, $"ALTER TABLE {Qualified} DROP CHECK `Before`;"),
            (MySqlTableMemberKind.Index, $"ALTER TABLE {Qualified} DROP INDEX `Before`;"),
            (MySqlTableMemberKind.Trigger, "DROP TRIGGER `inventory`.`Before`;")
        })
        {
            Program.Check(MySqlStatements.DropTableMember(table, column with { Kind = kind }) == expected,
                $"Drop must use native syntax for a {kind}.");
        }
        Program.Check(MySqlStatements.RenameTableMember(table, column with { Kind = MySqlTableMemberKind.ForeignKey }, "new") is null,
            "The explorer must not offer a rename for a foreign key.");

        var rename = new ExplorerDdlPreview(Qualified, column.Name, null, next => MySqlStatements.RenameTableMember(table, column, next))
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10_000,
            Top = -10_000
        };
        var interact = rename.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                Program.Check(rename.Sql.Length == 0 && !rename.ApplyButton.IsEnabled, "Opening Rename must wait for a new name.");
                rename.NewNameInput.Text = " ";
                Program.Check(!rename.ApplyButton.IsEnabled, "An invalid name must not enable Rename.");
                rename.NewNameInput.Text = "After`Rename";
                Program.Check(rename.SqlPreview.IsReadOnly && rename.ApplyButton.IsEnabled &&
                    rename.Sql == $"ALTER TABLE {Qualified} RENAME COLUMN `Before` TO `After``Rename`;",
                    "Rename must show the exact SQL before the user can confirm.");
                Click(rename.ApplyButton);
            }
            finally
            {
                if (rename.IsVisible)
                {
                    rename.Close();
                }
            }
        }, DispatcherPriority.Background);
        bool confirmed = rename.ShowDialog() == true;
        await interact;
        Program.Check(confirmed, "Rename must report an explicit confirmation.");

        var drop = new ExplorerDdlPreview(Qualified, table.Name, MySqlStatements.Drop(table), null)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10_000,
            Top = -10_000
        };
        interact = drop.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                Program.Check(drop.Sql == $"DROP TABLE {Qualified};" && drop.SqlPreview.IsReadOnly && !drop.ApplyButton.IsDefault,
                    "Drop must preview the exact SQL and require its own confirmation.");
            }
            finally
            {
                drop.Close();
            }
        }, DispatcherPriority.Background);
        confirmed = drop.ShowDialog() == true;
        await interact;
        Program.Check(!confirmed, "Closing Drop must cancel the requested change.");
        Console.WriteLine("PASS Explorer create database, rename, and drop SQL previews");
    }

    private static async Task CheckExplorerContextMenuAsync(MainWindow window)
    {
        var tree = Find<TreeView>(window, "ObjectTree");
        var originalItems = tree.ItemsSource;
        bool wasEnabled = tree.IsEnabled;
        var options = new MySqlConnectionOptions("localhost", 3306, "fixture", "");
        var server = new WorkbayServer(new ConnectionRequest(ConnectionPreferences.FromConnection(options), ""));
        CheckExplorerDragText(server, GetActiveQuery(window).Editor);
        foreach (string key in new[] { "TableMenu", "DatabaseObjectMenu" })
        {
            var objectMenu = (ContextMenu)tree.Resources[key];
            Program.Check(objectMenu.Items.OfType<MenuItem>().All(item => !Equals(item.Header, "_Insert SELECT")),
                "Table and view context menus must omit Insert SELECT.");
        }
        var database = new ExplorerNode("Inventory", ExplorerNodeKind.Database)
        {
            Server = server,
            IsActive = true,
            IsExpanded = true
        };
        database.Children.Add(new ExplorerNode("Tables", ExplorerNodeKind.Folder));
        var root = new ExplorerNode("Test server", ExplorerNodeKind.Server) { Server = server, IsExpanded = true };
        root.Children.Add(database);
        tree.ItemsSource = new[] { root };
        tree.IsEnabled = true;
        try
        {
            var serverItem = GetChildContainer(window, tree, 0);
            var item = GetChildContainer(window, serverItem, 0);
            var row = GetNodeRow(window, item);
            var menu = row.ContextMenu ?? throw new InvalidOperationException("The database row is missing its context menu.");
            var child = GetNodeRow(window, GetChildContainer(window, item, 0));
            var expander = row.TranslatePoint(new Point(8, row.ActualHeight / 2), tree);
            double rightEdge = tree.ActualWidth - tree.Padding.Right - 4;
            double childY = child.TranslatePoint(new Point(0, child.ActualHeight / 2), tree).Y;
            Program.Check(ReferenceEquals(HitMenu(expander), menu), "The expander must target its row's menu.");
            Program.Check(ReferenceEquals(HitMenu(new Point(rightEdge, expander.Y)), menu), "The right edge must target its row's menu.");
            Program.Check(HitMenu(new Point(rightEdge, childY)) is null,
                "A child row without a menu must stay menu-free.");

            serverItem.IsSelected = true;
            tree.IsEnabled = true;
            var hit = (UIElement)tree.InputHitTest(new Point(rightEdge, expander.Y));
            hit.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            });
            Program.Check(item.IsSelected && !serverItem.IsSelected && ReferenceEquals(tree.SelectedItem, database),
                "Right-clicking the blank end of a row must move the selection to that row.");
            tree.IsEnabled = true;

            menu.PlacementTarget = row;
            menu.IsOpen = true;
            try
            {
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                var active = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "Activate"));
                var create = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_Create Table…"));
                Program.Check(menu.Parent is Popup { PopupAnimation: PopupAnimation.None } &&
                    menu.Background is SolidColorBrush { Color.A: 255, Opacity: 1 } &&
                    create.IsEnabled && create.Foreground is SolidColorBrush { Color.A: 255, Opacity: 1 } &&
                    !active.IsEnabled && !Equals(active.Foreground, create.Foreground),
                    "The database menu must open at full opacity and distinguish enabled commands from disabled commands.");

                var action = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_New Query"));
                Program.Check(action.IsEnabled, "New Query must be available even when the database is active.");
            }
            finally
            {
                menu.IsOpen = false;
                menu.ClearValue(ContextMenu.PlacementTargetProperty);
            }

            tree.ItemsSource = Enumerable.Range(1, 60)
                .Select(index => new ExplorerNode($"{new string('W', 72)} {index}", ExplorerNodeKind.Database))
                .ToArray();
            tree.IsEnabled = true;
            var wideRow = GetNodeRow(window, GetChildContainer(window, tree, 0));
            var scroll = FindChild<ScrollViewer>(tree, _ => true)!;
            CheckCompactScrollbar(scroll, Orientation.Horizontal);
            CheckCompactScrollbar(scroll, Orientation.Vertical);
            await CheckShiftWheelAsync(scroll, wideRow);

            double horizontalOffset = scroll.HorizontalOffset;
            wideRow.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.MouseWheelEvent });
            await WaitUntilAsync(() => scroll.VerticalOffset > 0, "The ordinary wheel must scroll the explorer vertically.");
            Program.Check(scroll.HorizontalOffset == horizontalOffset, "The ordinary wheel must keep the explorer's horizontal position.");
        }
        finally
        {
            tree.ItemsSource = originalItems;
            tree.IsEnabled = wasEnabled;
        }

        ContextMenu? HitMenu(Point point)
        {
            for (var hit = tree.InputHitTest(point) as DependencyObject;
                hit is not null && hit != tree; hit = VisualTreeHelper.GetParent(hit))
            {
                if (ContextMenuService.GetContextMenu(hit) is { } menu)
                {
                    return menu;
                }
            }
            return null;
        }
    }

    private static void CheckExplorerDragText(WorkbayServer mysql, SqlQueryEditor editor)
    {
        var sqlServer = new WorkbayServer(new ConnectionRequest(mysql.Preferences with
        {
            Engine = DatabaseEngine.SqlServer,
            IntegratedSecurity = true,
            Port = 0
        }, ""));
        var table = new ExplorerNode("line`items", ExplorerNodeKind.Table, new DatabaseObject("store db", "line`items", DatabaseObjectKind.Table))
        {
            Server = mysql
        };
        table.SetTableMembers([new CatalogMember("unit`price", CatalogMemberKind.Column, "decimal(10,2)")]);
        var view = new ExplorerNode("Recent]Orders", ExplorerNodeKind.View,
            new DatabaseObject("sales", "Recent]Orders", DatabaseObjectKind.View, "Store DB")) { Server = sqlServer };
        var routine = new ExplorerNode("refresh", ExplorerNodeKind.Routine,
            new DatabaseObject("sales", "refresh", DatabaseObjectKind.Procedure, "Store DB")) { Server = sqlServer };
        var folder = new ExplorerNode("Columns", ExplorerNodeKind.TableFolder, table.Item) { Server = mysql };

        Program.Check(editor.AllowDrop &&
            MainWindow.GetExplorerDragText(table) == "`store db`.`line``items`" &&
            MainWindow.GetExplorerDragText(table.Children.Single()) == "`unit``price`" &&
            MainWindow.GetExplorerDragText(view) == "[Store DB].[sales].[Recent]]Orders]" &&
            MainWindow.GetExplorerDragText(routine) == "[Store DB].[sales].[refresh]" &&
            MainWindow.GetExplorerDragText(ExplorerNode.Database("Store DB", sqlServer)) == "[Store DB]" &&
            MainWindow.GetExplorerDragText(folder) is null,
            "Explorer drags must offer quoted SQL names for both engines and skip grouping folders.");
    }

    private static async Task CheckDatabaseMenusAsync(MainWindow window, QueryPane original, string target, bool createDatabase)
    {
        var catalog = original.Server!;
        var tree = Find<TreeView>(window, "ObjectTree");
        var tabs = Find<TabControl>(window, "QueryTabs");
        var originalTab = (TabItem)tabs.SelectedItem;
        var server = GetChildContainer(window, tree, tree.Items.IndexOf(catalog.Root));
        var serverHeader = GetNodeHeader(window, server);
        var databases = GetChildContainer(window, server, 0);
        var folderRow = GetNodeRow(window, databases);
        var database = FindDatabase(window, databases, target);
        var databaseHeader = GetNodeHeader(window, database);
        var icon = GetEngineIcon(window, catalog.Engine);
        foreach (var header in new[] { serverHeader, databaseHeader })
        {
            Program.Check(FindChild<System.Windows.Shapes.Path>(header, path => path.Data is not null)?.Data?.ToString() == icon.ToString(),
                "The server and database icons must match their connection’s engine.");
        }
        CheckStatusEngineIcon(window, catalog.Engine);
        await CheckServerPickerIconAsync(window, catalog.Engine);
        string? originalDatabase = original.Database;
        await ClickRefreshAsync(window, databases);
        await WaitUntilAsync(() => original.Activity == "Refreshed Databases", "The Databases folder must offer a working Refresh.");
        Program.Check(ReferenceEquals(server.DataContext, catalog.Root) &&
            ReferenceEquals(database.DataContext, catalog.DatabaseNodes[target]) && original.Database == originalDatabase,
            "Refreshing the Databases folder must preserve current database nodes and the active query context.");
        foreach (var (row, expectedDatabase) in new[]
        {
            (GetNodeRow(window, server), originalDatabase),
            (folderRow, originalDatabase),
            (GetNodeRow(window, database), target)
        })
        {
            var menu = row.ContextMenu!;
            var action = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_New Query"));
            await ClickContextActionAsync(window, row, menu, menu.Items.IndexOf(action));
            var newQuery = GetActiveQuery(window);
            Program.Check(newQuery != original && newQuery.Server == catalog && newQuery.Database == expectedDatabase &&
                newQuery.Editor.Text.Length == 0 && original.Database == originalDatabase,
                "New Query must open a blank tab for the right-clicked server or database and keep the original tab's context.");
            var newTab = (TabItem)tabs.SelectedItem;
            MainWindow.CloseQueryCommand.Execute(newTab, window);
            await WaitUntilAsync(() => !tabs.Items.Contains(newTab), "The new query tab did not close.");
            tabs.SelectedItem = originalTab;
        }

        if (createDatabase)
        {
            string name = "sqlworkbay_menu_" + Guid.NewGuid().ToString("N");
            try
            {
                await ClickExplorerDdlActionAsync(window, folderRow, "CreateDatabase", preview =>
                {
                    preview.NewNameInput.Text = name;
                    Program.Check(preview.Title == "New Database" && preview.Sql == $"CREATE DATABASE {catalog.Quote(name)};",
                        "The Databases folder must open a database creation preview for its own connection.");
                    Click(preview.ApplyButton);
                });
                await WaitUntilAsync(() => catalog.DatabaseNodes.ContainsKey(name) && original.Activity == "Database created",
                    "New Database did not create the database and refresh Object Explorer.");
                Program.Check(GetActiveQuery(window) == original && original.Database == originalDatabase,
                    "Creating a database must preserve the open query’s database context.");
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                string sql = $"DROP DATABASE IF EXISTS {catalog.Quote(name)};";
                if (catalog.SqlServer is { } sqlServer)
                {
                    await sqlServer.ExecuteDdlAsync("master", sql, cleanup.Token);
                }
                else
                {
                    await catalog.MySql!.ExecuteDdlAsync(sql, cleanup.Token);
                }
                Click(Find<Button>(window, "RefreshButton"));
                await WaitUntilAsync(() => original.Activity == "Object Explorer refreshed" && !catalog.DatabaseNodes.ContainsKey(name),
                    "Object Explorer did not refresh after test cleanup.");
            }
        }

        Console.WriteLine($"PASS {catalog.Name} database icons and Explorer context menus");
    }

    private static Geometry GetEngineIcon(MainWindow window, DatabaseEngine engine) =>
        (Geometry)window.FindResource(engine == DatabaseEngine.MySql ? "MySqlEngineIcon" : "SqlServerEngineIcon");

    private static void CheckStatusEngineIcon(MainWindow window, DatabaseEngine engine)
    {
        var statusIcon = Find<System.Windows.Shapes.Path>(window, "ConnectionEngineIcon");
        Program.Check(statusIcon.IsVisible && statusIcon.Data?.ToString() == GetEngineIcon(window, engine).ToString(),
            "The status icon must match the selected query’s engine.");
    }

    private static async Task CheckServerPickerIconAsync(MainWindow window, DatabaseEngine engine, bool reconnect = false)
    {
        var picker = Find<ComboBox>(window, "ActiveServerBox");
        string expected = GetEngineIcon(window, engine).ToString();
        bool HasEngineIcon(DependencyObject parent) =>
            FindChild<System.Windows.Shapes.Path>(parent, path => path.Name == "ServerChoiceIcon") is { IsVisible: true } icon &&
            icon.Data?.ToString() == expected;

        window.UpdateLayout();
        if (!reconnect)
        {
            Program.Check(HasEngineIcon(picker), "The selected server must display its engine icon.");
        }

        picker.IsDropDownOpen = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            int index = reconnect ? picker.Items.Count - 1 : picker.SelectedIndex;
            Program.Check(picker.ItemContainerGenerator.ContainerFromIndex(index) is ComboBoxItem item && HasEngineIcon(item),
                "The server picker menu entry must display its engine icon.");
        }
        finally
        {
            picker.IsDropDownOpen = false;
        }
    }

    private static async Task CheckAutoRefreshControlAsync()
    {
        var refresh = new AutoRefreshControl();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window
        {
            Content = refresh,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10_000,
            Top = -10_000,
            ShowInTaskbar = false
        };
        refresh.RefreshRequested += async () =>
        {
            refresh.SetRefreshing(true);
            await completed.Task;
            refresh.SetRefreshing(false);
        };
        try
        {
            window.Show();
            Program.Check(refresh.RefreshCountdown.Visibility == Visibility.Collapsed && Equals(refresh.RefreshIntervalInput.SelectedItem, 5),
                "Auto Refresh must start disabled with a five-second interval selected.");
            refresh.RefreshIntervalInput.SelectedItem = 1;
            refresh.AutoRefreshInput.IsChecked = true;
            await WaitUntilAsync(() => refresh.RefreshCountdown.IsVisible && refresh.RefreshIndicator.HasAnimatedProperties &&
                refresh.RefreshIndicator.Value is > 0 and < 1, "The countdown must animate as the refresh approaches.");
            await WaitUntilAsync(() => refresh.RefreshIndicator.IsIndeterminate && refresh.RefreshCountdownText.Text == "Refreshing…",
                "The countdown must display a loading indicator during the refresh.");
            completed.SetResult();
            await WaitUntilAsync(() => !refresh.RefreshIndicator.IsIndeterminate && refresh.RefreshCountdownText.Text.StartsWith("Next in"),
                "A completed refresh must restart the countdown.");
            refresh.DisableAutoRefresh();
            Program.Check(refresh.RefreshCountdown.Visibility == Visibility.Collapsed && !refresh.RefreshIndicator.HasAnimatedProperties,
                "Disabling auto refresh must hide the indicator and stop the animation.");
        }
        finally
        {
            refresh.Stop();
            completed.TrySetResult();
            window.Close();
        }
        Console.WriteLine("PASS shared auto refresh interval, countdown, and loading state");
    }

    private static async Task CheckExplorerChangesAsync(MainWindow window, QueryPane query, string schema)
    {
        string before = $"sqlworkbay_explorer_{Guid.NewGuid():N}";
        string after = before + "_New";
        string sibling = before + "_sibling";
        string original = MySqlStatements.QualifiedName(schema, before);
        string renamed = MySqlStatements.QualifiedName(schema, after);
        string other = MySqlStatements.QualifiedName(schema, sibling);
        try
        {
            await ExecuteAsync(window, query, $"CREATE TABLE {original} (id INT PRIMARY KEY, label VARCHAR(32)); CREATE TABLE {other} (id INT PRIMARY KEY);");
            Click(Find<Button>(window, "RefreshButton"));
            await WaitUntilAsync(() => query.Activity == "Object Explorer refreshed", "The explorer did not refresh for the DDL check.");
            var tree = Find<TreeView>(window, "ObjectTree");
            var databases = GetChildContainer(window, GetChildContainer(window, tree, 0), 0);
            var database = FindDatabase(window, databases, schema);
            database.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            await WaitUntilAsync(() => !((ExplorerNode)database.DataContext).NeedsLoad, "The DDL fixture schema did not load.");
            var tables = GetChildContainer(window, database, 0);
            tables.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var beforeNode = tables.Items.OfType<ExplorerNode>().Single(node => node.Name == before);
            var siblingNode = tables.Items.OfType<ExplorerNode>().Single(node => node.Name == sibling);
            var table = GetChildContainer(window, tables, tables.Items.IndexOf(beforeNode));
            var siblingTable = GetChildContainer(window, tables, tables.Items.IndexOf(siblingNode));
            table.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            siblingTable.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var columns = GetChildContainer(window, table, 0);
            var indexes = GetChildContainer(window, siblingTable, (int)CatalogPart.Indexes);
            columns.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            indexes.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            await WaitUntilAsync(() => !((ExplorerNode)columns.DataContext).NeedsLoad && !((ExplorerNode)indexes.DataContext).NeedsLoad,
                "Both expanded metadata folders must finish loading before rename.");
            var originalRow = GetNodeRow(window, table);
            await ClickExplorerDdlActionAsync(window, originalRow, "Rename", preview =>
            {
                preview.NewNameInput.Text = after;
                Program.Check(preview.Sql == $"RENAME TABLE {original} TO {renamed};", "Rename must preview the selected table's SQL.");
                Click(preview.ApplyButton);
            });
            await WaitUntilAsync(() => query.Activity == "Rename completed", "A confirmed rename did not finish.");
            var renamedNode = tables.Items.OfType<ExplorerNode>().Single(node => node.Name.Equals(after, StringComparison.OrdinalIgnoreCase));
            renamed = MySqlStatements.QualifiedName(schema, renamedNode.Name);
            Program.Check(ReferenceEquals(renamedNode, beforeNode) && tables.IsExpanded && table.IsExpanded && columns.IsExpanded &&
                siblingTable.IsExpanded && indexes.IsExpanded && ((ExplorerNode)columns.DataContext).Item == renamedNode.Item &&
                columns.Items.OfType<ExplorerNode>().Any(node => node.Member?.Name == "label"),
                "Renaming a table must keep its open metadata folders and sibling branches expanded.");

            var label = columns.Items.OfType<ExplorerNode>().Single(node => node.Member?.Name == "label");
            var columnRow = GetNodeRow(window, GetChildContainer(window, columns, columns.Items.IndexOf(label)));
            await ClickExplorerDdlActionAsync(window, columnRow, "Rename", preview =>
            {
                preview.NewNameInput.Text = "display_label";
                Program.Check(preview.Sql == $"ALTER TABLE {renamed} RENAME COLUMN `label` TO `display_label`;",
                    "Renaming an expanded table must retarget its column actions to the new table name.");
                Click(preview.ApplyButton);
            });
            await WaitUntilAsync(() => MainWindow.ExecuteQueryCommand.CanExecute(null, window) && query.Activity == "Rename completed",
                "A confirmed column rename did not finish.");
            Program.Check(table.IsExpanded && columns.IsExpanded && indexes.IsExpanded &&
                columns.Items.OfType<ExplorerNode>().Any(node => node.Member?.Name == "display_label"),
                "Renaming a column must update its parent folder in place and keep all branches expanded.");

            var renamedRow = GetNodeRow(window, GetChildContainer(window, tables, tables.Items.IndexOf(renamedNode)));
            await ClickExplorerDdlActionAsync(window, renamedRow, "Drop", preview =>
            {
                Program.Check(preview.Sql == $"DROP TABLE {renamed};", "Drop must preview the selected table's SQL.");
                preview.Close();
            });
            await ExecuteAsync(window, query, $"SELECT COUNT(*) FROM {renamed};");

            await ClickExplorerDdlActionAsync(window, renamedRow, "Drop", preview => Click(preview.ApplyButton));
            await WaitUntilAsync(() => query.Activity == "Drop completed", "A confirmed drop did not finish.");
            tables = GetChildContainer(window, database, 0);
            Program.Check(!tables.Items.OfType<ExplorerNode>().Any(node => node.Name.Equals(after, StringComparison.OrdinalIgnoreCase)),
                "The explorer must remove the dropped table.");
        }
        finally
        {
            await ExecuteAsync(window, query, $"DROP TABLE IF EXISTS {original}, {renamed}, {other};");
        }
        Console.WriteLine("PASS live table and column renames preserve expanded Object Explorer branches");
    }

    private static async Task ClickExplorerDdlActionAsync(MainWindow window, FrameworkElement target, string action,
        Action<ExplorerDdlPreview> interact)
    {
        var menu = target.ContextMenu!;
        menu.PlacementTarget = target;
        menu.IsOpen = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            var entry = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, action));
            Program.Check(entry.IsEnabled && entry.Visibility == Visibility.Visible, $"The explorer must enable {action} for this node.");
            var confirmation = window.Dispatcher.InvokeAsync(() =>
            {
                var preview = Application.Current.Windows.OfType<ExplorerDdlPreview>().Single();
                try
                {
                    interact(preview);
                }
                finally
                {
                    if (preview.IsVisible)
                    {
                        preview.Close();
                    }
                }
            }, DispatcherPriority.Background);
            entry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await confirmation;
        }
        finally
        {
            menu.IsOpen = false;
        }
    }
}
