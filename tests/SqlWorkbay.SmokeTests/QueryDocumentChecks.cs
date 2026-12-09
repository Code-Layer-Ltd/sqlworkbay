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
    private static async Task CheckRestoredTabLayoutAsync(string TemporaryDirectory)
    {
        string Directory = Path.Combine(TemporaryDirectory, "wrapped-tabs");
        string[] Titles = ["Orders", "Compare daily order totals by warehouse", "Yet to ship", "Audit"];
        var Drafts = Enumerable.Range(1, 24).Select(Number => new QueryDraft(Guid.NewGuid(), Number, $"SELECT {Number};",
            IsDirty: Number == 20, Title: $"{Titles[(Number - 1) % Titles.Length]} {Number}", IsPinned: Number <= 3)).ToArray();
        QueryDraft Active = Drafts[14];
        using (var Store = new QueryDraftStore(Path.Combine(Directory, "query-drafts")))
        {
            await Store.SaveAsync(new QueryWorkspace(Active.Id, Drafts));
        }

        var Window = CreateWindow(Path.Combine(Directory, "connection.json"), OpenConnectionOnLoad: true);
        Window.Width = Window.MinWidth;
        try
        {
            Window.Show();
            ConnectionDialog? Dialog = null;
            await WaitUntilAsync(() => (Dialog = Application.Current.Windows.OfType<ConnectionDialog>()
                .SingleOrDefault(Candidate => Candidate.Owner == Window && Candidate.IsVisible)) is not null,
                "Startup must open the connection dialog after restoring query tabs.");
            Dialog!.Close();

            var Tabs = Find<TabControl>(Window, "QueryTabs");
            var Strip = (FrameworkElement)Tabs.Template.FindName("WorkspaceTabStrip", Tabs);
            var Scroller = (ScrollViewer)Tabs.Template.FindName("WorkspaceTabScroller", Tabs);
            var Headers = Tabs.Items.OfType<WorkspaceTabItem>().ToArray();
            var Panes = Headers.Select(Tab => (QueryPane)Tab.Content).ToArray();
            Program.Check(Panes.Select(Pane => Pane.DocumentId).SequenceEqual(Drafts.Select(Draft => Draft.Id)) &&
                Headers.Take(3).All(Tab => Tab.IsPinned) && GetActiveQuery(Window).Editor.Text == Active.Sql,
                "Startup must restore every query tab in order, including pinned tabs and the active draft.");
            Program.Check(Panes.Where(Pane => Pane.DocumentId != Active.Id).All(Pane => Pane.Content is null) &&
                Panes[19].HasUnsavedSql, "Startup must keep inactive drafts without constructing their editors.");

            bool IsFullyVisible(TabItem Tab)
            {
                double Left = Tab.TranslatePoint(new Point(), Scroller).X;
                return Left >= -1 && Left + Tab.ActualWidth <= Scroller.ViewportWidth + 1;
            }

            await WaitUntilAsync(() => Scroller.HorizontalOffset > 0 && IsFullyVisible(Headers[14]),
                "Startup must scroll the selected query tab into view.");
            double Row = Headers[0].TranslatePoint(new Point(), Strip).Y;
            Program.Check(Headers.All(Tab => Math.Abs(Tab.TranslatePoint(new Point(), Strip).Y - Row) < 1) &&
                Scroller.ComputedHorizontalScrollBarVisibility == Visibility.Visible,
                "Restored tabs must use a single horizontally scrollable row by default.");

            var HorizontalBar = CheckCompactScrollbar(Scroller, Orientation.Horizontal);

            double Offset = Scroller.HorizontalOffset;
            Scroller.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
            await WaitUntilAsync(() => Scroller.HorizontalOffset < Offset, "The mouse wheel must scroll the tab strip horizontally.");
            Tabs.SelectedItem = Headers[^1];
            await WaitUntilAsync(() => IsFullyVisible(Headers[^1]), "Selecting an overflowing tab must reveal its whole header.");
            Offset = Scroller.HorizontalOffset;
            ScrollBar.PageLeftCommand.Execute(null, HorizontalBar);
            await WaitUntilAsync(() => Scroller.HorizontalOffset < Offset, "Clicking the compact track must scroll by a page.");
            var Plus = (Button)Tabs.Template.FindName("NewQueryTabButton", Tabs);
            Program.Check(Plus.IsVisible && Plus.TranslatePoint(new Point(Plus.ActualWidth, 0), Strip).X <= Strip.ActualWidth,
                "The New Query button must stay reachable when the tab strip overflows.");

            var Settings = OpenSettings(Window);
            Program.Check(Settings.WrapWorkspaceTabsInput.IsChecked == false, "Wrapping workspace tabs must be off by default.");
            Settings.WrapWorkspaceTabsInput.IsChecked = true;
            Settings.WordWrapInput.IsChecked = true;
            await WaitUntilAsync(() => Scroller.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled,
                "The settings change must immediately switch the tab strip to wrapping.");

            foreach (double Width in new[] { Window.MinWidth, 1180, Window.MinWidth })
            {
                Window.Width = Width;
                Window.UpdateLayout();
                Point First = Headers[0].TranslatePoint(new Point(), Strip);
                Point Last = Headers[^1].TranslatePoint(new Point(), Strip);
                Program.Check(Last.Y > First.Y && Headers.All(Tab =>
                {
                    Point BottomRight = Tab.TranslatePoint(new Point(Tab.ActualWidth, Tab.ActualHeight), Strip);
                    return Tab.ActualWidth > 0 && Tab.ActualHeight > 0 &&
                        BottomRight.X <= Strip.ActualWidth + 1 && BottomRight.Y <= Strip.ActualHeight + 1;
                }), "Restored tabs must wrap within the workspace strip at both narrow and wide window sizes.");
            }

            Program.Check(Panes[16].Content is null, "Changing editor settings must leave unopened editors deferred.");
            Tabs.SelectedItem = Headers[16];
            Program.Check(Panes[16].Content is not null && Panes[16].Editor.Text == Drafts[16].Sql &&
                Panes[16].Editor.TextWrapping == TextWrapping.Wrap, "Selecting a deferred editor must load its SQL and current settings.");
        }
        finally
        {
            await CloseAsync(Window);
        }
        var Saved = new LocalJsonFile<WorkbaySettings>(Path.Combine(Directory, "settings.json")).Load();
        Program.Check(Saved is { WrapWorkspaceTabs: true }, "The wrapping option must be saved automatically.");
        using var Recovered = new QueryDraftStore(Path.Combine(Directory, "query-drafts"));
        Program.Check(Recovered.Load()?.Documents.Any(Draft => Draft.Id == Drafts[19].Id && Draft.IsDirty && Draft.Sql == Drafts[19].Sql) == true,
            "Closing the workspace must retain the unsaved SQL in an unopened tab.");
        Console.WriteLine("PASS startup, one-row scrolling, and configurable wrapping with 24 restored query tabs");
    }

    private static async Task CheckQueryDocumentsAsync(string TemporaryDirectory)
    {
        string DirectoryPath = Directory.CreateDirectory(Path.Combine(TemporaryDirectory, "documents")).FullName;
        string Settings = Path.Combine(DirectoryPath, "connection.json");
        string Source = Path.Combine(DirectoryPath, "source.sql");
        string CloseWithSave = Path.Combine(DirectoryPath, "close-with-save.sql");
        string NamedDraft = Path.Combine(DirectoryPath, "named-draft.sql");
        string Recovery = Path.Combine(DirectoryPath, "query-drafts");
        const string Original = "SELECT 'α';\r\n-- original\r\n";
        const string Untitled = "SELECT 'untitled';\n-- second line";
        const string LastEdit = "\r\n-- changed immediately before closing";
        var Encoding = new UnicodeEncoding(false, true, true);
        await File.WriteAllTextAsync(Source, Original, Encoding);
        await File.WriteAllTextAsync(CloseWithSave, "SELECT 2;");

        MessageBoxResult CloseChoice = MessageBoxResult.Cancel;
        var Window = CreateWindow(Settings, ConfirmCloseQuery: _ => CloseChoice);
        bool WindowClosed = false;
        Window.Closed += (_, _) => WindowClosed = true;
        string EditedSource;
        try
        {
            Window.Show();
            var Tabs = Find<TabControl>(Window, "QueryTabs");
            var UntitledTab = (TabItem)Tabs.SelectedItem;
            var UntitledValue = GetActiveQuery(Window);
            Program.Check(MainWindow.OpenQueryFileCommand.CanExecute(null, Window) &&
                Window.InputBindings.OfType<KeyBinding>().Any(Binding => Binding.Key == Key.O &&
                    Binding.Modifiers == ModifierKeys.Control && Binding.Command == MainWindow.OpenQueryFileCommand),
                "Open SQL File must be available with Ctrl+O while disconnected.");
            Program.Check(Window.InputBindings.OfType<KeyBinding>().Any(Binding => Binding.Key == Key.S &&
                    Binding.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && Binding.Command == MainWindow.SaveQueryFileAsCommand),
                "Save As must be available with Ctrl+Shift+S.");

            await Window.OpenQueryFilesAsync([Source, CloseWithSave]);
            var ToClose = GetActiveQuery(Window);
            ToClose.Editor.Text = "SELECT 3;";
            MainWindow.CloseQueryCommand.Execute(null, Window);
            Program.Check(Tabs.Items.Count == 3 && ReferenceEquals(GetActiveQuery(Window), ToClose),
                "Cancelling Close Tab must keep the original editor and its changes.");
            CloseChoice = MessageBoxResult.Yes;
            MainWindow.CloseQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Tabs.Items.Count == 2, "Save and Close did not close the file tab.");
            Program.Check(await File.ReadAllTextAsync(CloseWithSave) == "SELECT 3;", "Save and Close must write the edited SQL.");

            await Window.OpenQueryFilesAsync([Source]);
            var FromFile = GetActiveQuery(Window);
            var FileTab = (TabItem)Tabs.SelectedItem;
            Program.Check(Tabs.Items.Count == 2 && FromFile.Editor.Text == Original &&
                FromFile.DocumentFile is { Encoding: SqlFileEncoding.Utf16LittleEndian } &&
                Equals(FileTab.Header, "source.sql") && Equals(FileTab.ToolTip, Source),
                "Opening an existing SQL file must preserve its contents and select an already open tab.");

            MainWindow.NewQueryCommand.Execute(null, Window);
            var SavedAs = GetActiveQuery(Window);
            SavedAs.Editor.Text = "SELECT 'saved as';";
            await Window.SaveQueryFileAsync(SavedAs, NamedDraft, SaveAs: true);
            Program.Check(SavedAs.DocumentFile?.Path == NamedDraft && !SavedAs.HasUnsavedSql &&
                await File.ReadAllTextAsync(NamedDraft) == SavedAs.Editor.Text, "Save As must name the tab and write the SQL.");
            MainWindow.CloseQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Tabs.Items.Count == 2, "A clean SQL file tab did not close.");

            Window.MoveWorkspaceTab(FileTab, UntitledTab, InsertAfter: false);
            Tabs.SelectedItem = FileTab;
            FromFile.Editor.Text = Original + "-- draft edit";
            UntitledValue.Editor.Text = "SELECT 'unflushed';";
            await Task.Delay(TimeSpan.FromSeconds(2.5));
            UntitledValue.Editor.Text = Untitled;
            await Task.Delay(TimeSpan.FromSeconds(2.8));
            Program.Check(!Directory.EnumerateFiles(Recovery, "workspace-*.json").Any(),
                "A later edit must restart the five-second debounce for all open queries.");
            await WaitUntilAsync(() => Directory.EnumerateFiles(Recovery, "workspace-*.json").Any(),
                "Open SQL should be saved during inactivity while the window is still open.");

            var Checkpoint = new LocalJsonFile<QueryWorkspace>(Directory.GetFiles(Recovery, "workspace-*.json").Single()).Load();
            Program.Check(Checkpoint?.Documents is [var First, var Second] && First.Sql == FromFile.Editor.Text &&
                Second.Sql == Untitled && Checkpoint.ActiveDocument == First.Id && First.IsDirty &&
                await File.ReadAllTextAsync(Source) == Original,
                "Draft checkpoints must preserve tab order, selection, and text without writing to the original SQL file.");

            EditedSource = FromFile.Editor.Text + LastEdit;
            FromFile.Editor.Text = EditedSource;
            var FileMenu = Find<Menu>(Window, "MenuBar").Items.OfType<MenuItem>()
                .Single(MenuArgument => Equals(MenuArgument.Header, "_File"));
            var ExitItem = FileMenu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "E_xit"));
            ExitItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitUntilAsync(() => WindowClosed, "File > Exit must close the window.");
        }
        finally
        {
            if (!WindowClosed)
            {
                await CloseAsync(Window);
            }
        }

        var Reopened = CreateWindow(Settings);
        try
        {
            Reopened.Show();
            var Tabs = Find<TabControl>(Reopened, "QueryTabs");
            var Restored = GetActiveQuery(Reopened);
            Program.Check(Tabs.Items.Count == 2 && Tabs.SelectedIndex == 0 && Restored.Editor.Text == EditedSource &&
                Restored.DocumentFile?.Path == Source && Restored.HasUnsavedSql && !Restored.IsOutputVisible &&
                ((TabItem)Tabs.Items[1]).Content is QueryPane { Editor.Text: Untitled, DocumentFile: null } &&
                await File.ReadAllTextAsync(Source) == Original, "Restart must restore all open drafts, including immediately before exit.");

            MainWindow.SaveQueryFileCommand.Execute(null, Reopened);
            await WaitUntilAsync(() => !Restored.HasUnsavedSql, "Save did not mark the restored file clean.");
            byte[] Written = await File.ReadAllBytesAsync(Source);
            Program.Check(Written.AsSpan().StartsWith(Encoding.Preamble) &&
                Encoding.GetString(Written.AsSpan(Encoding.Preamble.Length)) == EditedSource,
                "Saving a restored file must preserve its original text encoding.");
            MainWindow.CloseQueryCommand.Execute(null, Reopened);
            await WaitUntilAsync(() => Tabs.Items.Count == 1, "The saved file tab did not close.");
            MainWindow.CloseQueryCommand.Execute(null, Reopened);
            await WaitUntilAsync(() => Tabs.Items.Count == 0, "Discard and Close did not close the untitled draft.");
        }
        finally
        {
            await CloseAsync(Reopened);
        }

        var Empty = CreateWindow(Settings);
        try
        {
            Empty.Show();
            Program.Check(Find<TabControl>(Empty, "QueryTabs").Items.Count == 0, "Closed tabs must stay closed after restarting.");
        }
        finally
        {
            await CloseAsync(Empty);
        }

        var (_, Reference) = await SqlQueryFile.ReadAsync(CloseWithSave, CancellationToken.None);
        await File.WriteAllTextAsync(CloseWithSave, "SELECT 'changed elsewhere';");
        bool Conflict = false;
        try
        {
            await SqlQueryFile.SaveAsync(CloseWithSave, "SELECT 'my changes';", Reference, CancellationToken.None);
        }
        catch (IOException Exception) when (Exception.Message.Contains("changed on disk", StringComparison.Ordinal))
        {
            Conflict = true;
        }
        Program.Check(Conflict && await File.ReadAllTextAsync(CloseWithSave) == "SELECT 'changed elsewhere';",
            "Save must preserve an external change to the original file.");
        await CheckEmptyQueryRecoveryAsync(Path.Combine(DirectoryPath, "empty-queries"));
        await CheckConcurrentDraftRecoveryAsync(Path.Combine(DirectoryPath, "concurrent-drafts"));
        Console.WriteLine("PASS SQL files, close decisions, debounced drafts, and recovery across restarts");
    }

    private static async Task CheckEmptyQueryRecoveryAsync(string DirectoryPath)
    {
        string Settings = Path.Combine(DirectoryPath, "connection.json");
        string Recovery = Directory.CreateDirectory(Path.Combine(DirectoryPath, "query-drafts")).FullName;
        string EmptyFile = Path.Combine(DirectoryPath, "empty.sql");
        await File.WriteAllTextAsync(EmptyFile, "");
        var Blank = new QueryDraft(Guid.NewGuid(), 1, "", Title: "Blank", IsPinned: true);
        var Whitespace = new QueryDraft(Guid.NewGuid(), 2, " \r\n\t");
        var Notes = new QueryDraft(Guid.NewGuid(), 3, "-- notes for the next session");
        var Snapshot = new LocalJsonFile<QueryWorkspace>(Path.Combine(Recovery, $"workspace-{Guid.NewGuid():N}.json"));
        await Snapshot.SaveAsync(new QueryWorkspace(Blank.Id, [Blank, Whitespace, Notes]), CancellationToken.None);

        var Window = CreateWindow(Settings);
        try
        {
            Window.Show();
            var Tabs = Find<TabControl>(Window, "QueryTabs");
            Program.Check(Tabs.Items.Count == 1 && GetActiveQuery(Window).DocumentId == Notes.Id,
                "Older snapshots must skip blank tabs and select the first remaining query.");

            await Window.OpenQueryFilesAsync([EmptyFile]);
            MainWindow.NewQueryCommand.Execute(null, Window);
            MainWindow.NewQueryCommand.Execute(null, Window);
            GetActiveQuery(Window).Editor.Text = " \r\n\t";
            Program.Check(Tabs.Items.Count == 4, "Empty tabs must remain open until the workspace closes.");
        }
        finally
        {
            await CloseAsync(Window);
        }

        Program.Check(Snapshot.Load() is { ActiveDocument: null, Documents: [var SavedNotes, var SavedFile] } &&
            SavedNotes.Id == Notes.Id && SavedNotes.Sql == Notes.Sql && SavedFile.Sql.Length == 0 && SavedFile.File?.Path == EmptyFile,
            "The saved workspace must retain notes and empty files while omitting blank scratch queries.");
        Console.WriteLine("PASS blank scratch queries are omitted from draft saves and recovery");
    }

    private static async Task CheckConcurrentDraftRecoveryAsync(string DirectoryPath)
    {
        var One = new QueryDraft(Guid.NewGuid(), 1, "SELECT 1;");
        var Two = new QueryDraft(Guid.NewGuid(), 1, "SELECT 2;");
        using (var First = new QueryDraftStore(DirectoryPath))
        {
            Program.Check(First.Load() is null, "A fresh draft directory must have no workspace.");
            await First.SaveAsync(new QueryWorkspace(One.Id, [One]));
            using var Second = new QueryDraftStore(DirectoryPath);
            Program.Check(Second.Load() is null && Second.ReadError is null, "A second window must leave a live workspace alone.");
            await Second.SaveAsync(new QueryWorkspace(Two.Id, [Two]));
        }

        using (var Combined = new QueryDraftStore(DirectoryPath))
        {
            var Snapshot = Combined.Load();
            Program.Check(Snapshot?.Documents.Select(Document => Document.Id).ToHashSet().SetEquals([One.Id, Two.Id]) == true,
                "Recovery must include drafts from both closed workspaces.");
            await Combined.SaveAsync(new QueryWorkspace(Two.Id, [Two]));
        }

        using var Last = new QueryDraftStore(DirectoryPath);
        Program.Check(Last.Load() is { Documents: [var Remaining] } && Remaining == Two &&
            Directory.EnumerateFiles(DirectoryPath, "workspace-*.json").Count() == 1,
            "A merged checkpoint must replace earlier snapshots without resurrecting closed tabs.");
    }
}
