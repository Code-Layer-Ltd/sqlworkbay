using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private async void OpenSecurityFromMenuAsync(object Sender, RoutedEventArgs E)
    {
        var Node = GetContextNode(Sender);
        string? Database = Node is { Kind: ExplorerNodeKind.Database } && Node.Server?.Supports(DatabaseFeatures.DatabaseSecurity) == true ? Node.Name : null;
        if (OpenSecurity(Node?.Server, Database) is { } Pane && Database is not null)
        {
            await Pane.SelectDatabaseAsync(Database);
        }
    }

    private SecurityPane? OpenSecurity(WorkbayServer? Server, string? Database = null)
    {
        if (!WorkspaceIdle || Server?.Supports(DatabaseFeatures.Security) != true || !Servers.Contains(Server))
        {
            return null;
        }
        var Existing = WorkspaceTabs.OfType<WorkspaceTabItem>()
            .FirstOrDefault(Tab => Tab.Server == Server && Tab.Content is SecurityPane);
        if (Existing?.Content is SecurityPane Pane)
        {
            QueryTabs.SelectedItem = Existing;
            return Pane;
        }

        var Security = new SecurityPane(Server, Database);
        var Tab = AddWorkspaceTab("Users and Permissions", Security, TargetServer: Server);
        Tab.ToolTip = $"{Server.Preferences.TargetName} · Users and Permissions";
        return Security;
    }
}
