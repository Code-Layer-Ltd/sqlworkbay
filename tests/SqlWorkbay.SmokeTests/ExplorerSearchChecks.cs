using System.IO;
using System.Windows;
using System.Windows.Controls;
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
        var Results = Find<ListBox>(Window, "ExplorerSearchResults");
        var Status = Find<TextBlock>(Window, "ExplorerSearchStatus");
        var Scope = Find<TextBlock>(Window, "ExplorerSearchScopeLabel");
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
        await FindMatchesAsync("dEr \"iT", 2);
        await FindMatchesAsync("bEl LeNg", 2);
        await FindMatchesAsync("oKUp bY", 2);
        Program.Check(Scope.Text == "All connected databases" && OriginalNode.NeedsLoad &&
            ReferenceEquals(Tree.ItemsSource, OriginalTree),
            "Find objects must search case-insensitive substrings across connections and leave the tree untouched.");

        Input.Text = "nonexistent-fake-object";
        await WaitUntilAsync(() => Results.Items.Count == 0 && Status.Text == "No matching objects.",
            "Refining search should replace stale results and show the empty state.");
        await CheckExplorerSearchSelectionAsync(Window, Input);
        Click(Clear);
        Program.Check(Tree.IsVisible && ReferenceEquals(Tree.SelectedItem, OriginalNode) && !Database.IsExpanded,
            "Clearing search must restore the original tree selection and expansion.");

        await FindMatchesAsync("ecEnT", 2);
        ChooseMatch();
        await WaitUntilAsync(() => Input.Text.Length == 0 && Tree.IsVisible &&
            Tree.SelectedItem is ExplorerNode { Kind: ExplorerNodeKind.View, Name: "Recent orders" } Found &&
            Found.Server == OriginalServer && GetActiveQuery(Window) == ActiveQuery,
            "Enter must reveal the real object in the tree without retargeting the active query.");
        await FindMatchesAsync("oKUp bY", 2);
        Results.SelectedIndex = 1;
        ChooseMatch();
        await WaitUntilAsync(() => Input.Text.Length == 0 && Tree.SelectedItem is ExplorerNode
        { Member.Name: "Lookup by label", Parent.TablePart: SqlWorkbay.Core.CatalogPart.Indexes } Index &&
            Index.Server == ActiveQuery.Server, "Enter must reveal an index in a different connection.");

        ActiveQuery.Editor.Text = "CREATE TABLE \"Added after search\" (\"New column name\" TEXT);";
        MainWindow.ExecuteQueryCommand.Execute(null, Window);
        await WaitUntilAsync(() => ActiveQuery.Operation is null, "Creating a table from the active query did not finish.");
        await FindMatchesAsync("w colu", 1);
        ChooseMatch();
        await WaitUntilAsync(() => Input.Text.Length == 0 && Tree.SelectedItem is ExplorerNode
        { Member.Name: "New column name", Item.Name: "Added after search" },
            "Search must reveal columns on a new table even when its database tree was already loaded.");
        Tabs.SelectedItem = OriginalTab;
        Console.WriteLine("PASS Object Explorer global Contains search for databases, tables, views, columns, and indexes");

        async Task FindMatchesAsync(string Term, int Count)
        {
            Input.Text = Term;
            string Expected = Count == 1 ? "1 match" : $"{Count} matches";
            await WaitUntilAsync(() => Results.Items.Count == Count && Status.Text == Expected,
                $"Explorer did not find {Count} completed matches for '{Term}'. {Status.Text}");
        }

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
