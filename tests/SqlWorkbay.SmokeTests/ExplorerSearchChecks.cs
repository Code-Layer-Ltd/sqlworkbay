using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SqlWorkbay.App;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckExplorerSearchAsync(MainWindow Window, QueryPane Query, string FileArgument)
    {
        var Tree = Find<TreeView>(Window, "ObjectTree");
        var Input = Find<TextBox>(Window, "ExplorerSearchInput");
        var Status = Find<TextBlock>(Window, "ExplorerSearchStatus");
        var Clear = Find<Button>(Window, "ClearExplorerSearchButton");
        var Tabs = Find<TabControl>(Window, "QueryTabs");
        var OriginalTab = Tabs.SelectedItem;
        var OriginalServer = Query.Server!;

        string SecondFile = Path.Combine(Path.GetDirectoryName(FileArgument)!, "other-search.db");
        File.Copy(FileArgument, SecondFile);
        await OpenConnectDialogAsync(Window, Dialog =>
        {
            Dialog.FileInput.Text = SecondFile;
            Click(Dialog.SubmitButton);
        });
        await WaitUntilAsync(() => GetActiveQuery(Window).Server is { } Server && Server != OriginalServer &&
            MainWindow.ExecuteQueryCommand.CanExecute(null, Window), "The second SQLite file did not open.");
        var ActiveQuery = GetActiveQuery(Window);
        var OriginalRoot = GetChildContainer(Window, Tree, 0);
        var Databases = GetChildContainer(Window, OriginalRoot, 0);
        var Database = GetChildContainer(Window, Databases, 0);
        var OriginalNode = (ExplorerNode)Database.DataContext;
        Database.IsSelected = true;
        Program.Check(OriginalNode.NeedsLoad && !Database.IsExpanded,
            "The database used for Explorer search must start unloaded.");

        var OriginalTree = Tree.ItemsSource;
        await FindMatchesAsync("hEr-SeArCh", 1);
        Program.Check(Tree.Items.Count == 1 && ((ExplorerNode)Tree.Items[0]).Server == ActiveQuery.Server,
            "A database filter must hide unrelated connections.");
        await FindMatchesAsync("dEr \"iT", 2);
        var TableFolder = GetFolder(0);
        Program.Check(TableFolder.Items.Count == 1 && TableFolder.Items[0] is ExplorerNode { Kind: ExplorerNodeKind.Table } &&
            GetNodeRow(Window, TableFolder).ContextMenu is not null,
            "A table match must keep its normal Explorer path and hide unrelated objects.");
        var TableMatch = GetChildContainer(Window, TableFolder, 0);
        string TableName = ((ExplorerNode)TableMatch.DataContext).Name;
        int MatchedStart = TableName.IndexOf("dEr \"iT", StringComparison.OrdinalIgnoreCase);
        Program.Check(HighlightedText(TableMatch).SequenceEqual([TableName.Substring(MatchedStart, "dEr \"iT".Length)]) &&
            HighlightedText(TableFolder).Length == 0,
            "The table must highlight exactly the matching characters in their original case.");
        Input.Text = $"{OriginalNode.Name}.{TableName[..3]}";
        await WaitUntilAsync(() => Status.Text.EndsWith(" matches", StringComparison.Ordinal) || Status.Text == "1 match",
            "The qualified filter must finish.");
        var QualifiedFolder = GetFolder(0);
        Program.Check(HighlightedText(GetDatabase(0)).SequenceEqual([OriginalNode.Name]) &&
            HighlightedText(GetChildContainer(Window, QualifiedFolder, 0)).SequenceEqual([TableName[..3]]),
            "A qualified filter must highlight each matching segment on its row.");
        Click(Clear);
        Program.Check(HighlightedText(GetDatabase(0)).Length == 0, "Clearing the filter must remove match highlighting.");
        await FindMatchesAsync("bEl LeNg", 2);
        await FindMatchesAsync("oKUp bY", 2);
        Program.Check(Tree.IsVisible && Tree.Items.Count == 2 && !OriginalNode.IsExpanded &&
            ReferenceEquals(Tree.ItemsSource, OriginalTree),
            "The same tree must show both matching connections without changing the saved expansion.");

        Input.Text = "nonexistent-fake-object";
        await WaitUntilAsync(() => Tree.Items.Count == 0 && Status.Text == "No matching objects.",
            "Refining search should replace stale results and show the empty state.");
        await CheckExplorerSearchSelectionAsync(Window, Input);
        Click(Clear);
        Program.Check(Tree.IsVisible && ReferenceEquals(Tree.SelectedItem, OriginalNode) && !OriginalNode.IsTreeExpanded,
            "Clearing search must restore the original tree selection and expansion.");

        await FindMatchesAsync("ecEnT", 2);
        ChooseMatch();
        await WaitUntilAsync(() => Input.Text == "ecEnT" && Tree.IsVisible &&
            Tree.SelectedItem is ExplorerNode { Kind: ExplorerNodeKind.View, Name: "Recent orders" } Found &&
            Found.Server == OriginalServer && GetActiveQuery(Window) == ActiveQuery,
            "Enter must focus the real match in the filtered tree without retargeting the active query.");
        await FindMatchesAsync("oKUp bY", 2);
        var Table = GetChildContainer(Window, GetFolder(1), 0);
        var IndexFolder = GetChildContainer(Window, Table, 0);
        var IndexRow = GetChildContainer(Window, IndexFolder, 0);
        IndexRow.IsSelected = true;
        Program.Check(GetNodeRow(Window, IndexRow).ContextMenu is not null && Tree.SelectedItem is ExplorerNode
            { Member.Name: "Lookup by label", Parent.TablePart: SqlWorkbay.Core.CatalogPart.Indexes } Index &&
            Index.Server == ActiveQuery.Server, "The filtered index must be selectable and retain its context menu in the other connection.");

        ActiveQuery.Editor.Text = "CREATE TABLE \"Added after search\" (\"New column name\" TEXT);";
        MainWindow.ExecuteQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => ActiveQuery.Operation is null, "Creating a table from the active query did not finish.");
        await FindMatchesAsync("w colu", 1);
        ChooseMatch();
        await WaitUntilAsync(() => Input.Text == "w colu" && Tree.SelectedItem is ExplorerNode
        { Member.Name: "New column name", Item.Name: "Added after search" },
            "Search must reveal columns on a new table even when its database tree was already loaded.");
        ActiveQuery.Editor.Text = "ALTER TABLE \"Added after search\" ADD COLUMN \"New column two\" TEXT;";
        MainWindow.ExecuteQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => ActiveQuery.Operation is null && Status.Text == "2 matches",
            "The active filter must include a new column after a schema change.");
        var UpdatedTable = GetChildContainer(Window, GetFolder(0), 0);
        var UpdatedColumns = GetChildContainer(Window, UpdatedTable, 0);
        Program.Check(UpdatedColumns.Items.OfType<ExplorerNode>().Select(Node => Node.Member?.Name)
            .SequenceEqual(["New column name", "New column two"]),
            "Refreshing a filtered branch must retain its existing matches when a new one appears.");
        var Escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(Tree)!, 0, Key.Escape)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent
        };
        Tree.RaiseEvent(Escape);
        Program.Check(Escape.Handled && Input.Text.Length == 0 && ReferenceEquals(Tree.SelectedItem, OriginalNode),
            "Escape in the tree must clear the filter and return to the original selection.");
        Tabs.SelectedItem = OriginalTab;
        Console.WriteLine("PASS Object Explorer global Contains search for databases, tables, views, columns, and indexes");

        async Task FindMatchesAsync(string Term, int Count)
        {
            Input.Text = Term;
            string Expected = Count == 1 ? "1 match" : $"{Count} matches";
            await WaitUntilAsync(() => Status.Text == Expected,
                $"Explorer did not find {Count} completed matches for '{Term}'. {Status.Text}");
        }

        TreeViewItem GetFolder(int ConnectionIndex) => GetChildContainer(Window, GetDatabase(ConnectionIndex), 0);

        TreeViewItem GetDatabase(int ConnectionIndex)
        {
            var Root = GetChildContainer(Window, Tree, ConnectionIndex);
            var DatabaseFolder = GetChildContainer(Window, Root, 0);
            return GetChildContainer(Window, DatabaseFolder, 0);
        }

        string[] HighlightedText(TreeViewItem Item) =>
            FindChild<ExplorerObjectName>(GetNodeRow(Window, Item), _ => true)!.Inlines.OfType<Run>()
                .Where(Text => Text.Background is not null).Select(Text => Text.Text).ToArray();

        void ChooseMatch()
        {
            var Enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(Input)!, 0, Key.Enter)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            };
            Input.RaiseEvent(Enter);
            Program.Check(Enter.Handled, "Enter should activate the search result.");
        }
    }

    private static async Task CheckExplorerSearchSelectionAsync(MainWindow Window, TextBox Input)
    {
        Input.IsInactiveSelectionHighlightEnabled = true;
        Input.Focus();
        Input.SelectAll();
        try
        {
            foreach (var Theme in new[] { WorkbayThemes.DefaultTheme, WorkbayThemeName.DarkBlue })
            {
                WorkbayThemes.Apply(Theme);
                await Dispatcher.Yield(DispatcherPriority.Input);
                Window.UpdateLayout();
                var First = Input.GetRectFromCharacterIndex(0);
                var Last = Input.GetRectFromCharacterIndex(Input.Text.Length - 1, trailingEdge: true);
                Program.Check(!First.IsEmpty && !Last.IsEmpty, "The selected search text must be laid out.");

                // Render the window so that any WPF selection adorner is included.
                Point Start = Input.TranslatePoint(First.TopLeft, Window);
                Point End = Input.TranslatePoint(new Point(Last.Right, First.Bottom), Window);
                int Left = (int)Math.Ceiling(Start.X);
                int Top = (int)Math.Ceiling(Start.Y);
                int Width = (int)End.X - Left;
                int Height = (int)End.Y - Top;
                var Image = new RenderTargetBitmap((int)Math.Ceiling(Window.ActualWidth), (int)Math.Ceiling(Window.ActualHeight),
                    96, 96, PixelFormats.Pbgra32);
                Image.Render(Window);
                var Pixels = new byte[Width * Height * 4];
                Image.CopyPixels(new Int32Rect(Left, Top, Width, Height), Pixels, Width * 4, 0);
                var Highlight = ((SolidColorBrush)Input.SelectionBrush).Color;
                double HighlightLuminance = Luminance(Highlight);
                bool HasInk = false;
                bool HasHighlight = false;
                for (int Index = 0; Index < Pixels.Length; Index += 4)
                {
                    var Pixel = Color.FromArgb(Pixels[Index + 3], Pixels[Index + 2], Pixels[Index + 1], Pixels[Index]);
                    double PixelLuminance = Luminance(Pixel);
                    HasInk |= (Math.Max(PixelLuminance, HighlightLuminance) + 0.05) /
                        (Math.Min(PixelLuminance, HighlightLuminance) + 0.05) >= 3;
                    HasHighlight |= Pixel == Highlight;
                }
                Program.Check(HasInk && HasHighlight,
                    $"{Theme} must render selected Explorer search text over its highlight (text: {HasInk}, highlight: {HasHighlight}, focused: {Input.IsKeyboardFocused}, expected: {Highlight}).");
            }
        }
        finally
        {
            Input.IsInactiveSelectionHighlightEnabled = false;
            WorkbayThemes.Apply(WorkbayThemes.DefaultTheme);
        }
        Console.WriteLine("PASS Object Explorer selected search text renders in light and dark themes");
    }
}
