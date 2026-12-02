using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private static PropertiesTarget? ExplorerPropertiesTarget(ExplorerNode Node) => Node switch
    {
        { Kind: ExplorerNodeKind.Database } => new PropertiesTarget(Node.Name),
        { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View, Item: { } Item } => new PropertiesTarget(Item.DatabaseName, Item),
        { Kind: ExplorerNodeKind.TableMember, Parent.TablePart: CatalogPart.Indexes, Item: { } Item, Member: { } Index } =>
            new PropertiesTarget(Item.DatabaseName, Item, Index.Name, Index.Kind == CatalogMemberKind.FullTextIndex),
        _ => null
    };

    private void OpenObjectPropertiesFromMenu(object Sender, RoutedEventArgs E)
    {
        if (GetContextNode(Sender) is { Server: { } Server } Node && ExplorerPropertiesTarget(Node) is { } Target)
        {
            OpenObjectProperties(Server, Target);
        }
    }

    private static bool CanPreviewTableStatistics(ExplorerNode Node) =>
        Node is { Kind: ExplorerNodeKind.Table, Item.Kind: DatabaseObjectKind.Table, Server: { } Server } &&
        Server.Supports(DatabaseFeatures.Properties);

    private void OpenTableStatisticsFromMenu(object Sender, RoutedEventArgs E)
    {
        if (GetContextNode(Sender) is { Server: { } Server, Item: { } Table } Node && CanPreviewTableStatistics(Node))
        {
            OpenTableStatistics(Server, Table);
        }
    }

    private void OpenTableStatistics(WorkbayServer Server, DatabaseObject Table) =>
        OpenObjectProperties(Server, new PropertiesTarget(Table.DatabaseName, Table))?.ShowTableStatisticsPreview();

    private ObjectPropertiesPane? OpenObjectProperties(WorkbayServer Server, PropertiesTarget Target)
    {
        if (!WorkspaceIdle || !Server.Supports(DatabaseFeatures.Properties) || !Servers.Contains(Server))
        {
            return null;
        }
        var Existing = WorkspaceTabs.OfType<WorkspaceTabItem>()
            .FirstOrDefault(Tab => Tab.Server == Server && Tab.Content is ObjectPropertiesPane Pane && Pane.Target == Target);
        if (Existing?.Content is ObjectPropertiesPane Pane)
        {
            QueryTabs.SelectedItem = Existing;
            return Pane;
        }

        var Properties = new ObjectPropertiesPane(Server, Target);
        Properties.InspectRequested += Requested => OpenObjectProperties(Server, Requested);
        Properties.TableStatisticsRequested += Table => OpenTableStatistics(Server, Table);
        string Title = Target.Index ?? Target.Object?.Name ?? Target.Database;
        var Tab = AddWorkspaceTab($"Properties · {Title}", Properties, TargetServer: Server);
        string ObjectPath = Target.Object is { } Item ? Server.QualifiedName(Item) : Server.Quote(Target.Database);
        Tab.ToolTip = $"{Server.Preferences.TargetName} · {ObjectPath}" +
            (Target.Index is { } Index ? $" · {Server.Quote(Index)}" : "");
        return Properties;
    }
}
