using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SqlWorkbay.App;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckRestoredTabLayoutAsync(string temporaryDirectory)
    {
        string directory = Path.Combine(temporaryDirectory, "wrapped-tabs");
        string[] titles = ["Orders", "Compare daily order totals by warehouse", "Yet to ship", "Audit"];
        var drafts = Enumerable.Range(1, 24).Select(number => new QueryDraft(Guid.NewGuid(), number, $"SELECT {number};",
            Title: $"{titles[(number - 1) % titles.Length]} {number}", IsPinned: number <= 3)).ToArray();
        QueryDraft active = drafts[14];
        using (var store = new QueryDraftStore(Path.Combine(directory, "query-drafts")))
        {
            await store.SaveAsync(new QueryWorkspace(active.Id, drafts));
        }

        var window = CreateWindow(Path.Combine(directory, "connection.json"), openConnectionOnLoad: true);
        window.Width = window.MinWidth;
        try
        {
            window.Show();
            ConnectionDialog? dialog = null;
            await WaitUntilAsync(() => (dialog = Application.Current.Windows.OfType<ConnectionDialog>()
                .SingleOrDefault(candidate => candidate.Owner == window && candidate.IsVisible)) is not null,
                "Startup must open the connection dialog after restoring query tabs.");
            dialog!.Close();

            var tabs = Find<TabControl>(window, "QueryTabs");
            var strip = (FrameworkElement)tabs.Template.FindName("WorkspaceTabStrip", tabs);
            var scroller = (ScrollViewer)tabs.Template.FindName("WorkspaceTabScroller", tabs);
            var headers = tabs.Items.OfType<WorkspaceTabItem>().ToArray();
            Program.Check(headers.Select(tab => ((QueryPane)tab.Content).DocumentId).SequenceEqual(drafts.Select(draft => draft.Id)) &&
                headers.Take(3).All(tab => tab.IsPinned) && GetActiveQuery(window).Editor.Text == active.Sql,
                "Startup must restore every query tab in order, including pinned tabs and the active draft.");

            bool IsFullyVisible(TabItem tab)
            {
                double left = tab.TranslatePoint(new Point(), scroller).X;
                return left >= -1 && left + tab.ActualWidth <= scroller.ViewportWidth + 1;
            }

            await WaitUntilAsync(() => scroller.HorizontalOffset > 0 && IsFullyVisible(headers[14]),
                "Startup must scroll the selected query tab into view.");
            double row = headers[0].TranslatePoint(new Point(), strip).Y;
            Program.Check(headers.All(tab => Math.Abs(tab.TranslatePoint(new Point(), strip).Y - row) < 1) &&
                scroller.ComputedHorizontalScrollBarVisibility == Visibility.Visible,
                "Restored tabs must use a single horizontally scrollable row by default.");

            var horizontalBar = CheckCompactScrollbar(scroller, Orientation.Horizontal);

            double offset = scroller.HorizontalOffset;
            scroller.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
            await WaitUntilAsync(() => scroller.HorizontalOffset < offset, "The mouse wheel must scroll the tab strip horizontally.");
            tabs.SelectedItem = headers[^1];
            await WaitUntilAsync(() => IsFullyVisible(headers[^1]), "Selecting an overflowing tab must reveal its whole header.");
            offset = scroller.HorizontalOffset;
            ScrollBar.PageLeftCommand.Execute(null, horizontalBar);
            await WaitUntilAsync(() => scroller.HorizontalOffset < offset, "Clicking the compact track must scroll by a page.");
            var plus = (Button)tabs.Template.FindName("NewQueryTabButton", tabs);
            Program.Check(plus.IsVisible && plus.TranslatePoint(new Point(plus.ActualWidth, 0), strip).X <= strip.ActualWidth,
                "The New Query button must stay reachable when the tab strip overflows.");

            var settings = OpenSettings(window);
            Program.Check(settings.WrapWorkspaceTabsInput.IsChecked == false, "Wrapping workspace tabs must be off by default.");
            settings.WrapWorkspaceTabsInput.IsChecked = true;
            await WaitUntilAsync(() => scroller.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled,
                "The settings change must immediately switch the tab strip to wrapping.");

            foreach (double width in new[] { window.MinWidth, 1180, window.MinWidth })
            {
                window.Width = width;
                window.UpdateLayout();
                Point first = headers[0].TranslatePoint(new Point(), strip);
                Point last = headers[^1].TranslatePoint(new Point(), strip);
                Program.Check(last.Y > first.Y && headers.All(tab =>
                {
                    Point bottomRight = tab.TranslatePoint(new Point(tab.ActualWidth, tab.ActualHeight), strip);
                    return tab.ActualWidth > 0 && tab.ActualHeight > 0 &&
                        bottomRight.X <= strip.ActualWidth + 1 && bottomRight.Y <= strip.ActualHeight + 1;
                }), "Restored tabs must wrap within the workspace strip at both narrow and wide window sizes.");
            }
        }
        finally
        {
            await CloseAsync(window);
        }
        var saved = new LocalJsonFile<WorkbaySettings>(Path.Combine(directory, "settings.json")).Load();
        Program.Check(saved is { WrapWorkspaceTabs: true }, "The wrapping option must be saved automatically.");
        Console.WriteLine("PASS startup, one-row scrolling, and configurable wrapping with 24 restored query tabs");
    }

    private static async Task CheckQueryDocumentsAsync(string temporaryDirectory)
    {
        string directory = Directory.CreateDirectory(Path.Combine(temporaryDirectory, "documents")).FullName;
        string settings = Path.Combine(directory, "connection.json");
        string source = Path.Combine(directory, "source.sql");
        string closeWithSave = Path.Combine(directory, "close-with-save.sql");
        string namedDraft = Path.Combine(directory, "named-draft.sql");
        string recovery = Path.Combine(directory, "query-drafts");
        const string Original = "SELECT 'α';\r\n-- original\r\n";
        const string Untitled = "SELECT 'untitled';\n-- second line";
        const string LastEdit = "\r\n-- changed immediately before closing";
        var encoding = new UnicodeEncoding(false, true, true);
        await File.WriteAllTextAsync(source, Original, encoding);
        await File.WriteAllTextAsync(closeWithSave, "SELECT 2;");

        MessageBoxResult closeChoice = MessageBoxResult.Cancel;
        var window = CreateWindow(settings, confirmCloseQuery: _ => closeChoice);
        bool windowClosed = false;
        window.Closed += (_, _) => windowClosed = true;
        string editedSource;
        try
        {
            window.Show();
            var tabs = Find<TabControl>(window, "QueryTabs");
            var untitledTab = (TabItem)tabs.SelectedItem;
            var untitled = GetActiveQuery(window);
            Program.Check(MainWindow.OpenQueryFileCommand.CanExecute(null, window) &&
                window.InputBindings.OfType<KeyBinding>().Any(binding => binding.Key == Key.O &&
                    binding.Modifiers == ModifierKeys.Control && binding.Command == MainWindow.OpenQueryFileCommand),
                "Open SQL File must be available with Ctrl+O while disconnected.");
            Program.Check(window.InputBindings.OfType<KeyBinding>().Any(binding => binding.Key == Key.S &&
                    binding.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && binding.Command == MainWindow.SaveQueryFileAsCommand),
                "Save As must be available with Ctrl+Shift+S.");

            await window.OpenQueryFilesAsync([source, closeWithSave]);
            var toClose = GetActiveQuery(window);
            toClose.Editor.Text = "SELECT 3;";
            MainWindow.CloseQueryCommand.Execute(null, window);
            Program.Check(tabs.Items.Count == 3 && ReferenceEquals(GetActiveQuery(window), toClose),
                "Cancelling Close Tab must keep the original editor and its changes.");
            closeChoice = MessageBoxResult.Yes;
            MainWindow.CloseQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => tabs.Items.Count == 2, "Save and Close did not close the file tab.");
            Program.Check(await File.ReadAllTextAsync(closeWithSave) == "SELECT 3;", "Save and Close must write the edited SQL.");

            await window.OpenQueryFilesAsync([source]);
            var fromFile = GetActiveQuery(window);
            var fileTab = (TabItem)tabs.SelectedItem;
            Program.Check(tabs.Items.Count == 2 && fromFile.Editor.Text == Original &&
                fromFile.DocumentFile is { Encoding: SqlFileEncoding.Utf16LittleEndian } &&
                Equals(fileTab.Header, "source.sql") && Equals(fileTab.ToolTip, source),
                "Opening an existing SQL file must preserve its contents and select an already open tab.");

            MainWindow.NewQueryCommand.Execute(null, window);
            var savedAs = GetActiveQuery(window);
            savedAs.Editor.Text = "SELECT 'saved as';";
            await window.SaveQueryFileAsync(savedAs, namedDraft, saveAs: true);
            Program.Check(savedAs.DocumentFile?.Path == namedDraft && !savedAs.HasUnsavedSql &&
                await File.ReadAllTextAsync(namedDraft) == savedAs.Editor.Text, "Save As must name the tab and write the SQL.");
            MainWindow.CloseQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => tabs.Items.Count == 2, "A clean SQL file tab did not close.");

            window.MoveWorkspaceTab(fileTab, untitledTab, insertAfter: false);
            tabs.SelectedItem = fileTab;
            fromFile.Editor.Text = Original + "-- draft edit";
            untitled.Editor.Text = "SELECT 'unflushed';";
            await Task.Delay(TimeSpan.FromSeconds(2.5));
            untitled.Editor.Text = Untitled;
            await Task.Delay(TimeSpan.FromSeconds(2.8));
            Program.Check(!Directory.EnumerateFiles(recovery, "workspace-*.json").Any(),
                "A later edit must restart the five-second debounce for all open queries.");
            await WaitUntilAsync(() => Directory.EnumerateFiles(recovery, "workspace-*.json").Any(),
                "Open SQL should be saved during inactivity while the window is still open.");

            var checkpoint = new LocalJsonFile<QueryWorkspace>(Directory.GetFiles(recovery, "workspace-*.json").Single()).Load();
            Program.Check(checkpoint?.Documents is [var first, var second] && first.Sql == fromFile.Editor.Text &&
                second.Sql == Untitled && checkpoint.ActiveDocument == first.Id && first.IsDirty &&
                await File.ReadAllTextAsync(source) == Original,
                "Draft checkpoints must preserve tab order, selection, and text without writing to the original SQL file.");

            editedSource = fromFile.Editor.Text + LastEdit;
            fromFile.Editor.Text = editedSource;
            var fileMenu = Find<Menu>(window, "MenuBar").Items.OfType<MenuItem>()
                .Single(menu => Equals(menu.Header, "_File"));
            var exitItem = fileMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "E_xit"));
            exitItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitUntilAsync(() => windowClosed, "File > Exit must close the window.");
        }
        finally
        {
            if (!windowClosed)
            {
                await CloseAsync(window);
            }
        }

        var reopened = CreateWindow(settings);
        try
        {
            reopened.Show();
            var tabs = Find<TabControl>(reopened, "QueryTabs");
            var restored = GetActiveQuery(reopened);
            Program.Check(tabs.Items.Count == 2 && tabs.SelectedIndex == 0 && restored.Editor.Text == editedSource &&
                restored.DocumentFile?.Path == source && restored.HasUnsavedSql && !restored.IsOutputVisible &&
                ((TabItem)tabs.Items[1]).Content is QueryPane { Editor.Text: Untitled, DocumentFile: null } &&
                await File.ReadAllTextAsync(source) == Original, "Restart must restore all open drafts, including immediately before exit.");

            MainWindow.SaveQueryFileCommand.Execute(null, reopened);
            await WaitUntilAsync(() => !restored.HasUnsavedSql, "Save did not mark the restored file clean.");
            byte[] written = await File.ReadAllBytesAsync(source);
            Program.Check(written.AsSpan().StartsWith(encoding.Preamble) &&
                encoding.GetString(written.AsSpan(encoding.Preamble.Length)) == editedSource,
                "Saving a restored file must preserve its original text encoding.");
            MainWindow.CloseQueryCommand.Execute(null, reopened);
            await WaitUntilAsync(() => tabs.Items.Count == 1, "The saved file tab did not close.");
            MainWindow.CloseQueryCommand.Execute(null, reopened);
            await WaitUntilAsync(() => tabs.Items.Count == 0, "Discard and Close did not close the untitled draft.");
        }
        finally
        {
            await CloseAsync(reopened);
        }

        var empty = CreateWindow(settings);
        try
        {
            empty.Show();
            Program.Check(Find<TabControl>(empty, "QueryTabs").Items.Count == 0, "Closed tabs must stay closed after restarting.");
        }
        finally
        {
            await CloseAsync(empty);
        }

        var (_, reference) = await SqlQueryFile.ReadAsync(closeWithSave, CancellationToken.None);
        await File.WriteAllTextAsync(closeWithSave, "SELECT 'changed elsewhere';");
        bool conflict = false;
        try
        {
            await SqlQueryFile.SaveAsync(closeWithSave, "SELECT 'my changes';", reference, CancellationToken.None);
        }
        catch (IOException exception) when (exception.Message.Contains("changed on disk", StringComparison.Ordinal))
        {
            conflict = true;
        }
        Program.Check(conflict && await File.ReadAllTextAsync(closeWithSave) == "SELECT 'changed elsewhere';",
            "Save must preserve an external change to the original file.");
        await CheckConcurrentDraftRecoveryAsync(Path.Combine(directory, "concurrent-drafts"));
        Console.WriteLine("PASS SQL files, close decisions, debounced drafts, and recovery across restarts");
    }

    private static async Task CheckConcurrentDraftRecoveryAsync(string directory)
    {
        var one = new QueryDraft(Guid.NewGuid(), 1, "SELECT 1;");
        var two = new QueryDraft(Guid.NewGuid(), 1, "SELECT 2;");
        using (var first = new QueryDraftStore(directory))
        {
            Program.Check(first.Load() is null, "A fresh draft directory must have no workspace.");
            await first.SaveAsync(new QueryWorkspace(one.Id, [one]));
            using var second = new QueryDraftStore(directory);
            Program.Check(second.Load() is null && second.ReadError is null, "A second window must leave a live workspace alone.");
            await second.SaveAsync(new QueryWorkspace(two.Id, [two]));
        }

        using (var combined = new QueryDraftStore(directory))
        {
            var snapshot = combined.Load();
            Program.Check(snapshot?.Documents.Select(document => document.Id).ToHashSet().SetEquals([one.Id, two.Id]) == true,
                "Recovery must include drafts from both closed workspaces.");
            await combined.SaveAsync(new QueryWorkspace(two.Id, [two]));
        }

        using var last = new QueryDraftStore(directory);
        Program.Check(last.Load() is { Documents: [var remaining] } && remaining == two &&
            Directory.EnumerateFiles(directory, "workspace-*.json").Count() == 1,
            "A merged checkpoint must replace earlier snapshots without resurrecting closed tabs.");
    }
}
