using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckRowActionsAsync(DatabaseConnection Connection, IDatabaseSession Session, string Database,
        bool Mysql, CancellationToken Token)
    {
        string Name = "row_action_" + Guid.NewGuid().ToString("N")[..8];
        string Table = Mysql ? SqlWorkbay.MySql.MySqlStatements.QualifiedName(Database, Name) : $"[dbo].[{Name}]";
        string Identity = Mysql ? "int AUTO_INCREMENT" : "int IDENTITY(1,1)";
        string PayloadType = Mysql ? "json" : "xml";
        string Full = Mysql ? "{\"a\":\"" + new string('x', 3500) + "tail\"}" : "<a>" + new string('x', 3500) + "tail</a>";
        try
        {
            await ExecuteAsync(Session, $"CREATE TABLE {Table} (id {Identity} PRIMARY KEY, label varchar(60) NOT NULL DEFAULT 'new', payload {PayloadType} NULL);", Token);
            var (Origins, _) = await ReadRowsAsync();
            var Insert = await Connection.PrepareRowActionAsync(Session, Origins, null, ResultRowAction.Insert, Token);
            Check(Insert.Columns.Count == 2 && Insert.Columns[0].Name == "label" && Insert.Columns[0].HasDefault,
                "The insert form must offer the table default and let the database generate the identity.");
            await Insert.Build([new(ResultValueMode.Default, null), new(ResultValueMode.Value, Full)]).ApplyAsync(Token);
            var (_, Rows) = await ReadRowsAsync();
            Check(Rows is [{ }] && Rows[0][1] == "new" && Rows[0].IsTruncated(2) &&
                Rows[0].GetFullValue(2)?.Contains("tail", StringComparison.Ordinal) == true,
                "Insert must honor defaults and retain the complete structured payload behind a shortened grid value.");
            var Duplicate = await Connection.PrepareRowActionAsync(Session, Origins, Rows[0], ResultRowAction.Duplicate, Token);
            await Duplicate.Build([new(ResultValueMode.Value, "copy's label"), new(ResultValueMode.Source, null)]).ApplyAsync(Token);
            var (_, Copies) = await ReadRowsAsync();
            Check(Copies.Length == 2 && Copies[0][0] != Copies[1][0] && Copies[1][1] == "copy's label" &&
                Copies[1].GetFullValue(2) == Copies[0].GetFullValue(2),
                "Duplication must generate a new key and copy the full original value on the server.");

            var (_, KeyOnly) = await ExecuteAsync(Session, $"SELECT id FROM {Table} WHERE id = 1;", Token);
            await ExpectAsync<InvalidOperationException>(async () => await Connection.PrepareRowActionAsync(Session,
                KeyOnly.OfType<ResultStarted>().Single().Origins!, KeyOnly.OfType<RowsReceived>().Single().Rows.Single(),
                ResultRowAction.Delete, Token));
            var Delete = await Connection.PrepareRowActionAsync(Session, Origins, Copies[0], ResultRowAction.Delete, Token);
            await ExecuteAsync(Session, $"UPDATE {Table} SET label = 'changed' WHERE id = 1;", Token);
            await ExpectAsync<InvalidOperationException>(() => Delete.Build([]).ApplyAsync(Token));
            var (_, Current) = await ReadRowsAsync();
            var Confirmed = await Connection.PrepareRowActionAsync(Session, Origins, Current[0], ResultRowAction.Delete, Token);
            await ExecuteAsync(Session, Mysql ? "START TRANSACTION;" : "BEGIN TRANSACTION;", Token);
            await Confirmed.Build([]).ApplyAsync(Token);
            await CheckScalarAsync(Session, $"SELECT COUNT(*) FROM {Table};", "1", Token);
            await ((ITransactionSession)Session).EndTransactionAsync(Commit: false, Token);
            await CheckScalarAsync(Session, $"SELECT COUNT(*) FROM {Table};", "2", Token);
            await Confirmed.Build([]).ApplyAsync(Token);
            await CheckScalarAsync(Session, $"SELECT COUNT(*) FROM {Table};", "1", Token);
            Console.WriteLine("PASS insert, duplicate, stale delete, rollback, and full structured values");
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ExecuteAsync(Session, $"DROP TABLE IF EXISTS {Table};", Cleanup.Token);
        }

        async Task<(IReadOnlyList<ResultColumnOrigin?> Origins, ResultRow[] Rows)> ReadRowsAsync()
        {
            var (_, Updates) = await ExecuteAsync(Session, $"SELECT id, label, payload FROM {Table} ORDER BY id;", Token);
            return (Updates.OfType<ResultStarted>().Single().Origins!, Updates.OfType<RowsReceived>().SelectMany(Update => Update.Rows).ToArray());
        }
    }
}

