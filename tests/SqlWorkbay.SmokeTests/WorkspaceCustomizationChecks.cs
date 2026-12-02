using System.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SqlWorkbay.App;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckWorkspaceCustomizationAsync(string temporaryDirectory)
    {
        string directory = Directory.CreateDirectory(Path.Combine(temporaryDirectory, "workspace")).FullName;
        string connectionPath = Path.Combine(directory, "connection.json");
        string queryPath = Path.Combine(directory, "sales.sql");
        const string querySql = "SELECT 'Sales';";
        const string renamed = "Monthly sales";
        await File.WriteAllTextAsync(queryPath, querySql);

        var window = CreateWindow(connectionPath);
        try
        {
            window.Show();
            var tabs = Find<TabControl>(window, "QueryTabs");
            var editor = GetActiveQuery(window).Editor;
            string longSql = string.Concat(Enumerable.Repeat("SELECT 'query text that wraps' AS label ", 90));
            editor.Text = longSql;
            editor.Select(0, 6);
            window.UpdateLayout();
            Program.Check(editor.TextWrapping == TextWrapping.NoWrap && editor.LineCount == 1, "The editor should start with wrap off.");

            var wrap = Find<ToggleButton>(window, "WordWrapButton");
            var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(wrap).GetPattern(PatternInterface.Toggle);
            toggle.Toggle();
            await WaitUntilAsync(() => editor.TextWrapping == TextWrapping.Wrap, "The toolbar did not turn on word wrap.");
            window.UpdateLayout();
            Program.Check(editor.LineCount > 2 && editor.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled &&
                editor.Text == longSql && editor.SelectedText == "SELECT", "Wrapping must reflow long lines and preserve the SQL and selection.");
            await CheckWrappedHighlightAsync(window, editor);

            await window.OpenQueryFilesAsync([queryPath]);
            var fileTab = (WorkspaceTabItem)tabs.SelectedItem;
            var query = GetActiveQuery(window);
            Program.Check(query.Editor.TextWrapping == TextWrapping.Wrap, "Newly opened queries must inherit word wrap.");
            await RenameWorkspaceTabAsync(window, fileTab, renamed);
            Program.Check(Equals(fileTab.Header, renamed) && query.DocumentFile?.Path == queryPath &&
                !query.HasUnsavedSql && await File.ReadAllTextAsync(queryPath) == querySql,
                "Renaming a file tab must keep its file and SQL intact.");

            MainWindow.NewQueryCommand.Execute(null, window);
            var unpinned = (TabItem)tabs.SelectedItem;
            await ClickQueryTabActionAsync(window, fileTab, 5);
            Program.Check(fileTab.IsPinned && query.IsPinned && ReferenceEquals(tabs.Items[0], fileTab) &&
                ReferenceEquals(tabs.SelectedItem, unpinned), "Pinning must move the tab to the front and preserve the selected editor.");
            window.MoveWorkspaceTab(unpinned, fileTab, insertAfter: false);
            Program.Check(ReferenceEquals(tabs.Items[0], fileTab), "An unpinned tab must stay outside the pinned group when dragged.");

            var settings = await CustomizeToolbarAsync(window);
            settings.Categories.SelectedItem = settings.EditorCategory;
            settings.WordWrapInput.IsChecked = false;
            Program.Check(wrap.IsChecked == false && editor.TextWrapping == TextWrapping.NoWrap &&
                query.Editor.TextWrapping == TextWrapping.NoWrap, "Settings must synchronize the toolbar and existing editors.");
            toggle.Toggle();
            Program.Check(settings.WordWrapInput.IsChecked == true && query.Editor.TextWrapping == TextWrapping.Wrap,
                "The toolbar must update the currently open Settings page.");

            await ClickQueryTabActionAsync(window, unpinned, 2);
            await WaitUntilAsync(() => tabs.Items.Count == 1 && ReferenceEquals(tabs.SelectedItem, fileTab),
                "Closing all unpinned tabs must keep the pinned file open.");
        }
        finally
        {
            await CloseAsync(window);
        }

        var reopened = CreateWindow(connectionPath);
        try
        {
            reopened.Show();
            var tabs = Find<TabControl>(reopened, "QueryTabs");
            var fileTab = (WorkspaceTabItem)tabs.SelectedItem;
            var query = GetActiveQuery(reopened);
            Program.Check(tabs.Items.Count == 1 && fileTab.IsPinned && Equals(fileTab.Header, renamed) &&
                query.DocumentFile?.Path == queryPath && query.Editor.Text == querySql && query.Editor.TextWrapping == TextWrapping.Wrap,
                "Restart must restore the tab name, pin, SQL file, and word wrap.");
            reopened.UpdateLayout();
            var tabSurface = (Border)fileTab.Template.FindName("TabSurface", fileTab);
            var activeIndicator = (Border)fileTab.Template.FindName("ActiveIndicator", fileTab);
            Program.Check(tabSurface.BorderThickness == new Thickness(0) && activeIndicator.IsVisible,
                "The active tab must use the underline without a focus border around the header.");

            var toolbar = Find<ToolBar>(reopened, "CommandToolbar");
            Program.Check(Find<Button>(reopened, "NewQueryButton").Visibility == Visibility.Collapsed &&
                Find<Button>(reopened, "OpenSqlButton").Visibility == Visibility.Visible &&
                toolbar.Items.IndexOf(Find<Button>(reopened, "OpenSqlButton")) == 0 &&
                Find<TextBlock>(reopened, "ExecuteToolbarLabel").Visibility == Visibility.Collapsed,
                "The toolbar must restore visible commands, order, and icon-only display.");

            var settings = OpenSettings(reopened);
            settings.Categories.SelectedItem = settings.ToolbarCategory;
            Click(settings.RestoreToolbarButton);
            Program.Check(Find<Button>(reopened, "NewQueryButton").Visibility == Visibility.Visible &&
                Find<Button>(reopened, "OpenSqlButton").Visibility == Visibility.Collapsed &&
                toolbar.Items.IndexOf(Find<Button>(reopened, "ConnectButton")) == 0 &&
                Find<TextBlock>(reopened, "ExecuteToolbarLabel").Visibility == Visibility.Visible,
                "Restore Defaults must reset command visibility, ordering, and labels.");

            MainWindow.NewQueryCommand.Execute(null, reopened);
            var otherPin = (WorkspaceTabItem)tabs.SelectedItem;
            await ClickQueryTabActionAsync(reopened, otherPin, 5);
            reopened.UpdateLayout();
            var unpin = FindChild<Button>(fileTab, item => item.Name == "UnpinTabButton");
            Program.Check(unpin is { IsVisible: true, IsEnabled: true }, "The pin icon must be an enabled unpin button.");
            InvokeButton(unpin!);
            await WaitUntilAsync(() => !fileTab.IsPinned, "Clicking the pin icon did not unpin the tab.");
            Program.Check(otherPin.IsPinned && ReferenceEquals(tabs.Items[0], otherPin) &&
                ReferenceEquals(tabs.Items[1], fileTab) && ReferenceEquals(tabs.SelectedItem, otherPin) &&
                !unpin!.IsVisible && Equals(fileTab.Header, renamed), "Unpinning must keep the tab open and preserve the active editor.");
            await RenameWorkspaceTabAsync(reopened, fileTab, "");
            Program.Check(Equals(fileTab.Header, "sales.sql"), "Clearing a custom name should restore the file title.");
        }
        finally
        {
            await CloseAsync(reopened);
        }

        Console.WriteLine("PASS query tab names and pins, customizable toolbar, and word wrap across restarts");
    }

    private static async Task CheckWrappedHighlightAsync(MainWindow window, SqlQueryEditor editor)
    {
        await WaitUntilAsync(() => editor.HighlightTokens.Count > 10, "Wrapped query text did not receive syntax highlighting.");
        await Dispatcher.Yield(DispatcherPriority.Input);
        window.UpdateLayout();
        int index = editor.GetCharacterIndexFromLineIndex(2);
        var line = editor.GetRectFromCharacterIndex(index);
        var origin = editor.TranslatePoint(new Point(0, line.Y), window);
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        var color = ((SolidColorBrush)editor.FindResource("SqlKeyword")).Color;
        for (int y = (int)origin.Y; y < (int)(origin.Y + line.Height); y++)
        {
            for (int x = (int)origin.X; x < (int)(origin.X + editor.ActualWidth); x++)
            {
                int offset = y * stride + x * 4;
                if (pixels[offset] == color.B && pixels[offset + 1] == color.G && pixels[offset + 2] == color.R)
                {
                    return;
                }
            }
        }

        throw new InvalidOperationException("Syntax colors must render on soft-wrapped lines.");
    }

    private static async Task RenameWorkspaceTabAsync(MainWindow window, TabItem tab, string title)
    {
        var header = GetQueryTabHeader(window, tab);
        var menu = header.ContextMenu!;
        menu.PlacementTarget = header;
        menu.IsOpen = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            var action = (MenuItem)menu.Items[4];
            Program.Check(action.IsEnabled, "Query tabs must expose Rename Tab in the context menu.");
            var interaction = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Application.Current.Windows.OfType<QueryTabRenameDialog>().Single(item => item.IsVisible);
                dialog.NameInput.Text = title;
                Click(dialog.ApplyButton);
            }, DispatcherPriority.Background);
            action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await interaction;
        }
        finally
        {
            menu.IsOpen = false;
        }
    }

    private static async Task<SettingsPane> CustomizeToolbarAsync(MainWindow window)
    {
        window.UpdateLayout();
        var toolbar = Find<ToolBar>(window, "CommandToolbar");
        var overflow = (ToggleButton)toolbar.Template.FindName("ToolbarOverflowButton", toolbar);
        var options = (Button)toolbar.Template.FindName("ToolbarOptionsButton", toolbar);
        Program.Check(!overflow.IsVisible && options.IsVisible && options.IsEnabled,
            "The main toolbar must show its options button and hide the empty overflow control.");
        var glyph = options.Content as Grid;
        var marks = glyph?.Children.OfType<System.Windows.Shapes.Path>().ToArray();
        Program.Check(marks is [var line, var arrow] && line.Stroke is not null && arrow.Fill is not null,
            "The toolbar options button must use the standard bar and filled drop-down arrow.");

        var results = Find<ToggleButton>(window, "ToggleResultsButton");
        var query = GetActiveQuery(window);
        bool outputWasVisible = query.IsOutputVisible;
        ToolBar.SetOverflowMode(results, OverflowMode.Always);
        try
        {
            window.UpdateLayout();
            Program.Check(toolbar.HasOverflowItems && overflow.IsVisible && options.IsVisible,
                "Commands that overflow must have a separate, working control.");
            ((IToggleProvider)new ToggleButtonAutomationPeer(overflow).GetPattern(PatternInterface.Toggle)).Toggle();
            await WaitUntilAsync(() => toolbar.IsOverflowOpen && results.IsVisible, "The toolbar overflow did not open.");
            ((IToggleProvider)new ToggleButtonAutomationPeer(results).GetPattern(PatternInterface.Toggle)).Toggle();
            await WaitUntilAsync(() => query.IsOutputVisible != outputWasVisible, "The overflow command did not run.");
            Program.Check(results.IsChecked == query.IsOutputVisible, "The overflow button must reflect the results pane’s visibility.");
        }
        finally
        {
            toolbar.IsOverflowOpen = false;
            ToolBar.SetOverflowMode(results, OverflowMode.AsNeeded);
            window.UpdateLayout();
        }

        var menu = options.ContextMenu!;
        InvokeButton(options);
        try
        {
            await WaitUntilAsync(() => menu.IsOpen && ((MenuItem)menu.Items[0]).Items.Count > 0,
                "The toolbar end button did not open its customization menu.");
            var choices = ((MenuItem)menu.Items[0]).Items.OfType<MenuItem>().ToArray();
            choices.Single(item => Equals(item.Tag, "NewQueryButton")).IsChecked = false;
            choices.Single(item => Equals(item.Tag, "OpenSqlButton")).IsChecked = true;
            Program.Check(Find<Button>(window, "NewQueryButton").Visibility == Visibility.Collapsed &&
                Find<Button>(window, "OpenSqlButton").Visibility == Visibility.Visible, "Toolbar options must add and remove buttons immediately.");
            ((MenuItem)menu.Items[2]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        finally
        {
            menu.IsOpen = false;
        }

        var tabs = Find<TabControl>(window, "QueryTabs");
        var settings = (SettingsPane)((TabItem)tabs.SelectedItem).Content;
        Program.Check(settings.Categories.SelectedItem == settings.ToolbarCategory, "Customize Toolbar must open the Toolbar settings.");
        var choicesList = settings.ToolbarCommandsList;
        object openSql = choicesList.Items.Cast<object>().Single(option =>
            Equals(TypeDescriptor.GetProperties(option)["Id"]?.GetValue(option), "OpenSqlButton"));
        choicesList.SelectedItem = openSql;
        while (choicesList.SelectedIndex > 0)
        {
            int previousIndex = choicesList.SelectedIndex;
            Click(settings.MoveToolbarUpButton);
            Program.Check(choicesList.SelectedIndex == previousIndex - 1, "Move Up must reorder the selected control.");
        }
        Program.Check(Find<ToolBar>(window, "CommandToolbar").Items.IndexOf(Find<Button>(window, "OpenSqlButton")) == 0,
            "The customized order must be applied to the toolbar.");
        settings.ToolbarIconsOnlyInput.IsChecked = true;
        Program.Check(Find<TextBlock>(window, "ExecuteToolbarLabel").Visibility == Visibility.Collapsed,
            "Icons only must hide command captions.");
        return settings;
    }

    private static void InvokeButton(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
}
