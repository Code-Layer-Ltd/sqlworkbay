using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    public static async Task RunAsync(MySqlConnectionOptions? options = null)
    {
        var temporaryDirectory = Directory.CreateTempSubdirectory("sqlworkbay-window-");
        string settingsPath = Path.Combine(temporaryDirectory.FullName, "connection.json");
        try
        {
            if (options is null)
            {
                await CheckUserDataMigrationAsync(temporaryDirectory.FullName);
                await CheckShellAndSettingsAsync(settingsPath);
                await CheckRestoredTabLayoutAsync(temporaryDirectory.FullName);
                await CheckStartupConnectionsAsync(temporaryDirectory.FullName);
                await CheckCrashLogAsync(temporaryDirectory.FullName);
                await CheckExplorerDdlPreviewAsync();
                await CheckAutoRefreshControlAsync();
                await CheckQueryDocumentsAsync(temporaryDirectory.FullName);
                await CheckWorkspaceCustomizationAsync(temporaryDirectory.FullName);
                await CheckMdbWindowAsync(temporaryDirectory.FullName);
                await CheckSqliteWindowAsync(temporaryDirectory.FullName);
                await CheckDriverConnectionDialogAsync();
            }
            else
            {
                await CheckRememberedMySqlStartupAsync(options, temporaryDirectory.FullName);
                await CheckConnectedWindowAsync(options, settingsPath);
            }
        }
        finally
        {
            temporaryDirectory.Delete(recursive: true);
        }
    }

    private static async Task CheckShellAndSettingsAsync(string settingsPath)
    {
        var file = new ConnectionPreferencesFile(settingsPath);
        Program.Check(file.Load() is null, "Missing connection settings should use the defaults.");
        await File.WriteAllTextAsync(settingsPath, "{ incomplete");
        var window = CreateWindow(settingsPath);
        try
        {
            window.Show();
            var first = GetActiveQuery(window);
            Program.Check(first.Editor.Text.StartsWith("SELECT VERSION()", StringComparison.Ordinal), "The query editor should start with a runnable example.");
            Program.Check(!MainWindow.ExecuteQueryCommand.CanExecute(null, window), "Execute must be disabled until connected.");
            Program.Check(first.ResultsGrid.EnableRowVirtualization &&
                first.ResultsGrid.EnableColumnVirtualization && first.ResultsGrid.ClipboardCopyMode == DataGridClipboardCopyMode.ExcludeHeader,
                "The results grid must be virtualized, copy values without headers, and edit through a preview.");
            Program.Check(window.InputBindings.OfType<KeyBinding>().Any(binding => binding.Key == Key.F5 && binding.Command == MainWindow.ExecuteQueryCommand),
                "F5 must execute the SQL.");
            Program.Check(Find<TextBlock>(window, "ActivityStatus").Text == "Connection settings unavailable",
                "Damaged settings must leave the app usable and surface an error.");
            Program.Check(Find<ToggleButton>(window, "ToggleResultsButton").Content is Geometry &&
                Find<Button>(window, "RefreshButton").Content is Geometry && window.Icon is not null,
                "The results toggle, explorer icon, and app icon must be available.");
            var menuBar = Find<Menu>(window, "MenuBar");
            var menus = menuBar.Items.OfType<MenuItem>().ToArray();
            Program.Check(menus.All(menu => menu.Icon is null) &&
                menus.SelectMany(menu => menu.Items.OfType<MenuItem>()).All(item => item.Icon is Geometry),
                "The menu headings must use text while submenu commands keep their icons.");
            var title = Find<TextBlock>(window, "WindowTitle");
            var help = menus.Single(menu => Equals(menu.Header, "_Help"));
            Program.Check(help.Items.OfType<MenuItem>().Select(item => item.Header).SequenceEqual(
                ["_Report an Issue", "_Feature Request", "_About"]),
                "Help must offer issue reporting, feature requests, and the project home in the menu bar.");
            var sizeButton = Find<Button>(window, "WindowSizeButton");
            var titleBar = Find<Grid>(window, "TitleBar");
            Program.Check(ReferenceEquals(menuBar.Parent, titleBar) && ReferenceEquals(title.Parent, titleBar) &&
                ReferenceEquals(((FrameworkElement)sizeButton.Parent).Parent, titleBar) &&
                title.Text == window.Title && WindowChrome.GetIsHitTestVisibleInChrome(menuBar) &&
                WindowChrome.GetIsHitTestVisibleInChrome(sizeButton),
                "The menu, title, and usable window controls must share the title bar.");
            await CheckWindowMenuAsync(window);
            Click(sizeButton);
            await WaitUntilAsync(() => window.WindowState == WindowState.Maximized &&
                AutomationProperties.GetName(sizeButton) == "Restore", "The maximize button must switch to Restore.");
            Click(sizeButton);
            await WaitUntilAsync(() => window.WindowState == WindowState.Normal &&
                AutomationProperties.GetName(sizeButton) == "Maximize", "The restore button must return to the windowed layout.");
            CheckRestoredWindowFrame(window);
            var fileMenu = menus[0];
            window.UpdateLayout();
            CheckLiveExplorerResize(window, first.Editor);
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            fileMenu.ApplyTemplate();
            fileMenu.IsSubmenuOpen = true;
            var menuHeader = (Border)fileMenu.Template.FindName("MenuHeader", fileMenu);
            var hoverBrush = (SolidColorBrush)fileMenu.FindResource("MenuHotSurface");
            Program.Check(((SolidColorBrush)fileMenu.Foreground).Color == Color.FromRgb(23, 45, 69) &&
                hoverBrush.Color == Color.FromRgb(199, 228, 243) &&
                (!fileMenu.IsSubmenuOpen || Equals(menuHeader.Background, hoverBrush)),
                "The default menu must use dark text on a light blue highlight.");
            fileMenu.IsSubmenuOpen = false;
            await CheckExplorerContextMenuAsync(window);
            await CheckLocalEditorAsync(window, first.Editor);
            await CheckEditorSearchAsync(window, first);
            CheckEditorFormattingCommand(window, first);

            first.Editor.Select(0, 6);
            var tabs = Find<TabControl>(window, "QueryTabs");
            var newQueryButton = (Button)tabs.Template.FindName("NewQueryTabButton", tabs);
            var firstTab = (TabItem)tabs.SelectedItem;
            window.UpdateLayout();
            var serverPicker = Find<ComboBox>(window, "ActiveServerBox");
            var databasePicker = Find<ComboBox>(window, "ActiveDatabaseBox");
            var pickerGroup = (StackPanel)serverPicker.Parent;
            Program.Check(pickerGroup.Children.IndexOf(serverPicker) < pickerGroup.Children.IndexOf(databasePicker) &&
                serverPicker.IsEnabled && serverPicker.Items.Count == 1,
                "The server picker must precede the database picker and offer Connect on a disconnected query.");
            var close = FindChild<Button>(firstTab, button => System.Windows.Automation.AutomationProperties.GetName(button) == "Close tab");
            Program.Check(close is not null && FindChild<System.Windows.Shapes.Path>(close, path => path.Width == 10) is not null &&
                close.ActualWidth >= 22, "The query tab must use a smaller close glyph with the existing click target.");
            var headerEnd = firstTab.TranslatePoint(new Point(firstTab.ActualWidth, 0), tabs);
            var buttonStart = newQueryButton.TranslatePoint(new Point(), tabs);
            Program.Check(newQueryButton.IsVisible && newQueryButton.IsEnabled &&
                buttonStart.X >= headerEnd.X && buttonStart.X - headerEnd.X < 12 &&
                buttonStart.Y < headerEnd.Y + firstTab.ActualHeight,
                "The New Query button must appear alongside the tab headers.");
            var invokeNewQuery = (IInvokeProvider)new ButtonAutomationPeer(newQueryButton).GetPattern(PatternInterface.Invoke);
            invokeNewQuery.Invoke();
            await WaitUntilAsync(() => tabs.Items.Count == 2, "The plus button did not open a new query tab.");
            var second = GetActiveQuery(window);
            Program.Check(second != first && second.Editor.Text.Length == 0, "The plus button should select a blank, independent tab.");
            second.Editor.Text = "SELECT 12";
            var closeShortcut = window.InputBindings.OfType<KeyBinding>()
                .Single(binding => binding.Key == Key.F4 && binding.Modifiers == ModifierKeys.Control);
            Program.Check(closeShortcut.Command == MainWindow.CloseQueryCommand && window.InputBindings.OfType<KeyBinding>()
                .Any(binding => binding.Key == Key.W && binding.Modifiers == ModifierKeys.Control && binding.Command == closeShortcut.Command),
                "Ctrl+F4 and Ctrl+W should both use the Close Tab command.");
            ((RoutedCommand)closeShortcut.Command).Execute(closeShortcut.CommandParameter, window);
            await WaitUntilAsync(() => ReferenceEquals(GetActiveQuery(window), first), "Closing the new tab with the Ctrl+F4 command did not return to the first.");
            Program.Check(first.Editor.SelectedText == "SELECT", "The first tab must retain its selection after another tab is closed.");
            await CheckOutputAndTabMenuAsync(window, first);
            var settings = OpenSettings(window);
            Program.Check(settings.RowLimitInput.Text == "5000" && settings.SafeUpdatesInput.IsChecked == true,
                    "Settings must default to 5,000 rows with SAFE UPDATES enabled.");
            Program.Check(settings.Categories.SelectedIndex == 0 && settings.ThemeInput.SelectedIndex == 0 &&
                ((SolidColorBrush)settings.Background).Color == Color.FromRgb(249, 253, 255),
                "The default theme must apply the light blue palette.");
            CheckThemeContrast(window, settings);
            settings.RowLimitInput.Text = "0";
            Program.Check(settings.ValidationText.Visibility == Visibility.Visible, "Settings must reject a zero row limit.");
            settings.RowLimitInput.Text = "19";
            settings.SafeUpdatesInput.IsChecked = false;
            settings.ThemeInput.SelectedIndex = 1;
            settings.RecordHistoryInput.IsChecked = false;
            Program.Check(((SolidColorBrush)settings.Background).Color == Colors.White && ReferenceEquals(settings, OpenSettings(window)),
                "Light gray must apply immediately and Settings must reuse its existing tab.");
            settings.ThemeInput.SelectedValue = WorkbayThemeName.DarkPlum;
            Program.Check(((SolidColorBrush)settings.Background).Color == Color.FromRgb(34, 28, 43),
                "A new theme must apply its palette immediately.");
            var savedFile = new LocalJsonFile<WorkbaySettings>(Path.Combine(Path.GetDirectoryName(settingsPath)!, "settings.json"));
            await WaitUntilAsync(() => savedFile.Load() is { DefaultSelectLimit: 19, ConfirmUnsafeUpdates: false,
                Theme: WorkbayThemeName.DarkPlum, RecordQueryHistory: false }, "The final settings changes were not autosaved.");
        }
        finally
        {
            await CloseAsync(window);
        }

        var sample = new MySqlConnectionOptions("remembered.example", 3307, "remembered-user", "fixture-password")
        {
            Database = "remembered-database",
            TlsMode = MySqlTlsMode.RequireEncryption
        };
        var preferences = ConnectionPreferences.FromConnection(sample);
        await file.SaveAsync(preferences, CancellationToken.None);
        Program.Check(file.Load() == preferences, "Connection details must survive a JSON round trip.");
        CheckSavedFile(settingsPath, sample);
        await CheckSavedDialogAsync(settingsPath, preferences);
        var reopened = CreateWindow(settingsPath);
        try
        {
            reopened.Show();
            var settings = OpenSettings(reopened);
            Program.Check(settings.RowLimitInput.Text == "19" && settings.SafeUpdatesInput.IsChecked == false &&
                Equals(settings.ThemeInput.SelectedValue, WorkbayThemeName.DarkPlum) && settings.RecordHistoryInput.IsChecked == false,
                "Query settings must reload with their saved values.");
            await CheckWindowIconDoubleClickAsync(reopened);
        }
        finally
        {
            if (reopened.IsVisible)
            {
                await CloseAsync(reopened);
            }
        }
        Console.WriteLine("PASS Windows shell, output visibility, tab context menu, and settings across restarts");
    }

    private static void CheckRestoredWindowFrame(MainWindow window)
    {
        const int cornerPreference = 33;
        nint handle = new WindowInteropHelper(window).Handle;
        Program.Check(DwmGetWindowAttribute(handle, cornerPreference, out uint corners, sizeof(uint)) >= 0 && corners == 2,
            "The restored window must opt into rounded Windows corners.");
        Program.Check(WindowChrome.GetWindowChrome(window)?.GlassFrameThickness.Top > 0,
            "The restored window must let Windows render the frame.");
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint handle, int attribute, out uint value, int valueSize);

    private static async Task CheckWindowMenuAsync(MainWindow window)
    {
        var icon = Find<Button>(window, "WindowMenuButton");
        Program.Check(WindowChrome.GetIsHitTestVisibleInChrome(icon) &&
            AutomationProperties.GetName(icon) == "Window menu", "The title bar icon must accept clicks and identify the window menu.");

        const int enterMenuLoop = 0x0211;
        const int cancelMode = 0x001F;
        bool menuOpened = false;
        var source = (HwndSource)PresentationSource.FromVisual(window)!;
        source.AddHook(WatchMenu);
        try
        {
            Click(icon);
            await WaitUntilAsync(() => menuOpened, "Clicking the title bar icon must open a native window menu.");
        }
        finally
        {
            source.RemoveHook(WatchMenu);
        }

        nint WatchMenu(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == enterMenuLoop)
            {
                menuOpened = true;
                PostMessage(hwnd, cancelMode, 0, 0);
            }
            return 0;
        }
    }

    private static async Task CheckWindowIconDoubleClickAsync(MainWindow window)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        var icon = Find<Button>(window, "WindowMenuButton");
        Click(icon);
        icon.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = Control.PreviewMouseDoubleClickEvent
        });
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint hwnd, int message, nint wParam, nint lParam);

    private static void CheckLiveExplorerResize(MainWindow window, SqlQueryEditor editor)
    {
        var explorer = Find<TreeView>(window, "ObjectTree");
        var splitter = FindChild<GridSplitter>(window,
            control => System.Windows.Automation.AutomationProperties.GetName(control) == "Resize Object Explorer")
            ?? throw new InvalidOperationException("Missing Object Explorer splitter.");
        double explorerWidth = explorer.ActualWidth;
        double editorWidth = editor.ActualWidth;
        const double dragDistance = 40;

        splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        try
        {
            splitter.RaiseEvent(new DragDeltaEventArgs(dragDistance, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            window.UpdateLayout();
            Program.Check(explorer.ActualWidth > explorerWidth && editor.ActualWidth < editorWidth,
                "Dragging the Object Explorer splitter must resize both panes before the drag ends.");
        }
        finally
        {
            splitter.RaiseEvent(new DragCompletedEventArgs(dragDistance, 0, canceled: false) { RoutedEvent = Thumb.DragCompletedEvent });
        }
    }

    private static async Task CheckConnectedWindowAsync(MySqlConnectionOptions options, string settingsPath)
    {
        int confirmations = 0;
        bool approveSql = true;
        string reconnectedDatabase;
        var window = CreateWindow(settingsPath, () =>
        {
            confirmations++;
            return approveSql;
        });
        try
        {
            window.Show();
            var first = GetActiveQuery(window);
            await OpenConnectDialogAsync(window, dialog =>
            {
                Find<TextBox>(dialog, "HostInput").Text = options.Host;
                Find<TextBox>(dialog, "PortInput").Text = "0";
                Find<TextBox>(dialog, "UserInput").Text = options.User;
                Find<PasswordBox>(dialog, "PasswordInput").Password = options.Password;
                Find<TextBox>(dialog, "DatabaseInput").Text = options.Database;
                Find<TextBox>(dialog, "CaInput").Text = options.CaCertificateFile;

                Click(Find<Button>(dialog, "SubmitButton"));
                Program.Check(Find<TextBlock>(dialog, "ValidationText").Visibility == Visibility.Visible, "The connection form must reject port 0.");
                Find<TextBox>(dialog, "PortInput").Text = options.Port.ToString(CultureInfo.InvariantCulture);
                Click(Find<Button>(dialog, "SubmitButton"));
            });
            await WaitUntilAsync(() => MainWindow.ExecuteQueryCommand.CanExecute(null, window), "The window did not connect.");
            Program.Check(Find<TextBlock>(window, "ConnectionStatus").Text.Contains("MySQL 8.", StringComparison.Ordinal),
                "The status bar must show the live server version.");
            CheckSavedFile(settingsPath, options);

            await CheckDatabaseMenusAsync(window, first, "information_schema",
                Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_CREATE_DATABASE") == "1");
            await CheckExplorerAsync(window, first, options.Database);
            if (options.Database.Length != 0 && Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_ROUTINES") == "1")
            {
                await CheckMySqlRoutineExplorerAsync(window, first, options.Database);
            }
            if (options.Database.Length != 0 && Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_SECURITY") == "1")
            {
                await CheckSecurityExplorerAsync(window, first, mySql: true);
            }
            if (options.Database.Length != 0 && Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DIAGNOSTICS") == "1")
            {
                await CheckDiagnosticsExplorerAsync(window, first, mySql: true);
            }
            await CheckCatalogCompletionAsync(first, options.Database);
            await CheckExecutionAsync(window, first);
            await CheckExplainAsync(window, first);
            await CheckActualPlanWindowAsync(window, first);
            await CheckQuerySettingsAsync(window, first);
            var profilerTab = await CheckQueryProfilerAsync(window, first);
            if (options.Database.Length > 0 && options.Database != "information_schema")
            {
                await CheckResultEditAsync(window, first);
                await ExecuteAsync(window, first,
                    "CREATE TEMPORARY TABLE sqlworkbay_safe_updates (id INT, value INT); INSERT INTO sqlworkbay_safe_updates VALUES (1, 0), (2, 0);");
                await ExecuteAsync(window, first, "SELECT value FROM sqlworkbay_safe_updates ORDER BY id;");
                int previousConfirmations = confirmations;
                approveSql = false;
                first.Editor.Text = "SELECT 100; UPDATE sqlworkbay_safe_updates SET value = 7;";
                first.Editor.Select(0, 0);
                MainWindow.ExecuteQueryCommand.Execute(null, window);
                Program.Check(confirmations == previousConfirmations + 1 && first.Activity == "Execution cancelled" &&
                    ((ResultGridRow)first.ResultsGrid.Items[0])[0] == "0", "Declining an unfiltered UPDATE must stop the batch and keep the previous result.");
                await ExecuteAsync(window, first, "SELECT SUM(value) FROM sqlworkbay_safe_updates;");
                Program.Check(((ResultGridRow)first.ResultsGrid.Items[0])[0] == "0", "A declined UPDATE must leave the table untouched.");
                await ExecuteAsync(window, first, "UPDATE sqlworkbay_safe_updates SET value = 1 WHERE id = 1;");
                Program.Check(confirmations == previousConfirmations + 1, "An UPDATE with an outer WHERE should run directly.");

                approveSql = true;
                await ExecuteAsync(window, first, "UPDATE sqlworkbay_safe_updates SET value = 2;");
                Program.Check(confirmations == previousConfirmations + 2, "An approved unfiltered UPDATE should run after confirmation.");
                SetQuerySettings(window, 5, safeUpdates: false);
                await ExecuteAsync(window, first, "UPDATE sqlworkbay_safe_updates SET value = 3;");
                Program.Check(confirmations == previousConfirmations + 2, "Disabling SAFE UPDATES should skip the editor’s confirmation.");
                await ExecuteAsync(window, first, "SELECT SUM(value) FROM sqlworkbay_safe_updates;");
                Program.Check(((ResultGridRow)first.ResultsGrid.Items[0])[0] == "6", "The disabled guard should let the unfiltered UPDATE execute.");
            }

            await CheckHistoryAsync(window, first);
            await CheckExecutionAsync(window, first);
            await CheckTabSessionsAsync(window, first, options.Database);
            string? activeDatabase = first.Database;
            reconnectedDatabase = activeDatabase ?? "";
            Click(Find<Button>(window, "RefreshButton"));
            await WaitUntilAsync(() => first.Activity == "Object Explorer refreshed" && MainWindow.ExecuteQueryCommand.CanExecute(null, window),
                "The refresh icon did not reload Object Explorer.");
            Program.Check(first.Database == activeDatabase && Equals(Find<ComboBox>(window, "ActiveDatabaseBox").SelectedItem, activeDatabase),
                "Refreshing Object Explorer must preserve the selected tab’s database.");

            MainWindow.DisconnectCommand.Execute(null, window);
            await WaitUntilAsync(() => MainWindow.ConnectCommand.CanExecute(null, window), "Disconnect did not release the workspace.");
            var tabs = Find<TabControl>(window, "QueryTabs");
            Program.Check(!tabs.Items.Contains(profilerTab), "Disconnect must close the server's profiler tab.");
            Program.Check(tabs.Items.OfType<TabItem>().Select(item => item.Content).OfType<QueryPane>()
                .All(query => query is { Session: null, Database: null }), "Disconnect must release sessions and database context in all query tabs.");
            var serverPicker = Find<ComboBox>(window, "ActiveServerBox");
            string sql = first.Editor.Text;
            int tabCount = tabs.Items.Count;
            CheckStatusEngineIcon(window, DatabaseEngine.MySql);
            await CheckServerPickerIconAsync(window, DatabaseEngine.MySql, reconnect: true);
            await OpenConnectDialogAsync(window, dialog =>
            {
                Program.Check(dialog.HostInput.Text == options.Host && dialog.UserInput.Text == options.User &&
                    dialog.DatabaseInput.Text == reconnectedDatabase,
                    "The server picker must prefill the disconnected query’s connection and database.");
                dialog.PasswordInput.Password = options.Password;
                Click(dialog.SubmitButton);
            }, () => serverPicker.SelectedIndex = serverPicker.Items.Count - 1);
            await WaitUntilAsync(() => first.Session is MySqlSession { IsConnected: true } && serverPicker.IsEnabled,
                "The server picker did not reconnect the query.");
            Program.Check(GetActiveQuery(window) == first && first.Editor.Text == sql && first.Database == activeDatabase &&
                tabs.Items.Count == tabCount && ReferenceEquals(serverPicker.SelectedValue, first.Server),
                "Reconnecting from the server picker must restore the same query tab and database.");
            Console.WriteLine("PASS server picker reconnects a disconnected query tab");
        }
        finally
        {
            await CloseAsync(window);
        }

        await CheckSavedDialogAsync(settingsPath, ConnectionPreferences.FromConnection(options) with { Database = reconnectedDatabase });
        Console.WriteLine("PASS Windows workspace tabs, result editing, visual EXPLAIN, Object Explorer, and live Process List");
    }

    private static async Task CheckOutputAndTabMenuAsync(MainWindow window, QueryPane first)
    {
        var results = Find<ToggleButton>(window, "ToggleResultsButton");
        const string ShowResults = "Show Results Pane (Ctrl+R)";
        const string HideResults = "Hide Results Pane (Ctrl+R)";
        Program.Check(!first.IsOutputVisible && results.IsChecked == false && Equals(results.ToolTip, ShowResults),
            "A new workspace must open with the results pane hidden and offer to show it.");
        MainWindow.ToggleResultsCommand.Execute(null, window);
        Program.Check(results.IsChecked == true && Equals(results.Background, window.FindResource("SelectionSurface")) &&
            Equals(results.ToolTip, HideResults), "The button must highlight and offer to hide a visible results pane.");
        await CheckResultsScrollingAsync(window, first);
        window.UpdateLayout();
        double editorHeight = first.Editor.ActualHeight;
        MainWindow.ToggleResultsCommand.Execute(null, window);
        window.UpdateLayout();
        Program.Check(!first.IsOutputVisible && first.Editor.ActualHeight > editorHeight && results.IsChecked == false &&
            Equals(results.ToolTip, ShowResults),
            "Hiding the results pane must return its space to the SQL editor.");
        var tabs = Find<TabControl>(window, "QueryTabs");
        var left = (TabItem)tabs.SelectedItem;
        CheckQueryMenuScope(window, left, first);
        MainWindow.NewQueryCommand.Execute(null, window);
        var anchor = (TabItem)tabs.SelectedItem;
        Program.Check(!GetActiveQuery(window).IsOutputVisible, "New query tabs must start with the results pane hidden.");
        MainWindow.NewQueryCommand.Execute(null, window);
        MainWindow.NewQueryCommand.Execute(null, window);
        var moved = (TabItem)tabs.SelectedItem;
        window.UpdateLayout();
        var tabStrip = (FrameworkElement)tabs.Template.FindName("WorkspaceTabStrip", tabs);
        double rowY = left.TranslatePoint(new Point(0, left.ActualHeight / 2), tabStrip).Y;
        var before = window.GetTabDropTarget(tabStrip, new Point(1, rowY));
        Program.Check(before is { After: false } && before.Value.Tab == left, "The leading gap must accept a tab drop.");
        window.MoveWorkspaceTab(moved, before!.Value.Tab, before.Value.After);
        Program.Check(ReferenceEquals(tabs.Items[0], moved) && ReferenceEquals(tabs.SelectedItem, moved),
            "Moving a workspace tab must preserve its selection and content.");
        window.UpdateLayout();
        var after = window.GetTabDropTarget(tabStrip, new Point(tabStrip.ActualWidth - 1, rowY));
        Program.Check(after is { After: true } && ReferenceEquals(after.Value.Tab, tabs.Items[^1]) &&
            window.GetTabDropTarget(tabStrip, new Point(20, tabStrip.ActualHeight + 10)) is null,
            "The open end of the tab row must accept a drop and the editor must not.");
        window.MoveWorkspaceTab(moved, after!.Value.Tab, after.Value.After);
        Program.Check(ReferenceEquals(tabs.Items[^1], moved) && ReferenceEquals(tabs.Items[1], anchor),
            "Reordering must update the logical order used by Close to the Right.");
        await ClickQueryTabActionAsync(window, anchor, 1);
        await WaitUntilAsync(() => tabs.Items.Count == 2, "Close All Tabs to the Right did not close the target tabs.");
        Program.Check(ReferenceEquals(tabs.Items[0], left) && ReferenceEquals(tabs.Items[1], anchor),
            "Close to the right must use the context tab as its anchor.");
        tabs.SelectedItem = left;
        Program.Check(!first.IsOutputVisible, "Switching tabs must restore the hidden results pane.");
        first.RevealOutput();
        Program.Check(first.IsOutputVisible && results.IsChecked == true && Equals(results.ToolTip, HideResults),
            "Automatically revealing results must update the checked state and tooltip.");
        tabs.SelectedItem = anchor;
        Program.Check(results.IsChecked == false && Equals(results.ToolTip, ShowResults),
            "The button must follow the selected query’s results pane.");
        tabs.SelectedItem = left;
        Program.Check(results.IsChecked == true && Equals(results.ToolTip, HideResults),
            "Returning to a query must restore the button’s checked state and tooltip.");
        await ClickQueryTabActionAsync(window, anchor, 0);
        await WaitUntilAsync(() => tabs.Items.Count == 1, "Close Tab did not remove the context tab.");
        Program.Check(ReferenceEquals(tabs.Items[0], left), "Close Tab must leave the other query tab open.");
        await ClickQueryTabActionAsync(window, left, 2);
        await WaitUntilAsync(() => tabs.Items.Count == 0, "Close All Tabs must leave the query workspace empty.");
        Program.Check(MainWindow.ConnectCommand.CanExecute(null, window), "Connect must remain available with no query tabs.");
        var newQueryButton = (Button)tabs.Template.FindName("NewQueryTabButton", tabs);
        Program.Check(newQueryButton.IsVisible && newQueryButton.IsEnabled, "The plus button must stay available in an empty workspace.");
        ((IInvokeProvider)new ButtonAutomationPeer(newQueryButton).GetPattern(PatternInterface.Invoke)).Invoke();
        await WaitUntilAsync(() => tabs.Items.Count == 1, "The plus button did not reopen a tab in the empty workspace.");
    }

    private static async Task CheckLocalEditorAsync(MainWindow window, SqlQueryEditor editor)
    {
        string original = editor.Text;
        var complete = editor.CompleteMetadataAsync;
        try
        {
            editor.Text = "SEL";
            editor.CaretIndex = editor.Text.Length;
            await Dispatcher.Yield(DispatcherPriority.Background);
            await editor.RequestCompletionAsync();
            Program.Check(editor.Suggestions.Any(item => item.Label == "SELECT") && editor.AcceptCompletion() &&
                editor.Text == "SELECT" && editor.CaretIndex == 6, "The editor must complete a keyword at the caret.");
            editor.Undo();
            Program.Check(editor.Text == "SEL", "Accepting completion must be one undoable edit.");

            editor.CompleteMetadataAsync = (context, _) => Task.FromResult<IReadOnlyList<SqlCompletionOption>>(
                context is { Prefix.Length: 0, StartsPredicate: true, Sources: [{ Table: "APILogs" }] }
                    ? [new("RequestId", "`RequestId`", "int", 1)] : []);
            editor.Text = "SELECT * FROM APILogs WHERE ";
            editor.CaretIndex = editor.Text.Length;
            await Dispatcher.Yield(DispatcherPriority.Background);
            await editor.RequestCompletionAsync(explicitRequest: false);
            Program.Check(editor.Suggestions.FirstOrDefault()?.Label == "RequestId",
                "Typing a space after WHERE must offer the referenced table's columns before aliases and keywords.");
            await editor.RequestCompletionAsync();
            Program.Check(editor.AcceptCompletion() && editor.Text.EndsWith("WHERE `RequestId`", StringComparison.Ordinal),
                "Explicit completion must also insert the column after WHERE.");
            editor.CompleteMetadataAsync = complete;

            editor.Text = "SELECT CONCAT('literal', 42) FROM example;\r\n-- colored comment";
            editor.CaretIndex = 0;
            Program.Check(editor.HighlightTokens.Count(token => token.Kind is MySqlTokenKind.String or MySqlTokenKind.Comment) == 2,
                "Short queries must retain their highlights immediately after a text change.");
            await Dispatcher.Yield(DispatcherPriority.Input);
            window.UpdateLayout();
            var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight,
                96, 96, PixelFormats.Pbgra32);
            image.Render(window);
            var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            Program.Check(HasEditorColor(((SolidColorBrush)editor.FindResource("SqlString")).Color) &&
                HasEditorColor(((SolidColorBrush)editor.FindResource("SqlComment")).Color),
                "The editor must render the theme's string and comment colors.");

            editor.Text = "SELECT 12;\r\nSELECT 'retained';\r\n" + new string(' ', 10_000);
            editor.ScrollToHome();
            await WaitUntilAsync(() => editor.HighlightTokens.Count > 0, "The large script did not receive its initial syntax colors.");
            editor.Select("SELECT ".Length, 2);
            editor.SelectedText = "234567";
            await Dispatcher.Yield(DispatcherPriority.Input);
            Program.Check(editor.HighlightTokens.Count == 0, "The full-document recolor should remain asynchronous.");
            window.UpdateLayout();
            image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight,
                96, 96, PixelFormats.Pbgra32);
            image.Render(window);
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            Program.Check(HasEditorColor(((SolidColorBrush)editor.FindResource("SqlKeyword")).Color) &&
                HasEditorColor(((SolidColorBrush)editor.FindResource("SqlString")).Color) &&
                !HasEditorColor(((SolidColorBrush)editor.FindResource("SqlNumber")).Color),
                "The edited run must redraw while unchanged text keeps its colors during the background refresh.");

            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var response = new TaskCompletionSource<IReadOnlyList<SqlCompletionOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
            editor.CompleteMetadataAsync = (_, token) =>
            {
                started.TrySetResult(token);
                return response.Task;
            };
            editor.Text = "SELECT t. FROM example t";
            editor.CaretIndex = "SELECT t.".Length;
            var lookup = editor.RequestCompletionAsync();
            var cancellation = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            editor.CaretIndex = 0;
            response.SetResult([new("stale", "stale", "Column", 0)]);
            await lookup;
            Program.Check(cancellation.IsCancellationRequested && editor.Suggestions.Count == 0,
                "A caret move must cancel the old lookup and suppress its late response.");

            editor.CompleteMetadataAsync = complete;
            string largeScript = string.Concat(Enumerable.Repeat("SELECT CONCAT('example', 25), CURRENT_DATE;\r\n", 1_500)) + "SEL";
            editor.Text = largeScript;
            editor.CaretIndex = largeScript.Length;
            editor.ScrollToEnd();
            await Dispatcher.Yield(DispatcherPriority.Background);
            await editor.RequestCompletionAsync();
            Program.Check(editor.AcceptCompletion() && editor.Text.EndsWith("SELECT"),
                "Completion must work near the end of a large multi-statement script.");

            editor.Text = largeScript + new string('x', 1_000);
            window.UpdateLayout();
            var scroll = (ScrollViewer)editor.Template.FindName("PART_ContentHost", editor);
            CheckCompactScrollbar(scroll, Orientation.Horizontal);
            CheckCompactScrollbar(scroll, Orientation.Vertical);
            scroll.ScrollToHorizontalOffset(80);
            scroll.ScrollToVerticalOffset(80);
            await WaitUntilAsync(() => scroll.HorizontalOffset > 0 && scroll.VerticalOffset > 0,
                "Compact editor scrollbars must preserve scrolling on both axes.");
            await CheckShiftWheelAsync(scroll, (UIElement)scroll.Template.FindName("PART_ScrollContentPresenter", scroll));

            bool HasEditorColor(Color color)
            {
                int count = 0;
                for (int index = 0; index < pixels.Length; index += 4)
                {
                    if (Math.Abs(pixels[index] - color.B) <= 6 && Math.Abs(pixels[index + 1] - color.G) <= 6 &&
                        Math.Abs(pixels[index + 2] - color.R) <= 6 && ++count >= 3)
                    {
                        return true;
                    }
                }
                return false;
            }
        }
        finally
        {
            editor.CompleteMetadataAsync = complete;
            editor.ResetCompletion();
            editor.Text = original;
        }
    }

    private static ScrollBar CheckCompactScrollbar(ScrollViewer scroll, Orientation orientation)
    {
        string part = orientation == Orientation.Horizontal ? "PART_HorizontalScrollBar" : "PART_VerticalScrollBar";
        var bar = (ScrollBar)scroll.Template.FindName(part, scroll);
        var track = (Track?)bar.Template.FindName("PART_Track", bar);
        double thickness = orientation == Orientation.Horizontal ? bar.ActualHeight : bar.ActualWidth;
        Program.Check(bar.IsVisible && thickness is > 0 and <= 11 && track?.Thumb is { ActualWidth: > 0, ActualHeight: > 0 },
            $"The {orientation} scrollbar must render a functional thumb within its compact track " +
            $"(visibility {bar.Visibility}, thickness {thickness}, thumb {track?.Thumb?.RenderSize}, scrollable {scroll.ScrollableWidth} × {scroll.ScrollableHeight}).");
        return bar;
    }

    private static async Task CheckResultsScrollingAsync(MainWindow window, QueryPane query)
    {
        var previousOutput = query.OutputTabs.SelectedItem;
        string previousMessages = query.Messages.Text;
        query.OutputTabs.SelectedItem = query.ResultsTab;
        var grid = query.ResultsGrid;
        try
        {
            string[] columns = Enumerable.Range(1, 16).Select(index => $"Column {index}").ToArray();
            columns[0] = "ID";
            columns[2] = "Text";
            columns[3] = "Descriptive column";
            columns[^1] = "A heading that is much wider than the initial column width";
            string longValue = new('W', 80);
            var values = Enumerable.Repeat<string?>(longValue, columns.Length).ToArray();
            values[0] = "1";
            values[2] = "a wider value";
            values[3] = null;
            var publish = query.CreateResultPublisher();
            await publish(new ResultStarted(columns));
            double headerWidth = grid.Columns[2].Width.Value;
            await publish(new RowsReceived(Enumerable.Repeat(new ResultRow(values), 40).ToArray()));
            window.UpdateLayout();
            Program.Check(grid.Columns[0].ActualWidth < 80 &&
                grid.Columns[2].ActualWidth > headerWidth && grid.Columns[2].ActualWidth < 200 &&
                grid.Columns[3].ActualWidth > grid.Columns[0].ActualWidth,
                "Results must fit both narrow values and wider values or headings.");
            Program.Check(grid.Columns[1].ActualWidth == 200 && grid.Columns[^1].Width.Value == 200,
                "Long values and off-screen headings must be capped at an initial width of 200.");
            var scroll = FindChild<ScrollViewer>(grid, _ => true)!;
            CheckCompactScrollbar(scroll, Orientation.Horizontal);
            CheckCompactScrollbar(scroll, Orientation.Vertical);
            await CheckShiftWheelAsync(scroll, FindChild<DataGridColumnHeader>(grid, header => Equals(header.Content, columns[1]))!);

            grid.Columns[0].Width = new DataGridLength(260);
            var laterValues = (string?[])values.Clone();
            laterValues[0] = longValue;
            laterValues[2] = longValue;
            await publish(new RowsReceived([new ResultRow(laterValues)]));
            window.UpdateLayout();
            Program.Check(grid.Columns[0].ActualWidth == 260 && grid.Columns[2].ActualWidth == 200,
                "Later rows must grow untouched columns while preserving a manual width beyond the initial cap.");
        }
        finally
        {
            query.ClearOutput();
            query.ShowMessage(previousMessages, selectMessages: false);
            query.OutputTabs.SelectedItem = previousOutput;
        }
    }

    private static async Task CheckShiftWheelAsync(ScrollViewer scroll, UIElement source)
    {
        double horizontalOffset = scroll.HorizontalOffset;
        double verticalOffset = scroll.VerticalOffset;
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.PreviewMouseWheelEvent, Source = source };
        ScrollWheel.HandleShiftWheel(wheel, ModifierKeys.None);
        Program.Check(!wheel.Handled, "The horizontal wheel handler must leave unmodified wheel input available.");

        ScrollWheel.HandleShiftWheel(wheel, ModifierKeys.Shift);
        await WaitUntilAsync(() => scroll.HorizontalOffset > horizontalOffset, "Shift+wheel down must scroll right.");
        Program.Check(wheel.Handled && scroll.VerticalOffset == verticalOffset,
            "Shift+wheel must keep the vertical position when horizontal scrolling is available.");

        horizontalOffset = scroll.HorizontalOffset;
        wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = Mouse.PreviewMouseWheelEvent, Source = source };
        ScrollWheel.HandleShiftWheel(wheel, ModifierKeys.Shift);
        await WaitUntilAsync(() => scroll.HorizontalOffset < horizontalOffset, "Shift+wheel up must scroll left.");
    }

    private static async Task CheckCatalogCompletionAsync(QueryPane query, string database)
    {
        if (database != "sqlworkbay_fixture")
        {
            return;
        }

        var editor = query.Editor;
        await WaitUntilAsync(() => editor.IsVisible && editor.IsLoaded, "The query editor did not return after closing the designer.");
        editor.Text = "SELECT * FROM exa";
        editor.CaretIndex = editor.Text.Length;
        await Dispatcher.Yield(DispatcherPriority.Background);
        await editor.RequestCompletionAsync();
        string actualOptions = string.Join(", ", editor.Suggestions.Select(item => $"{item.Label} ({item.Detail})"));
        Program.Check(editor.Suggestions.Any(item => item.Label == "example" && item.Detail == "Table") &&
            editor.Suggestions.Any(item => item.Label == "example_view" && item.Detail == "View") &&
            editor.AcceptCompletion() && editor.Text.EndsWith("\u0060example\u0060"),
            $"FROM completion must read and insert tables and views from the active database. Suggestions were [{actualOptions}].");

        editor.Text = "SELECT * FROM example WHERE ";
        editor.CaretIndex = editor.Text.Length;
        await Dispatcher.Yield(DispatcherPriority.Background);
        await editor.RequestCompletionAsync(explicitRequest: false);
        Program.Check(editor.Suggestions.Any(item => item.Label == "label" && item.Detail.StartsWith("varchar")),
            "Automatic WHERE completion must show the live column names and data types.");

        editor.Text = "SELECT e.la FROM example AS e";
        editor.CaretIndex = "SELECT e.la".Length;
        await Dispatcher.Yield(DispatcherPriority.Background);
        await editor.RequestCompletionAsync();
        Program.Check(editor.Suggestions.Single().Label == "label" && editor.Suggestions.Single().Detail.StartsWith("varchar"),
            "Qualified completion must resolve aliases and display the column type.");
        var durations = new double[20];
        for (int index = 0; index < durations.Length; index++)
        {
            editor.Text = index % 2 == 0 ? "SELECT e.l FROM example AS e" : "SELECT e.la FROM example AS e";
            editor.CaretIndex = index % 2 == 0 ? "SELECT e.l".Length : "SELECT e.la".Length;
            await Dispatcher.Yield(DispatcherPriority.Background);
            var elapsed = Stopwatch.StartNew();
            await editor.RequestCompletionAsync();
            durations[index] = elapsed.Elapsed.TotalMilliseconds;
        }
        Array.Sort(durations);
        Console.WriteLine($"PASS live table, view, alias, and column completion. Cached completion p95 {durations[18]:F1} ms");
        editor.ResetCompletion();
    }

    private static async Task CheckQuerySettingsAsync(MainWindow window, QueryPane query)
    {
        SetQuerySettings(window, 5, safeUpdates: true);
        await ExecuteAsync(window, query, Program.LargeSelect);
        Program.Check(GetResultTabs(query).Length == 1 && query.ResultsGrid.Items.Count == 5,
            "The Settings row limit must apply on the next query in an already-connected tab.");
        await ExecuteAsync(window, query, Program.LargeSelect + " LIMIT 5600;");
        var result = (ResultView)GetResultTabs(query).Single().Tag;
        Program.Check(result.TotalRows == 5600 && result.PageCount > 1 && query.ResultsGrid.Items.Count == 500,
            "The grid must retain all explicitly requested rows and bound its visible page.");
        Click(query.NextPageButton);
        await WaitUntilAsync(() => result.SelectedPage == 1, "The second result page did not load.");
        Program.Check(((ResultGridRow)query.ResultsGrid.Items[0])[0] == "500", "The next page must start at the expected row.");
        query.PageNumberInput.Text = result.PageCount.ToString(CultureInfo.InvariantCulture);
        var source = PresentationSource.FromVisual(query.PageNumberInput)!;
        query.PageNumberInput.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
        await WaitUntilAsync(() => result.SelectedPage == result.PageCount - 1, "Jumping to the last result page did not work.");
        Program.Check(((ResultGridRow)query.ResultsGrid.Items[^1])[0] == "5599", "Rows past the former 5,000-row cap must remain accessible.");
    }

    private static void SetQuerySettings(MainWindow window, int limit, bool safeUpdates)
    {
        var tabs = Find<TabControl>(window, "QueryTabs");
        var selected = tabs.SelectedItem;
        var settings = OpenSettings(window);
        settings.RowLimitInput.Text = limit.ToString(CultureInfo.InvariantCulture);
        settings.SafeUpdatesInput.IsChecked = safeUpdates;
        tabs.SelectedItem = selected;
    }

    private static SettingsPane OpenSettings(MainWindow window)
    {
        Find<MenuItem>(window, "SettingsMenuItem").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        return (SettingsPane)((TabItem)Find<TabControl>(window, "QueryTabs").SelectedItem).Content;
    }

    private static async Task CheckExplorerAsync(MainWindow window, QueryPane query, string fixtureDatabase)
    {
        var tree = Find<TreeView>(window, "ObjectTree");
        var databases = GetChildContainer(window, GetChildContainer(window, tree, 0), 0);
        var information = FindDatabase(window, databases, "information_schema");
        var header = GetNodeHeader(window, information);
        Program.Check(!header.Focusable && information.Focusable, "Only the tree item should take keyboard focus.");
        header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        await WaitUntilAsync(() => query.Database == "information_schema" && query.Operation is null, "Double-click did not change the active database.");
        Program.Check(((ExplorerNode)information.DataContext).IsActive && !information.IsExpanded,
            "The active database must be marked without expanding its tree node.");

        header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        Program.Check(information.IsExpanded, "Double-clicking the active database must expand it.");
        await WaitUntilAsync(() => ((ExplorerNode)information.DataContext).NeedsLoad == false, "The database did not load tables and views.");
        header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        Program.Check(!information.IsExpanded && query.Database == "information_schema",
            "Double-clicking the expanded database must collapse it and keep it active.");
        header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        var views = GetChildContainer(window, information, 1);
        views.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        var item = GetChildContainer(window, views, 0);
        item.IsSelected = true;
        var insert = Find<Button>(window, "InsertSelectButton");
        Program.Check(insert.IsEnabled, "Selecting a view should enable its preview query.");
        Click(insert);
        Program.Check(query.Editor.SelectedText.StartsWith("SELECT * FROM `information_schema`.", StringComparison.Ordinal) &&
            query.Editor.Text.StartsWith("SELECT VERSION()", StringComparison.Ordinal), "Insert SELECT must preserve existing SQL and select the new query.");

        if (fixtureDatabase.Length != 0 && fixtureDatabase != "information_schema")
        {
            information.SetCurrentValue(TreeViewItem.IsExpandedProperty, false);
            information.IsSelected = true;
            var fixture = FindDatabase(window, databases, fixtureDatabase);
            await ClickSetActiveDatabaseAsync(window, fixture);
            await WaitUntilAsync(() => query.Database == fixtureDatabase && query.Operation is null, "The context menu did not activate its own database.");
            Program.Check(!((ExplorerNode)information.DataContext).IsActive && ((ExplorerNode)fixture.DataContext).IsActive,
                "Only the selected tab’s active database should be marked.");
            await CheckTableActionsAsync(window, fixture);
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DESIGN") == "1")
            {
                await CheckExplorerChangesAsync(window, query, fixtureDatabase);
                await CheckExplorerBranchRefreshAsync(window, query, fixtureDatabase);
            }
        }
    }

    private static async Task CheckTableActionsAsync(MainWindow window, TreeViewItem database)
    {
        database.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        await WaitUntilAsync(() => ((ExplorerNode)database.DataContext).NeedsLoad == false, "The fixture database did not expand.");
        var tables = GetChildContainer(window, database, 0);
        var workspace = Find<TabControl>(window, "QueryTabs");
        var original = workspace.SelectedItem;
        await CheckCreateTableActionAsync(window, database, checkPreview: false);
        await CheckCreateTableActionAsync(window, tables, checkPreview: true);
        tables.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        if (tables.Items.OfType<ExplorerNode>().FirstOrDefault(node => node.Name == "example") is not { } example)
        {
            return;
        }

        var table = GetChildContainer(window, tables, tables.Items.IndexOf(example));
        table.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        Program.Check(example.Children.Select(node => node.Name).SequenceEqual(["Columns", "Keys", "Constraints", "Triggers", "Indexes"]),
            "Each table must expose all five metadata folders.");
        var columns = GetChildContainer(window, table, 0);
        var databasePicker = Find<ComboBox>(window, "ActiveDatabaseBox");
        int pickerChanges = 0;
        DependencyPropertyChangedEventHandler onEnabledChanged = (_, _) => pickerChanges++;
        databasePicker.IsEnabledChanged += onEnabledChanged;
        columns.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        await WaitUntilAsync(() => !((ExplorerNode)columns.DataContext).NeedsLoad, "The Columns folder did not load metadata.");
        databasePicker.IsEnabledChanged -= onEnabledChanged;
        Program.Check(pickerChanges == 0 && databasePicker.IsEnabled, "Loading table columns must leave the database picker enabled.");
        Program.Check(columns.Items.OfType<ExplorerNode>().Any(node => node.Name.StartsWith("id (", StringComparison.Ordinal)),
            "The Columns folder must show the fixture table's columns.");

        var row = GetNodeRow(window, table);
        var menu = row.ContextMenu!;
        await ClickContextActionAsync(window, row, menu, 1);
        await WaitUntilAsync(() => workspace.SelectedItem is TabItem { Content: TableDesignerPane },
            "Design did not open a workspace tab.");
        var designTab = (TabItem)workspace.SelectedItem;
        var designer = (TableDesignerPane)designTab.Content;
        var grid = Find<DataGrid>(designer, "ColumnsGrid");
        Program.Check(grid.Items.Count >= 2 && Find<TextBlock>(designer, "PrimaryKeyText").Text.StartsWith("PRIMARY KEY"),
            "The designer must load live columns and the primary key.");
        Click(designer.ReviewSqlButton);
        Program.Check(designer.SqlPreview.Text.Length == 0 && designer.ValidationText.Text == "There are no pending changes.",
            "Opening an existing table must keep its definitions intact.");
        int count = grid.Items.Count;
        Click(Find<Button>(designer, "AddButton"));
        Program.Check(grid.Items.Count == count + 1, "The designer must add a draft column.");
        await ClickContextActionAsync(window, row, menu, 1);
        Program.Check(ReferenceEquals(designTab, workspace.SelectedItem), "The designer must reuse the tab for the same table.");
        MainWindow.CloseQueryCommand.Execute(null, window);
        await WaitUntilAsync(() => workspace.SelectedItem == original, "Closing the designer must return to the original query.");

        await ClickContextActionAsync(window, row, menu, 0);
        var preview = GetActiveQuery(window);
        await WaitUntilAsync(() => preview.Operation is null && preview.Activity == "Completed", "Select Top 100 did not finish.");
        Program.Check(workspace.SelectedItem != original && preview.Editor.Text.EndsWith("LIMIT 100;") &&
            preview.IsOutputVisible && preview.ResultsGrid.Columns.Count >= 2,
            "Select Top 100 must open and execute a qualified query in its own tab.");
        MainWindow.CloseQueryCommand.Execute(null, window);
        await WaitUntilAsync(() => workspace.SelectedItem == original, "Closing the row preview must return to the original query.");
    }

    private static async Task CheckCreateTableActionAsync(MainWindow window, TreeViewItem node, bool checkPreview)
    {
        var workspace = Find<TabControl>(window, "QueryTabs");
        var original = workspace.SelectedItem;
        var row = GetNodeRow(window, node);
        var menu = row.ContextMenu!;
        var action = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_Create Table…"));
        await ClickContextActionAsync(window, row, menu, menu.Items.IndexOf(action));
        await WaitUntilAsync(() => workspace.SelectedItem is TabItem { Content: TableDesignerPane { Table.Name.Length: 0 } },
            "Create Table must open a new-table designer.");
        var designTab = (TabItem)workspace.SelectedItem;
        var designer = (TableDesignerPane)designTab.Content;
        Program.Check(designer.Table.Schema == ((ExplorerNode)node.DataContext).Schema &&
            designer.TableNameEntry.Visibility == Visibility.Visible && designer.PrimaryKeyColumn.Visibility == Visibility.Visible,
            "Create Table must show name and primary-key controls for the selected database.");
        if (checkPreview)
        {
            designer.TableNameInput.Text = "ui new table";
            var grid = designer.ColumnsGrid;
            object column = grid.Items[0];
            var draft = TypeDescriptor.GetProperties(column);
            draft["Name"]!.SetValue(column, "id");
            grid.SelectedItem = column;
            grid.ScrollIntoView(column, designer.ColumnTypeColumn);
            window.UpdateLayout();
            grid.CurrentCell = new DataGridCellInfo(column, designer.ColumnTypeColumn);
            Program.Check(grid.BeginEdit(), "The MySQL type cell must open a dropdown editor.");
            var typePicker = (ComboBox)designer.ColumnTypeColumn.GetCellContent(column);
            Program.Check(typePicker.Items.Cast<string>().Contains("JSON") && typePicker.Items.Cast<string>().Contains("MULTIPOLYGON"),
                "The type dropdown must include JSON and spatial options.");
            typePicker.SelectedItem = "DECIMAL";
            grid.CommitEdit();
            draft["Size"]!.SetValue(column, "14, 4");
            draft["IsNotNull"]!.SetValue(column, true);
            draft["IsPrimaryKey"]!.SetValue(column, true);
            Click(designer.ReviewSqlButton);
            string expected = $"CREATE TABLE {MySqlStatements.QualifiedName(designer.Table.Schema, "ui new table")}";
            Program.Check(designer.SqlPreview.Text.StartsWith(expected) && designer.SqlPreview.Text.Contains("`id` DECIMAL(14, 4) NOT NULL") &&
                designer.SqlPreview.Text.Contains("PRIMARY KEY (`id`)"),
                "The new-table designer must preview qualified CREATE TABLE SQL.");
            Click(designer.OpenInQueryButton);
            Program.Check(GetActiveQuery(window).Editor.Text == designer.SqlPreview.Text, "Open in Query must stage the reviewed CREATE TABLE.");
            MainWindow.CloseQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => workspace.SelectedItem == designTab, "Closing the SQL draft must restore the designer.");
        }
        MainWindow.CloseQueryCommand.Execute(null, window);
        await WaitUntilAsync(() => workspace.SelectedItem == original, "Closing the create designer must restore the original query.");
    }

    private static async Task CheckResultEditAsync(MainWindow window, QueryPane query)
    {
        await ExecuteAsync(window, query, """
            CREATE TEMPORARY TABLE sqlworkbay_ui_edit (id INT PRIMARY KEY, label VARCHAR(44), score INT);
            INSERT INTO sqlworkbay_ui_edit (id, label, score)
            WITH RECURSIVE ids AS (SELECT 1 AS id UNION ALL SELECT id + 1 FROM ids WHERE id < 501)
            SELECT id, CONCAT('row', id), 0 FROM ids LIMIT 501;
            """);
        const string select = "SELECT id, label, score FROM sqlworkbay_ui_edit ORDER BY id LIMIT 501;";
        const string firstLabel = "2אופה לחם";
        const string lastLabel = "3מכשירים";
        await ExecuteAsync(window, query, select);
        var grid = query.ResultsGrid;
        var result = (ResultView)GetResultTabs(query).Single().Tag;
        await EditCellAsync(1, firstLabel);
        await EditCellAsync(2, "0007");
        Click(query.NextPageButton);
        await WaitUntilAsync(() => result.SelectedPage == 1, "Editing must allow navigating to another result page.");
        await EditCellAsync(1, lastLabel);
        Click(query.PreviousPageButton);
        await WaitUntilAsync(() => result.SelectedPage == 0, "The original result page did not return.");
        Program.Check(((ResultGridRow)grid.Items[0])[1] == firstLabel && result.PendingEdits.Count == 3 &&
            query.EditTarget.Text == "2 edited rows", "Staged edits must survive paging and be counted by row.");
        await PreviewAsync(approve: false);
        Program.Check(result.PendingEdits.Count == 3 && query.Operation is null,
            "Cancelling the preview must retain the edits without starting an update.");
        await PreviewAsync(approve: true);
        await WaitUntilAsync(() => query.Operation is null && query.Activity == "2 rows updated" && result.PendingEdits.Count == 0,
            "The confirmed row updates did not finish.");
        Program.Check(((ResultGridRow)grid.Items[0])[1] == firstLabel && ((ResultGridRow)grid.Items[0])[2] == "7",
            "The grid must show what MySQL stored immediately after the update.");
        await EditCellAsync(2, "8");
        Program.Check(result.PendingEdits[(0, 2)].Edit.OriginalValue == "7", "A later edit must use the updated original value.");
        Click(query.DiscardEditsButton);
        Click(query.NextPageButton);
        await WaitUntilAsync(() => result.SelectedPage == 1, "The second page did not load again.");
        Program.Check(((ResultGridRow)grid.Items[0])[1] == lastLabel, "Updates must stay visible when revisiting a result page.");

        string csv = Path.GetTempFileName();
        try
        {
            await ResultCsv.ExportAsync(csv, result, result.FirstPage.Select(row => row.Original).ToArray(), CancellationToken.None);
            string[] lines = await File.ReadAllLinesAsync(csv);
            Program.Check(lines[1] == $"1,{firstLabel},7" && lines[^1] == $"501,{lastLabel},0",
                "Exported rows must include updates across pages.");
        }
        finally
        {
            File.Delete(csv);
        }

        async Task EditCellAsync(int column, string value)
        {
            grid.CurrentCell = new DataGridCellInfo(grid.Items[0], grid.Columns[column]);
            await ClickContextActionAsync(window, grid, grid.ContextMenu, 1);
            await WaitUntilAsync(() => grid.Columns[column].GetCellContent(grid.Items[0]) is TextBox,
                "Edit Value did not start an in-grid edit.");
            var editor = (TextBox)grid.Columns[column].GetCellContent(grid.Items[0]);
            editor.SelectAll();
            editor.SelectedText = value;
            query.CommitActiveEdit();
        }

        async Task PreviewAsync(bool approve)
        {
            var interaction = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Application.Current.Windows.OfType<ResultUpdatePreview>().Single(item => item.IsVisible);
                try
                {
                    string sql = dialog.ProposedSql.Text;
                    Program.Check(sql.Contains($"SET `label` = _utf8mb4'{firstLabel}'") && sql.Contains("`score` = 0007") &&
                        sql.Contains($"_utf8mb4'{lastLabel}'") && !sql.Contains("CONVERT(X'") &&
                        sql.Contains("WHERE `id` = 1") && sql.Contains("WHERE `id` = 501") &&
                        dialog.UpdateSummary.Text == "2 rows to update",
                        "Preview must group changes to the same primary-key row and show all updated rows.");
                    if (approve)
                    {
                        Click(dialog.ExecuteUpdatesButton);
                    }
                }
                finally
                {
                    if (dialog.IsVisible)
                    {
                        dialog.Close();
                    }
                }
            }, DispatcherPriority.Background);
            Click(query.PreviewEditsButton);
            await interaction;
        }
    }

    private static async Task CheckHistoryAsync(MainWindow window, QueryPane query)
    {
        const string sql = "SELECT 'sqlworkbay_history_check' AS example;";
        await ExecuteAsync(window, query, sql);
        var workspace = Find<TabControl>(window, "QueryTabs");
        var original = workspace.SelectedItem;
        Click(Find<Button>(window, "QueryHistoryButton"));
        var historyTab = (TabItem)workspace.SelectedItem;
        var history = (QueryHistoryPane)historyTab.Content;
        history.SearchInput.Text = "sqlworkbay_history_check";
        Program.Check(history.HistoryGrid.Items.Count == 1 && history.SqlPreview.Text == sql,
            "History must filter and preview SQL within its workspace tab.");
        Click(Find<Button>(window, "QueryHistoryButton"));
        Program.Check(ReferenceEquals(workspace.SelectedItem, historyTab), "History must reuse its existing tab.");
        history.HistoryGrid.ScrollIntoView(history.HistoryGrid.Items[0]);
        window.UpdateLayout();
        var row = (DataGridRow)history.HistoryGrid.ItemContainerGenerator.ContainerFromIndex(0);
        row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        var restored = GetActiveQuery(window);
        Program.Check(restored != query && restored.Editor.Text == sql && !restored.IsOutputVisible && restored.Session is null,
            "Restoring history must open the SQL as a new draft.");
        MainWindow.CloseQueryCommand.Execute(null, window);
        await WaitUntilAsync(() => !workspace.Items.OfType<TabItem>().Any(item => item.Content == restored),
            "The restored query did not close.");
        workspace.SelectedItem = original;
    }

    private static async Task CheckExecutionAsync(MainWindow window, QueryPane query)
    {
        const string prefix = "SELECT nonexistent_column; ";
        const string selected = "SET @sqlworkbay_tab = 42; SELECT 42 AS selected_value; SELECT NULL AS empty_value;";
        query.Editor.Text = prefix + selected;
        query.Editor.Select(prefix.Length, selected.Length);
        if (query.IsOutputVisible)
        {
            query.ToggleOutput();
        }
        MainWindow.ExecuteQueryCommand.Execute(null, window);
        Program.Check(query.IsOutputVisible, "Running SQL must reopen an explicitly hidden results pane.");
        await WaitUntilAsync(() => query.Activity == "Completed" && query.Operation is null, "The selected SQL did not finish.");

        var grid = query.ResultsGrid;
        Program.Check(grid.Items.Count == 1 && (string)grid.Columns[0].Header == "selected_value", "Only the selected SQL should run.");
        grid.ScrollIntoView(grid.Items[0]);
        window.UpdateLayout();
        var cell = grid.Columns[0].GetCellContent(grid.Items[0]) as TextBlock;
        Program.Check(cell?.Text == "42", "The result value must be bound to the visible cell.");

        var resultTabs = GetResultTabs(query);
        Program.Check(resultTabs.Length == 2 && Equals(resultTabs[0].Header, "Result 1") && Equals(resultTabs[1].Header, "Result 2"),
            "Each result set should have its own tab beside Messages.");
        Program.Check(resultTabs.All(tab => tab.ContextMenu is { Items.Count: 1 } &&
            ((MenuItem)tab.ContextMenu.Items[0]).Header.ToString() == "Export to _CSV…") && query.MessagesTab.ContextMenu is null,
            "Only result sets should offer CSV export, and Messages should have no tab menu.");
        CheckQueryMenuScope(window, (TabItem)Find<TabControl>(window, "QueryTabs").SelectedItem, query);
        query.OutputTabs.SelectedItem = resultTabs[1];
        grid.ScrollIntoView(grid.Items[0]);
        window.UpdateLayout();
        var nullCell = grid.Columns[0].GetCellContent(grid.Items[0]) as TextBlock;
        Program.Check(nullCell is { Text: "NULL" } && nullCell.FontStyle == FontStyles.Italic, "The SQL NULL cell must have distinct presentation.");
    }

    private static async Task CheckExplainAsync(MainWindow window, QueryPane query)
    {
        const string prefix = "SELECT missing_column; ";
        const string sql = "SELECT 'plan selection' AS result;";
        query.Editor.Text = prefix + sql;
        query.Editor.Select(prefix.Length, sql.Length);
        MainWindow.ExplainQueryCommand.Execute(null, window);
        await WaitUntilAsync(() => query.Activity == "Execution plan ready" && query.Operation is null,
            "Explain did not return a plan for the selected SQL.");
        var plan = query.PlanHost.Content as ExecutionPlanPane;
        Program.Check(query.OutputTabs.SelectedItem == query.ExecutionPlanTab && plan?.Graph.Children.Count > 0,
            "Explain must select a visual plan in the query output.");
        plan!.PlanViews.SelectedItem = plan.RawTab;
        Program.Check(plan.RawJson.Text.Contains("query_block"), "The JSON view must contain the complete server output.");
    }

    private static async Task CheckTabSessionsAsync(MainWindow window, QueryPane first, string fixtureDatabase)
    {
        var tabs = Find<TabControl>(window, "QueryTabs");
        var firstItem = (TabItem)tabs.SelectedItem;
        string? firstDatabase = first.Database;
        string firstDraft = first.Editor.Text;
        MainWindow.NewQueryCommand.Execute(null, window);
        var secondItem = (TabItem)tabs.SelectedItem;
        var second = GetActiveQuery(window);
        Program.Check(second != first && second.Session is null && second.Database == firstDatabase,
            "New queries should inherit the visible database and open their own sessions on demand.");

        var selector = Find<ComboBox>(window, "ActiveDatabaseBox");
        if (fixtureDatabase.Length != 0 && fixtureDatabase != "information_schema")
        {
            selector.SelectedItem = "information_schema";
            await WaitUntilAsync(() => second.Database == "information_schema" && second.Operation is null,
                "Selecting a toolbar database should change the active tab.");
        }

        await ExecuteAsync(window, second, "SELECT DATABASE() AS selected_database, @sqlworkbay_tab AS session_value;");
        var row = (ResultGridRow)second.ResultsGrid.Items[0];
        Program.Check(row[0] == second.Database && row[1] is null && first.Database == firstDatabase,
            "Database changes and session variables must stay in their own tabs.");

        tabs.SelectedItem = firstItem;
        Program.Check(first.Editor.Text == firstDraft && ReferenceEquals(first.OutputTabs.SelectedItem, GetResultTabs(first)[1]) &&
            Equals(selector.SelectedItem, firstDatabase), "Switching tabs must restore the selected database, SQL and result view.");

        first.Editor.Text = "SELECT 11 AS first_result; SELECT n FROM (SELECT 1 AS n UNION ALL SELECT 2) AS numbers WHERE SLEEP(15) = 0;";
        first.Editor.Select(0, 0);
        MainWindow.ExecuteQueryCommand.Execute(null, window);
        await WaitUntilAsync(() => first.ResultsGrid.Items.Count == 1 && MainWindow.CancelOperationCommand.CanExecute(null, window),
            "The first result must remain available while the next statement is running.");
        var elapsed = Find<TextBlock>(window, "ExecutionElapsed");
        await WaitUntilAsync(() => elapsed.Visibility == Visibility.Visible && elapsed.Text != "00:00:00",
            "The execution timer must advance while MySQL is running.");
        var processTab = await CheckProcessListAsync(window);
        var processes = (ProcessListPane)processTab.Content;
        tabs.SelectedItem = secondItem;
        Program.Check(!MainWindow.CancelOperationCommand.CanExecute(null, window) && elapsed.Visibility == Visibility.Collapsed,
            "The timer and Cancel action must follow the selected query tab.");
        await ExecuteAsync(window, second, "SELECT 99 AS second_tab;");
        await WaitUntilAsync(() => !processes.IsLoaded, "Switching tabs must take the process grid out of the active view.");
        string hiddenSnapshot = processes.ProcessStatus.Text;
        await Task.Delay(TimeSpan.FromMilliseconds(1250));
        Program.Check(processes.ProcessStatus.Text == hiddenSnapshot, "Auto-refresh must pause while the process tab is in the background.");
        Program.Check(first.Operation is not null && ((ResultGridRow)second.ResultsGrid.Items[0])[0] == "99",
            "An independent query must finish while the first tab is still executing.");

        tabs.SelectedItem = firstItem;
        MainWindow.CancelOperationCommand.Execute(null, window);
        await WaitUntilAsync(() => first.Activity == "Cancelled" && first.Operation is null, "Cancel did not finish in the selected tab.");
        Program.Check(elapsed.Visibility == Visibility.Collapsed && first.Messages.Text.Contains("may be partial", StringComparison.Ordinal) &&
            ((ResultGridRow)second.ResultsGrid.Items[0])[0] == "99", "Cancelling should preserve partial output and leave other tabs unchanged.");
        first.OutputTabs.SelectedItem = GetResultTabs(first)[0];
        Program.Check(first.ResultsGrid.Items.Count == 1, "The partial result tab must remain available after cancellation.");

        tabs.SelectedItem = processTab;
        await WaitUntilAsync(() => processes.ProcessStatus.Text != hiddenSnapshot && processes.RefreshProcessesButton.IsEnabled &&
            processes.ProcessesGrid.Items.OfType<ServerProcess>().All(process =>
                process.Statement?.Contains("SLEEP(15)", StringComparison.Ordinal) != true),
            "Auto-refresh must resume on return to Process List and show that the cancelled query has ended.");
        tabs.SelectedItem = firstItem;
    }

    private static async Task<TabItem> CheckProcessListAsync(MainWindow window)
    {
        var tree = Find<TreeView>(window, "ObjectTree");
        var server = GetChildContainer(window, tree, 0);
        var features = GetChildContainer(window, server, 1);
        features.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        var processNode = GetChildContainer(window, features, 0);
        var header = GetNodeHeader(window, processNode);
        Program.Check(GetNodeRow(window, processNode).ContextMenu is null, "The Process List explorer item must have no right-click menu.");
        var tabs = Find<TabControl>(window, "QueryTabs");
        int previousTabCount = tabs.Items.Count;
        header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        var tab = (TabItem)tabs.SelectedItem;
        Program.Check(tabs.Items.Count == previousTabCount + 1 && Equals(tab.Header, "Process List") && tab.Content is ProcessListPane,
            "Double-clicking Process List must open a table in its own workspace tab.");
        var processes = (ProcessListPane)tab.Content;
        var tabHeader = GetQueryTabHeader(window, tab);
        var tabMenu = tabHeader.ContextMenu!;
        tabMenu.PlacementTarget = tabHeader;
        tabMenu.IsOpen = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            Program.Check(tabMenu.Items.OfType<MenuItem>().Count(item => item.Visibility == Visibility.Visible) == 3,
                "The Process List tab must show the close actions.");
        }
        finally
        {
            tabMenu.IsOpen = false;
        }
        await WaitUntilAsync(() => processes.ProcessesGrid.Items.OfType<ServerProcess>().Any(process =>
            process.Statement?.Contains("SLEEP(15)", StringComparison.Ordinal) == true), "The Process List did not show the running MySQL query.");
        var autoRefresh = processes.AutoRefresh;
        Program.Check(processes.IncludeIdle.IsChecked == false && autoRefresh.AutoRefreshInput.IsChecked == false &&
            Equals(autoRefresh.RefreshIntervalInput.SelectedItem, 5), "Process List must hide idle connections and offer a five-second default interval.");
        Program.Check(processes.ProcessesGrid.Items.OfType<ServerProcess>().All(process => process.Command != "Sleep"),
            "The default process filter must hide idle connections.");

        var serverRow = GetNodeRow(window, server);
        await ClickContextActionAsync(window, serverRow, serverRow.ContextMenu!, 0);
        Program.Check(ReferenceEquals(tabs.SelectedItem, tab) && tabs.Items.Count == previousTabCount + 1,
            "The server's Open Process List action should reuse the existing workspace tab.");
        processes.IncludeIdle.IsChecked = true;
        processes.IncludeIdle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Program.Check(processes.ProcessesGrid.Items.OfType<ServerProcess>().Any(process => process.Command == "Sleep"),
            "Enabling the idle option should show a sleeping query session.");
        processes.IncludeIdle.IsChecked = false;
        processes.IncludeIdle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));

        string previousSnapshot = processes.ProcessStatus.Text;
        autoRefresh.RefreshIntervalInput.SelectedItem = 1;
        autoRefresh.AutoRefreshInput.IsChecked = true;
        await WaitUntilAsync(() => autoRefresh.RefreshCountdown.Visibility == Visibility.Visible &&
            autoRefresh.RefreshIndicator.Value is > 0 and < 1, "The progress bar must count toward the next refresh.");
        await WaitUntilAsync(() => processes.RefreshProcessesButton.IsEnabled && processes.ProcessStatus.Text != previousSnapshot &&
            processes.ProcessStatus.Text.Contains("visible processes", StringComparison.Ordinal),
            "Enabling auto-refresh must take a fresh snapshot at the selected interval.");
        return tab;
    }

    private static async Task<TabItem> CheckQueryProfilerAsync(MainWindow window, QueryPane query)
    {
        const string probe = "sqlworkbay_profiler_probe";
        await ExecuteAsync(window, query, $"SELECT SLEEP(0.01) AS {probe};");
        var tree = Find<TreeView>(window, "ObjectTree");
        var features = GetChildContainer(window, GetChildContainer(window, tree, 0), 1);
        features.IsExpanded = true;
        var node = GetChildContainer(window, features, 1);
        var header = GetNodeHeader(window, node);
        var tabs = Find<TabControl>(window, "QueryTabs");
        var original = tabs.SelectedItem;
        header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        var tab = (TabItem)tabs.SelectedItem;
        Program.Check(tab.Content is QueryProfilerPane && Equals(tab.Header, "Query Profiler"),
            "The Query Profiler explorer item must open a workspace tab.");
        var pane = (QueryProfilerPane)tab.Content;
        await WaitUntilAsync(() => pane.RefreshButton.IsEnabled && pane.ProfilerStatus.Text.Length > 0,
            "The profiler did not load recent statements.");
        var autoRefresh = pane.AutoRefresh;
        Program.Check(autoRefresh.AutoRefreshInput.IsChecked == false && Equals(autoRefresh.RefreshIntervalInput.SelectedItem, 5),
            "Profiler auto refresh must be opt-in with a five-second default interval.");
        string? expectedSource = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_PROFILER_SOURCE");
        if (expectedSource is not null)
        {
            var recent = pane.ProfileGrid.Items.OfType<ProfileRow>().FirstOrDefault(row => row.Statement.Contains(probe));
            Program.Check(recent is { TotalMilliseconds: > 0, ThreadId: > 0, RowsSent: 1 } &&
                pane.ProfilerStatus.Text.Contains(expectedSource), $"The profiler must report the statement and server timing. {pane.ProfilerStatus.Text}");
            pane.ProfileGrid.SelectedItem = recent;
            await WaitUntilAsync(() => pane.StatementDetails.Text.Contains(probe), "Selecting a profiler row must show the SQL.");
            pane.ProfileGrid.ScrollIntoView(recent);
            window.UpdateLayout();
            var row = (DataGridRow)pane.ProfileGrid.ItemContainerGenerator.ContainerFromItem(recent);
            row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
            var opened = GetActiveQuery(window);
            Program.Check(!ReferenceEquals(opened, query) && opened.Editor.Text == recent!.Statement &&
                opened.Operation is null && (string.IsNullOrEmpty(recent.Database) || opened.Database == recent.Database),
                "Double-clicking a profiler row must open its exact SQL and database in a new draft without executing it.");
            MainWindow.CloseQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => !tabs.Items.OfType<TabItem>().Any(item => item.Content == opened), "The profiler query draft did not close.");
            tabs.SelectedItem = tab;
        }

        pane.ModePicker.SelectedIndex = 1;
        await WaitUntilAsync(() => pane.RefreshButton.IsEnabled, "The profiler did not finish loading the top statements.");
        if (expectedSource is not null)
        {
            var top = pane.ProfileGrid.Items.OfType<ProfileRow>().ToArray();
            Program.Check(top.Any(row => row.Statement.Contains(probe) && row is
                { Executions: >= 1, AverageMilliseconds: > 0, TotalMilliseconds: > 0 }) &&
                top.Select(row => row.TotalMilliseconds).SequenceEqual(top.Select(row => row.TotalMilliseconds).OrderDescending()),
                $"The top-statement view must report counts and rank by total server time. {pane.ProfilerStatus.Text}");
            string originalSnapshot = pane.ProfilerStatus.Text;
            autoRefresh.RefreshIntervalInput.SelectedItem = 1;
            autoRefresh.AutoRefreshInput.IsChecked = true;
            await WaitUntilAsync(() => autoRefresh.RefreshCountdown.IsVisible && autoRefresh.RefreshIndicator.Value is > 0 and < 1,
                "The profiler must show progress toward the next automatic refresh.");
            await WaitUntilAsync(() => pane.RefreshButton.IsEnabled && pane.ProfilerStatus.Text != originalSnapshot,
                "The profiler did not fetch its next automatic snapshot.");
            Program.Check(autoRefresh.AutoRefreshInput.IsChecked == true, "Profiler auto refresh must stay enabled after a successful sample.");
            autoRefresh.AutoRefreshInput.IsChecked = false;
            Console.WriteLine($"PASS live Query Profiler through {expectedSource}, SQL details, top statements, and auto refresh");
        }

        Find<MenuItem>(window, "QueryProfilerMenuItem").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Program.Check(ReferenceEquals(tabs.SelectedItem, tab), "The profiler menu must reuse the existing workspace tab.");
        tabs.SelectedItem = original;
        return tab;
    }

    private static async Task ExecuteAsync(MainWindow window, QueryPane query, string sql)
    {
        query.Editor.Text = sql;
        query.Editor.Select(0, 0);
        query.Activity = "Waiting to submit query";
        MainWindow.ExecuteQueryCommand.Execute(null, window);
        await WaitUntilAsync(() => query.Activity == "Completed" && query.Operation is null,
            $"The query did not finish successfully. {query.Messages.Text}");
    }

    private static async Task ClickSetActiveDatabaseAsync(MainWindow window, TreeViewItem item)
    {
        var row = GetNodeRow(window, item);
        var menu = row.ContextMenu ?? throw new InvalidOperationException("The database node is missing its context menu.");
        await ClickContextActionAsync(window, row, menu, 0);
    }

    private static async Task ClickQueryTabActionAsync(MainWindow window, TabItem tab, int index)
    {
        var header = GetQueryTabHeader(window, tab);
        await ClickContextActionAsync(window, header, header.ContextMenu!, index);
    }

    private static Border GetQueryTabHeader(MainWindow window, TabItem tab)
    {
        window.UpdateLayout();
        return FindChild<Border>(tab, border => ReferenceEquals(border.Tag, tab) && border.ContextMenu is not null)
            ?? throw new InvalidOperationException("The query tab header did not expose its context menu.");
    }

    private static void CheckQueryMenuScope(MainWindow window, TabItem queryTab, QueryPane query)
    {
        var menu = GetQueryTabHeader(window, queryTab).ContextMenu;
        Program.Check(queryTab.ContextMenu is null, "The query tab must attach its menu to the header rather than the tab item.");
        foreach (var outputHeader in query.OutputTabs.Items.OfType<TabItem>())
        {
            for (DependencyObject? element = outputHeader; element is not null; element = LogicalTreeHelper.GetParent(element))
            {
                Program.Check(element is not FrameworkElement control || !ReferenceEquals(control.ContextMenu, menu),
                    "Results and Messages must not inherit the query tab's close menu.");
            }
        }
    }

    private static async Task ClickContextActionAsync(MainWindow window, FrameworkElement target, ContextMenu menu, int index)
    {
        menu.PlacementTarget = target;
        menu.IsOpen = true;
        try
        {
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            var action = (MenuItem)menu.Items[index];
            Program.Check(action.IsEnabled, "The requested context menu action should be available.");
            action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        finally
        {
            menu.IsOpen = false;
        }
    }

    private static async Task CheckSavedDialogAsync(string settingsPath, ConnectionPreferences options)
    {
        var window = CreateWindow(settingsPath, openConnectionOnLoad: true);
        try
        {
            window.Show();
            ConnectionDialog? dialog = null;
            await WaitUntilAsync(() => (dialog = Application.Current.Windows.OfType<ConnectionDialog>()
                .SingleOrDefault(candidate => candidate.IsVisible)) is not null,
                "The Connect dialog should open on startup.");
            try
            {
                Program.Check(Find<TextBox>(dialog!, "HostInput").Text == options.Host &&
                    Find<TextBox>(dialog!, "PortInput").Text == options.Port.ToString(CultureInfo.InvariantCulture) &&
                    Find<TextBox>(dialog!, "UserInput").Text == options.User &&
                    Find<TextBox>(dialog!, "DatabaseInput").Text == options.Database &&
                    Find<TextBox>(dialog!, "CaInput").Text == options.CaCertificateFile &&
                    Find<ComboBox>(dialog!, "TlsInput").SelectedIndex == (options.TlsMode == MySqlTlsMode.VerifyIdentity ? 0 : 1),
                    "The connection dialog must restore all saved non-password fields.");
                var password = Find<PasswordBox>(dialog!, "PasswordInput");
                Program.Check(password.Password.Length == 0 && ReferenceEquals(FocusManager.GetFocusedElement(dialog!), password),
                    "A saved connection must start with the blank password field focused.");
            }
            finally
            {
                dialog!.Close();
            }
        }
        finally
        {
            await CloseAsync(window);
        }
    }

    private static Task OpenConnectDialogAsync(MainWindow window, Action<ConnectionDialog> interact, Action? open = null) =>
        OpenConnectDialogAsync(window, dialog =>
        {
            interact(dialog);
            return Task.CompletedTask;
        }, open);

    private static async Task OpenConnectDialogAsync(MainWindow window, Func<ConnectionDialog, Task> interact, Action? open = null)
    {
        var interaction = window.Dispatcher.InvokeAsync(async () =>
        {
            var dialog = Application.Current.Windows.OfType<ConnectionDialog>().Single();
            try
            {
                await interact(dialog);
                await WaitUntilAsync(() => !dialog.IsVisible || dialog.SubmitButton.IsEnabled,
                    "The connection attempt did not finish.");
                Program.Check(!dialog.IsVisible && dialog.Connection is not null, "The connection dialog did not close after a successful connection.");
            }
            finally
            {
                if (dialog.IsVisible)
                {
                    dialog.Close();
                }
            }
        }, DispatcherPriority.Background);

        if (open is null)
        {
            MainWindow.ConnectCommand.Execute(null, window);
        }
        else
        {
            open();
        }
        await interaction.Task.Unwrap();
    }

    private static void CheckSavedFile(string settingsPath, MySqlConnectionOptions options)
    {
        using var settings = JsonDocument.Parse(File.ReadAllText(settingsPath));
        var values = settings.RootElement;
        Program.Check(values.GetProperty("host").GetString() == options.Host &&
            values.GetProperty("user").GetString() == options.User &&
            values.GetProperty("port").GetInt32() == options.Port &&
            values.GetProperty("database").GetString() == options.Database &&
            values.GetProperty("caCertificateFile").GetString() == options.CaCertificateFile &&
            values.GetProperty("tlsMode").GetString() == options.TlsMode.ToString() &&
            values.EnumerateObject().Count() == 6 &&
            !values.TryGetProperty("password", out _), "The saved JSON must contain only the six non-password connection fields.");
    }

    private static MainWindow CreateWindow(string settingsPath, Func<bool>? confirm = null, bool openConnectionOnLoad = false,
        Func<string, MessageBoxResult>? confirmCloseQuery = null, Func<bool, bool>? confirmEndTransaction = null) =>
        new(settingsPath, confirm, openConnectionOnLoad, confirmDiscardResultEdits: () => true,
            confirmCloseQueryDocument: confirmCloseQuery ?? (_ => MessageBoxResult.No), confirmEndTransaction: confirmEndTransaction)
    {
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -10_000,
        Top = -10_000,
        ShowInTaskbar = false,
        ShowActivated = false
    };

    private static async Task CloseAsync(MainWindow window)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static QueryPane GetActiveQuery(MainWindow window) =>
        (QueryPane)((TabItem)Find<TabControl>(window, "QueryTabs").SelectedItem).Content;

    private static TabItem[] GetResultTabs(QueryPane query) =>
        query.OutputTabs.Items.OfType<TabItem>().Where(tab => tab.Tag is ResultView).ToArray();

    private static TreeViewItem FindDatabase(MainWindow window, TreeViewItem databases, string name)
    {
        var node = databases.Items.OfType<ExplorerNode>().Single(item => item.Name == name);
        return GetChildContainer(window, databases, databases.Items.IndexOf(node));
    }

    private static TreeViewItem GetChildContainer(MainWindow window, ItemsControl container, int index)
    {
        window.UpdateLayout();
        return (TreeViewItem?)container.ItemContainerGenerator.ContainerFromIndex(index)
            ?? throw new InvalidOperationException("Object Explorer did not render the requested item.");
    }

    private static ContentControl GetNodeHeader(MainWindow window, TreeViewItem item)
    {
        window.UpdateLayout();
        return FindChild<ContentControl>(item, control => control.GetType() == typeof(ContentControl) && ReferenceEquals(control.DataContext, item.DataContext))
            ?? throw new InvalidOperationException("Object Explorer did not render the requested header.");
    }

    private static Grid GetNodeRow(MainWindow window, TreeViewItem item)
    {
        window.UpdateLayout();
        return (Grid)item.Template.FindName("ExplorerRow", item);
    }

    private static T? FindChild<T>(DependencyObject parent, Predicate<T> match) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T candidate && match(candidate))
            {
                return candidate;
            }

            if (FindChild(child, match) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static T Find<T>(FrameworkElement window, string name) where T : FrameworkElement =>
        (T)(window.FindName(name) ?? throw new InvalidOperationException($"Missing control {name}."));

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));


    private static async Task WaitUntilAsync(Func<bool> ready, string message)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            while (!ready())
            {
                await Task.Delay(20, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new InvalidOperationException(message);
        }
    }
}
