using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckWorkspaceCustomizationAsync(string TemporaryDirectory)
    {
        string DirectoryPath = Directory.CreateDirectory(Path.Combine(TemporaryDirectory, "workspace")).FullName;
        string ConnectionPath = Path.Combine(DirectoryPath, "connection.json");
        string QueryPath = Path.Combine(DirectoryPath, "sales.sql");
        const string QuerySql = "SELECT 'Sales';";
        const string Renamed = "Monthly sales";
        await File.WriteAllTextAsync(QueryPath, QuerySql);

        var Window = CreateWindow(ConnectionPath);
        try
        {
            Window.Show();
            var Tabs = Find<TabControl>(Window, "QueryTabs");
            var StarterQuery = GetActiveQuery(Window);
            var Editor = StarterQuery.Editor;
            const string InvalidSql = "dete from `schedule`";
            Editor.Text = InvalidSql;
            Editor.Select(10, 3);
            await WaitUntilAsync(() => Editor.SyntaxErrorRange == new SqlTextSpan(0, 4),
                "The misspelled MySQL command should receive an underline before execution.");
            await CheckSyntaxHoverAsync(Editor, "Expected a SQL command before FROM.");
            Program.Check(Editor.SelectionStart == 10 && Editor.SelectionLength == 3 && StarterQuery.Operation is null && !StarterQuery.IsOutputVisible,
                "Live syntax checking must preserve the selection and leave the query and output idle.");
            Editor.Text = "DELETE FROM `schedule` WHERE id = 1;";
            Program.Check(Editor.SyntaxErrorRange is null, "Correcting text should clear the live underline immediately.");
            Editor.Text = "SELECT 1 FROM missing_table WHERE";
            await WaitUntilAsync(() => Editor.SyntaxErrorRange is { } Range && Editor.Text[Range.Start..Range.End] == "WHERE",
                "A new syntax error should replace the previous diagnostic while editing.");

            int Lookups = 0;
            Editor.FindMissingTableAsync = (Table, _) =>
            {
                Lookups++;
                return Task.FromResult(Table.Name == "scheduleddd" ? "Table scheduleddd is missing from the catalog." : null);
            };
            const string Missing = "delete from `scheduleddd`";
            Editor.Text = Missing;
            await WaitUntilAsync(() => Editor.SyntaxErrorRange == new SqlTextSpan(12, "`scheduleddd`".Length) &&
                Editor.SyntaxDiagnostic?.Message.Contains("scheduleddd", StringComparison.Ordinal) == true,
                "A missing MySQL DELETE target should underline the table and explain the catalog error before execution.");
            await CheckSyntaxHoverAsync(Editor, "Table scheduleddd is missing from the catalog.");
            Editor.Text = Missing + "sss\r\nddd;";
            await WaitUntilAsync(() => Editor.SyntaxErrorRange == new SqlTextSpan(Editor.Text.LastIndexOf("ddd", StringComparison.Ordinal), 3),
                "Unexpected text after the DELETE alias should be highlighted locally.");
            await CheckSyntaxHoverAsync(Editor,
                "Unexpected text after the DELETE target. Expected a clause such as WHERE, ORDER BY, or LIMIT, or the end of the statement.");
            Program.Check(Lookups == 1 && StarterQuery.Operation is null && !StarterQuery.IsOutputVisible,
                "A local syntax error should take precedence over a table lookup, and neither check should execute the editor command.");
            Editor.Text = "delete from `schedule`";
            await WaitUntilAsync(() => Lookups == 2, "Correcting the target should check the new table name.");
            Program.Check(Editor.SyntaxDiagnostic is null, "A known table should clear the live error.");

            string LongSql = string.Concat(Enumerable.Repeat("SELECT 'query text that wraps' AS label ", 90));
            Editor.Text = LongSql;
            Editor.Select(0, 6);
            Window.UpdateLayout();
            Program.Check(Editor.TextWrapping == TextWrapping.NoWrap && Editor.LineCount == 1, "The editor should start with wrap off.");

            var Wrap = Find<ToggleButton>(Window, "WordWrapButton");
            var Toggle = (IToggleProvider)new ToggleButtonAutomationPeer(Wrap).GetPattern(PatternInterface.Toggle);
            Toggle.Toggle();
            await WaitUntilAsync(() => Editor.TextWrapping == TextWrapping.Wrap, "The toolbar did not turn on word wrap.");
            Window.UpdateLayout();
            Program.Check(Editor.LineCount > 2 && Editor.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled &&
                Editor.Text == LongSql && Editor.SelectedText == "SELECT", "Wrapping must reflow long lines and preserve the SQL and selection.");
            await CheckWrappedHighlightAsync(Window, Editor);

            await Window.OpenQueryFilesAsync([QueryPath]);
            var FileTab = (WorkspaceTabItem)Tabs.SelectedItem;
            var Query = GetActiveQuery(Window);
            Program.Check(Query.Editor.TextWrapping == TextWrapping.Wrap, "Newly opened queries must inherit word wrap.");
            await RenameWorkspaceTabAsync(Window, FileTab, Renamed);
            Program.Check(Equals(FileTab.Header, Renamed) && Query.DocumentFile?.Path == QueryPath &&
                !Query.HasUnsavedSql && await File.ReadAllTextAsync(QueryPath) == QuerySql,
                "Renaming a file tab must keep its file and SQL intact.");

            MainWindow.NewQueryCommand.Execute(null, Window);
            var Unpinned = (TabItem)Tabs.SelectedItem;
            await ClickQueryTabActionAsync(Window, FileTab, 5);
            Program.Check(FileTab.IsPinned && Query.IsPinned && ReferenceEquals(Tabs.Items[0], FileTab) &&
                ReferenceEquals(Tabs.SelectedItem, Unpinned), "Pinning must move the tab to the front and preserve the selected editor.");
            Window.MoveWorkspaceTab(Unpinned, FileTab, InsertAfter: false);
            Program.Check(ReferenceEquals(Tabs.Items[0], FileTab), "An unpinned tab must stay outside the pinned group when dragged.");

            var Settings = await CustomizeToolbarAsync(Window);
            Settings.Categories.SelectedItem = Settings.EditorCategory;
            Settings.WordWrapInput.IsChecked = false;
            Program.Check(Wrap.IsChecked == false && Editor.TextWrapping == TextWrapping.NoWrap &&
                Query.Editor.TextWrapping == TextWrapping.NoWrap, "Settings must synchronize the toolbar and existing editors.");
            Toggle.Toggle();
            Program.Check(Settings.WordWrapInput.IsChecked == true && Query.Editor.TextWrapping == TextWrapping.Wrap,
                "The toolbar must update the currently open Settings page.");

            await ClickQueryTabActionAsync(Window, Unpinned, 2);
            await WaitUntilAsync(() => Tabs.Items.Count == 1 && ReferenceEquals(Tabs.SelectedItem, FileTab),
                "Closing all unpinned tabs must keep the pinned file open.");
        }
        finally
        {
            await CloseAsync(Window);
        }

        var Reopened = CreateWindow(ConnectionPath);
        try
        {
            Reopened.Show();
            var Tabs = Find<TabControl>(Reopened, "QueryTabs");
            var FileTab = (WorkspaceTabItem)Tabs.SelectedItem;
            var Query = GetActiveQuery(Reopened);
            Program.Check(Tabs.Items.Count == 1 && FileTab.IsPinned && Equals(FileTab.Header, Renamed) &&
                Query.DocumentFile?.Path == QueryPath && Query.Editor.Text == QuerySql && Query.Editor.TextWrapping == TextWrapping.Wrap,
                "Restart must restore the tab name, pin, SQL file, and word wrap.");
            Reopened.UpdateLayout();
            var TabSurface = (Border)FileTab.Template.FindName("TabSurface", FileTab);
            var ActiveIndicator = (Border)FileTab.Template.FindName("ActiveIndicator", FileTab);
            Program.Check(TabSurface.BorderThickness == new Thickness(0) && ActiveIndicator.IsVisible,
                "The active tab must use the underline without a focus border around the header.");

            var Toolbar = Find<ToolBar>(Reopened, "CommandToolbar");
            Program.Check(Find<Button>(Reopened, "NewQueryButton").Visibility == Visibility.Collapsed &&
                Find<Button>(Reopened, "OpenSqlButton").Visibility == Visibility.Visible &&
                Toolbar.Items.IndexOf(Find<Button>(Reopened, "OpenSqlButton")) == 0 &&
                Find<TextBlock>(Reopened, "ExecuteToolbarLabel").Visibility == Visibility.Collapsed,
                "The toolbar must restore visible commands, order, and icon-only display.");

            var Settings = OpenSettings(Reopened);
            Settings.Categories.SelectedItem = Settings.ToolbarCategory;
            Click(Settings.RestoreToolbarButton);
            Program.Check(Find<Button>(Reopened, "NewQueryButton").Visibility == Visibility.Visible &&
                Find<Button>(Reopened, "OpenSqlButton").Visibility == Visibility.Collapsed &&
                Toolbar.Items.IndexOf(Find<Button>(Reopened, "ConnectButton")) == 0 &&
                Find<TextBlock>(Reopened, "ExecuteToolbarLabel").Visibility == Visibility.Visible,
                "Restore Defaults must reset command visibility, ordering, and labels.");

            MainWindow.NewQueryCommand.Execute(null, Reopened);
            var OtherPin = (WorkspaceTabItem)Tabs.SelectedItem;
            await ClickQueryTabActionAsync(Reopened, OtherPin, 5);
            Reopened.UpdateLayout();
            var Unpin = FindChild<Button>(FileTab, Item => Item.Name == "UnpinTabButton");
            Program.Check(Unpin is { IsVisible: true, IsEnabled: true }, "The pin icon must be an enabled unpin button.");
            InvokeButton(Unpin!);
            await WaitUntilAsync(() => !FileTab.IsPinned, "Clicking the pin icon did not unpin the tab.");
            Program.Check(OtherPin.IsPinned && ReferenceEquals(Tabs.Items[0], OtherPin) &&
                ReferenceEquals(Tabs.Items[1], FileTab) && ReferenceEquals(Tabs.SelectedItem, OtherPin) &&
                !Unpin!.IsVisible && Equals(FileTab.Header, Renamed), "Unpinning must keep the tab open and preserve the active editor.");
            await RenameWorkspaceTabAsync(Reopened, FileTab, "");
            Program.Check(Equals(FileTab.Header, "sales.sql"), "Clearing a custom name should restore the file title.");
        }
        finally
        {
            await CloseAsync(Reopened);
        }

        Console.WriteLine("PASS query tab names and pins, customizable toolbar, and word wrap across restarts");
    }

    private static async Task CheckWrappedHighlightAsync(MainWindow Window, SqlQueryEditor Editor)
    {
        await WaitUntilAsync(() => Editor.HighlightTokens.Count > 10, "Wrapped query text did not receive syntax highlighting.");
        await Dispatcher.Yield(DispatcherPriority.Input);
        Window.UpdateLayout();
        int Index = Editor.GetCharacterIndexFromLineIndex(2);
        var Line = Editor.GetRectFromCharacterIndex(Index);
        var Origin = Editor.TranslatePoint(new Point(0, Line.Y), Window);
        var Bitmap = new RenderTargetBitmap((int)Window.ActualWidth, (int)Window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        Bitmap.Render(Window);
        int Stride = Bitmap.PixelWidth * 4;
        var Pixels = new byte[Stride * Bitmap.PixelHeight];
        Bitmap.CopyPixels(Pixels, Stride, 0);
        var Color = ((SolidColorBrush)Editor.FindResource("SqlKeyword")).Color;
        for (int Y = (int)Origin.Y; Y < (int)(Origin.Y + Line.Height); Y++)
        {
            for (int X = (int)Origin.X; X < (int)(Origin.X + Editor.ActualWidth); X++)
            {
                int Offset = (Y * Stride) + (X * 4);
                if (Pixels[Offset] == Color.B && Pixels[Offset + 1] == Color.G && Pixels[Offset + 2] == Color.R)
                {
                    return;
                }
            }
        }

        throw new InvalidOperationException("Syntax colors must render on soft-wrapped lines.");
    }

    private static async Task CheckSyntaxHoverAsync(SqlQueryEditor Editor, string Expected)
    {
        Point Marker = default;
        await WaitUntilAsync(() =>
        {
            if (Editor.SyntaxErrorRange is not { } Range || Editor.GetRectFromCharacterIndex(Range.Start) is not { IsEmpty: false } Character)
            {
                return false;
            }
            Marker = new Point(Character.X + 2, Character.Bottom - 2);
            return Editor.SyntaxMessageAt(Marker) == Expected;
        }, "Hovering over the underline should show the specific SQL diagnostic.");
        Program.Check(Editor.SyntaxMessageAt(new Point(0, Marker.Y)) is null,
            "The SQL diagnostic should only be available over the marked text.");
    }

    private static async Task RenameWorkspaceTabAsync(MainWindow Window, TabItem Tab, string Title)
    {
        var Header = GetQueryTabHeader(Window, Tab);
        var Menu = Header.ContextMenu!;
        Menu.PlacementTarget = Header;
        Menu.IsOpen = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            var Action = (MenuItem)Menu.Items[4];
            Program.Check(Action.IsEnabled, "Query tabs must expose Rename Tab in the context menu.");
            var Interaction = Window.Dispatcher.InvokeAsync(() =>
            {
                var Dialog = Application.Current.Windows.OfType<QueryTabRenameDialog>().Single(Item => Item.IsVisible);
                Dialog.NameInput.Text = Title;
                Click(Dialog.ApplyButton);
            }, DispatcherPriority.Background);
            Action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Interaction;
        }
        finally
        {
            Menu.IsOpen = false;
        }
    }

    private static async Task<SettingsPane> CustomizeToolbarAsync(MainWindow Window)
    {
        Window.UpdateLayout();
        var Toolbar = Find<ToolBar>(Window, "CommandToolbar");
        var Overflow = (ToggleButton)Toolbar.Template.FindName("ToolbarOverflowButton", Toolbar);
        var Options = (Button)Toolbar.Template.FindName("ToolbarOptionsButton", Toolbar);
        Program.Check(!Overflow.IsVisible && Options.IsVisible && Options.IsEnabled,
            "The main toolbar must show its options button and hide the empty overflow control.");
        var Glyph = Options.Content as Grid;
        var Marks = Glyph?.Children.OfType<System.Windows.Shapes.Path>().ToArray();
        Program.Check(Marks is [var Line, var Arrow] && Line.Stroke is not null && Arrow.Fill is not null,
            "The toolbar options button must use the standard bar and filled drop-down arrow.");

        var Results = Find<ToggleButton>(Window, "ToggleResultsButton");
        var Query = GetActiveQuery(Window);
        bool OutputWasVisible = Query.IsOutputVisible;
        ToolBar.SetOverflowMode(Results, OverflowMode.Always);
        try
        {
            Window.UpdateLayout();
            Program.Check(Toolbar.HasOverflowItems && Overflow.IsVisible && Options.IsVisible,
                "Commands that overflow must have a separate, working control.");
            ((IToggleProvider)new ToggleButtonAutomationPeer(Overflow).GetPattern(PatternInterface.Toggle)).Toggle();
            await WaitUntilAsync(() => Toolbar.IsOverflowOpen && Results.IsVisible, "The toolbar overflow did not open.");
            ((IToggleProvider)new ToggleButtonAutomationPeer(Results).GetPattern(PatternInterface.Toggle)).Toggle();
            await WaitUntilAsync(() => Query.IsOutputVisible != OutputWasVisible, "The overflow command did not run.");
            Program.Check(Results.IsChecked == Query.IsOutputVisible, "The overflow button must reflect the results pane’s visibility.");
        }
        finally
        {
            Toolbar.IsOverflowOpen = false;
            ToolBar.SetOverflowMode(Results, OverflowMode.AsNeeded);
            Window.UpdateLayout();
        }

        var Menu = Options.ContextMenu!;
        InvokeButton(Options);
        try
        {
            await WaitUntilAsync(() => Menu.IsOpen && ((MenuItem)Menu.Items[0]).Items.Count > 0,
                "The toolbar end button did not open its customization menu.");
            var Choices = ((MenuItem)Menu.Items[0]).Items.OfType<MenuItem>().ToArray();
            Choices.Single(Item => Equals(Item.Tag, "NewQueryButton")).IsChecked = false;
            Choices.Single(Item => Equals(Item.Tag, "OpenSqlButton")).IsChecked = true;
            Program.Check(Find<Button>(Window, "NewQueryButton").Visibility == Visibility.Collapsed &&
                Find<Button>(Window, "OpenSqlButton").Visibility == Visibility.Visible, "Toolbar options must add and remove buttons immediately.");
            ((MenuItem)Menu.Items[2]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        finally
        {
            Menu.IsOpen = false;
        }

        var Tabs = Find<TabControl>(Window, "QueryTabs");
        var Settings = (SettingsPane)((TabItem)Tabs.SelectedItem).Content;
        Program.Check(Settings.Categories.SelectedItem == Settings.ToolbarCategory, "Customize Toolbar must open the Toolbar settings.");
        var ChoicesList = Settings.ToolbarCommandsList;
        object OpenSql = ChoicesList.Items.Cast<object>().Single(Option =>
            Equals(TypeDescriptor.GetProperties(Option)["Id"]?.GetValue(Option), "OpenSqlButton"));
        ChoicesList.SelectedItem = OpenSql;
        while (ChoicesList.SelectedIndex > 0)
        {
            int PreviousIndex = ChoicesList.SelectedIndex;
            Click(Settings.MoveToolbarUpButton);
            Program.Check(ChoicesList.SelectedIndex == PreviousIndex - 1, "Move Up must reorder the selected control.");
        }
        Program.Check(Find<ToolBar>(Window, "CommandToolbar").Items.IndexOf(Find<Button>(Window, "OpenSqlButton")) == 0,
            "The customized order must be applied to the toolbar.");
        Settings.ToolbarIconsOnlyInput.IsChecked = true;
        Program.Check(Find<TextBlock>(Window, "ExecuteToolbarLabel").Visibility == Visibility.Collapsed,
            "Icons only must hide command captions.");
        return Settings;
    }

    private static void InvokeButton(Button ButtonArgument) =>
        ((IInvokeProvider)new ButtonAutomationPeer(ButtonArgument).GetPattern(PatternInterface.Invoke)).Invoke();
}
