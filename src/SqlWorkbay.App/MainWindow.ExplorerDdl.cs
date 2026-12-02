using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private static string? BuildRenameSql(ExplorerNode node, string name) => node.Server?.Supports(DatabaseFeatures.ObjectChanges) != true ||
        node is { Item.Kind: DatabaseObjectKind.View, Member: not null }
        ? null : node.Server.Engine == DatabaseEngine.SqlServer
        ? node.Item is { } sqlItem ? SqlServerStatements.Rename(sqlItem, name, node.Member) : null
        : node switch
    {
        { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View, Item: { } item } => MySqlStatements.Rename(item, name),
        { Kind: ExplorerNodeKind.TableMember, Item: { } table, Member: { } member } => MySqlStatements.RenameTableMember(table, MySqlMember(member), name),
        _ => null
    };

    private static string? BuildDropSql(ExplorerNode node) => node.Server?.Supports(DatabaseFeatures.ObjectChanges) != true ||
        node is { Item.Kind: DatabaseObjectKind.View, Member: not null }
        ? null : node.Server.Engine == DatabaseEngine.SqlServer
        ? node.Kind == ExplorerNodeKind.Database ? SqlServerStatements.DropDatabase(node.Name)
            : node.Item is { } sqlItem ? SqlServerStatements.Drop(sqlItem, node.Member) : null
        : node switch
    {
        { Kind: ExplorerNodeKind.Database } => MySqlStatements.DropDatabase(node.Name),
        { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View, Item: { } item } => MySqlStatements.Drop(item),
        { Kind: ExplorerNodeKind.TableMember, Item: { } table, Member: { } member } => MySqlStatements.DropTableMember(table, MySqlMember(member)),
        _ => null
    };

    private static MySqlTableMember MySqlMember(CatalogMember member) =>
        new(member.Name, (MySqlTableMemberKind)member.Kind, member.Definition);

    private void UpdateExplorerDdlMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: ExplorerNode node } } menu)
        {
            return;
        }

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            bool? supported = item.Tag switch
            {
                "Rename" => BuildRenameSql(node, node.Member?.Name ?? node.Name) is not null,
                "Drop" => BuildDropSql(node) is not null,
                _ => null
            };
            if (supported is { } enabled)
            {
                item.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
                item.IsEnabled = enabled && WorkspaceIdle && node.Server is not null;
            }
        }
    }

    private async void RenameExplorerObject(object sender, RoutedEventArgs e) =>
        await PreviewExplorerChangeAsync(GetContextNode(sender), rename: true);

    private async void DropExplorerObject(object sender, RoutedEventArgs e) =>
        await PreviewExplorerChangeAsync(GetContextNode(sender), rename: false);

    private async void CreateExplorerDatabase(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceIdle || GetContextNode(sender) is not { Kind: ExplorerNodeKind.DatabasesFolder, Server: { } catalog } ||
            !catalog.Supports(DatabaseFeatures.ObjectChanges))
        {
            return;
        }

        var preview = new ExplorerDdlPreview($"{catalog.Name} · {catalog.Preferences.TargetName}", catalog.Engine) { Owner = this };
        if (preview.ShowDialog() != true || !WorkspaceIdle || !_servers.Contains(catalog))
        {
            return;
        }

        await RunExplorerDdlAsync(catalog, null, preview, "Creating database…", async token =>
        {
            try
            {
                ShowDatabases(catalog, await catalog.ListDatabasesAsync(token));
                _workspaceActivity = "Database created";
            }
            catch (Exception)
            {
                _workspaceActivity = "Database created. Refresh Object Explorer to reload databases.";
            }
        });
    }

    private async Task PreviewExplorerChangeAsync(ExplorerNode? node, bool rename)
    {
        if (node is null || !WorkspaceIdle || node.Server is not { } catalog)
        {
            return;
        }

        string name = node.Member?.Name ?? node.Name;
        string? example = rename ? BuildRenameSql(node, name) : BuildDropSql(node);
        if (example is null)
        {
            return;
        }

        string target = node.Item is { } item ? catalog.QualifiedName(item) : catalog.Quote(name);
        if (node.Member is not null)
        {
            target += $" · {catalog.Quote(name)}";
        }
        var preview = new ExplorerDdlPreview(target, name, rename ? null : example,
            rename ? next => BuildRenameSql(node, next) : null) { Owner = this };
        if (preview.ShowDialog() != true || !WorkspaceIdle || !_servers.Contains(catalog))
        {
            return;
        }

        string action = rename ? "Rename" : "Drop";
        await RunExplorerDdlAsync(catalog, node.Item?.DatabaseName, preview, rename ? "Renaming object…" : "Dropping object…", async token =>
        {
            _workspaceActivity = $"{action} completed";
            InvalidateCompletionMetadata(catalog);
            try
            {
                if (rename)
                {
                    await RefreshRenamedExplorerNodeAsync(catalog, node, preview.NewName, token);
                }
                else if (node.Kind == ExplorerNodeKind.Database)
                {
                    ClearDroppedDatabaseContext(catalog, node.Name);
                    ShowDatabases(catalog, await catalog.ListDatabasesAsync(token));
                }
                else if (node.Item is { } changed && catalog.DatabaseNodes.TryGetValue(changed.DatabaseName, out var database))
                {
                    await LoadDatabaseObjectsAsync(catalog, database, token);
                }
            }
            catch (Exception)
            {
                _workspaceActivity = $"{action} completed. Refresh Object Explorer to reload metadata.";
            }
        });
    }

    private async Task RunExplorerDdlAsync(WorkbayServer catalog, string? database, ExplorerDdlPreview preview, string activity,
        Func<CancellationToken, Task> refresh)
    {
        string? failure = null;
        await RunOperationAsync(null, activity, async token =>
        {
            try
            {
                if (catalog.SqlServer is { } sqlServer)
                {
                    await sqlServer.ExecuteDdlAsync(database ?? "master", preview.Sql, token);
                }
                else
                {
                    await catalog.MySql!.ExecuteDdlAsync(preview.Sql, token);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failure = exception.Message;
                throw;
            }

            await refresh(token);
        });
        if (failure is not null && !_closing)
        {
            MessageBox.Show(this, failure, preview.Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static async Task RefreshRenamedExplorerNodeAsync(WorkbayServer catalog, ExplorerNode node, string name, CancellationToken token)
    {
        node.ApplyRename(name);
        if (catalog.MySql is { } mySql && node.Member is null && node.Item is { } renamed)
        {
            if (await mySql.FindObjectNameAsync(renamed, token) is { } canonical && canonical != name)
            {
                node.ApplyRename(canonical);
            }
        }

        var table = node.Member is null ? node : node.Parent?.Parent;
        if (table is { Kind: ExplorerNodeKind.Table })
        {
            await Task.WhenAll(table.Children.Where(folder => folder.TablePart is not null &&
                (folder.IsExpanded || folder.IsLoading || !folder.NeedsLoad))
                .Select(folder => LoadExplorerNodeAsync(catalog, folder, token, refresh: true)));
        }
    }

    private void ClearDroppedDatabaseContext(WorkbayServer server, string database)
    {
        foreach (var query in Queries.Where(query => query.Server == server && query.Database == database))
        {
            query.Database = null;
        }
        if (server.Database == database)
        {
            server.Database = server.Engine == DatabaseEngine.SqlServer ? "master" : "";
        }
    }
}
