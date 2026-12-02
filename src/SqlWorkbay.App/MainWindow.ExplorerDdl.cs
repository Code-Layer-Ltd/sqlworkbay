using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private static string? BuildRenameSql(ExplorerNode Node, string Name) => Node.Server?.Supports(DatabaseFeatures.ObjectChanges) != true ||
        Node is { Item.Kind: DatabaseObjectKind.View, Member: not null }
        ? null : Node.Server.Engine == DatabaseEngine.SqlServer
        ? Node.Item is { } SqlItem ? SqlServerStatements.Rename(SqlItem, Name, Node.Member) : null
        : Node switch
        {
            { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View, Item: { } ItemValue } => MySqlStatements.Rename(ItemValue, Name),
            { Kind: ExplorerNodeKind.TableMember, Item: { } Table, Member: { } Member } => MySqlStatements.RenameTableMember(Table, MySqlMember(Member), Name),
            _ => null
        };

    private static string? BuildDropSql(ExplorerNode Node) => Node.Server?.Supports(DatabaseFeatures.ObjectChanges) != true ||
        Node is { Item.Kind: DatabaseObjectKind.View, Member: not null }
        ? null : Node.Server.Engine == DatabaseEngine.SqlServer
        ? Node.Kind == ExplorerNodeKind.Database ? SqlServerStatements.DropDatabase(Node.Name)
            : Node.Item is { } SqlItem ? SqlServerStatements.Drop(SqlItem, Node.Member) : null
        : Node switch
        {
            { Kind: ExplorerNodeKind.Database } => MySqlStatements.DropDatabase(Node.Name),
            { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View, Item: { } ItemValue } => MySqlStatements.Drop(ItemValue),
            { Kind: ExplorerNodeKind.TableMember, Item: { } Table, Member: { } Member } => MySqlStatements.DropTableMember(Table, MySqlMember(Member)),
            _ => null
        };

    private static MySqlTableMember MySqlMember(CatalogMember Member) =>
        new(Member.Name, (MySqlTableMemberKind)Member.Kind, Member.Definition);

    private void UpdateExplorerDdlMenu(object Sender, RoutedEventArgs E)
    {
        if (Sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: ExplorerNode Node } } Menu)
        {
            return;
        }

        foreach (var Item in Menu.Items.OfType<MenuItem>())
        {
            bool? Supported = Item.Tag switch
            {
                "Rename" => BuildRenameSql(Node, Node.Member?.Name ?? Node.Name) is not null,
                "Drop" => BuildDropSql(Node) is not null,
                _ => null
            };
            if (Supported is { } Enabled)
            {
                Item.Visibility = Enabled ? Visibility.Visible : Visibility.Collapsed;
                Item.IsEnabled = Enabled && WorkspaceIdle && Node.Server is not null;
            }
        }
    }

    private async void RenameExplorerObjectAsync(object Sender, RoutedEventArgs E) =>
        await PreviewExplorerChangeAsync(GetContextNode(Sender), Rename: true);

    private async void DropExplorerObjectAsync(object Sender, RoutedEventArgs E) =>
        await PreviewExplorerChangeAsync(GetContextNode(Sender), Rename: false);

    private async void CreateExplorerDatabaseAsync(object Sender, RoutedEventArgs E)
    {
        if (!WorkspaceIdle || GetContextNode(Sender) is not { Kind: ExplorerNodeKind.DatabasesFolder, Server: { } Catalog } ||
            !Catalog.Supports(DatabaseFeatures.ObjectChanges))
        {
            return;
        }

        var Preview = new ExplorerDdlPreview($"{Catalog.Name} · {Catalog.Preferences.TargetName}", Catalog.Engine) { Owner = this };
        if (Preview.ShowDialog() != true || !WorkspaceIdle || !Servers.Contains(Catalog))
        {
            return;
        }

        await RunExplorerDdlAsync(Catalog, null, Preview, "Creating database…", async Token =>
        {
            try
            {
                ShowDatabases(Catalog, await Catalog.ListDatabasesAsync(Token));
                WorkspaceActivity = "Database created";
            }
            catch (Exception)
            {
                WorkspaceActivity = "Database created. Refresh Object Explorer to reload databases.";
            }
        });
    }

    private async Task PreviewExplorerChangeAsync(ExplorerNode? Node, bool Rename)
    {
        if (Node is null || !WorkspaceIdle || Node.Server is not { } Catalog)
        {
            return;
        }

        string Name = Node.Member?.Name ?? Node.Name;
        string? Example = Rename ? BuildRenameSql(Node, Name) : BuildDropSql(Node);
        if (Example is null)
        {
            return;
        }

        string Target = Node.Item is { } Item ? Catalog.QualifiedName(Item) : Catalog.Quote(Name);
        if (Node.Member is not null)
        {
            Target += $" · {Catalog.Quote(Name)}";
        }
        var Preview = new ExplorerDdlPreview(Target, Name, Rename ? null : Example,
            Rename ? Next => BuildRenameSql(Node, Next) : null)
        { Owner = this };
        if (Preview.ShowDialog() != true || !WorkspaceIdle || !Servers.Contains(Catalog))
        {
            return;
        }

        string Action = Rename ? "Rename" : "Drop";
        await RunExplorerDdlAsync(Catalog, Node.Item?.DatabaseName, Preview, Rename ? "Renaming object…" : "Dropping object…", async Token =>
        {
            WorkspaceActivity = $"{Action} completed";
            InvalidateCompletionMetadata(Catalog);
            try
            {
                if (Rename)
                {
                    await RefreshRenamedExplorerNodeAsync(Catalog, Node, Preview.NewName, Token);
                }
                else if (Node.Kind == ExplorerNodeKind.Database)
                {
                    ClearDroppedDatabaseContext(Catalog, Node.Name);
                    ShowDatabases(Catalog, await Catalog.ListDatabasesAsync(Token));
                }
                else if (Node.Item is { } Changed && Catalog.DatabaseNodes.TryGetValue(Changed.DatabaseName, out var Database))
                {
                    await LoadDatabaseObjectsAsync(Catalog, Database, Token);
                }
            }
            catch (Exception)
            {
                WorkspaceActivity = $"{Action} completed. Refresh Object Explorer to reload metadata.";
            }
        });
    }

    private async Task RunExplorerDdlAsync(WorkbayServer Catalog, string? Database, ExplorerDdlPreview Preview, string Activity,
        Func<CancellationToken, Task> Refresh)
    {
        string? Failure = null;
        await RunOperationAsync(null, Activity, async Token =>
        {
            try
            {
                if (Catalog.SqlServer is { } SqlServer)
                {
                    await SqlServer.ExecuteDdlAsync(Database ?? "master", Preview.Sql, Token);
                }
                else
                {
                    await Catalog.MySql!.ExecuteDdlAsync(Preview.Sql, Token);
                }
            }
            catch (Exception Error) when (Error is not OperationCanceledException)
            {
                Failure = Error.Message;
                throw;
            }

            await Refresh(Token);
        });
        if (Failure is not null && !IsClosing)
        {
            MessageBox.Show(this, Failure, Preview.Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static async Task RefreshRenamedExplorerNodeAsync(WorkbayServer Catalog, ExplorerNode Node, string Name, CancellationToken Token)
    {
        Node.ApplyRename(Name);
        if (Catalog.MySql is { } MySql && Node.Member is null && Node.Item is { } Renamed)
        {
            if (await MySql.FindObjectNameAsync(Renamed, Token) is { } Canonical && Canonical != Name)
            {
                Node.ApplyRename(Canonical);
            }
        }

        var Table = Node.Member is null ? Node : Node.Parent?.Parent;
        if (Table is { Kind: ExplorerNodeKind.Table })
        {
            await Task.WhenAll(Table.Children.Where(Folder => Folder.TablePart is not null &&
                (Folder.IsExpanded || Folder.IsLoading || !Folder.NeedsLoad))
                .Select(Folder => LoadExplorerNodeAsync(Catalog, Folder, Token, Refresh: true)));
        }
    }

    private void ClearDroppedDatabaseContext(WorkbayServer Server, string Database)
    {
        foreach (var Query in Queries.Where(Query => Query.Server == Server && Query.Database == Database))
        {
            Query.Database = null;
        }
        if (Server.Database == Database)
        {
            Server.Database = Server.Engine == DatabaseEngine.SqlServer ? "master" : "";
        }
    }
}
