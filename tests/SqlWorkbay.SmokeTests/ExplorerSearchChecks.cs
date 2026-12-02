using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SqlWorkbay.App;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckExplorerSearchAsync(MainWindow window, QueryPane query, string file)
    {
        var tree = Find<TreeView>(window, "ObjectTree");
        var input = Find<TextBox>(window, "ExplorerSearchInput");
        var results = Find<ListBox>(window, "ExplorerSearchResults");
        var status = Find<TextBlock>(window, "ExplorerSearchStatus");
        var scope = Find<TextBlock>(window, "ExplorerSearchScopeLabel");
        var clear = Find<Button>(window, "ClearExplorerSearchButton");
        var tabs = Find<TabControl>(window, "QueryTabs");
        var originalTab = tabs.SelectedItem;
        var originalServer = query.Server!;

        string secondFile = Path.Combine(Path.GetDirectoryName(file)!, "other-search.db");
        File.Copy(file, secondFile);
        await OpenConnectDialogAsync(window, dialog =>
        {
            dialog.FileInput.Text = secondFile;
            Click(dialog.SubmitButton);
        });
        await WaitUntilAsync(() => GetActiveQuery(window).Server is { } server && server != originalServer &&
            MainWindow.ExecuteQueryCommand.CanExecute(null, window), "The second SQLite file did not open.");
        var activeQuery = GetActiveQuery(window);
        var originalRoot = GetChildContainer(window, tree, 0);
        var databases = GetChildContainer(window, originalRoot, 0);
        var database = GetChildContainer(window, databases, 0);
        var originalNode = (ExplorerNode)database.DataContext;
        database.IsSelected = true;
        Program.Check(originalNode.NeedsLoad && !database.IsExpanded,
            "The database used for Explorer search must start unloaded.");

        var originalTree = tree.ItemsSource;
        await FindMatchesAsync("hEr-SeArCh", 1);
        await FindMatchesAsync("dEr \"iT", 2);
        await FindMatchesAsync("bEl LeNg", 2);
        await FindMatchesAsync("oKUp bY", 2);
        Program.Check(scope.Text == "All connected databases" && originalNode.NeedsLoad &&
            ReferenceEquals(tree.ItemsSource, originalTree),
            "Find objects must search case-insensitive substrings across connections and leave the tree untouched.");

        input.Text = "nonexistent-fake-object";
        await WaitUntilAsync(() => results.Items.Count == 0 && status.Text == "No matching objects.",
            "Refining search should replace stale results and show the empty state.");
        Click(clear);
        Program.Check(tree.IsVisible && ReferenceEquals(tree.SelectedItem, originalNode) && !database.IsExpanded,
            "Clearing search must restore the original tree selection and expansion.");

        await FindMatchesAsync("ecEnT", 2);
        ChooseMatch();
        await WaitUntilAsync(() => input.Text.Length == 0 && tree.IsVisible &&
            tree.SelectedItem is ExplorerNode { Kind: ExplorerNodeKind.View, Name: "Recent orders" } found &&
            found.Server == originalServer && GetActiveQuery(window) == activeQuery,
            "Enter must reveal the real object in the tree without retargeting the active query.");
        await FindMatchesAsync("oKUp bY", 2);
        results.SelectedIndex = 1;
        ChooseMatch();
        await WaitUntilAsync(() => input.Text.Length == 0 && tree.SelectedItem is ExplorerNode
            { Member.Name: "Lookup by label", Parent.TablePart: SqlWorkbay.Core.CatalogPart.Indexes } index &&
            index.Server == activeQuery.Server, "Enter must reveal an index in a different connection.");

        activeQuery.Editor.Text = "CREATE TABLE \"Added after search\" (\"New column name\" TEXT);";
        MainWindow.ExecuteQueryCommand.Execute(null, window);
        await WaitUntilAsync(() => activeQuery.Operation is null, "Creating a table from the active query did not finish.");
        await FindMatchesAsync("w colu", 1);
        ChooseMatch();
        await WaitUntilAsync(() => input.Text.Length == 0 && tree.SelectedItem is ExplorerNode
            { Member.Name: "New column name", Item.Name: "Added after search" },
            "Search must reveal columns on a new table even when its database tree was already loaded.");
        tabs.SelectedItem = originalTab;
        Console.WriteLine("PASS Object Explorer global Contains search for databases, tables, views, columns, and indexes");

        async Task FindMatchesAsync(string term, int count)
        {
            input.Text = term;
            string expected = count == 1 ? "1 match" : $"{count} matches";
            await WaitUntilAsync(() => results.Items.Count == count && status.Text == expected,
                $"Explorer did not find {count} completed matches for '{term}'. {status.Text}");
        }

        void ChooseMatch()
        {
            var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input)!, 0, Key.Enter)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            };
            input.RaiseEvent(enter);
            Program.Check(enter.Handled, "Enter should activate the search result.");
        }
    }
}
