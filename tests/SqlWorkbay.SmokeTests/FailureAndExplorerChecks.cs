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
    private static async Task CheckCrashLogAsync(string Directory)
    {
        var Error = new InvalidOperationException("Test startup failure", new FormatException("Test inner exception"));
        string FilePath = CrashReporter.WriteLog(Directory, Error, "Startup check");
        string Log = await File.ReadAllTextAsync(FilePath);
        Program.Check(Path.GetDirectoryName(FilePath) == Path.Combine(Directory, "SqlWorkbay", "CrashLogs") &&
            Log.Contains("Startup check") && Log.Contains("InvalidOperationException: Test startup failure") &&
            Log.Contains("FormatException: Test inner exception"), "Crash logs must retain the failure context and nested exception.");
        Console.WriteLine("PASS local crash log diagnostics");
    }

    private static async Task CheckExplorerDdlPreviewAsync()
    {
        foreach (var (Engine, Name, Expected) in new[]
        {
            (DatabaseEngine.MySql, "stock`levels", "CREATE DATABASE `stock``levels`;"),
            (DatabaseEngine.SqlServer, "stock]levels", "CREATE DATABASE [stock]]levels];")
        })
        {
            var Server = new WorkbayServer(new ConnectionRequest(new ConnectionPreferences("localhost", 0, "", "",
                ConnectionTlsMode.VerifyIdentity, "", Engine), ""));
            var Create = new ExplorerDdlPreview("Test server", "", null, Server.Connection.CreateDatabaseSql,
                Server.Provider.CreateDatabaseNameRules, Create: true);
            Program.Check(!Create.ApplyButton.IsEnabled, "New Database must wait for a valid name.");
            Create.NewNameInput.Text = new string('x', Engine == DatabaseEngine.MySql ? 65 : 129);
            Program.Check(!Create.ApplyButton.IsEnabled, "New Database must enforce the selected engine’s identifier length.");
            Create.NewNameInput.Text = Name;
            Program.Check(Create.ApplyButton.IsEnabled && Create.Sql == Expected,
                "New Database must preview the selected engine’s quoted SQL.");
            Create.Close();
        }

        var Table = new DatabaseObject("inventory", "Stock`Levels", DatabaseObjectKind.Table);
        var View = Table with { Kind = DatabaseObjectKind.View };
        var Column = new MySqlTableMember("Before", MySqlTableMemberKind.Column, "int");
        var Index = new MySqlTableMember("old`index", MySqlTableMemberKind.Index, "BTREE");
        const string Qualified = "`inventory`.`Stock``Levels`";
        Program.Check(MySqlStatements.DropDatabase("inventory") == "DROP DATABASE `inventory`;" &&
            MySqlStatements.Drop(View) == $"DROP VIEW {Qualified};" &&
            MySqlStatements.Rename(View, "New View") == $"RENAME TABLE {Qualified} TO `inventory`.`New View`;" &&
            MySqlStatements.RenameTableMember(Table, Index, "new index") == $"ALTER TABLE {Qualified} RENAME INDEX `old``index` TO `new index`;",
            "Explorer commands must choose the correct statement and quote the original and new identifiers.");
        foreach (var (KindValue, Expected) in new (MySqlTableMemberKind, string)[]
        {
            (MySqlTableMemberKind.Column, $"ALTER TABLE {Qualified} DROP COLUMN `Before`;"),
            (MySqlTableMemberKind.PrimaryKey, $"ALTER TABLE {Qualified} DROP PRIMARY KEY;"),
            (MySqlTableMemberKind.ForeignKey, $"ALTER TABLE {Qualified} DROP FOREIGN KEY `Before`;"),
            (MySqlTableMemberKind.CheckConstraint, $"ALTER TABLE {Qualified} DROP CHECK `Before`;"),
            (MySqlTableMemberKind.Index, $"ALTER TABLE {Qualified} DROP INDEX `Before`;"),
            (MySqlTableMemberKind.Trigger, "DROP TRIGGER `inventory`.`Before`;")
        })
        {
            Program.Check(MySqlStatements.DropTableMember(Table, Column with { Kind = KindValue }) == Expected,
                $"Drop must use native syntax for a {KindValue}.");
        }
        Program.Check(MySqlStatements.RenameTableMember(Table, Column with { Kind = MySqlTableMemberKind.ForeignKey }, "new") is null,
            "The explorer must not offer a rename for a foreign key.");

        var Rename = new ExplorerDdlPreview(Qualified, Column.Name, null, Next => MySqlStatements.RenameTableMember(Table, Column, Next), DatabaseProviders.Get(DatabaseEngine.MySql).RenameObjectNameRules)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10_000,
            Top = -10_000
        };
        var Interact = Rename.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                Program.Check(Rename.Sql.Length == 0 && !Rename.ApplyButton.IsEnabled, "Opening Rename must wait for a new name.");
                Rename.NewNameInput.Text = " ";
                Program.Check(!Rename.ApplyButton.IsEnabled, "An invalid name must not enable Rename.");
                Rename.NewNameInput.Text = "After`Rename";
                Program.Check(Rename.SqlPreview.IsReadOnly && Rename.ApplyButton.IsEnabled &&
                    Rename.Sql == $"ALTER TABLE {Qualified} RENAME COLUMN `Before` TO `After``Rename`;",
                    "Rename must show the exact SQL before the user can confirm.");
                Click(Rename.ApplyButton);
            }
            finally
            {
                if (Rename.IsVisible)
                {
                    Rename.Close();
                }
            }
        }, DispatcherPriority.Background);
        bool Confirmed = Rename.ShowDialog() == true;
        await Interact;
        Program.Check(Confirmed, "Rename must report an explicit confirmation.");

        var Drop = new ExplorerDdlPreview(Qualified, Table.Name, MySqlStatements.Drop(Table), null)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10_000,
            Top = -10_000
        };
        Interact = Drop.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                Program.Check(Drop.Sql == $"DROP TABLE {Qualified};" && Drop.SqlPreview.IsReadOnly && !Drop.ApplyButton.IsDefault,
                    "Drop must preview the exact SQL and require its own confirmation.");
            }
            finally
            {
                Drop.Close();
            }
        }, DispatcherPriority.Background);
        Confirmed = Drop.ShowDialog() == true;
        await Interact;
        Program.Check(!Confirmed, "Closing Drop must cancel the requested change.");
        Console.WriteLine("PASS Explorer create database, rename, and drop SQL previews");
    }

    private static async Task CheckExplorerContextMenuAsync(MainWindow Window)
    {
        var Tree = Find<TreeView>(Window, "ObjectTree");
        var OriginalItems = Tree.ItemsSource;
        bool WasEnabled = Tree.IsEnabled;
        var Options = new MySqlConnectionOptions("localhost", 3306, "fixture", "");
        var TargetServer = new WorkbayServer(new ConnectionRequest(MySqlPreferences(Options), ""));
        CheckExplorerDragText(TargetServer, GetActiveQuery(Window).Editor);
        foreach (string Key in new[] { "TableMenu", "DatabaseObjectMenu" })
        {
            var ObjectMenu = (ContextMenu)Tree.Resources[Key];
            Program.Check(ObjectMenu.Items.OfType<MenuItem>().All(Item => !Equals(Item.Header, "_Insert SELECT")),
                "Table and view context menus must omit Insert SELECT.");
        }
        var Database = new ExplorerNode("Inventory", ExplorerNodeKind.Database)
        {
            Server = TargetServer,
            IsActive = true,
            IsExpanded = true
        };
        Database.Children.Add(new ExplorerNode("Tables", ExplorerNodeKind.Folder));
        var Root = new ExplorerNode("Test server", ExplorerNodeKind.Server) { Server = TargetServer, IsExpanded = true };
        Root.Children.Add(Database);
        Tree.ItemsSource = new[] { Root };
        Tree.IsEnabled = true;
        try
        {
            var ServerItem = GetChildContainer(Window, Tree, 0);
            var Item = GetChildContainer(Window, ServerItem, 0);
            var Row = GetNodeRow(Window, Item);
            var Menu = Row.ContextMenu ?? throw new InvalidOperationException("The database row is missing its context menu.");
            var Child = GetNodeRow(Window, GetChildContainer(Window, Item, 0));
            var Expander = Row.TranslatePoint(new Point(8, Row.ActualHeight / 2), Tree);
            double RightEdge = Tree.ActualWidth - Tree.Padding.Right - 4;
            double ChildY = Child.TranslatePoint(new Point(0, Child.ActualHeight / 2), Tree).Y;
            Program.Check(ReferenceEquals(HitMenu(Expander), Menu), "The expander must target its row's menu.");
            Program.Check(ReferenceEquals(HitMenu(new Point(RightEdge, Expander.Y)), Menu), "The right edge must target its row's menu.");
            Program.Check(HitMenu(new Point(RightEdge, ChildY)) is null,
                "A child row without a menu must stay menu-free.");

            ServerItem.IsSelected = true;
            Tree.IsEnabled = true;
            var Hit = (UIElement)Tree.InputHitTest(new Point(RightEdge, Expander.Y));
            Hit.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            });
            Program.Check(Item.IsSelected && !ServerItem.IsSelected && ReferenceEquals(Tree.SelectedItem, Database),
                "Right-clicking the blank end of a row must move the selection to that row.");
            Tree.IsEnabled = true;

            Menu.PlacementTarget = Row;
            Menu.IsOpen = true;
            try
            {
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                var Active = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Tag, "Activate"));
                var Create = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "_Create Table…"));
                Program.Check(Menu.Parent is Popup { PopupAnimation: PopupAnimation.None } &&
                    Menu.Background is SolidColorBrush { Color.A: 255, Opacity: 1 } &&
                    Create.IsEnabled && Create.Foreground is SolidColorBrush { Color.A: 255, Opacity: 1 } &&
                    !Active.IsEnabled && !Equals(Active.Foreground, Create.Foreground),
                    "The database menu must open at full opacity and distinguish enabled commands from disabled commands.");

                var Action = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "_New Query"));
                Program.Check(Action.IsEnabled, "New Query must be available even when the database is active.");
            }
            finally
            {
                Menu.IsOpen = false;
                Menu.ClearValue(ContextMenu.PlacementTargetProperty);
            }

            Tree.ItemsSource = Enumerable.Range(1, 60)
                .Select(Index => new ExplorerNode($"{new string('W', 72)} {Index}", ExplorerNodeKind.Database))
                .ToArray();
            Tree.IsEnabled = true;
            var WideRow = GetNodeRow(Window, GetChildContainer(Window, Tree, 0));
            var Scroll = FindChild<ScrollViewer>(Tree, _ => true)!;
            CheckCompactScrollbar(Scroll, Orientation.Horizontal);
            CheckCompactScrollbar(Scroll, Orientation.Vertical);
            await CheckShiftWheelAsync(Scroll, WideRow);

            double HorizontalOffset = Scroll.HorizontalOffset;
            WideRow.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.MouseWheelEvent });
            await WaitUntilAsync(() => Scroll.VerticalOffset > 0, "The ordinary wheel must scroll the explorer vertically.");
            Program.Check(Scroll.HorizontalOffset == HorizontalOffset, "The ordinary wheel must keep the explorer's horizontal position.");
        }
        finally
        {
            Tree.ItemsSource = OriginalItems;
            Tree.IsEnabled = WasEnabled;
        }

        ContextMenu? HitMenu(Point PointArgument)
        {
            for (var Hit = Tree.InputHitTest(PointArgument) as DependencyObject;
                Hit is not null && Hit != Tree; Hit = VisualTreeHelper.GetParent(Hit))
            {
                if (ContextMenuService.GetContextMenu(Hit) is { } Menu)
                {
                    return Menu;
                }
            }
            return null;
        }
    }

    private static void CheckExplorerDragText(WorkbayServer Mysql, SqlQueryEditor Editor)
    {
        var SqlServer = new WorkbayServer(new ConnectionRequest(Mysql.Preferences with
        {
            Engine = DatabaseEngine.SqlServer,
            IntegratedSecurity = true,
            Port = 0
        }, ""));
        var Table = new ExplorerNode("line`items", ExplorerNodeKind.Table, new DatabaseObject("store db", "line`items", DatabaseObjectKind.Table))
        {
            Server = Mysql
        };
        Table.SetTableMembers([new CatalogMember("unit`price", CatalogMemberKind.Column, "decimal(10,2)")]);
        var View = new ExplorerNode("Recent]Orders", ExplorerNodeKind.View,
            new DatabaseObject("sales", "Recent]Orders", DatabaseObjectKind.View, "Store DB"))
        { Server = SqlServer };
        var Routine = new ExplorerNode("refresh", ExplorerNodeKind.Routine,
            new DatabaseObject("sales", "refresh", DatabaseObjectKind.Procedure, "Store DB"))
        { Server = SqlServer };
        var Folder = new ExplorerNode("Columns", ExplorerNodeKind.TableFolder, Table.Item) { Server = Mysql };

        Program.Check(Editor.AllowDrop &&
            MainWindow.GetExplorerDragText(Table) == "`store db`.`line``items`" &&
            MainWindow.GetExplorerDragText(Table.Children.Single()) == "`unit``price`" &&
            MainWindow.GetExplorerDragText(View) == "[Store DB].[sales].[Recent]]Orders]" &&
            MainWindow.GetExplorerDragText(Routine) == "[Store DB].[sales].[refresh]" &&
            MainWindow.GetExplorerDragText(ExplorerNode.Database("Store DB", SqlServer)) == "[Store DB]" &&
            MainWindow.GetExplorerDragText(Folder) is null,
            "Explorer drags must offer quoted SQL names for both engines and skip grouping folders.");
    }

    private static async Task CheckDatabaseMenusAsync(MainWindow Window, QueryPane Original, string Target, bool CreateDatabase)
    {
        var Catalog = Original.Server!;
        var Tree = Find<TreeView>(Window, "ObjectTree");
        var Tabs = Find<TabControl>(Window, "QueryTabs");
        var OriginalTab = (TabItem)Tabs.SelectedItem;
        var Server = GetChildContainer(Window, Tree, Tree.Items.IndexOf(Catalog.Root));
        var ServerHeader = GetNodeHeader(Window, Server);
        var Databases = GetChildContainer(Window, Server, 0);
        var FolderRow = GetNodeRow(Window, Databases);
        var Database = FindDatabase(Window, Databases, Target);
        var DatabaseHeader = GetNodeHeader(Window, Database);
        var Icon = GetEngineIcon(Window, Catalog.Engine);
        foreach (var Header in new[] { ServerHeader, DatabaseHeader })
        {
            Program.Check(FindChild<System.Windows.Shapes.Path>(Header, Path => Path.Data is not null)?.Data?.ToString() == Icon.ToString(),
                "The server and database icons must match their connection’s engine.");
        }
        CheckStatusEngineIcon(Window, Catalog.Engine);
        await CheckServerPickerIconAsync(Window, Catalog.Engine);
        string? OriginalDatabase = Original.Database;
        await ClickRefreshAsync(Window, Databases);
        await WaitUntilAsync(() => Original.Activity == "Refreshed Databases", "The Databases folder must offer a working Refresh.");
        Program.Check(ReferenceEquals(Server.DataContext, Catalog.Root) &&
            ReferenceEquals(Database.DataContext, Catalog.DatabaseNodes[Target]) && Original.Database == OriginalDatabase,
            "Refreshing the Databases folder must preserve current database nodes and the active query context.");
        foreach (var (Row, ExpectedDatabase) in new[]
        {
            (GetNodeRow(Window, Server), OriginalDatabase),
            (FolderRow, OriginalDatabase),
            (GetNodeRow(Window, Database), Target)
        })
        {
            var Menu = Row.ContextMenu!;
            var Action = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "_New Query"));
            await ClickContextActionAsync(Window, Row, Menu, Menu.Items.IndexOf(Action));
            var NewQuery = GetActiveQuery(Window);
            Program.Check(NewQuery != Original && NewQuery.Server == Catalog && NewQuery.Database == ExpectedDatabase &&
                NewQuery.Editor.Text.Length == 0 && Original.Database == OriginalDatabase,
                "New Query must open a blank tab for the right-clicked server or database and keep the original tab's context.");
            var NewTab = (TabItem)Tabs.SelectedItem;
            MainWindow.CloseQueryCommand.Execute(NewTab, Window);
            await WaitUntilAsync(() => !Tabs.Items.Contains(NewTab), "The new query tab did not close.");
            Tabs.SelectedItem = OriginalTab;
        }

        if (CreateDatabase)
        {
            string Name = "sqlworkbay_menu_" + Guid.NewGuid().ToString("N");
            try
            {
                await ClickExplorerDdlActionAsync(Window, FolderRow, "CreateDatabase", Preview =>
                {
                    Preview.NewNameInput.Text = Name;
                    Program.Check(Preview.Title == "New Database" && Preview.Sql == $"CREATE DATABASE {Catalog.Quote(Name)};",
                        "The Databases folder must open a database creation preview for its own connection.");
                    Click(Preview.ApplyButton);
                });
                await WaitUntilAsync(() => Catalog.DatabaseNodes.ContainsKey(Name) && Original.Activity == "Database created",
                    "New Database did not create the database and refresh Object Explorer.");
                Program.Check(GetActiveQuery(Window) == Original && Original.Database == OriginalDatabase,
                    "Creating a database must preserve the open query’s database context.");
            }
            finally
            {
                using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                string Sql = $"DROP DATABASE IF EXISTS {Catalog.Quote(Name)};";
                await Catalog.Connection.ExecuteDdlAsync(null, Sql, Cleanup.Token);
                Click(Find<Button>(Window, "RefreshButton"));
                await WaitUntilAsync(() => Original.Activity == "Object Explorer refreshed" && !Catalog.DatabaseNodes.ContainsKey(Name),
                    "Object Explorer did not refresh after test cleanup.");
            }
        }

        Console.WriteLine($"PASS {Catalog.Name} database icons and Explorer context menus");
    }

    private static Geometry GetEngineIcon(MainWindow Window, DatabaseEngine Engine) =>
        (Geometry)Window.FindResource(Engine == DatabaseEngine.MySql ? "DatabaseCylinderIcon" : "DatabaseStackIcon");

    private static void CheckStatusEngineIcon(MainWindow Window, DatabaseEngine Engine)
    {
        var StatusIcon = Find<System.Windows.Shapes.Path>(Window, "ConnectionEngineIcon");
        Program.Check(StatusIcon.IsVisible && StatusIcon.Data?.ToString() == GetEngineIcon(Window, Engine).ToString(),
            "The status icon must match the selected query’s engine.");
    }

    private static async Task CheckServerPickerIconAsync(MainWindow Window, DatabaseEngine Engine, bool Reconnect = false)
    {
        var Picker = Find<ComboBox>(Window, "ActiveServerBox");
        string Expected = GetEngineIcon(Window, Engine).ToString();
        bool HasEngineIcon(DependencyObject Parent) =>
            FindChild<System.Windows.Shapes.Path>(Parent, Path => Path.Name == "ServerChoiceIcon") is { IsVisible: true } Icon &&
            Icon.Data?.ToString() == Expected;

        Window.UpdateLayout();
        if (!Reconnect)
        {
            Program.Check(HasEngineIcon(Picker), "The selected server must display its engine icon.");
        }

        Picker.IsDropDownOpen = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            int Index = Reconnect ? Picker.Items.Count - 1 : Picker.SelectedIndex;
            Program.Check(Picker.ItemContainerGenerator.ContainerFromIndex(Index) is ComboBoxItem Item && HasEngineIcon(Item),
                "The server picker menu entry must display its engine icon.");
        }
        finally
        {
            Picker.IsDropDownOpen = false;
        }
    }

    private static async Task CheckAutoRefreshControlAsync()
    {
        var Refresh = new AutoRefreshControl();
        var Completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var WindowValue = new Window
        {
            Content = Refresh,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10_000,
            Top = -10_000,
            ShowInTaskbar = false
        };
        Refresh.RefreshRequested += async () =>
        {
            Refresh.SetRefreshing(true);
            await Completed.Task;
            Refresh.SetRefreshing(false);
        };
        try
        {
            WindowValue.Show();
            Program.Check(Refresh.RefreshCountdown.Visibility == Visibility.Collapsed && Equals(Refresh.RefreshIntervalInput.SelectedItem, 5),
                "Auto Refresh must start disabled with a five-second interval selected.");
            Refresh.RefreshIntervalInput.SelectedItem = 1;
            Refresh.AutoRefreshInput.IsChecked = true;
            await WaitUntilAsync(() => Refresh.RefreshCountdown.IsVisible && Refresh.RefreshIndicator.HasAnimatedProperties &&
                Refresh.RefreshIndicator.Value is > 0 and < 1, "The countdown must animate as the refresh approaches.");
            await WaitUntilAsync(() => Refresh.RefreshIndicator.IsIndeterminate && Refresh.RefreshCountdownText.Text == "Refreshing…",
                "The countdown must display a loading indicator during the refresh.");
            Completed.SetResult();
            await WaitUntilAsync(() => !Refresh.RefreshIndicator.IsIndeterminate && Refresh.RefreshCountdownText.Text.StartsWith("Next in"),
                "A completed refresh must restart the countdown.");
            Refresh.DisableAutoRefresh();
            Program.Check(Refresh.RefreshCountdown.Visibility == Visibility.Collapsed && !Refresh.RefreshIndicator.HasAnimatedProperties,
                "Disabling auto refresh must hide the indicator and stop the animation.");
        }
        finally
        {
            Refresh.Stop();
            Completed.TrySetResult();
            WindowValue.Close();
        }
        Console.WriteLine("PASS shared auto refresh interval, countdown, and loading state");
    }

    private static async Task CheckExplorerChangesAsync(MainWindow Window, QueryPane Query, string Schema)
    {
        string Before = $"sqlworkbay_explorer_{Guid.NewGuid():N}";
        string After = Before + "_New";
        string Sibling = Before + "_sibling";
        string Original = MySqlStatements.QualifiedName(Schema, Before);
        string Renamed = MySqlStatements.QualifiedName(Schema, After);
        string Other = MySqlStatements.QualifiedName(Schema, Sibling);
        try
        {
            await ExecuteAsync(Window, Query, $"CREATE TABLE {Original} (id INT PRIMARY KEY, label VARCHAR(32)); CREATE TABLE {Other} (id INT PRIMARY KEY);");
            Click(Find<Button>(Window, "RefreshButton"));
            await WaitUntilAsync(() => Query.Activity == "Object Explorer refreshed", "The explorer did not refresh for the DDL check.");
            var Tree = Find<TreeView>(Window, "ObjectTree");
            var Databases = GetChildContainer(Window, GetChildContainer(Window, Tree, 0), 0);
            var Database = FindDatabase(Window, Databases, Schema);
            Database.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            await WaitUntilAsync(() => !((ExplorerNode)Database.DataContext).NeedsLoad, "The DDL fixture schema did not load.");
            var Tables = GetChildContainer(Window, Database, 0);
            Tables.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var BeforeNode = Tables.Items.OfType<ExplorerNode>().Single(Node => Node.Name == Before);
            var SiblingNode = Tables.Items.OfType<ExplorerNode>().Single(Node => Node.Name == Sibling);
            var Table = GetChildContainer(Window, Tables, Tables.Items.IndexOf(BeforeNode));
            var SiblingTable = GetChildContainer(Window, Tables, Tables.Items.IndexOf(SiblingNode));
            Table.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            SiblingTable.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            var Columns = GetChildContainer(Window, Table, 0);
            var Indexes = GetChildContainer(Window, SiblingTable, (int)CatalogPart.Indexes);
            Columns.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            Indexes.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            await WaitUntilAsync(() => !((ExplorerNode)Columns.DataContext).NeedsLoad && !((ExplorerNode)Indexes.DataContext).NeedsLoad,
                "Both expanded metadata folders must finish loading before rename.");
            var OriginalRow = GetNodeRow(Window, Table);
            await ClickExplorerDdlActionAsync(Window, OriginalRow, "Rename", Preview =>
            {
                Preview.NewNameInput.Text = After;
                Program.Check(Preview.Sql == $"RENAME TABLE {Original} TO {Renamed};", "Rename must preview the selected table's SQL.");
                Click(Preview.ApplyButton);
            });
            await WaitUntilAsync(() => Query.Activity == "Rename completed", "A confirmed rename did not finish.");
            var RenamedNode = Tables.Items.OfType<ExplorerNode>().Single(Node => Node.Name.Equals(After, StringComparison.OrdinalIgnoreCase));
            Renamed = MySqlStatements.QualifiedName(Schema, RenamedNode.Name);
            Program.Check(ReferenceEquals(RenamedNode, BeforeNode) && Tables.IsExpanded && Table.IsExpanded && Columns.IsExpanded &&
                SiblingTable.IsExpanded && Indexes.IsExpanded && ((ExplorerNode)Columns.DataContext).Item == RenamedNode.Item &&
                Columns.Items.OfType<ExplorerNode>().Any(Node => Node.Member?.Name == "label"),
                "Renaming a table must keep its open metadata folders and sibling branches expanded.");

            var Label = Columns.Items.OfType<ExplorerNode>().Single(Node => Node.Member?.Name == "label");
            var ColumnRow = GetNodeRow(Window, GetChildContainer(Window, Columns, Columns.Items.IndexOf(Label)));
            await ClickExplorerDdlActionAsync(Window, ColumnRow, "Rename", Preview =>
            {
                Preview.NewNameInput.Text = "display_label";
                Program.Check(Preview.Sql == $"ALTER TABLE {Renamed} RENAME COLUMN `label` TO `display_label`;",
                    "Renaming an expanded table must retarget its column actions to the new table name.");
                Click(Preview.ApplyButton);
            });
            await WaitUntilAsync(() => MainWindow.ExecuteQueryCommand.CanExecute(null, Window) && Query.Activity == "Rename completed",
                "A confirmed column rename did not finish.");
            Program.Check(Table.IsExpanded && Columns.IsExpanded && Indexes.IsExpanded &&
                Columns.Items.OfType<ExplorerNode>().Any(Node => Node.Member?.Name == "display_label"),
                "Renaming a column must update its parent folder in place and keep all branches expanded.");

            var RenamedRow = GetNodeRow(Window, GetChildContainer(Window, Tables, Tables.Items.IndexOf(RenamedNode)));
            await ClickExplorerDdlActionAsync(Window, RenamedRow, "Drop", Preview =>
            {
                Program.Check(Preview.Sql == $"DROP TABLE {Renamed};", "Drop must preview the selected table's SQL.");
                Preview.Close();
            });
            await ExecuteAsync(Window, Query, $"SELECT COUNT(*) FROM {Renamed};");

            await ClickExplorerDdlActionAsync(Window, RenamedRow, "Drop", Preview => Click(Preview.ApplyButton));
            await WaitUntilAsync(() => Query.Activity == "Drop completed", "A confirmed drop did not finish.");
            Tables = GetChildContainer(Window, Database, 0);
            Program.Check(!Tables.Items.OfType<ExplorerNode>().Any(Node => Node.Name.Equals(After, StringComparison.OrdinalIgnoreCase)),
                "The explorer must remove the dropped table.");
        }
        finally
        {
            await ExecuteAsync(Window, Query, $"DROP TABLE IF EXISTS {Original}, {Renamed}, {Other};");
        }
        Console.WriteLine("PASS live table and column renames preserve expanded Object Explorer branches");
    }

    private static async Task ClickExplorerDdlActionAsync(MainWindow Window, FrameworkElement Target, string ActionArgument,
        Action<ExplorerDdlPreview> Interact)
    {
        var Menu = Target.ContextMenu!;
        Menu.PlacementTarget = Target;
        Menu.IsOpen = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            var Entry = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Tag, ActionArgument));
            Program.Check(Entry.IsEnabled && Entry.Visibility == Visibility.Visible, $"The explorer must enable {ActionArgument} for this node.");
            var Confirmation = Window.Dispatcher.InvokeAsync(() =>
            {
                var Preview = Application.Current.Windows.OfType<ExplorerDdlPreview>().Single();
                try
                {
                    Interact(Preview);
                }
                finally
                {
                    if (Preview.IsVisible)
                    {
                        Preview.Close();
                    }
                }
            }, DispatcherPriority.Background);
            Entry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Confirmation;
        }
        finally
        {
            Menu.IsOpen = false;
        }
    }
}
