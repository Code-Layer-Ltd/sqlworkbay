using System.Windows;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private static ExplorerNode? ExplorerRefreshTarget(ExplorerNode node) => node.Kind switch
    {
        ExplorerNodeKind.DatabasesFolder or ExplorerNodeKind.Schema or ExplorerNodeKind.TablesFolder or
            ExplorerNodeKind.ViewsFolder or ExplorerNodeKind.TableFolder or ExplorerNodeKind.RoutineFolder => node,
        ExplorerNodeKind.View => node.Parent,
        _ => null
    };

    private async void RefreshExplorerBranch(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceIdle || GetContextNode(sender) is not { } node ||
            ExplorerRefreshTarget(node) is not { IsLoading: false, Server: { ExplorerLifetime: { } lifetime } server } target)
        {
            return;
        }

        if (target.Kind == ExplorerNodeKind.RoutineFolder)
        {
            await LoadExplorerNodeAsync(server, target, lifetime.Token);
            return;
        }

        await RunOperationAsync(null, $"Refreshing {target.Name}…", async operationToken =>
        {
            using var refresh = CancellationTokenSource.CreateLinkedTokenSource(operationToken, lifetime.Token);
            var token = refresh.Token;
            if (target.Kind == ExplorerNodeKind.DatabasesFolder)
            {
                var databases = await server.ListDatabasesAsync(token);
                token.ThrowIfCancellationRequested();
                SetExplorerDatabases(server, target, databases);
                UpdateActiveDatabase();
            }
            else
            {
                await LoadExplorerNodeAsync(server, target, token, refresh: true);
            }
            InvalidateCompletionMetadata(server);
            _workspaceActivity = $"Refreshed {target.Name}";
        });
    }

    private static void SetExplorerDatabases(
        WorkbayServer server, ExplorerNode folder, IReadOnlyList<string> databases, string? emptyText = null)
    {
        var nodes = databases.Select(name => server.DatabaseNodes.GetValueOrDefault(name) ?? ExplorerNode.Database(name, server)).ToArray();
        server.DatabaseNodes.Clear();
        foreach (var database in nodes)
        {
            server.DatabaseNodes.Add(database.Name, database);
        }
        folder.UpdateChildren(nodes.Length == 0
            ? [new ExplorerNode(emptyText ?? "No visible databases", ExplorerNodeKind.Placeholder)] : nodes);
    }
}
