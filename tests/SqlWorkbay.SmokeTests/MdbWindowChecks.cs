using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckMdbWindowAsync(string directory)
    {
        string path = Program.WriteMdbFixture(directory);
        string settingsPath = Path.Combine(directory, "mdb-connection.json");
        var window = CreateWindow(settingsPath);
        try
        {
            window.Show();
            await OpenConnectDialogAsync(window, dialog =>
            {
                dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.Mdb);
                Program.Check(dialog.FileInput.IsVisible && !dialog.HostInput.IsVisible && !dialog.PasswordInput.IsVisible,
                    "Access MDB should ask for a file using the connection picker.");
                dialog.FileInput.Text = path;
                Click(dialog.SubmitButton);
            });

            var query = GetActiveQuery(window);
            await WaitUntilAsync(() => query.Server?.Engine == DatabaseEngine.Mdb &&
                MainWindow.ExecuteQueryCommand.CanExecute(null, window), "The Access file did not connect.");
            string database = Path.GetFileName(path);
            var connection = new ConnectionPreferencesFile(settingsPath).Load();
            Program.Check(connection is { Engine: DatabaseEngine.Mdb } && connection.FilePath == path &&
                query.Database == database && !MainWindow.ExplainQueryCommand.CanExecute(null, window) &&
                !MainWindow.ExecuteActualPlanCommand.CanExecute(null, window),
                "The file connection should persist its path, select its database, and disable plans.");

            var server = query.Server!;
            var tree = Find<TreeView>(window, "ObjectTree");
            Program.Check(server.Root?.Children is [{ Kind: ExplorerNodeKind.DatabasesFolder }],
                "The file connection should omit server tools.");
            var root = GetChildContainer(window, tree, 0);
            var databases = GetChildContainer(window, root, 0);
            var databaseRow = FindDatabase(window, databases, database);
            databaseRow.IsExpanded = true;
            await WaitUntilAsync(() => !server.DatabaseNodes[database].NeedsLoad, "Access tables did not load.");
            var tables = GetChildContainer(window, databaseRow, 0);
            tables.IsExpanded = true;
            var table = GetChildContainer(window, tables, 0);
            table.IsExpanded = true;
            var columns = GetChildContainer(window, table, 0);
            columns.IsExpanded = true;
            await WaitUntilAsync(() => columns.Items.OfType<ExplorerNode>().Any(node => node.Member?.Name == "Item ID"),
                "Access table columns did not load.");
            Program.Check(table.Items.Count == 1, "The file provider should expose only its supported catalog parts.");

            query.Editor.Text = "SELECT * FROM [Inventory list] WHERE ";
            query.Editor.CaretIndex = query.Editor.Text.Length;
            await query.Editor.RequestCompletionAsync();
            Program.Check(query.Editor.Suggestions.Any(item => item.InsertText == "[Item ID]"),
                "The editor should suggest Access columns after WHERE.");
            query.Editor.ResetCompletion();

            columns.IsExpanded = false;
            var row = GetNodeRow(window, table);
            var menu = row.ContextMenu!;
            menu.PlacementTarget = row;
            menu.IsOpen = true;
            try
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                var items = menu.Items.OfType<MenuItem>().Where(item => item.Visibility == Visibility.Visible).ToArray();
                Program.Check(items is [{ IsEnabled: true }], "The Access table menu should offer a read-only row preview.");
                items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            finally
            {
                menu.IsOpen = false;
            }
            var preview = GetActiveQuery(window);
            await WaitUntilAsync(() => preview.Operation is null && preview.HasResults, "Access preview did not reach the grid.");
            var result = (ResultView)GetResultTabs(preview).Single().Tag;
            Program.Check(preview != query && result.FirstPage.Count == 3 && result.Origins is null,
                "The Access preview should open a new tab with read-only results.");
            var warning = Find<TextBlock>(preview, "QueryWarnings");
            Program.Check(warning.Visibility == Visibility.Collapsed, "Ordinary MDB queries should omit the LIKE warning.");
            preview.Editor.Text = "SELECT [Item ID] FROM [Inventory list] WHERE Label LIKE 'cof%';";
            MainWindow.ExecuteQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => preview.Operation is null && warning.IsVisible &&
                GetResultTabs(preview) is [{ Tag: ResultView filtered }] && filtered.FirstPage.Count == 1,
                "The MDB LIKE query did not show its result and warning.");
            Program.Check(((ResultView)GetResultTabs(preview).Single().Tag).FirstPage[0][0] == "2" &&
                warning.Text.Contains("C# pattern matcher", StringComparison.Ordinal) &&
                preview.Messages.Text.Contains(warning.Text, StringComparison.Ordinal),
                "MDB LIKE must show the C# warning alongside results and in Messages.");
            preview.Editor.Text = "SELECT TOP 2 [Item ID] FROM [Inventory list];";
            MainWindow.ExecuteQueryCommand.Execute(null, window);
            await WaitUntilAsync(() => preview.Operation is null && warning.Visibility == Visibility.Collapsed &&
                GetResultTabs(preview) is [{ Tag: ResultView normal }] && normal.FirstPage.Count == 2,
                "Running an ordinary query should clear the LIKE warning.");
        }
        finally
        {
            await CloseAsync(window);
        }
        Console.WriteLine("PASS Access MDB connection dialog, explorer, SQL completion, read-only results, and visible LIKE warning");
    }
}
