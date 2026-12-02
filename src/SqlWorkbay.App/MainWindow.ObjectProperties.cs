using System.Windows;
using System.Windows.Controls;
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
        Server.Supports(DatabaseFeatures.Properties) && Server.Provider.Maintenance is { Count: > 0 };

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
        if (Target.Object is null)
        {
            SetPropertiesRowMenu(Properties.TablesGrid, "TableMenu");
        }
        else if (Target.Index is null)
        {
            SetPropertiesRowMenu(Properties.IndexesGrid, "TableMemberMenu");
        }
        string Title = Target.Index ?? Target.Object?.Name ?? Target.Database;
        var Tab = AddWorkspaceTab($"Properties · {Title}", Properties, TargetServer: Server);
        string ObjectPath = Target.Object is { } Item ? Server.QualifiedName(Item) : Server.Quote(Target.Database);
        Tab.ToolTip = $"{Server.Preferences.TargetName} · {ObjectPath}" +
            (Target.Index is { } Index ? $" · {Server.Quote(Index)}" : "");
        return Properties;
    }

    private void SetPropertiesRowMenu(DataGrid Grid, string ResourceKey)
    {
        var Style = new Style(typeof(DataGridRow), Grid.RowStyle);
        Style.Setters.Add(new Setter(ContextMenuService.ContextMenuProperty, ObjectTree.FindResource(ResourceKey)));
        Grid.RowStyle = Style;
    }

    private static ExplorerNode? GetPropertiesContextNode(DataGridRow Row)
    {
        if (FindAncestor<ObjectPropertiesPane>(Row) is not { } Pane)
        {
            return null;
        }
        return Row.Item switch
        {
            TableSpace Table => FindPropertiesObjectNode(Pane.Server, Table.Object),
            ObjectIndex Index when Pane.Target.Object is { } Item => FindPropertiesIndexNode(Pane.Server, Item, Index),
            _ => null
        };
    }

    private static ExplorerNode FindPropertiesObjectNode(WorkbayServer Server, DatabaseObject Item)
    {
        var Database = Server.DatabaseNodes.GetValueOrDefault(Item.DatabaseName);
        var Parent = Server.Supports(DatabaseFeatures.Schemas)
            ? Database?.Children.FirstOrDefault(Node => Node.Kind == ExplorerNodeKind.Schema && Node.Schema == Item.Schema)
            : Database;
        bool View = Item.Kind == DatabaseObjectKind.View;
        var Folder = Parent?.Children.FirstOrDefault(Node => Node.Kind == (View ? ExplorerNodeKind.ViewsFolder : ExplorerNodeKind.TablesFolder));
        return Folder?.Children.FirstOrDefault(Node => Node.Item == Item) ??
            new ExplorerNode(Item.Name, View ? ExplorerNodeKind.View : ExplorerNodeKind.Table, Item) { Server = Server };
    }

    private static ExplorerNode FindPropertiesIndexNode(WorkbayServer Server, DatabaseObject Item, ObjectIndex Index)
    {
        var Table = FindPropertiesObjectNode(Server, Item);
        var Folder = Table.Children.FirstOrDefault(Node => Node.TablePart == CatalogPart.Indexes);
        var Kind = Index switch
        {
            { IsPrimary: true } => CatalogMemberKind.PrimaryKey,
            { IsUniqueConstraint: true } => CatalogMemberKind.UniqueConstraint,
            { IsFullText: true } when Server.Supports(DatabaseFeatures.FullTextIndexProperties) => CatalogMemberKind.FullTextIndex,
            _ => CatalogMemberKind.Index
        };
        return Folder?.Children.FirstOrDefault(Node => Node.Member is { } Member && Member.Name == Index.Name && Member.Kind == Kind) ??
            Table.IndexMenuNode(new CatalogMember(Index.Name, Kind, Index.Type, Item.Schema), Folder);
    }
}
