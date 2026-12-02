using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private static PropertiesTarget? ExplorerPropertiesTarget(ExplorerNode node) => node switch
    {
        { Kind: ExplorerNodeKind.Database } => new PropertiesTarget(node.Name),
        { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View, Item: { } item } => new PropertiesTarget(item.DatabaseName, item),
        { Kind: ExplorerNodeKind.TableMember, Parent.TablePart: CatalogPart.Indexes, Item: { } item, Member: { } index } =>
            new PropertiesTarget(item.DatabaseName, item, index.Name, index.Kind == CatalogMemberKind.FullTextIndex),
        _ => null
    };

    private void OpenObjectPropertiesFromMenu(object sender, RoutedEventArgs e)
    {
        if (GetContextNode(sender) is { Server: { } server } node && ExplorerPropertiesTarget(node) is { } target)
        {
            OpenObjectProperties(server, target);
        }
    }

    private static bool CanPreviewTableStatistics(ExplorerNode node) =>
        node is { Kind: ExplorerNodeKind.Table, Item.Kind: DatabaseObjectKind.Table, Server: { } server } &&
        server.Supports(DatabaseFeatures.Properties);

    private void OpenTableStatisticsFromMenu(object sender, RoutedEventArgs e)
    {
        if (GetContextNode(sender) is { Server: { } server, Item: { } table } node && CanPreviewTableStatistics(node))
        {
            OpenTableStatistics(server, table);
        }
    }

    private void OpenTableStatistics(WorkbayServer server, DatabaseObject table) =>
        OpenObjectProperties(server, new PropertiesTarget(table.DatabaseName, table))?.ShowTableStatisticsPreview();

    private ObjectPropertiesPane? OpenObjectProperties(WorkbayServer server, PropertiesTarget target)
    {
        if (!WorkspaceIdle || !server.Supports(DatabaseFeatures.Properties) || !_servers.Contains(server))
        {
            return null;
        }
        var existing = _workspaceTabs.OfType<WorkspaceTabItem>()
            .FirstOrDefault(tab => tab.Server == server && tab.Content is ObjectPropertiesPane pane && pane.Target == target);
        if (existing?.Content is ObjectPropertiesPane pane)
        {
            QueryTabs.SelectedItem = existing;
            return pane;
        }

        var properties = new ObjectPropertiesPane(server, target);
        properties.InspectRequested += requested => OpenObjectProperties(server, requested);
        properties.TableStatisticsRequested += table => OpenTableStatistics(server, table);
        string title = target.Index ?? target.Object?.Name ?? target.Database;
        var tab = AddWorkspaceTab($"Properties · {title}", properties, server: server);
        string objectPath = target.Object is { } item ? server.QualifiedName(item) : server.Quote(target.Database);
        tab.ToolTip = $"{server.Preferences.TargetName} · {objectPath}" +
            (target.Index is { } index ? $" · {server.Quote(index)}" : "");
        return properties;
    }
}
