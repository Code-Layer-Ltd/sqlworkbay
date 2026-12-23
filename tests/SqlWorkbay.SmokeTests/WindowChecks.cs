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
    public static async Task RunAsync(MySqlConnectionOptions? Options = null)
    {
        var TemporaryDirectory = Directory.CreateTempSubdirectory("sqlworkbay-window-");
        string SettingsPath = Path.Combine(TemporaryDirectory.FullName, "connection.json");
        try
        {
            if (Options is null)
            {
                CheckSniLicense(TemporaryDirectory.FullName);
                await CheckUserDataMigrationAsync(TemporaryDirectory.FullName);
                await CheckShellAndSettingsAsync(SettingsPath);
                await CheckResultExportMenuAsync();
                await CheckRestoredTabLayoutAsync(TemporaryDirectory.FullName);
                await CheckStartupConnectionsAsync(TemporaryDirectory.FullName);
                await CheckCrashLogAsync(TemporaryDirectory.FullName);
                await CheckExplorerDdlPreviewAsync();
                CheckSchemaExportSelection();
                await CheckAutoRefreshControlAsync();
                await CheckQueryDocumentsAsync(TemporaryDirectory.FullName);
                await CheckProductionRegressionsAsync(TemporaryDirectory.FullName);
                CheckCredentialTargetChanges();
                CheckNewConnectionProfile();
                await CheckSavedProfileManagementAsync(TemporaryDirectory.FullName);
                await CheckEditableProfileEnvironmentsAsync(TemporaryDirectory.FullName);
                await CheckWorkspaceCustomizationAsync(TemporaryDirectory.FullName);
                await CheckMdbWindowAsync(TemporaryDirectory.FullName);
                await CheckSqliteWindowAsync(TemporaryDirectory.FullName);
                await CheckDriverConnectionDialogAsync();
            }
            else
            {
                await CheckRememberedMySqlStartupAsync(Options, TemporaryDirectory.FullName);
                await CheckConnectedWindowAsync(Options, SettingsPath);
            }
        }
        finally
        {
            TemporaryDirectory.Delete(recursive: true);
        }
    }

    private static async Task CheckShellAndSettingsAsync(string SettingsPath)
    {
        var FileValue = new ConnectionPreferencesFile(SettingsPath);
        Program.Check(FileValue.Load() is null, "Missing connection settings should use the defaults.");
        await File.WriteAllTextAsync(SettingsPath, "{ incomplete");
        var Window = CreateWindow(SettingsPath);
        try
        {
            Window.Show();
            var First = GetActiveQuery(Window);
            Program.Check(First.Editor.Text.StartsWith("SELECT VERSION()", StringComparison.Ordinal), "The query editor should start with a runnable example.");
            Program.Check(!MainWindow.ExecuteQueryCommand.CanExecute(null, Window), "Execute must be disabled until connected.");
            Program.Check(First.ResultsGrid.EnableRowVirtualization &&
                First.ResultsGrid.EnableColumnVirtualization && First.ResultsGrid.ClipboardCopyMode == DataGridClipboardCopyMode.ExcludeHeader,
                "The results grid must be virtualized, copy values without headers, and edit through a preview.");
            Program.Check(Window.InputBindings.OfType<KeyBinding>().Any(Binding => Binding.Key == Key.F5 && Binding.Command == MainWindow.ExecuteQueryCommand),
                "F5 must execute the SQL.");
            Program.Check(Find<TextBlock>(Window, "ActivityStatus").Text == "Connection settings unavailable",
                "Damaged settings must leave the app usable and surface an error.");
            Program.Check(Find<ToggleButton>(Window, "ToggleResultsButton").Content is Geometry &&
                Find<Button>(Window, "RefreshButton").Content is Geometry && Window.Icon is not null,
                "The results toggle, explorer icon, and app icon must be available.");
            var MenuBar = Find<Menu>(Window, "MenuBar");
            var Menus = MenuBar.Items.OfType<MenuItem>().ToArray();
            Program.Check(Menus.All(MenuArgument => MenuArgument.Icon is null) &&
                Menus.SelectMany(MenuArgument => MenuArgument.Items.OfType<MenuItem>()).All(Item => Item.Icon is Geometry),
                "The menu headings must use text while submenu commands keep their icons.");
            var Title = Find<TextBlock>(Window, "WindowTitle");
            var Help = Menus.Single(MenuArgument => Equals(MenuArgument.Header, "_Help"));
            Program.Check(Help.Items.OfType<MenuItem>().Select(Item => Item.Header).SequenceEqual(
                ["_Report an Issue", "_Feature Request", "_About"]),
                "Help must offer issue reporting, feature requests, and About in the menu bar.");
            await CheckAboutDialogAsync(Window, Help.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "_About")));
            var SizeButton = Find<Button>(Window, "WindowSizeButton");
            var TitleBar = Find<Grid>(Window, "TitleBar");
            Program.Check(ReferenceEquals(MenuBar.Parent, TitleBar) && ReferenceEquals(Title.Parent, TitleBar) &&
                ReferenceEquals(((FrameworkElement)SizeButton.Parent).Parent, TitleBar) &&
                Title.Text == Window.Title && WindowChrome.GetIsHitTestVisibleInChrome(MenuBar) &&
                WindowChrome.GetIsHitTestVisibleInChrome(SizeButton),
                "The menu, title, and usable window controls must share the title bar.");
            await CheckWindowMenuAsync(Window);
            Click(SizeButton);
            await WaitUntilAsync(() => Window.WindowState == WindowState.Maximized &&
                AutomationProperties.GetName(SizeButton) == "Restore", "The maximize button must switch to Restore.");
            Click(SizeButton);
            await WaitUntilAsync(() => Window.WindowState == WindowState.Normal &&
                AutomationProperties.GetName(SizeButton) == "Maximize", "The restore button must return to the windowed layout.");
            CheckRestoredWindowFrame(Window);
            var FileMenu = Menus[0];
            Window.UpdateLayout();
            CheckLiveExplorerResize(Window, First.Editor);
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            FileMenu.ApplyTemplate();
            FileMenu.IsSubmenuOpen = true;
            var MenuHeader = (Border)FileMenu.Template.FindName("MenuHeader", FileMenu);
            var HoverBrush = (SolidColorBrush)FileMenu.FindResource("MenuHotSurface");
            Program.Check(((SolidColorBrush)FileMenu.Foreground).Color == Color.FromRgb(23, 45, 69) &&
                HoverBrush.Color == Color.FromRgb(199, 228, 243) &&
                (!FileMenu.IsSubmenuOpen || Equals(MenuHeader.Background, HoverBrush)),
                "The default menu must use dark text on a light blue highlight.");
            FileMenu.IsSubmenuOpen = false;
            await CheckExplorerContextMenuAsync(Window);
            await CheckLocalEditorAsync(Window, First.Editor);
            await CheckEditorSearchAsync(Window, First);
            CheckEditorFormattingCommand(Window, First);

            First.Editor.Select(0, 6);
            var Tabs = Find<TabControl>(Window, "QueryTabs");
            var NewQueryButton = (Button)Tabs.Template.FindName("NewQueryTabButton", Tabs);
            var FirstTab = (TabItem)Tabs.SelectedItem;
            Window.UpdateLayout();
            var ServerPicker = Find<ComboBox>(Window, "ActiveServerBox");
            var DatabasePicker = Find<ComboBox>(Window, "ActiveDatabaseBox");
            var PickerGroup = (StackPanel)ServerPicker.Parent;
            Program.Check(PickerGroup.Children.IndexOf(ServerPicker) < PickerGroup.Children.IndexOf(DatabasePicker) &&
                ServerPicker.IsEnabled && ServerPicker.Items.Count == 1,
                "The server picker must precede the database picker and offer Connect on a disconnected query.");
            var Close = FindChild<Button>(FirstTab, ButtonArgument => System.Windows.Automation.AutomationProperties.GetName(ButtonArgument) == "Close tab");
            Program.Check(Close is not null && FindChild<System.Windows.Shapes.Path>(Close, FilePath => FilePath.Width == 10) is not null &&
                Close.ActualWidth >= 22, "The query tab must use a smaller close glyph with the existing click target.");
            var HeaderEnd = FirstTab.TranslatePoint(new Point(FirstTab.ActualWidth, 0), Tabs);
            var ButtonStart = NewQueryButton.TranslatePoint(new Point(), Tabs);
            Program.Check(NewQueryButton.IsVisible && NewQueryButton.IsEnabled &&
                ButtonStart.X >= HeaderEnd.X && ButtonStart.X - HeaderEnd.X < 12 &&
                ButtonStart.Y < HeaderEnd.Y + FirstTab.ActualHeight,
                "The New Query button must appear alongside the tab headers.");
            var InvokeNewQuery = (IInvokeProvider)new ButtonAutomationPeer(NewQueryButton).GetPattern(PatternInterface.Invoke);
            InvokeNewQuery.Invoke();
            await WaitUntilAsync(() => Tabs.Items.Count == 2, "The plus button did not open a new query tab.");
            var Second = GetActiveQuery(Window);
            Program.Check(Second != First && Second.Editor.Text.Length == 0, "The plus button should select a blank, independent tab.");
            Second.Editor.Text = "SELECT 12";
            var CloseShortcut = Window.InputBindings.OfType<KeyBinding>()
                .Single(Binding => Binding.Key == Key.F4 && Binding.Modifiers == ModifierKeys.Control);
            Program.Check(CloseShortcut.Command == MainWindow.CloseQueryCommand && Window.InputBindings.OfType<KeyBinding>()
                .Any(Binding => Binding.Key == Key.W && Binding.Modifiers == ModifierKeys.Control && Binding.Command == CloseShortcut.Command),
                "Ctrl+F4 and Ctrl+W should both use the Close Tab command.");
            ((RoutedCommand)CloseShortcut.Command).Execute(CloseShortcut.CommandParameter, Window);
            await WaitUntilAsync(() => ReferenceEquals(GetActiveQuery(Window), First), "Closing the new tab with the Ctrl+F4 command did not return to the first.");
            Program.Check(First.Editor.SelectedText == "SELECT", "The first tab must retain its selection after another tab is closed.");
            await CheckOutputAndTabMenuAsync(Window, First);
            var Settings = OpenSettings(Window);
            Program.Check(Settings.RowLimitInput.Text == "5000" && Settings.SafeUpdatesInput.IsChecked == true,
                    "Settings must default to 5,000 rows with SAFE UPDATES enabled.");
            Program.Check(Settings.Categories.SelectedIndex == 0 && Settings.ThemeInput.SelectedIndex == 0 &&
                ((SolidColorBrush)Settings.Background).Color == Color.FromRgb(249, 253, 255),
                "The default theme must apply the light blue palette.");
            CheckThemeContrast(Window, Settings);
            Settings.RowLimitInput.Text = "0";
            Program.Check(Settings.ValidationText.Visibility == Visibility.Visible, "Settings must reject a zero row limit.");
            Settings.RowLimitInput.Text = "19";
            Settings.SafeUpdatesInput.IsChecked = false;
            Settings.ThemeInput.SelectedIndex = 1;
            Settings.RecordHistoryInput.IsChecked = false;
            Program.Check(((SolidColorBrush)Settings.Background).Color == Colors.White && ReferenceEquals(Settings, OpenSettings(Window)),
                "Light gray must apply immediately and Settings must reuse its existing tab.");
            Settings.ThemeInput.SelectedValue = WorkbayThemeName.DarkPlum;
            Program.Check(((SolidColorBrush)Settings.Background).Color == Color.FromRgb(34, 28, 43),
                "A new theme must apply its palette immediately.");
            var SavedFile = new LocalJsonFile<WorkbaySettings>(Path.Combine(Path.GetDirectoryName(SettingsPath)!, "settings.json"));
            await WaitUntilAsync(() => SavedFile.Load() is
            {
                DefaultSelectLimit: 19, ConfirmUnsafeUpdates: false,
                Theme: WorkbayThemeName.DarkPlum, RecordQueryHistory: false
            }, "The final settings changes were not autosaved.");
        }
        finally
        {
            await CloseAsync(Window);
        }

        var Sample = new MySqlConnectionOptions("remembered.example", 3307, "remembered-user", "fixture-password")
        {
            Database = "remembered-database",
            TlsMode = MySqlTlsMode.RequireEncryption
        };
        var Preferences = MySqlPreferences(Sample);
        await FileValue.SaveAsync(Preferences, CancellationToken.None);
        Program.Check(FileValue.Load() == Preferences, "Connection details must survive a JSON round trip.");
        CheckSavedFile(SettingsPath, Sample);
        await CheckSavedDialogAsync(SettingsPath, Preferences);
        var Reopened = CreateWindow(SettingsPath);
        try
        {
            Reopened.Show();
            var Settings = OpenSettings(Reopened);
            Program.Check(Settings.RowLimitInput.Text == "19" && Settings.SafeUpdatesInput.IsChecked == false &&
                Equals(Settings.ThemeInput.SelectedValue, WorkbayThemeName.DarkPlum) && Settings.RecordHistoryInput.IsChecked == false,
                "Query settings must reload with their saved values.");
            await CheckWindowIconDoubleClickAsync(Reopened);
        }
        finally
        {
            if (Reopened.IsVisible)
            {
                await CloseAsync(Reopened);
            }
        }
        Console.WriteLine("PASS Windows shell, output visibility, tab context menu, and settings across restarts");
    }

    private static void CheckRestoredWindowFrame(MainWindow Window)
    {
        const int CornerPreference = 33;
        nint Handle = new WindowInteropHelper(Window).Handle;
        Program.Check(DwmGetWindowAttribute(Handle, CornerPreference, out uint Corners, sizeof(uint)) >= 0 && Corners == 2,
            "The restored window must opt into rounded Windows corners.");
        Program.Check(WindowChrome.GetWindowChrome(Window)?.GlassFrameThickness.Top > 0,
            "The restored window must let Windows render the frame.");
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint Handle, int Attribute, out uint Value, int ValueSize);

    private static async Task CheckAboutDialogAsync(MainWindow Window, MenuItem AboutItem)
    {
        var Inspection = Window.Dispatcher.InvokeAsync(() =>
        {
            var Dialog = Window.OwnedWindows.OfType<AboutDialog>().SingleOrDefault()
                ?? throw new InvalidOperationException("Help > About must open an owned dialog.");
            try
            {
                string? ProductVersion = FileVersionInfo.GetVersionInfo(typeof(MainWindow).Assembly.Location).ProductVersion;
                Program.Check(Dialog.IsVisible && Dialog.VersionText.Text == $"Version {ProductVersion?.Split('+', 2)[0]}",
                    "About must show the built app's version.");
                Program.Check(Dialog.RepositoryLink.NavigateUri.AbsoluteUri == "https://github.com/Code-Layer-Ltd/sqlworkbay",
                    "About must link to the SQL Workbay GitHub repository.");
            }
            finally
            {
                Dialog.Close();
            }
        }, DispatcherPriority.Background);
        AboutItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Inspection;
    }

    private static async Task CheckWindowMenuAsync(MainWindow Window)
    {
        var Icon = Find<Button>(Window, "WindowMenuButton");
        Program.Check(WindowChrome.GetIsHitTestVisibleInChrome(Icon) &&
            AutomationProperties.GetName(Icon) == "Window menu", "The title bar icon must accept clicks and identify the window menu.");

        const int EnterMenuLoop = 0x0211;
        const int CancelMode = 0x001F;
        bool MenuOpened = false;
        var Source = (HwndSource)PresentationSource.FromVisual(Window)!;
        Source.AddHook(WatchMenu);
        try
        {
            Click(Icon);
            await WaitUntilAsync(() => MenuOpened, "Clicking the title bar icon must open a native window menu.");
        }
        finally
        {
            Source.RemoveHook(WatchMenu);
        }

        nint WatchMenu(nint Hwnd, int Message, nint WParam, nint LParam, ref bool Handled)
        {
            if (Message == EnterMenuLoop)
            {
                MenuOpened = true;
                PostMessage(Hwnd, CancelMode, 0, 0);
            }
            return 0;
        }
    }

    private static async Task CheckWindowIconDoubleClickAsync(MainWindow Window)
    {
        var Closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Window.Closed += (_, _) => Closed.TrySetResult();
        var Icon = Find<Button>(Window, "WindowMenuButton");
        Click(Icon);
        Icon.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = Control.PreviewMouseDoubleClickEvent
        });
        await Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint Hwnd, int Message, nint WParam, nint LParam);

    private static void CheckLiveExplorerResize(MainWindow Window, SqlQueryEditor Editor)
    {
        var Explorer = Find<TreeView>(Window, "ObjectTree");
        var Splitter = FindChild<GridSplitter>(Window,
            Control => System.Windows.Automation.AutomationProperties.GetName(Control) == "Resize Object Explorer")
            ?? throw new InvalidOperationException("Missing Object Explorer splitter.");
        double ExplorerWidth = Explorer.ActualWidth;
        double EditorWidth = Editor.ActualWidth;
        const double DragDistance = 40;

        Splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        try
        {
            Splitter.RaiseEvent(new DragDeltaEventArgs(DragDistance, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            Window.UpdateLayout();
            Program.Check(Explorer.ActualWidth > ExplorerWidth && Editor.ActualWidth < EditorWidth,
                "Dragging the Object Explorer splitter must resize both panes before the drag ends.");
        }
        finally
        {
            Splitter.RaiseEvent(new DragCompletedEventArgs(DragDistance, 0, canceled: false) { RoutedEvent = Thumb.DragCompletedEvent });
        }
    }

    private static async Task CheckConnectedWindowAsync(MySqlConnectionOptions Options, string SettingsPath)
    {
        int Confirmations = 0;
        bool ApproveSql = true;
        string ReconnectedDatabase;
        var Window = CreateWindow(SettingsPath, () =>
        {
            Confirmations++;
            return ApproveSql;
        });
        try
        {
            Window.Show();
            var First = GetActiveQuery(Window);
            await OpenConnectDialogAsync(Window, Dialog =>
            {
                Find<TextBox>(Dialog, "HostInput").Text = Options.Host;
                Find<TextBox>(Dialog, "PortInput").Text = "0";
                Find<TextBox>(Dialog, "UserInput").Text = Options.User;
                Find<PasswordBox>(Dialog, "PasswordInput").Password = Options.Password;
                Find<TextBox>(Dialog, "DatabaseInput").Text = Options.Database;
                Find<TextBox>(Dialog, "CaInput").Text = Options.CaCertificateFile;

                Click(Find<Button>(Dialog, "SubmitButton"));
                Program.Check(Find<TextBlock>(Dialog, "ValidationText").Visibility == Visibility.Visible, "The connection form must reject port 0.");
                Find<TextBox>(Dialog, "PortInput").Text = Options.Port.ToString(CultureInfo.InvariantCulture);
                Click(Find<Button>(Dialog, "SubmitButton"));
            });
            await WaitUntilAsync(() => MainWindow.ExecuteQueryCommand.CanExecute(null, Window), "The window did not connect.");
            Program.Check(Find<TextBlock>(Window, "ConnectionStatus").Text.Contains("MySQL 8.", StringComparison.Ordinal),
                "The status bar must show the live server version.");
            CheckSavedFile(SettingsPath, Options);

            await CheckDatabaseMenusAsync(Window, First, "information_schema",
                Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_CREATE_DATABASE") == "1");
            await CheckExplorerAsync(Window, First, Options.Database);
            if (Options.Database.Length != 0 && Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_ROUTINES") == "1")
            {
                await CheckMySqlRoutineExplorerAsync(Window, First, Options.Database);
            }
            if (Options.Database.Length != 0 && Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_SECURITY") == "1")
            {
                await CheckSecurityExplorerAsync(Window, First, MySql: true);
            }
            if (Options.Database.Length != 0 && Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DIAGNOSTICS") == "1")
            {
                await CheckDiagnosticsExplorerAsync(Window, First, MySql: true);
            }
            await CheckCatalogCompletionAsync(First, Options.Database);
            await CheckExecutionAsync(Window, First);
            await CheckExplainAsync(Window, First);
            await CheckActualPlanWindowAsync(Window, First);
            await CheckQuerySettingsAsync(Window, First);
            var ProfilerTab = await CheckQueryProfilerAsync(Window, First);
            if (Options.Database.Length > 0 && Options.Database != "information_schema")
            {
                await CheckResultEditAsync(Window, First);
                if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DESIGN") == "1")
                {
                    await CheckRowActionMenusAsync(Window, First);
                }
                await ExecuteAsync(Window, First,
                    "CREATE TEMPORARY TABLE sqlworkbay_safe_updates (id INT, value INT); INSERT INTO sqlworkbay_safe_updates VALUES (1, 0), (2, 0);");
                await ExecuteAsync(Window, First, "SELECT value FROM sqlworkbay_safe_updates ORDER BY id;");
                int PreviousConfirmations = Confirmations;
                ApproveSql = false;
                First.Editor.Text = "SELECT 100; UPDATE sqlworkbay_safe_updates SET value = 7;";
                First.Editor.Select(0, 0);
                MainWindow.ExecuteQueryCommand.Execute(null, Window);
                Program.Check(Confirmations == PreviousConfirmations + 1 && First.Activity == "Execution cancelled" &&
                    ((ResultGridRow)First.ResultsGrid.Items[0])[0] == "0", "Declining an unfiltered UPDATE must stop the batch and keep the previous result.");
                await ExecuteAsync(Window, First, "SELECT SUM(value) FROM sqlworkbay_safe_updates;");
                Program.Check(((ResultGridRow)First.ResultsGrid.Items[0])[0] == "0", "A declined UPDATE must leave the table untouched.");
                await ExecuteAsync(Window, First, "UPDATE sqlworkbay_safe_updates SET value = 1 WHERE id = 1;");
                Program.Check(Confirmations == PreviousConfirmations + 1, "An UPDATE with an outer WHERE should run directly.");

                ApproveSql = true;
                await ExecuteAsync(Window, First, "UPDATE sqlworkbay_safe_updates SET value = 2;");
                Program.Check(Confirmations == PreviousConfirmations + 2, "An approved unfiltered UPDATE should run after confirmation.");
                SetQuerySettings(Window, 5, SafeUpdates: false);
                await ExecuteAsync(Window, First, "UPDATE sqlworkbay_safe_updates SET value = 3;");
                Program.Check(Confirmations == PreviousConfirmations + 2, "Disabling SAFE UPDATES should skip the editor’s confirmation.");
                await ExecuteAsync(Window, First, "SELECT SUM(value) FROM sqlworkbay_safe_updates;");
                Program.Check(((ResultGridRow)First.ResultsGrid.Items[0])[0] == "6", "The disabled guard should let the unfiltered UPDATE execute.");
            }

            await CheckHistoryAsync(Window, First);
            await CheckExecutionAsync(Window, First);
            await CheckTabSessionsAsync(Window, First, Options.Database);
            string? ActiveDatabase = First.Database;
            ReconnectedDatabase = ActiveDatabase ?? "";
            Click(Find<Button>(Window, "RefreshButton"));
            await WaitUntilAsync(() => First.Activity == "Object Explorer refreshed" && MainWindow.ExecuteQueryCommand.CanExecute(null, Window),
                "The refresh icon did not reload Object Explorer.");
            Program.Check(First.Database == ActiveDatabase && Equals(Find<ComboBox>(Window, "ActiveDatabaseBox").SelectedItem, ActiveDatabase),
                "Refreshing Object Explorer must preserve the selected tab’s database.");

            MainWindow.DisconnectCommand.Execute(null, Window);
            await WaitUntilAsync(() => MainWindow.ConnectCommand.CanExecute(null, Window), "Disconnect did not release the workspace.");
            var Tabs = Find<TabControl>(Window, "QueryTabs");
            Program.Check(!Tabs.Items.Contains(ProfilerTab), "Disconnect must close the server's profiler tab.");
            Program.Check(Tabs.Items.OfType<TabItem>().Select(Item => Item.Content).OfType<QueryPane>()
                .All(Query => Query is { Session: null, Database: null }), "Disconnect must release sessions and database context in all query tabs.");
            var ServerPicker = Find<ComboBox>(Window, "ActiveServerBox");
            string Sql = First.Editor.Text;
            int TabCount = Tabs.Items.Count;
            CheckStatusEngineIcon(Window, DatabaseEngine.MySql);
            await CheckServerPickerIconAsync(Window, DatabaseEngine.MySql, Reconnect: true);
            await OpenConnectDialogAsync(Window, Dialog =>
            {
                Program.Check(Dialog.HostInput.Text == Options.Host && Dialog.UserInput.Text == Options.User &&
                    Dialog.DatabaseInput.Text == ReconnectedDatabase,
                    "The server picker must prefill the disconnected query’s connection and database.");
                Dialog.PasswordInput.Password = Options.Password;
                Click(Dialog.SubmitButton);
            }, () => ServerPicker.SelectedIndex = ServerPicker.Items.Count - 1);
            await WaitUntilAsync(() => First.Session is MySqlSession { IsConnected: true } && ServerPicker.IsEnabled,
                "The server picker did not reconnect the query.");
            Program.Check(GetActiveQuery(Window) == First && First.Editor.Text == Sql && First.Database == ActiveDatabase &&
                Tabs.Items.Count == TabCount && ReferenceEquals(ServerPicker.SelectedValue, First.Server),
                "Reconnecting from the server picker must restore the same query tab and database.");
            Console.WriteLine("PASS server picker reconnects a disconnected query tab");
        }
        finally
        {
            await CloseAsync(Window);
        }

        await CheckSavedDialogAsync(SettingsPath, MySqlPreferences(Options) with { Database = ReconnectedDatabase });
        Console.WriteLine("PASS Windows workspace tabs, result editing, visual EXPLAIN, Object Explorer, and live Process List");
    }

    private static async Task CheckOutputAndTabMenuAsync(MainWindow Window, QueryPane First)
    {
        var Results = Find<ToggleButton>(Window, "ToggleResultsButton");
        var MenuResults = Find<MenuItem>(Window, "ToggleResultsMenuItem");
        const string ShowResults = "Show Results Pane (Ctrl+R)";
        const string HideResults = "Hide Results Pane (Ctrl+R)";
        Program.Check(!First.IsOutputVisible && Results.IsChecked == false && MenuResults.IsCheckable && !MenuResults.IsChecked &&
            Equals(Results.ToolTip, ShowResults),
            "A new workspace must open with the results pane hidden and offer to show it.");
        MainWindow.ToggleResultsCommand.Execute(null, Window);
        Program.Check(Results.IsChecked == true && MenuResults.IsChecked && Equals(Results.Background, Window.FindResource("SelectionSurface")) &&
            Equals(Results.ToolTip, HideResults), "The button must highlight and offer to hide a visible results pane.");
        await CheckResultsScrollingAsync(Window, First);
        await CheckResultBrowsingAsync(Window, First);
        await CheckManyResultSetsAsync(First);
        Window.UpdateLayout();
        double EditorHeight = First.Editor.ActualHeight;
        MainWindow.ToggleResultsCommand.Execute(null, Window);
        Window.UpdateLayout();
        Program.Check(!First.IsOutputVisible && First.Editor.ActualHeight > EditorHeight && Results.IsChecked == false && !MenuResults.IsChecked &&
            Equals(Results.ToolTip, ShowResults),
            "Hiding the results pane must return its space to the SQL editor.");
        var Tabs = Find<TabControl>(Window, "QueryTabs");
        var Left = (TabItem)Tabs.SelectedItem;
        CheckQueryMenuScope(Window, Left, First);
        MainWindow.NewQueryCommand.Execute(null, Window);
        var Anchor = (TabItem)Tabs.SelectedItem;
        Program.Check(!GetActiveQuery(Window).IsOutputVisible, "New query tabs must start with the results pane hidden.");
        MainWindow.NewQueryCommand.Execute(null, Window);
        MainWindow.NewQueryCommand.Execute(null, Window);
        var Moved = (TabItem)Tabs.SelectedItem;
        Window.UpdateLayout();
        var TabStrip = (FrameworkElement)Tabs.Template.FindName("WorkspaceTabStrip", Tabs);
        double RowY = Left.TranslatePoint(new Point(0, Left.ActualHeight / 2), TabStrip).Y;
        var Before = Window.GetTabDropTarget(TabStrip, new Point(1, RowY));
        Program.Check(Before is { After: false } && Before.Value.Tab == Left, "The leading gap must accept a tab drop.");
        Window.MoveWorkspaceTab(Moved, Before!.Value.Tab, Before.Value.After);
        Program.Check(ReferenceEquals(Tabs.Items[0], Moved) && ReferenceEquals(Tabs.SelectedItem, Moved),
            "Moving a workspace tab must preserve its selection and content.");
        Window.UpdateLayout();
        var After = Window.GetTabDropTarget(TabStrip, new Point(TabStrip.ActualWidth - 1, RowY));
        Program.Check(After is { After: true } && ReferenceEquals(After.Value.Tab, Tabs.Items[^1]) &&
            Window.GetTabDropTarget(TabStrip, new Point(20, TabStrip.ActualHeight + 10)) is null,
            "The open end of the tab row must accept a drop and the editor must not.");
        Window.MoveWorkspaceTab(Moved, After!.Value.Tab, After.Value.After);
        Program.Check(ReferenceEquals(Tabs.Items[^1], Moved) && ReferenceEquals(Tabs.Items[1], Anchor),
            "Reordering must update the logical order used by Close to the Right.");
        await ClickQueryTabActionAsync(Window, Anchor, 1);
        await WaitUntilAsync(() => Tabs.Items.Count == 2, "Close All Tabs to the Right did not close the target tabs.");
        Program.Check(ReferenceEquals(Tabs.Items[0], Left) && ReferenceEquals(Tabs.Items[1], Anchor),
            "Close to the right must use the context tab as its anchor.");
        Tabs.SelectedItem = Left;
        Program.Check(!First.IsOutputVisible, "Switching tabs must restore the hidden results pane.");
        First.RevealOutput();
        Program.Check(First.IsOutputVisible && Results.IsChecked == true && MenuResults.IsChecked && Equals(Results.ToolTip, HideResults),
            "Automatically revealing results must update the checked state and tooltip.");
        Tabs.SelectedItem = Anchor;
        Program.Check(Results.IsChecked == false && !MenuResults.IsChecked && Equals(Results.ToolTip, ShowResults),
            "The button must follow the selected query’s results pane.");
        Tabs.SelectedItem = Left;
        Program.Check(Results.IsChecked == true && MenuResults.IsChecked && Equals(Results.ToolTip, HideResults),
            "Returning to a query must restore the button’s checked state and tooltip.");
        await ClickQueryTabActionAsync(Window, Anchor, 0);
        await WaitUntilAsync(() => Tabs.Items.Count == 1, "Close Tab did not remove the context tab.");
        Program.Check(ReferenceEquals(Tabs.Items[0], Left), "Close Tab must leave the other query tab open.");
        await ClickQueryTabActionAsync(Window, Left, 2);
        await WaitUntilAsync(() => Tabs.Items.Count == 0, "Close All Tabs must leave the query workspace empty.");
        Program.Check(MainWindow.ConnectCommand.CanExecute(null, Window), "Connect must remain available with no query tabs.");
        var NewQueryButton = (Button)Tabs.Template.FindName("NewQueryTabButton", Tabs);
        Program.Check(NewQueryButton.IsVisible && NewQueryButton.IsEnabled, "The plus button must stay available in an empty workspace.");
        ((IInvokeProvider)new ButtonAutomationPeer(NewQueryButton).GetPattern(PatternInterface.Invoke)).Invoke();
        await WaitUntilAsync(() => Tabs.Items.Count == 1, "The plus button did not reopen a tab in the empty workspace.");
    }

    private static async Task CheckLocalEditorAsync(MainWindow Window, SqlQueryEditor Editor)
    {
        string Original = Editor.Text;
        var Complete = Editor.CompleteMetadataAsync;
        try
        {
            Editor.Text = "SEL";
            Editor.CaretIndex = Editor.Text.Length;
            await Dispatcher.Yield(DispatcherPriority.Background);
            await Editor.RequestCompletionAsync();
            Program.Check(Editor.Suggestions.Any(Item => Item.Label == "SELECT") && Editor.AcceptCompletion() &&
                Editor.Text == "SELECT" && Editor.CaretIndex == 6, "The editor must complete a keyword at the caret.");
            Editor.Undo();
            Program.Check(Editor.Text == "SEL", "Accepting completion must be one undoable edit.");

            Editor.CompleteMetadataAsync = (Context, _) => Task.FromResult<IReadOnlyList<SqlCompletionOption>>(
                Context is { Prefix.Length: 0, StartsPredicate: true, Sources: [{ Table: "APILogs" }] }
                    ? [new("RequestId", "`RequestId`", "int", 1)] : []);
            Editor.Text = "SELECT * FROM APILogs WHERE ";
            Editor.CaretIndex = Editor.Text.Length;
            await Dispatcher.Yield(DispatcherPriority.Background);
            await Editor.RequestCompletionAsync(ExplicitRequest: false);
            Program.Check(Editor.Suggestions is [{ Label: "RequestId" }, ..],
                "Typing a space after WHERE must offer the referenced table's columns before aliases and keywords.");
            await Editor.RequestCompletionAsync();
            Program.Check(Editor.AcceptCompletion() && Editor.Text.EndsWith("WHERE `RequestId`", StringComparison.Ordinal),
                "Explicit completion must also insert the column after WHERE.");
            Editor.CompleteMetadataAsync = Complete;

            Editor.Text = "SELECT CONCAT('literal', 42) FROM example;\r\n-- colored comment";
            Editor.CaretIndex = 0;
            Program.Check(Editor.HighlightTokens.Count(Token => Token.Kind is SqlTokenKind.String or SqlTokenKind.Comment) == 2,
                "Short queries must retain their highlights immediately after a text change.");
            await Dispatcher.Yield(DispatcherPriority.Input);
            Window.UpdateLayout();
            var Image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Window.ActualWidth, (int)Window.ActualHeight,
                96, 96, PixelFormats.Pbgra32);
            Image.Render(Window);
            var Pixels = new byte[Image.PixelWidth * Image.PixelHeight * 4];
            Image.CopyPixels(Pixels, Image.PixelWidth * 4, 0);
            Program.Check(HasEditorColor(((SolidColorBrush)Editor.FindResource("SqlString")).Color) &&
                HasEditorColor(((SolidColorBrush)Editor.FindResource("SqlComment")).Color),
                "The editor must render the theme's string and comment colors.");

            Editor.Text = "SELECT 12;\r\nSELECT 'retained';\r\n" + new string(' ', 10_000);
            Editor.ScrollToHome();
            await WaitUntilAsync(() => Editor.HighlightTokens.Count > 0, "The large script did not receive its initial syntax colors.");
            Editor.Select("SELECT ".Length, 2);
            Editor.SelectedText = "234567";
            await Dispatcher.Yield(DispatcherPriority.Input);
            Program.Check(Editor.HighlightTokens.Count == 0, "The full-document recolor should remain asynchronous.");
            Window.UpdateLayout();
            Image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Window.ActualWidth, (int)Window.ActualHeight,
                96, 96, PixelFormats.Pbgra32);
            Image.Render(Window);
            Image.CopyPixels(Pixels, Image.PixelWidth * 4, 0);
            Program.Check(HasEditorColor(((SolidColorBrush)Editor.FindResource("SqlKeyword")).Color) &&
                HasEditorColor(((SolidColorBrush)Editor.FindResource("SqlString")).Color) &&
                !HasEditorColor(((SolidColorBrush)Editor.FindResource("SqlNumber")).Color),
                "The edited run must redraw while unchanged text keeps its colors during the background refresh.");

            var Started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var Response = new TaskCompletionSource<IReadOnlyList<SqlCompletionOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
            Editor.CompleteMetadataAsync = (_, Token) =>
            {
                Started.TrySetResult(Token);
                return Response.Task;
            };
            Editor.Text = "SELECT t. FROM example t";
            Editor.CaretIndex = "SELECT t.".Length;
            var Lookup = Editor.RequestCompletionAsync();
            var Cancellation = await Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Editor.CaretIndex = 0;
            Response.SetResult([new("stale", "stale", "Column", 0)]);
            await Lookup;
            Program.Check(Cancellation.IsCancellationRequested && Editor.Suggestions.Count == 0,
                "A caret move must cancel the old lookup and suppress its late response.");

            Editor.CompleteMetadataAsync = Complete;
            string LargeScript = string.Concat(Enumerable.Repeat("SELECT CONCAT('example', 25), CURRENT_DATE;\r\n", 1_500)) + "SEL";
            Editor.Text = LargeScript;
            Editor.CaretIndex = LargeScript.Length;
            Editor.ScrollToEnd();
            await Dispatcher.Yield(DispatcherPriority.Background);
            await Editor.RequestCompletionAsync();
            Program.Check(Editor.AcceptCompletion() && Editor.Text.EndsWith("SELECT"),
                "Completion must work near the end of a large multi-statement script.");

            Editor.Text = LargeScript + new string('x', 1_000);
            Window.UpdateLayout();
            var Scroll = (ScrollViewer)Editor.Template.FindName("PART_ContentHost", Editor);
            CheckCompactScrollbar(Scroll, Orientation.Horizontal);
            CheckCompactScrollbar(Scroll, Orientation.Vertical);
            Scroll.ScrollToHorizontalOffset(80);
            Scroll.ScrollToVerticalOffset(80);
            await WaitUntilAsync(() => Scroll.HorizontalOffset > 0 && Scroll.VerticalOffset > 0,
                "Compact editor scrollbars must preserve scrolling on both axes.");
            await CheckShiftWheelAsync(Scroll, (UIElement)Scroll.Template.FindName("PART_ScrollContentPresenter", Scroll));

            bool HasEditorColor(Color ColorArgument)
            {
                int Count = 0;
                for (int Index = 0; Index < Pixels.Length; Index += 4)
                {
                    if (Math.Abs(Pixels[Index] - ColorArgument.B) <= 6 && Math.Abs(Pixels[Index + 1] - ColorArgument.G) <= 6 &&
                        Math.Abs(Pixels[Index + 2] - ColorArgument.R) <= 6 && ++Count >= 3)
                    {
                        return true;
                    }
                }
                return false;
            }
        }
        finally
        {
            Editor.CompleteMetadataAsync = Complete;
            Editor.ResetCompletion();
            Editor.Text = Original;
        }
    }

    private static ScrollBar CheckCompactScrollbar(ScrollViewer Scroll, Orientation OrientationArgument)
    {
        string Part = OrientationArgument == Orientation.Horizontal ? "PART_HorizontalScrollBar" : "PART_VerticalScrollBar";
        var Bar = (ScrollBar)Scroll.Template.FindName(Part, Scroll);
        var TrackValue = (Track?)Bar.Template.FindName("PART_Track", Bar);
        double Thickness = OrientationArgument == Orientation.Horizontal ? Bar.ActualHeight : Bar.ActualWidth;
        Program.Check(Bar.IsVisible && Thickness is > 0 and <= 11 && TrackValue?.Thumb is { ActualWidth: > 0, ActualHeight: > 0 },
            $"The {OrientationArgument} scrollbar must render a functional thumb within its compact track " +
            $"(visibility {Bar.Visibility}, thickness {Thickness}, thumb {TrackValue?.Thumb?.RenderSize}, scrollable {Scroll.ScrollableWidth} × {Scroll.ScrollableHeight}).");
        return Bar;
    }

    private static async Task CheckResultsScrollingAsync(MainWindow Window, QueryPane Query)
    {
        var PreviousOutput = Query.OutputTabs.SelectedItem;
        string PreviousMessages = Query.Messages.Text;
        Query.OutputTabs.SelectedItem = Query.ResultsTab;
        var Grid = Query.ResultsGrid;
        try
        {
            string[] Columns = Enumerable.Range(1, 16).Select(Index => $"Column {Index}").ToArray();
            Columns[0] = "ID";
            Columns[2] = "Text";
            Columns[3] = "Descriptive column";
            Columns[^1] = "A heading that is much wider than the initial column width";
            string LongValue = new('W', 80);
            var Values = Enumerable.Repeat<string?>(LongValue, Columns.Length).ToArray();
            Values[0] = "1";
            Values[2] = "a wider value";
            Values[3] = null;
            var Publish = Query.CreateResultPublisher();
            await Publish(new ResultStarted(Columns));
            double HeaderWidth = Grid.Columns[2].Width.Value;
            await Publish(new RowsReceived(Enumerable.Repeat(new ResultRow(Values), 40).ToArray()));
            Window.UpdateLayout();
            Program.Check(Grid.Columns[0].ActualWidth < 80 &&
                Grid.Columns[2].ActualWidth > HeaderWidth && Grid.Columns[2].ActualWidth < 200 &&
                Grid.Columns[3].ActualWidth > Grid.Columns[0].ActualWidth,
                "Results must fit both narrow values and wider values or headings.");
            Program.Check(Grid.Columns[1].ActualWidth == 200 && Grid.Columns[^1].Width.Value == 200,
                "Long values and off-screen headings must be capped at an initial width of 200.");
            var Scroll = FindChild<ScrollViewer>(Grid, _ => true)!;
            CheckCompactScrollbar(Scroll, Orientation.Horizontal);
            CheckCompactScrollbar(Scroll, Orientation.Vertical);
            await CheckShiftWheelAsync(Scroll, FindChild<DataGridColumnHeader>(Grid, Header => Equals(Header.Content, Columns[1]))!);

            Grid.Columns[0].Width = new DataGridLength(260);
            var LaterValues = (string?[])Values.Clone();
            LaterValues[0] = LongValue;
            LaterValues[2] = LongValue;
            await Publish(new RowsReceived([new ResultRow(LaterValues)]));
            Window.UpdateLayout();
            Program.Check(Grid.Columns[0].ActualWidth == 260 && Grid.Columns[2].ActualWidth == 200,
                "Later rows must grow untouched columns while preserving a manual width beyond the initial cap.");
        }
        finally
        {
            Query.ClearOutput();
            Query.ShowMessage(PreviousMessages, SelectMessages: false);
            Query.OutputTabs.SelectedItem = PreviousOutput;
        }
    }

    private static async Task CheckShiftWheelAsync(ScrollViewer Scroll, UIElement SourceArgument)
    {
        double HorizontalOffset = Scroll.HorizontalOffset;
        double VerticalOffset = Scroll.VerticalOffset;
        var Wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.PreviewMouseWheelEvent, Source = SourceArgument };
        ScrollWheel.HandleShiftWheel(Wheel, ModifierKeys.None);
        Program.Check(!Wheel.Handled, "The horizontal wheel handler must leave unmodified wheel input available.");

        ScrollWheel.HandleShiftWheel(Wheel, ModifierKeys.Shift);
        await WaitUntilAsync(() => Scroll.HorizontalOffset > HorizontalOffset, "Shift+wheel down must scroll right.");
        Program.Check(Wheel.Handled && Scroll.VerticalOffset == VerticalOffset,
            "Shift+wheel must keep the vertical position when horizontal scrolling is available.");

        HorizontalOffset = Scroll.HorizontalOffset;
        Wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = Mouse.PreviewMouseWheelEvent, Source = SourceArgument };
        ScrollWheel.HandleShiftWheel(Wheel, ModifierKeys.Shift);
        await WaitUntilAsync(() => Scroll.HorizontalOffset < HorizontalOffset, "Shift+wheel up must scroll left.");
    }

    private static async Task CheckCatalogCompletionAsync(QueryPane Query, string Database)
    {
        if (Database != "sqlworkbay_fixture")
        {
            return;
        }

        var Editor = Query.Editor;
        await WaitUntilAsync(() => Editor.IsVisible && Editor.IsLoaded, "The query editor did not return after closing the designer.");
        Editor.Text = "SELECT * FROM exa";
        Editor.CaretIndex = Editor.Text.Length;
        await Dispatcher.Yield(DispatcherPriority.Background);
        await Editor.RequestCompletionAsync();
        string ActualOptions = string.Join(", ", Editor.Suggestions.Select(Item => $"{Item.Label} ({Item.Detail})"));
        Program.Check(Editor.Suggestions.Any(Item => Item.Label == "example" && Item.Detail == "Table") &&
            Editor.Suggestions.Any(Item => Item.Label == "example_view" && Item.Detail == "View") &&
            Editor.AcceptCompletion() && Editor.Text.EndsWith("\u0060example\u0060"),
            $"FROM completion must read and insert tables and views from the active database. Suggestions were [{ActualOptions}].");

        Editor.Text = "SELECT * FROM example WHERE ";
        Editor.CaretIndex = Editor.Text.Length;
        await Dispatcher.Yield(DispatcherPriority.Background);
        await Editor.RequestCompletionAsync(ExplicitRequest: false);
        Program.Check(Editor.Suggestions.Any(Item => Item.Label == "label" && Item.Detail.StartsWith("varchar")),
            "Automatic WHERE completion must show the live column names and data types.");

        Editor.Text = "SELECT e.la FROM example AS e";
        Editor.CaretIndex = "SELECT e.la".Length;
        await Dispatcher.Yield(DispatcherPriority.Background);
        await Editor.RequestCompletionAsync();
        Program.Check(Editor.Suggestions.Single().Label == "label" && Editor.Suggestions.Single().Detail.StartsWith("varchar"),
            "Qualified completion must resolve aliases and display the column type.");
        var Durations = new double[20];
        for (int Index = 0; Index < Durations.Length; Index++)
        {
            Editor.Text = Index % 2 == 0 ? "SELECT e.l FROM example AS e" : "SELECT e.la FROM example AS e";
            Editor.CaretIndex = Index % 2 == 0 ? "SELECT e.l".Length : "SELECT e.la".Length;
            await Dispatcher.Yield(DispatcherPriority.Background);
            var Elapsed = Stopwatch.StartNew();
            await Editor.RequestCompletionAsync();
            Durations[Index] = Elapsed.Elapsed.TotalMilliseconds;
        }
        Array.Sort(Durations);
        Console.WriteLine($"PASS live table, view, alias, and column completion. Cached completion p95 {Durations[18]:F1} ms");
        Editor.ResetCompletion();
    }

    private static async Task CheckQuerySettingsAsync(MainWindow Window, QueryPane Query)
    {
        SetQuerySettings(Window, 5, SafeUpdates: true);
        await ExecuteAsync(Window, Query, Program.LargeSelect);
        Program.Check(GetResultTabs(Query).Length == 1 && Query.ResultsGrid.Items.Count == 5,
            "The Settings row limit must apply on the next query in an already-connected tab.");
        await ExecuteAsync(Window, Query, Program.LargeSelect + " LIMIT 5600;");
        var Result = (ResultView)GetResultTabs(Query).Single().Tag;
        Program.Check(Result.TotalRows == 5600 && Result.PageCount > 1 && Query.ResultsGrid.Items.Count == 500,
            "The grid must retain all explicitly requested rows and bound its visible page.");
        Click(Query.NextPageButton);
        await WaitUntilAsync(() => Result.SelectedPage == 1, "The second result page did not load.");
        Program.Check(((ResultGridRow)Query.ResultsGrid.Items[0])[0] == "500", "The next page must start at the expected row.");
        Query.PageNumberInput.Text = Result.PageCount.ToString(CultureInfo.InvariantCulture);
        var Source = PresentationSource.FromVisual(Query.PageNumberInput)!;
        Query.PageNumberInput.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, Source, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
        await WaitUntilAsync(() => Result.SelectedPage == Result.PageCount - 1, "Jumping to the last result page did not work.");
        Program.Check(((ResultGridRow)Query.ResultsGrid.Items[^1])[0] == "5599", "Rows past the former 5,000-row cap must remain accessible.");
    }

    private static void SetQuerySettings(MainWindow Window, int Limit, bool SafeUpdates)
    {
        var Tabs = Find<TabControl>(Window, "QueryTabs");
        var Selected = Tabs.SelectedItem;
        var Settings = OpenSettings(Window);
        Settings.RowLimitInput.Text = Limit.ToString(CultureInfo.InvariantCulture);
        Settings.SafeUpdatesInput.IsChecked = SafeUpdates;
        Tabs.SelectedItem = Selected;
    }

    private static SettingsPane OpenSettings(MainWindow Window)
    {
        Find<MenuItem>(Window, "SettingsMenuItem").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        return (SettingsPane)((TabItem)Find<TabControl>(Window, "QueryTabs").SelectedItem).Content;
    }

    private static async Task CheckExplorerAsync(MainWindow Window, QueryPane Query, string FixtureDatabase)
    {
        var Tree = Find<TreeView>(Window, "ObjectTree");
        var Databases = GetChildContainer(Window, GetChildContainer(Window, Tree, 0), 0);
        var Information = FindDatabase(Window, Databases, "information_schema");
        var Header = GetNodeHeader(Window, Information);
        Program.Check(!Header.Focusable && Information.Focusable, "Only the tree item should take keyboard focus.");
        Header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        await WaitUntilAsync(() => Query.Database == "information_schema" && Query.Operation is null, "Double-click did not change the active database.");
        Program.Check(((ExplorerNode)Information.DataContext).IsActive && !Information.IsExpanded,
            "The active database must be marked without expanding its tree node.");

        Header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        Program.Check(Information.IsExpanded, "Double-clicking the active database must expand it.");
        await WaitUntilAsync(() => !((ExplorerNode)Information.DataContext).NeedsLoad, "The database did not load tables and views.");
        Header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        Program.Check(!Information.IsExpanded && Query.Database == "information_schema",
            "Double-clicking the expanded database must collapse it and keep it active.");
        Header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        var Views = GetChildContainer(Window, Information, 1);
        Views.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        var Item = GetChildContainer(Window, Views, 0);
        Item.IsSelected = true;
        var Insert = Find<Button>(Window, "InsertSelectButton");
        Program.Check(Insert.IsEnabled, "Selecting a view should enable its preview query.");
        Click(Insert);
        Program.Check(Query.Editor.SelectedText.StartsWith("SELECT * FROM `information_schema`.", StringComparison.Ordinal) &&
            Query.Editor.Text.StartsWith("SELECT VERSION()", StringComparison.Ordinal), "Insert SELECT must preserve existing SQL and select the new query.");

        if (FixtureDatabase.Length != 0 && FixtureDatabase != "information_schema")
        {
            Information.SetCurrentValue(TreeViewItem.IsExpandedProperty, false);
            Information.IsSelected = true;
            var Fixture = FindDatabase(Window, Databases, FixtureDatabase);
            await ClickSetActiveDatabaseAsync(Window, Fixture);
            await WaitUntilAsync(() => Query.Database == FixtureDatabase && Query.Operation is null, "The context menu did not activate its own database.");
            Program.Check(!((ExplorerNode)Information.DataContext).IsActive && ((ExplorerNode)Fixture.DataContext).IsActive,
                "Only the selected tab’s active database should be marked.");
            await CheckTableActionsAsync(Window, Fixture);
            if (Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_DESIGN") == "1")
            {
                await CheckExplorerChangesAsync(Window, Query, FixtureDatabase);
                await CheckExplorerBranchRefreshAsync(Window, Query, FixtureDatabase);
            }
        }
    }

    private static async Task CheckTableActionsAsync(MainWindow Window, TreeViewItem Database)
    {
        Database.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        await WaitUntilAsync(() => !((ExplorerNode)Database.DataContext).NeedsLoad, "The fixture database did not expand.");
        var Tables = GetChildContainer(Window, Database, 0);
        var Workspace = Find<TabControl>(Window, "QueryTabs");
        var Original = Workspace.SelectedItem;
        await CheckCreateTableActionAsync(Window, Database, CheckPreview: false);
        await CheckCreateTableActionAsync(Window, Tables, CheckPreview: true);
        Tables.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        if (Tables.Items.OfType<ExplorerNode>().FirstOrDefault(Node => Node.Name == "example") is not { } Example)
        {
            return;
        }

        var Table = GetChildContainer(Window, Tables, Tables.Items.IndexOf(Example));
        Table.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        Program.Check(Example.Children.Select(Node => Node.Name).SequenceEqual(["Columns", "Keys", "Constraints", "Triggers", "Indexes"]),
            "Each table must expose all five metadata folders.");
        var Columns = GetChildContainer(Window, Table, 0);
        var DatabasePicker = Find<ComboBox>(Window, "ActiveDatabaseBox");
        int PickerChanges = 0;
        DependencyPropertyChangedEventHandler OnEnabledChanged = (_, _) => PickerChanges++;
        DatabasePicker.IsEnabledChanged += OnEnabledChanged;
        Columns.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        await WaitUntilAsync(() => !((ExplorerNode)Columns.DataContext).NeedsLoad, "The Columns folder did not load metadata.");
        DatabasePicker.IsEnabledChanged -= OnEnabledChanged;
        Program.Check(PickerChanges == 0 && DatabasePicker.IsEnabled, "Loading table columns must leave the database picker enabled.");
        Program.Check(Columns.Items.OfType<ExplorerNode>().Any(Node => Node.Name.StartsWith("id (", StringComparison.Ordinal)),
            "The Columns folder must show the fixture table's columns.");

        var Row = GetNodeRow(Window, Table);
        var Menu = Row.ContextMenu!;
        await ClickContextActionAsync(Window, Row, Menu, 1);
        await WaitUntilAsync(() => Workspace.SelectedItem is TabItem { Content: TableDesignerPane },
            "Design did not open a workspace tab.");
        var DesignTab = (TabItem)Workspace.SelectedItem;
        var Designer = (TableDesignerPane)DesignTab.Content;
        var Grid = Find<DataGrid>(Designer, "ColumnsGrid");
        Program.Check(Grid.Items.Count >= 2 && Find<TextBlock>(Designer, "PrimaryKeyText").Text.StartsWith("PRIMARY KEY"),
            "The designer must load live columns and the primary key.");
        Click(Designer.ReviewSqlButton);
        Program.Check(Designer.SqlPreview.Text.Length == 0 && Designer.ValidationText.Text == "There are no pending changes.",
            "Opening an existing table must keep its definitions intact.");
        int Count = Grid.Items.Count;
        Click(Find<Button>(Designer, "AddButton"));
        Program.Check(Grid.Items.Count == Count + 1, "The designer must add a draft column.");
        await ClickContextActionAsync(Window, Row, Menu, 1);
        Program.Check(ReferenceEquals(DesignTab, Workspace.SelectedItem), "The designer must reuse the tab for the same table.");
        MainWindow.CloseQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => Workspace.SelectedItem == Original, "Closing the designer must return to the original query.");

        await ClickContextActionAsync(Window, Row, Menu, 0);
        var Preview = GetActiveQuery(Window);
        await WaitUntilAsync(() => Preview.Operation is null && Preview.Activity == "Completed", "Select Top 100 did not finish.");
        Program.Check(Workspace.SelectedItem != Original && Preview.Editor.Text.EndsWith("LIMIT 100;") &&
            Preview.IsOutputVisible && Preview.ResultsGrid.Columns.Count >= 2,
            "Select Top 100 must open and execute a qualified query in its own tab.");
        MainWindow.CloseQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => Workspace.SelectedItem == Original, "Closing the row preview must return to the original query.");
    }

    private static async Task CheckCreateTableActionAsync(MainWindow Window, TreeViewItem Node, bool CheckPreview)
    {
        var Workspace = Find<TabControl>(Window, "QueryTabs");
        var Original = Workspace.SelectedItem;
        var Row = GetNodeRow(Window, Node);
        var Menu = Row.ContextMenu!;
        var Action = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "_Create Table…"));
        await ClickContextActionAsync(Window, Row, Menu, Menu.Items.IndexOf(Action));
        await WaitUntilAsync(() => Workspace.SelectedItem is TabItem { Content: TableDesignerPane { Table.Name.Length: 0 } },
            "Create Table must open a new-table designer.");
        var DesignTab = (TabItem)Workspace.SelectedItem;
        var Designer = (TableDesignerPane)DesignTab.Content;
        Program.Check(Designer.Table.Schema == ((ExplorerNode)Node.DataContext).Schema &&
            Designer.TableNameEntry.Visibility == Visibility.Visible && Designer.PrimaryKeyColumn.Visibility == Visibility.Visible,
            "Create Table must show name and primary-key controls for the selected database.");
        if (CheckPreview)
        {
            Designer.TableNameInput.Text = "ui new table";
            var Grid = Designer.ColumnsGrid;
            object Column = Grid.Items[0];
            var Draft = TypeDescriptor.GetProperties(Column);
            Draft["Name"]!.SetValue(Column, "id");
            Grid.SelectedItem = Column;
            Grid.ScrollIntoView(Column, Designer.ColumnTypeColumn);
            Window.UpdateLayout();
            Grid.CurrentCell = new DataGridCellInfo(Column, Designer.ColumnTypeColumn);
            Program.Check(Grid.BeginEdit(), "The MySQL type cell must open a dropdown editor.");
            var TypePicker = (ComboBox)Designer.ColumnTypeColumn.GetCellContent(Column);
            Program.Check(TypePicker.Items.Cast<string>().Contains("JSON") && TypePicker.Items.Cast<string>().Contains("MULTIPOLYGON"),
                "The type dropdown must include JSON and spatial options.");
            TypePicker.SelectedItem = "DECIMAL";
            Grid.CommitEdit();
            Draft["Size"]!.SetValue(Column, "14, 4");
            Draft["IsNotNull"]!.SetValue(Column, true);
            Draft["IsPrimaryKey"]!.SetValue(Column, true);
            Click(Designer.ReviewSqlButton);
            string Expected = $"CREATE TABLE {MySqlStatements.QualifiedName(Designer.Table.Schema, "ui new table")}";
            Program.Check(Designer.SqlPreview.Text.StartsWith(Expected) && Designer.SqlPreview.Text.Contains("`id` DECIMAL(14, 4) NOT NULL") &&
                Designer.SqlPreview.Text.Contains("PRIMARY KEY (`id`)"),
                "The new-table designer must preview qualified CREATE TABLE SQL.");
            Click(Designer.OpenInQueryButton);
            Program.Check(GetActiveQuery(Window).Editor.Text == Designer.SqlPreview.Text, "Open in Query must stage the reviewed CREATE TABLE.");
            MainWindow.CloseQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Workspace.SelectedItem == DesignTab, "Closing the SQL draft must restore the designer.");
        }
        MainWindow.CloseQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => Workspace.SelectedItem == Original, "Closing the create designer must restore the original query.");
    }

    private static async Task CheckResultEditAsync(MainWindow Window, QueryPane Query)
    {
        await ExecuteAsync(Window, Query, """
            CREATE TEMPORARY TABLE sqlworkbay_ui_edit (id INT PRIMARY KEY, label VARCHAR(44), score INT) CHARACTER SET utf8mb4;
            INSERT INTO sqlworkbay_ui_edit (id, label, score)
            WITH RECURSIVE ids AS (SELECT 1 AS id UNION ALL SELECT id + 1 FROM ids WHERE id < 501)
            SELECT id, CONCAT('row', id), 0 FROM ids LIMIT 501;
            """);
        const string Select = "SELECT id, label, score FROM sqlworkbay_ui_edit ORDER BY id LIMIT 501;";
        const string FirstLabel = "2אופה לחם";
        const string LastLabel = "3מכשירים";
        await ExecuteAsync(Window, Query, Select);
        var Grid = Query.ResultsGrid;
        var Result = (ResultView)GetResultTabs(Query).Single().Tag;
        await EditCellAsync(1, FirstLabel);
        await EditCellAsync(2, "0007");
        Click(Query.NextPageButton);
        await WaitUntilAsync(() => Result.SelectedPage == 1, "Editing must allow navigating to another result page.");
        await EditCellAsync(1, LastLabel);
        Click(Query.PreviousPageButton);
        await WaitUntilAsync(() => Result.SelectedPage == 0, "The original result page did not return.");
        Program.Check(((ResultGridRow)Grid.Items[0])[1] == FirstLabel && Result.PendingEdits.Count == 3 &&
            Query.EditTarget.Text == "2 edited rows", "Staged edits must survive paging and be counted by row.");
        await PreviewAsync(Approve: false);
        Program.Check(Result.PendingEdits.Count == 3 && Query.Operation is null,
            "Cancelling the preview must retain the edits without starting an update.");
        await PreviewAsync(Approve: true);
        await WaitUntilAsync(() => Query.Operation is null && Query.Activity == "2 rows updated" && Result.PendingEdits.Count == 0,
            "The confirmed row updates did not finish.");
        Program.Check(((ResultGridRow)Grid.Items[0])[1] == FirstLabel && ((ResultGridRow)Grid.Items[0])[2] == "7",
            "The grid must show what MySQL stored immediately after the update.");
        await EditCellAsync(2, "8");
        Program.Check(Result.PendingEdits[(0, 2)].Edit.OriginalValue == "7", "A later edit must use the updated original value.");
        Click(Query.DiscardEditsButton);
        Click(Query.NextPageButton);
        await WaitUntilAsync(() => Result.SelectedPage == 1, "The second page did not load again.");
        Program.Check(((ResultGridRow)Grid.Items[0])[1] == LastLabel, "Updates must stay visible when revisiting a result page.");

        string Csv = Path.GetTempFileName();
        try
        {
            await ResultCsv.ExportAsync(Csv, Result, Result.FirstPage.Select(Row => Row.Original).ToArray(), CancellationToken.None);
            string[] Lines = await File.ReadAllLinesAsync(Csv);
            Program.Check(Lines[1] == $"1,{FirstLabel},7" && Lines[^1] == $"501,{LastLabel},0",
                "Exported rows must include updates across pages.");
        }
        finally
        {
            File.Delete(Csv);
        }

        async Task EditCellAsync(int Column, string Value)
        {
            Grid.CurrentCell = new DataGridCellInfo(Grid.Items[0], Grid.Columns[Column]);
            await ClickContextActionAsync(Window, Grid, Grid.ContextMenu, 1);
            await WaitUntilAsync(() => Grid.Columns[Column].GetCellContent(Grid.Items[0]) is TextBox,
                "Edit Value did not start an in-grid edit.");
            var Editor = (TextBox)Grid.Columns[Column].GetCellContent(Grid.Items[0]);
            Editor.SelectAll();
            Editor.SelectedText = Value;
            Query.CommitActiveEdit();
        }

        async Task PreviewAsync(bool Approve)
        {
            var Interaction = Window.Dispatcher.InvokeAsync(() =>
            {
                var Dialog = Application.Current.Windows.OfType<ResultUpdatePreview>().Single(Item => Item.IsVisible);
                try
                {
                    string Sql = Dialog.ProposedSql.Text;
                    Program.Check(Sql.Contains($"SET `label` = '{FirstLabel}'") && Sql.Contains("`score` = 0007") &&
                        Sql.Contains($"SET `label` = '{LastLabel}'") && !Sql.Contains("_utf8mb4") &&
                        !Sql.Contains("CAST(") && !Sql.Contains("CONVERT(") &&
                        Sql.Contains("AND `label` <=> 'row1'\r\n") && Sql.Contains("AND `label` <=> 'row501'\r\n") &&
                        Sql.Contains("WHERE `id` = 1") && Sql.Contains("WHERE `id` = 501") &&
                        Dialog.UpdateSummary.Text == "2 rows to update",
                        "Preview must group changes to the same primary-key row and show all updated rows.");
                    if (Approve)
                    {
                        Click(Dialog.ExecuteUpdatesButton);
                    }
                }
                finally
                {
                    if (Dialog.IsVisible)
                    {
                        Dialog.Close();
                    }
                }
            }, DispatcherPriority.Background);
            Click(Query.PreviewEditsButton);
            await Interaction;
        }
    }

    private static async Task CheckHistoryAsync(MainWindow Window, QueryPane Query)
    {
        const string Sql = "SELECT 'sqlworkbay_history_check' AS example;";
        await ExecuteAsync(Window, Query, Sql);
        var Workspace = Find<TabControl>(Window, "QueryTabs");
        var Original = Workspace.SelectedItem;
        Click(Find<Button>(Window, "QueryHistoryButton"));
        var HistoryTab = (TabItem)Workspace.SelectedItem;
        var History = (QueryHistoryPane)HistoryTab.Content;
        History.SearchInput.Text = "sqlworkbay_history_check";
        Program.Check(History.HistoryGrid.Items.Count == 1 && History.SqlPreview.Text == Sql,
            "History must filter and preview SQL within its workspace tab.");
        Click(Find<Button>(Window, "QueryHistoryButton"));
        Program.Check(ReferenceEquals(Workspace.SelectedItem, HistoryTab), "History must reuse its existing tab.");
        History.HistoryGrid.ScrollIntoView(History.HistoryGrid.Items[0]);
        Window.UpdateLayout();
        var Row = (DataGridRow)History.HistoryGrid.ItemContainerGenerator.ContainerFromIndex(0);
        Row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        var Restored = GetActiveQuery(Window);
        Program.Check(Restored != Query && Restored.Editor.Text == Sql && !Restored.IsOutputVisible && Restored.Session is null,
            "Restoring history must open the SQL as a new draft.");
        MainWindow.CloseQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => !Workspace.Items.OfType<TabItem>().Any(Item => Item.Content == Restored),
            "The restored query did not close.");
        Workspace.SelectedItem = Original;
    }

    private static async Task CheckExecutionAsync(MainWindow Window, QueryPane Query)
    {
        const string Prefix = "SELECT nonexistent_column; ";
        const string Selected = "SET @sqlworkbay_tab = 42; SELECT 42 AS selected_value; SELECT NULL AS empty_value;";
        Query.Editor.Text = Prefix + Selected;
        Query.Editor.Select(Prefix.Length, Selected.Length);
        if (Query.IsOutputVisible)
        {
            Query.ToggleOutput();
        }
        MainWindow.ExecuteQueryCommand.Execute(null, Window);
        Program.Check(Query.IsOutputVisible, "Running SQL must reopen an explicitly hidden results pane.");
        await WaitUntilAsync(() => Query.Activity == "Completed" && Query.Operation is null, "The selected SQL did not finish.");

        var Grid = Query.ResultsGrid;
        Program.Check(Grid.Items.Count == 1 && (string)Grid.Columns[0].Header == "selected_value", "Only the selected SQL should run.");
        Grid.ScrollIntoView(Grid.Items[0]);
        Window.UpdateLayout();
        var Cell = Grid.Columns[0].GetCellContent(Grid.Items[0]) as TextBlock;
        Program.Check(Cell?.Text == "42", "The result value must be bound to the visible cell.");

        var ResultTabs = GetResultTabs(Query);
        Program.Check(ResultTabs.Length == 2 && Equals(ResultTabs[0].Header, "Result 1") && Equals(ResultTabs[1].Header, "Result 2"),
            "Each result set should have its own tab beside Messages.");
        Program.Check(ResultTabs.All(Tab => Tab.ContextMenu?.Items.OfType<MenuItem>().Select(Item => Item.Header).SequenceEqual(
            ["Export to _CSV…", "Export _Spreadsheet-Safe CSV…"]) == true) && Query.MessagesTab.ContextMenu is null,
            "Only result sets should offer CSV export, and Messages should have no tab menu.");
        CheckQueryMenuScope(Window, (TabItem)Find<TabControl>(Window, "QueryTabs").SelectedItem, Query);
        Query.OutputTabs.SelectedItem = ResultTabs[1];
        Grid.ScrollIntoView(Grid.Items[0]);
        Window.UpdateLayout();
        var NullCell = Grid.Columns[0].GetCellContent(Grid.Items[0]) as TextBlock;
        Program.Check(NullCell is { Text: "NULL" } && NullCell.FontStyle == FontStyles.Italic, "The SQL NULL cell must have distinct presentation.");
    }

    private static async Task CheckExplainAsync(MainWindow Window, QueryPane Query)
    {
        const string Prefix = "SELECT missing_column; ";
        const string Sql = "SELECT 'plan selection' AS result;";
        Query.Editor.Text = Prefix + Sql;
        Query.Editor.Select(Prefix.Length, Sql.Length);
        MainWindow.ExplainQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => Query.Activity == "Execution plan ready" && Query.Operation is null,
            "Explain did not return a plan for the selected SQL.");
        var Plan = Query.PlanHost.Content as ExecutionPlanPane;
        Program.Check(Query.OutputTabs.SelectedItem == Query.ExecutionPlanTab && Plan?.Graph.Children.Count > 0,
            "Explain must select a visual plan in the query output.");
        Plan!.PlanViews.SelectedItem = Plan.RawTab;
        Program.Check(Plan.RawPlanText.Text.Contains("query_block"), "The JSON view must contain the complete server output.");
    }

    private static async Task CheckTabSessionsAsync(MainWindow Window, QueryPane First, string FixtureDatabase)
    {
        var Tabs = Find<TabControl>(Window, "QueryTabs");
        var FirstItem = (TabItem)Tabs.SelectedItem;
        string? FirstDatabase = First.Database;
        string FirstDraft = First.Editor.Text;
        MainWindow.NewQueryCommand.Execute(null, Window);
        var SecondItem = (TabItem)Tabs.SelectedItem;
        var Second = GetActiveQuery(Window);
        Program.Check(Second != First && Second.Session is null && Second.Database == FirstDatabase,
            "New queries should inherit the visible database and open their own sessions on demand.");

        var Selector = Find<ComboBox>(Window, "ActiveDatabaseBox");
        if (FixtureDatabase.Length != 0 && FixtureDatabase != "information_schema")
        {
            Selector.SelectedItem = "information_schema";
            await WaitUntilAsync(() => Second.Database == "information_schema" && Second.Operation is null,
                "Selecting a toolbar database should change the active tab.");
        }

        await ExecuteAsync(Window, Second, "SELECT DATABASE() AS selected_database, @sqlworkbay_tab AS session_value;");
        var Row = (ResultGridRow)Second.ResultsGrid.Items[0];
        Program.Check(Row[0] == Second.Database && Row[1] is null && First.Database == FirstDatabase,
            "Database changes and session variables must stay in their own tabs.");

        Tabs.SelectedItem = FirstItem;
        Program.Check(First.Editor.Text == FirstDraft && ReferenceEquals(First.OutputTabs.SelectedItem, GetResultTabs(First)[1]) &&
            Equals(Selector.SelectedItem, FirstDatabase), "Switching tabs must restore the selected database, SQL and result view.");

        First.Editor.Text = "SELECT 11 AS first_result; SELECT n FROM (SELECT 1 AS n UNION ALL SELECT 2) AS numbers WHERE SLEEP(15) = 0;";
        First.Editor.Select(0, 0);
        MainWindow.ExecuteQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => First.ResultsGrid.Items.Count == 1 && MainWindow.CancelOperationCommand.CanExecute(null, Window),
            "The first result must remain available while the next statement is running.");
        var Elapsed = Find<TextBlock>(Window, "ExecutionElapsed");
        await WaitUntilAsync(() => Elapsed.Visibility == Visibility.Visible && Elapsed.Text != "00:00:00",
            "The execution timer must advance while MySQL is running.");
        var ProcessTab = await CheckProcessListAsync(Window);
        var Processes = (ProcessListPane)ProcessTab.Content;
        Tabs.SelectedItem = SecondItem;
        Program.Check(!MainWindow.CancelOperationCommand.CanExecute(null, Window) && Elapsed.Visibility == Visibility.Collapsed,
            "The timer and Cancel action must follow the selected query tab.");
        await ExecuteAsync(Window, Second, "SELECT 99 AS second_tab;");
        await WaitUntilAsync(() => !Processes.IsLoaded, "Switching tabs must take the process grid out of the active view.");
        string HiddenSnapshot = Processes.ProcessStatus.Text;
        await Task.Delay(TimeSpan.FromMilliseconds(1250));
        Program.Check(Processes.ProcessStatus.Text == HiddenSnapshot, "Auto-refresh must pause while the process tab is in the background.");
        Program.Check(First.Operation is not null && ((ResultGridRow)Second.ResultsGrid.Items[0])[0] == "99",
            "An independent query must finish while the first tab is still executing.");

        Tabs.SelectedItem = FirstItem;
        MainWindow.CancelOperationCommand.Execute(null, Window);
        await WaitUntilAsync(() => First.Activity == "Cancelled" && First.Operation is null, "Cancel did not finish in the selected tab.");
        Program.Check(Elapsed.Visibility == Visibility.Collapsed && First.Messages.Text.Contains("may be partial", StringComparison.Ordinal) &&
            ((ResultGridRow)Second.ResultsGrid.Items[0])[0] == "99", "Cancelling should preserve partial output and leave other tabs unchanged.");
        First.OutputTabs.SelectedItem = GetResultTabs(First)[0];
        Program.Check(First.ResultsGrid.Items.Count == 1, "The partial result tab must remain available after cancellation.");

        Tabs.SelectedItem = ProcessTab;
        await WaitUntilAsync(() => Processes.ProcessStatus.Text != HiddenSnapshot && Processes.RefreshProcessesButton.IsEnabled &&
            Processes.ProcessesGrid.Items.OfType<ServerProcess>().All(Process =>
                Process.Statement?.Contains("SLEEP(15)", StringComparison.Ordinal) != true),
            "Auto-refresh must resume on return to Process List and show that the cancelled query has ended.");
        Tabs.SelectedItem = FirstItem;
    }

    private static async Task<TabItem> CheckProcessListAsync(MainWindow Window)
    {
        var Tree = Find<TreeView>(Window, "ObjectTree");
        var Server = GetChildContainer(Window, Tree, 0);
        var Features = GetChildContainer(Window, Server, 1);
        Features.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        var ProcessNode = GetChildContainer(Window, Features, 0);
        var Header = GetNodeHeader(Window, ProcessNode);
        Program.Check(GetNodeRow(Window, ProcessNode).ContextMenu is null, "The Process List explorer item must have no right-click menu.");
        var Tabs = Find<TabControl>(Window, "QueryTabs");
        int PreviousTabCount = Tabs.Items.Count;
        Header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        var Tab = (TabItem)Tabs.SelectedItem;
        Program.Check(Tabs.Items.Count == PreviousTabCount + 1 && Equals(Tab.Header, "Process List") && Tab.Content is ProcessListPane,
            "Double-clicking Process List must open a table in its own workspace tab.");
        var Processes = (ProcessListPane)Tab.Content;
        var TabHeader = GetQueryTabHeader(Window, Tab);
        var TabMenu = TabHeader.ContextMenu!;
        TabMenu.PlacementTarget = TabHeader;
        TabMenu.IsOpen = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            Program.Check(TabMenu.Items.OfType<MenuItem>().Count(Item => Item.Visibility == Visibility.Visible) == 3,
                "The Process List tab must show the close actions.");
        }
        finally
        {
            TabMenu.IsOpen = false;
        }
        await WaitUntilAsync(() => Processes.ProcessesGrid.Items.OfType<ServerProcess>().Any(Process =>
            Process.Statement?.Contains("SLEEP(15)", StringComparison.Ordinal) == true), "The Process List did not show the running MySQL query.");
        var AutoRefresh = Processes.AutoRefresh;
        Program.Check(Processes.IncludeIdle.IsChecked == false && AutoRefresh.AutoRefreshInput.IsChecked == false &&
            Equals(AutoRefresh.RefreshIntervalInput.SelectedItem, 5), "Process List must hide idle connections and offer a five-second default interval.");
        Program.Check(Processes.ProcessesGrid.Items.OfType<ServerProcess>().All(Process => Process.Command != "Sleep"),
            "The default process filter must hide idle connections.");

        var ServerRow = GetNodeRow(Window, Server);
        await ClickContextActionAsync(Window, ServerRow, ServerRow.ContextMenu!, 0);
        Program.Check(ReferenceEquals(Tabs.SelectedItem, Tab) && Tabs.Items.Count == PreviousTabCount + 1,
            "The server's Open Process List action should reuse the existing workspace tab.");
        Processes.IncludeIdle.IsChecked = true;
        Processes.IncludeIdle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Program.Check(Processes.ProcessesGrid.Items.OfType<ServerProcess>().Any(Process => Process.Command == "Sleep"),
            "Enabling the idle option should show a sleeping query session.");
        Processes.IncludeIdle.IsChecked = false;
        Processes.IncludeIdle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));

        string PreviousSnapshot = Processes.ProcessStatus.Text;
        AutoRefresh.RefreshIntervalInput.SelectedItem = 1;
        AutoRefresh.AutoRefreshInput.IsChecked = true;
        await WaitUntilAsync(() => AutoRefresh.RefreshCountdown.Visibility == Visibility.Visible &&
            AutoRefresh.RefreshIndicator.Value is > 0 and < 1, "The progress bar must count toward the next refresh.");
        await WaitUntilAsync(() => Processes.RefreshProcessesButton.IsEnabled && Processes.ProcessStatus.Text != PreviousSnapshot &&
            Processes.ProcessStatus.Text.Contains("visible processes", StringComparison.Ordinal),
            "Enabling auto-refresh must take a fresh snapshot at the selected interval.");
        return Tab;
    }

    private static async Task<TabItem> CheckQueryProfilerAsync(MainWindow Window, QueryPane Query)
    {
        const string Probe = "sqlworkbay_profiler_probe";
        await ExecuteAsync(Window, Query, $"SELECT SLEEP(0.01) AS {Probe};");
        var Tree = Find<TreeView>(Window, "ObjectTree");
        var Features = GetChildContainer(Window, GetChildContainer(Window, Tree, 0), 1);
        Features.IsExpanded = true;
        var Node = GetChildContainer(Window, Features, 1);
        var Header = GetNodeHeader(Window, Node);
        var Tabs = Find<TabControl>(Window, "QueryTabs");
        var Original = Tabs.SelectedItem;
        Header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        var Tab = (TabItem)Tabs.SelectedItem;
        Program.Check(Tab.Content is QueryProfilerPane && Equals(Tab.Header, "Query Profiler"),
            "The Query Profiler explorer item must open a workspace tab.");
        var Pane = (QueryProfilerPane)Tab.Content;
        await WaitUntilAsync(() => Pane.RefreshButton.IsEnabled && Pane.ProfilerStatus.Text.Length > 0,
            "The profiler did not load recent statements.");
        var AutoRefresh = Pane.AutoRefresh;
        Program.Check(AutoRefresh.AutoRefreshInput.IsChecked == false && Equals(AutoRefresh.RefreshIntervalInput.SelectedItem, 5),
            "Profiler auto refresh must be opt-in with a five-second default interval.");
        string? ExpectedSource = Environment.GetEnvironmentVariable("SQLWORKBAY_TEST_PROFILER_SOURCE");
        if (ExpectedSource is not null)
        {
            var Recent = Pane.ProfileGrid.Items.OfType<ProfileRow>().FirstOrDefault(Row => Row.Statement.Contains(Probe));
            Program.Check(Recent is { TotalMilliseconds: > 0, ThreadId: > 0, RowsSent: 1 } &&
                Pane.ProfilerStatus.Text.Contains(ExpectedSource), $"The profiler must report the statement and server timing. {Pane.ProfilerStatus.Text}");
            Pane.ProfileGrid.SelectedItem = Recent;
            await WaitUntilAsync(() => Pane.StatementDetails.Text.Contains(Probe), "Selecting a profiler row must show the SQL.");
            Pane.ProfileGrid.ScrollIntoView(Recent);
            Window.UpdateLayout();
            var Row = (DataGridRow)Pane.ProfileGrid.ItemContainerGenerator.ContainerFromItem(Recent);
            Row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
            var Opened = GetActiveQuery(Window);
            Program.Check(!ReferenceEquals(Opened, Query) && Opened.Editor.Text == Recent!.Statement &&
                Opened.Operation is null && (string.IsNullOrEmpty(Recent.Database) || Opened.Database == Recent.Database),
                "Double-clicking a profiler row must open its exact SQL and database in a new draft without executing it.");
            MainWindow.CloseQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => !Tabs.Items.OfType<TabItem>().Any(Item => Item.Content == Opened), "The profiler query draft did not close.");
            Tabs.SelectedItem = Tab;
        }

        Pane.ModePicker.SelectedIndex = 1;
        await WaitUntilAsync(() => Pane.RefreshButton.IsEnabled, "The profiler did not finish loading the top statements.");
        if (ExpectedSource is not null)
        {
            var Top = Pane.ProfileGrid.Items.OfType<ProfileRow>().ToArray();
            Program.Check(Top.Any(Row => Row.Statement.Contains(Probe) && Row is
            { Executions: >= 1, AverageMilliseconds: > 0, TotalMilliseconds: > 0 }) &&
                Top.Select(Row => Row.TotalMilliseconds).SequenceEqual(Top.Select(Row => Row.TotalMilliseconds).OrderDescending()),
                $"The top-statement view must report counts and rank by total server time. {Pane.ProfilerStatus.Text}");
            string OriginalSnapshot = Pane.ProfilerStatus.Text;
            AutoRefresh.RefreshIntervalInput.SelectedItem = 1;
            AutoRefresh.AutoRefreshInput.IsChecked = true;
            await WaitUntilAsync(() => AutoRefresh.RefreshCountdown.IsVisible && AutoRefresh.RefreshIndicator.Value is > 0 and < 1,
                "The profiler must show progress toward the next automatic refresh.");
            await WaitUntilAsync(() => Pane.RefreshButton.IsEnabled && Pane.ProfilerStatus.Text != OriginalSnapshot,
                "The profiler did not fetch its next automatic snapshot.");
            Program.Check(AutoRefresh.AutoRefreshInput.IsChecked == true, "Profiler auto refresh must stay enabled after a successful sample.");
            AutoRefresh.AutoRefreshInput.IsChecked = false;
            Console.WriteLine($"PASS live Query Profiler through {ExpectedSource}, SQL details, top statements, and auto refresh");
        }

        Find<MenuItem>(Window, "QueryProfilerMenuItem").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Program.Check(ReferenceEquals(Tabs.SelectedItem, Tab), "The profiler menu must reuse the existing workspace tab.");
        Tabs.SelectedItem = Original;
        return Tab;
    }

    private static async Task ExecuteAsync(MainWindow Window, QueryPane Query, string Sql)
    {
        Query.Editor.Text = Sql;
        Query.Editor.Select(0, 0);
        Query.Activity = "Waiting to submit query";
        MainWindow.ExecuteQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => Query.Activity == "Completed" && Query.Operation is null,
            $"The query did not finish successfully. {Query.Messages.Text}");
    }

    private static async Task ClickSetActiveDatabaseAsync(MainWindow Window, TreeViewItem Item)
    {
        var Row = GetNodeRow(Window, Item);
        var Menu = Row.ContextMenu ?? throw new InvalidOperationException("The database node is missing its context menu.");
        await ClickContextActionAsync(Window, Row, Menu, 0);
    }

    private static async Task ClickQueryTabActionAsync(MainWindow Window, TabItem Tab, int Index)
    {
        var Header = GetQueryTabHeader(Window, Tab);
        await ClickContextActionAsync(Window, Header, Header.ContextMenu!, Index);
    }

    private static Border GetQueryTabHeader(MainWindow Window, TabItem Tab)
    {
        Window.UpdateLayout();
        return FindChild<Border>(Tab, BorderArgument => ReferenceEquals(BorderArgument.Tag, Tab) && BorderArgument.ContextMenu is not null)
            ?? throw new InvalidOperationException("The query tab header did not expose its context menu.");
    }

    private static void CheckQueryMenuScope(MainWindow Window, TabItem QueryTab, QueryPane Query)
    {
        var Menu = GetQueryTabHeader(Window, QueryTab).ContextMenu;
        Program.Check(QueryTab.ContextMenu is null, "The query tab must attach its menu to the header rather than the tab item.");
        foreach (var OutputHeader in Query.OutputTabs.Items.OfType<TabItem>())
        {
            for (DependencyObject? Element = OutputHeader; Element is not null; Element = LogicalTreeHelper.GetParent(Element))
            {
                Program.Check(Element is not FrameworkElement Control || !ReferenceEquals(Control.ContextMenu, Menu),
                    "Results and Messages must not inherit the query tab's close menu.");
            }
        }
    }

    private static async Task ClickContextActionAsync(MainWindow Window, FrameworkElement Target, ContextMenu Menu, int Index)
    {
        Menu.PlacementTarget = Target;
        Menu.IsOpen = true;
        try
        {
            await Window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            var Action = (MenuItem)Menu.Items[Index];
            Program.Check(Action.IsEnabled, "The requested context menu action should be available.");
            Action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        finally
        {
            Menu.IsOpen = false;
        }
    }

    private static async Task CheckSavedDialogAsync(string SettingsPath, ConnectionPreferences Options)
    {
        var Window = CreateWindow(SettingsPath, OpenConnectionOnLoad: true);
        try
        {
            Window.Show();
            ConnectionDialog? Dialog = null;
            await WaitUntilAsync(() => (Dialog = Application.Current.Windows.OfType<ConnectionDialog>()
                .SingleOrDefault(Candidate => Candidate.IsVisible)) is not null,
                "The Connect dialog should open on startup.");
            try
            {
                Program.Check(Find<TextBox>(Dialog!, "HostInput").Text == Options.Host &&
                    Find<TextBox>(Dialog!, "PortInput").Text == Options.Port.ToString(CultureInfo.InvariantCulture) &&
                    Find<TextBox>(Dialog!, "UserInput").Text == Options.User &&
                    Find<TextBox>(Dialog!, "DatabaseInput").Text == Options.Database &&
                    Find<TextBox>(Dialog!, "CaInput").Text == Options.CaCertificateFile &&
                    Find<ComboBox>(Dialog!, "TlsInput").SelectedIndex == (Options.TlsMode == ConnectionTlsMode.VerifyIdentity ? 0 : 1),
                    "The connection dialog must restore all saved non-password fields.");
                var Password = Find<PasswordBox>(Dialog!, "PasswordInput");
                Program.Check(Password.Password.Length == 0 && ReferenceEquals(FocusManager.GetFocusedElement(Dialog!), Password),
                    "A saved connection must start with the blank password field focused.");
            }
            finally
            {
                Dialog!.Close();
            }
        }
        finally
        {
            await CloseAsync(Window);
        }
    }

    private static Task OpenConnectDialogAsync(MainWindow Window, Action<ConnectionDialog> Interact, Action? Open = null) =>
        OpenConnectDialogAsync(Window, Dialog =>
        {
            Interact(Dialog);
            return Task.CompletedTask;
        }, Open);

    private static async Task OpenConnectDialogAsync(MainWindow Window, Func<ConnectionDialog, Task> Interact, Action? Open = null)
    {
        var Interaction = Window.Dispatcher.InvokeAsync(async () =>
        {
            var Dialog = Application.Current.Windows.OfType<ConnectionDialog>().Single();
            try
            {
                await Interact(Dialog);
                await WaitUntilAsync(() => !Dialog.IsVisible || Dialog.SubmitButton.IsEnabled,
                    "The connection attempt did not finish.");
                Program.Check(!Dialog.IsVisible && Dialog.Connection is not null, "The connection dialog did not close after a successful connection.");
            }
            finally
            {
                if (Dialog.IsVisible)
                {
                    Dialog.Close();
                }
            }
        }, DispatcherPriority.Background);

        if (Open is null)
        {
            MainWindow.ConnectCommand.Execute(null, Window);
        }
        else
        {
            Open();
        }
        await Interaction.Task.Unwrap();
    }

    private static void CheckSavedFile(string SettingsPath, MySqlConnectionOptions Options)
    {
        using var Settings = JsonDocument.Parse(File.ReadAllText(SettingsPath));
        var Values = Settings.RootElement;
        Program.Check(Values.GetProperty("host").GetString() == Options.Host &&
            Values.GetProperty("user").GetString() == Options.User &&
            Values.GetProperty("port").GetInt32() == Options.Port &&
            Values.GetProperty("database").GetString() == Options.Database &&
            Values.GetProperty("caCertificateFile").GetString() == Options.CaCertificateFile &&
            Values.GetProperty("tlsMode").GetString() == Options.TlsMode.ToString() &&
            Values.EnumerateObject().Count() == 6 &&
            !Values.TryGetProperty("password", out _), "The saved JSON must contain only the six non-password connection fields.");
    }

    private static MainWindow CreateWindow(string SettingsPath, Func<bool>? Confirm = null, bool OpenConnectionOnLoad = false,
        Func<string, MessageBoxResult>? ConfirmCloseQuery = null, Func<bool, bool>? ConfirmEndTransaction = null,
        Func<int, bool>? ConfirmReleaseTransactions = null) =>
        new(SettingsPath, Confirm, OpenConnectionOnLoad, ConfirmDiscardResultEditsArgument: () => true,
            ConfirmCloseQueryDocumentArgument: ConfirmCloseQuery ?? (_ => MessageBoxResult.No),
            ConfirmEndTransactionArgument: ConfirmEndTransaction, ConfirmReleaseTransactionsArgument: ConfirmReleaseTransactions ?? (_ => true))
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10_000,
            Top = -10_000,
            ShowInTaskbar = false,
            ShowActivated = false
        };

    private static async Task CloseAsync(MainWindow Window)
    {
        var Closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Window.Closed += (_, _) => Closed.TrySetResult();
        Window.Close();
        await Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static QueryPane GetActiveQuery(MainWindow Window) =>
        (QueryPane)((TabItem)Find<TabControl>(Window, "QueryTabs").SelectedItem).Content;

    private static TabItem[] GetResultTabs(QueryPane Query) =>
        Query.OutputTabs.Items.OfType<TabItem>().Where(Tab => Tab.Tag is ResultView).ToArray();

    private static TreeViewItem FindDatabase(MainWindow Window, TreeViewItem Databases, string Name)
    {
        var Node = Databases.Items.OfType<ExplorerNode>().Single(Item => Item.Name == Name);
        return GetChildContainer(Window, Databases, Databases.Items.IndexOf(Node));
    }

    private static TreeViewItem GetChildContainer(MainWindow Window, ItemsControl Container, int Index)
    {
        Window.UpdateLayout();
        return (TreeViewItem?)Container.ItemContainerGenerator.ContainerFromIndex(Index)
            ?? throw new InvalidOperationException("Object Explorer did not render the requested item.");
    }

    private static ContentControl GetNodeHeader(MainWindow Window, TreeViewItem Item)
    {
        Window.UpdateLayout();
        return FindChild<ContentControl>(Item, Control => Control.GetType() == typeof(ContentControl) && ReferenceEquals(Control.DataContext, Item.DataContext))
            ?? throw new InvalidOperationException("Object Explorer did not render the requested header.");
    }

    private static Grid GetNodeRow(MainWindow Window, TreeViewItem Item)
    {
        Window.UpdateLayout();
        return (Grid)Item.Template.FindName("ExplorerRow", Item);
    }

    private static T? FindChild<T>(DependencyObject Parent, Predicate<T> Match) where T : DependencyObject
    {
        for (int Index = 0; Index < VisualTreeHelper.GetChildrenCount(Parent); Index++)
        {
            var Child = VisualTreeHelper.GetChild(Parent, Index);
            if (Child is T Candidate && Match(Candidate))
            {
                return Candidate;
            }

            if (FindChild(Child, Match) is { } Nested)
            {
                return Nested;
            }
        }

        return null;
    }

    private static T Find<T>(FrameworkElement Window, string Name) where T : FrameworkElement =>
        (T)(Window.FindName(Name) ?? throw new InvalidOperationException($"Missing control {Name}."));

    private static void Click(Button ButtonArgument) => ButtonArgument.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));


    private static async Task WaitUntilAsync(Func<bool> Ready, string Message)
    {
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            while (!Ready())
            {
                await Task.Delay(20, Timeout.Token);
            }
        }
        catch (OperationCanceledException) when (Timeout.IsCancellationRequested)
        {
            throw new InvalidOperationException(Message);
        }
    }
}
