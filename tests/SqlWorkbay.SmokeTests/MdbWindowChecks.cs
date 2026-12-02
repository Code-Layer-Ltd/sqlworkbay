using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckMdbWindowAsync(string Directory)
    {
        string FilePath = Program.WriteMdbFixture(Directory);
        string SettingsPath = Path.Combine(Directory, "mdb-connection.json");
        var Window = CreateWindow(SettingsPath);
        try
        {
            Window.Show();
            await OpenConnectDialogAsync(Window, Dialog =>
            {
                Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.Mdb);
                Program.Check(Dialog.FileInput.IsVisible && !Dialog.HostInput.IsVisible && !Dialog.PasswordInput.IsVisible,
                    "Access MDB should ask for a file using the connection picker.");
                Dialog.FileInput.Text = FilePath;
                Click(Dialog.SubmitButton);
            });

            var Query = GetActiveQuery(Window);
            await WaitUntilAsync(() => Query.Server?.Engine == DatabaseEngine.Mdb &&
                MainWindow.ExecuteQueryCommand.CanExecute(null, Window), "The Access file did not connect.");
            string Database = Path.GetFileName(FilePath);
            var Connection = new ConnectionPreferencesFile(SettingsPath).Load();
            Program.Check(Connection is { Engine: DatabaseEngine.Mdb } && Connection.FilePath == FilePath &&
                Query.Database == Database && !MainWindow.ExplainQueryCommand.CanExecute(null, Window) &&
                !MainWindow.ExecuteActualPlanCommand.CanExecute(null, Window),
                "The file connection should persist its path, select its database, and disable plans.");

            var Server = Query.Server!;
            var Tree = Find<TreeView>(Window, "ObjectTree");
            Program.Check(Server.Root?.Children is [{ Kind: ExplorerNodeKind.DatabasesFolder }],
                "The file connection should omit server tools.");
            var Root = GetChildContainer(Window, Tree, 0);
            var Databases = GetChildContainer(Window, Root, 0);
            var DatabaseRow = FindDatabase(Window, Databases, Database);
            DatabaseRow.IsExpanded = true;
            await WaitUntilAsync(() => !Server.DatabaseNodes[Database].NeedsLoad, "Access tables did not load.");
            var Tables = GetChildContainer(Window, DatabaseRow, 0);
            Tables.IsExpanded = true;
            var Table = GetChildContainer(Window, Tables, 0);
            Table.IsExpanded = true;
            var Columns = GetChildContainer(Window, Table, 0);
            Columns.IsExpanded = true;
            await WaitUntilAsync(() => Columns.Items.OfType<ExplorerNode>().Any(Node => Node.Member?.Name == "Item ID"),
                "Access table columns did not load.");
            Program.Check(Table.Items.Count == 1, "The file provider should expose only its supported catalog parts.");

            Query.Editor.Text = "SELECT * FROM [Inventory list] WHERE ";
            Query.Editor.CaretIndex = Query.Editor.Text.Length;
            await Query.Editor.RequestCompletionAsync();
            Program.Check(Query.Editor.Suggestions.Any(Item => Item.InsertText == "[Item ID]"),
                "The editor should suggest Access columns after WHERE.");
            Query.Editor.ResetCompletion();

            Columns.IsExpanded = false;
            var Row = GetNodeRow(Window, Table);
            var Menu = Row.ContextMenu!;
            Menu.PlacementTarget = Row;
            Menu.IsOpen = true;
            try
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                var Items = Menu.Items.OfType<MenuItem>().Where(Item => Item.Visibility == Visibility.Visible).ToArray();
                Program.Check(Items is [{ IsEnabled: true }], "The Access table menu should offer a read-only row preview.");
                Items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            finally
            {
                Menu.IsOpen = false;
            }
            var Preview = GetActiveQuery(Window);
            await WaitUntilAsync(() => Preview.Operation is null && Preview.HasResults, "Access preview did not reach the grid.");
            var Result = (ResultView)GetResultTabs(Preview).Single().Tag;
            Program.Check(Preview != Query && Result.FirstPage.Count == 3 && Result.Origins is null,
                "The Access preview should open a new tab with read-only results.");
            var Warning = Find<TextBlock>(Preview, "QueryWarnings");
            Program.Check(Warning.Visibility == Visibility.Collapsed, "Ordinary MDB queries should omit the LIKE warning.");
            Preview.Editor.Text = "SELECT [Item ID] FROM [Inventory list] WHERE Label LIKE 'cof%';";
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Preview.Operation is null && Warning.IsVisible &&
                GetResultTabs(Preview) is [{ Tag: ResultView Filtered }] && Filtered.FirstPage.Count == 1,
                "The MDB LIKE query did not show its result and warning.");
            Program.Check(((ResultView)GetResultTabs(Preview).Single().Tag).FirstPage[0][0] == "2" &&
                Warning.Text.Contains("C# pattern matcher", StringComparison.Ordinal) &&
                Preview.Messages.Text.Contains(Warning.Text, StringComparison.Ordinal),
                "MDB LIKE must show the C# warning alongside results and in Messages.");
            Preview.Editor.Text = "SELECT TOP 2 [Item ID] FROM [Inventory list];";
            MainWindow.ExecuteQueryCommand.Execute(null, Window);
            await WaitUntilAsync(() => Preview.Operation is null && Warning.Visibility == Visibility.Collapsed &&
                GetResultTabs(Preview) is [{ Tag: ResultView Normal }] && Normal.FirstPage.Count == 2,
                "Running an ordinary query should clear the LIKE warning.");
        }
        finally
        {
            await CloseAsync(Window);
        }
        Console.WriteLine("PASS Access MDB connection dialog, explorer, SQL completion, read-only results, and visible LIKE warning");
    }
}