internal static partial class WindowChecks
{
    private static async Task CheckResultExportMenuAsync()
    {
        var Query = new QueryPane(new QueryDraft(Guid.NewGuid(), 1, ""), TargetDatabase: null);
        Query.InitializeView();
        Query.RevealOutput();
        var Host = new Window { Content = Query, Width = 600, Height = 400, ShowInTaskbar = false };
        try
        {
            Host.Show();
            var Export = Query.ResultExportButton;
            Program.Check(!Export.IsEnabled, "Export must be unavailable when there is no selected result.");
            var Publish = Query.CreateResultPublisher();
            foreach (string Column in new[] { "First", "Second" })
            {
                await Publish(new ResultStarted([Column]));
                await Publish(new ResultFinished(0, PreviewLimited: false));
            }
            var Second = Query.OutputTabs.Items.OfType<TabItem>().Last(Tab => Tab.Tag is ResultView);
            Query.OutputTabs.SelectedItem = Second;
            var Menu = Export.ContextMenu;
            var Requests = new List<(ResultView Result, bool SpreadsheetSafe)>();
            Query.ExportRequested += (_, Result, SpreadsheetSafe) => Requests.Add((Result, SpreadsheetSafe));
            Program.Check(Export.IsVisible && Export.IsEnabled, "The Results toolbar must offer Export when a result is selected.");

            await OpenMenuAsync();
            Program.Check(Menu.Items is { Count: 2 } && Menu.Items[0] is MenuItem { Header: "Export to _CSV…", IsEnabled: true } &&
                Menu.Items[1] is MenuItem { Header: "Export _Spreadsheet-Safe CSV…", IsEnabled: true },
                "The Results toolbar must show both existing CSV export actions.");
            ((MenuItem)Menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Menu.IsOpen = false;
            await OpenMenuAsync();
            ((MenuItem)Menu.Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Menu.IsOpen = false;
            Program.Check(Requests is [(var Plain, false), (var Safe, true)] && ReferenceEquals(Plain, Second.Tag) && ReferenceEquals(Safe, Second.Tag),
                "Both CSV actions must export the selected result set with the corresponding format.");

            ((ResultView)Second.Tag).EditsRequireRefresh = true;
            await OpenMenuAsync();
            Program.Check(Menu.Items.OfType<MenuItem>().All(Item => !Item.IsEnabled), "A stale result must disable both export actions.");
            Menu.IsOpen = false;

            async Task OpenMenuAsync()
            {
                Click(Export);
                await Host.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                Program.Check(Menu.IsOpen && ReferenceEquals(Menu.PlacementTarget, Export), "Clicking Export must open its menu below the toolbar button.");
            }
        }
        finally
        {
            Host.Close();
            Query.ReleaseResultStorage();
        }
        Console.WriteLine("PASS the Results toolbar exports the selected result as CSV or spreadsheet-safe CSV");
    }

    private static async Task CheckResultBrowsingAsync(MainWindow Window, QueryPane Query)
    {
        Query.ClearOutput();
        Query.RevealOutput();
        var Publish = Query.CreateResultPublisher();
        await Publish(new ResultStarted(["Number", "Payload"]));
        string Full = "{\"data\":\"" + new string('x', 2400) + "needle\"}";
        var Rows = Enumerable.Range(1, 502).Select(Index => Index switch
        {
            501 => new ResultRow(["501", "{\"data\":\"xxx…"], [false, true], [null, Full]),
            502 => new ResultRow(["502", "<a>needle</a>"]),
            _ => new ResultRow([Index.ToString(System.Globalization.CultureInfo.InvariantCulture), null])
        }).ToArray();
        await Publish(new RowsReceived(Rows));
        await Publish(new ResultFinished(Rows.Length, PreviewLimited: true));
        Click(Find<Button>(Query, "FindResultsButton"));
        var Input = Find<TextBox>(Query, "ResultSearchInput");
        Input.Text = "NEEDLE";
        FindNext();
        var Grid = Query.ResultsGrid;
        await WaitUntilAsync(() => Grid.CurrentCell.Item is ResultGridRow { RowIndex: 500 },
            "Find in results must find text beyond the preview on a later page.");
        var Show = Grid.ContextMenu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "View _JSON or XML…"));
        await ClickContextActionAsync(Window, Grid, Grid.ContextMenu, Grid.ContextMenu.Items.IndexOf(Show));
        await WaitUntilAsync(() => Application.Current.Windows.OfType<ResultValueViewer>().Any(Entry => Entry.IsVisible),
            "The structured value viewer did not open.");
        var Viewer = Application.Current.Windows.OfType<ResultValueViewer>().Single(Entry => Entry.IsVisible);
        var ValueText = Find<TextBox>(Viewer, "ValueText");
        Program.Check(ValueText.IsReadOnly && ValueText.Text == Full, "The viewer must show the exact complete captured value.");
        Click(Find<Button>(Viewer, "FormatButton"));
        await WaitUntilAsync(() => ValueText.Text.Contains('\n') && ValueText.Text.Contains("needle", StringComparison.Ordinal),
            "Formatting must keep the content of a full JSON value.");
        Viewer.Close();
        FindNext();
        await WaitUntilAsync(() => Grid.CurrentCell.Item is ResultGridRow { RowIndex: 501 }, "Find next must advance to the next matching cell.");
        FindNext();
        await WaitUntilAsync(() => Grid.CurrentCell.Item is ResultGridRow { RowIndex: 500 }, "Find next must wrap to the first match.");
        var Display = ResultValueViewer.Describe("<a><b>needle</b></a>", Truncated: false);
        Program.Check(Display is { Format: "XML", Formatted: { } Xml } && Xml.Contains('\n'), "XML must be available as formatted text.");
        var Copy = Grid.ContextMenu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "Copy with _Headers"));
        DataGridClipboardCopyMode? ModeDuringCopy = null;
        var ClipboardBinding = new CommandBinding(ApplicationCommands.Copy, (_, E) =>
        {
            ModeDuringCopy = Grid.ClipboardCopyMode;
            E.Handled = true;
        }, (_, E) => E.CanExecute = true);
        Grid.CommandBindings.Add(ClipboardBinding);
        try
        {
            await ClickContextActionAsync(Window, Grid, Grid.ContextMenu, Grid.ContextMenu.Items.IndexOf(Copy));
            Program.Check(ModeDuringCopy == DataGridClipboardCopyMode.IncludeHeader &&
                Grid.ClipboardCopyMode == DataGridClipboardCopyMode.ExcludeHeader,
                "Copy with Headers must include headers only for the explicit copy action.");
        }
        finally
        {
            Grid.CommandBindings.Remove(ClipboardBinding);
        }
        Query.ClearOutput();
        Console.WriteLine("PASS result search, Copy with Headers, and full JSON/XML viewer");

        void FindNext() => Input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(Input)!, 0, Key.Enter)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent
        });
    }

    private static async Task CheckRowActionMenusAsync(MainWindow Window, QueryPane Query)
    {
        var Server = Query.Server!;
        string Database = Query.Database!;
        string Table = SqlWorkbay.MySql.MySqlStatements.QualifiedName(Database, "row_menu_" + Guid.NewGuid().ToString("N")[..8]);
        string Select = $"SELECT id, label FROM {Table} ORDER BY id;";
        await Server.Connection.ExecuteDdlAsync(Database,
            $"CREATE TABLE {Table} (id INT AUTO_INCREMENT PRIMARY KEY, label VARCHAR(32) NOT NULL DEFAULT 'grid');", CancellationToken.None);
        try
        {
            await ExecuteAsync(Window, Query, Select);
            await ApplyFromMenuAsync("InsertResultRowMenu", "INSERT INTO", Form: true);
            await ExecuteAsync(Window, Query, Select);
            Program.Check(Query.ResultsGrid.Items.OfType<ResultGridRow>().Single()[1] == "grid",
                "Insert Row must be available in an empty result and apply its defaults.");
            await ApplyFromMenuAsync("DuplicateResultRowMenu", "INSERT INTO", Form: true);
            await ExecuteAsync(Window, Query, Select);
            Program.Check(Query.ResultsGrid.Items.Count == 2, "Duplicate Row must add a second matching record.");
            await ApplyFromMenuAsync("DeleteResultRowMenu", "DELETE FROM", Form: false);
            await ExecuteAsync(Window, Query, Select);
            Program.Check(Query.ResultsGrid.Items.OfType<ResultGridRow>().Single()[0] == "2",
                "Delete Row must remove the selected row only.");
            Console.WriteLine("PASS result row context menus and SQL preview");
        }
        finally
        {
            await Server.Connection.ExecuteDdlAsync(Database, $"DROP TABLE IF EXISTS {Table};", CancellationToken.None);
        }

        async Task ApplyFromMenuAsync(string Name, string SqlPrefix, bool Form)
        {
            var Grid = Query.ResultsGrid;
            if (Grid.Items.Count > 0)
            {
                Grid.CurrentCell = new DataGridCellInfo(Grid.Items[0], Grid.Columns[0]);
            }
            var Menu = Grid.ContextMenu;
            var Item = Menu.Items.OfType<MenuItem>().Single(Entry => Entry.Name == Name);
            await ClickContextActionAsync(Window, Grid, Menu, Menu.Items.IndexOf(Item));
            if (Form)
            {
                await WaitUntilAsync(() => Application.Current.Windows.OfType<ResultRowEditor>().Any(Entry => Entry.IsVisible),
                    $"{Name} did not open the row editor.");
                var Editor = Application.Current.Windows.OfType<ResultRowEditor>().Single(Entry => Entry.IsVisible);
                Click(Find<Button>(Editor, "PreviewButton"));
            }
            await WaitUntilAsync(() => Application.Current.Windows.OfType<ResultUpdatePreview>().Any(Entry => Entry.IsVisible),
                $"{Name} did not open the SQL preview.");
            var Preview = Application.Current.Windows.OfType<ResultUpdatePreview>().Single(Entry => Entry.IsVisible);
            try
            {
                Program.Check(Preview.ProposedSql.Text.StartsWith(SqlPrefix, StringComparison.Ordinal),
                    $"{Name} must show the exact SQL before applying it.");
                Click(Preview.ExecuteUpdatesButton);
            }
            finally
            {
                if (Preview.IsVisible) Preview.Close();
            }
            await WaitUntilAsync(() => Query.Operation is null && Query.Activity == "Row change applied",
                $"{Name} did not complete.");
        }
    }
}
