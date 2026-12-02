using System.Windows;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private static ExplorerNode? ExplorerRefreshTarget(ExplorerNode Node) => Node.Kind switch
    {
        ExplorerNodeKind.DatabasesFolder or ExplorerNodeKind.Schema or ExplorerNodeKind.TablesFolder or
            ExplorerNodeKind.ViewsFolder or ExplorerNodeKind.TableFolder or ExplorerNodeKind.RoutineFolder => Node,
        ExplorerNodeKind.View => Node.Parent,
        _ => null
    };

    private async void RefreshExplorerBranchAsync(object Sender, RoutedEventArgs E)
    {
        if (!WorkspaceIdle || GetContextNode(Sender) is not { } Node ||
            ExplorerRefreshTarget(Node) is not { IsLoading: false, Server: { ExplorerLifetime: { } Lifetime } Server } Target)
        {
            return;
        }

        if (Target.Kind == ExplorerNodeKind.RoutineFolder)
        {
            await LoadExplorerNodeAsync(Server, Target, Lifetime.Token);
            return;
        }

        await RunOperationAsync(null, $"Refreshing {Target.Name}…", async OperationToken =>
        {
            using var Refresh = CancellationTokenSource.CreateLinkedTokenSource(OperationToken, Lifetime.Token);
            var Token = Refresh.Token;
            if (Target.Kind == ExplorerNodeKind.DatabasesFolder)
            {
                var Databases = await Server.ListDatabasesAsync(Token);
                Token.ThrowIfCancellationRequested();
                SetExplorerDatabases(Server, Target, Databases);
                UpdateActiveDatabase();
            }
            else
            {
                await LoadExplorerNodeAsync(Server, Target, Token, Refresh: true);
            }
            InvalidateCompletionMetadata(Server);
            WorkspaceActivity = $"Refreshed {Target.Name}";
        });
    }

    private static void SetExplorerDatabases(
        WorkbayServer Server, ExplorerNode Folder, IReadOnlyList<string> Databases, string? EmptyText = null)
    {
        var Nodes = Databases.Select(Name => Server.DatabaseNodes.GetValueOrDefault(Name) ?? ExplorerNode.Database(Name, Server)).ToArray();
        Server.DatabaseNodes.Clear();
        foreach (var Database in Nodes)
        {
            Server.DatabaseNodes.Add(Database.Name, Database);
        }
        Folder.UpdateChildren(Nodes.Length == 0
            ? [new ExplorerNode(EmptyText ?? "No visible databases", ExplorerNodeKind.Placeholder)] : Nodes);
    }
}
