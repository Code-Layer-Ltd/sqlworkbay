using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private async void OpenSecurityFromMenu(object sender, RoutedEventArgs e)
    {
        var node = GetContextNode(sender);
        string? database = node is { Kind: ExplorerNodeKind.Database, Server.Engine: DatabaseEngine.SqlServer } ? node.Name : null;
        if (OpenSecurity(node?.Server, database) is { } pane && database is not null)
        {
            await pane.SelectDatabaseAsync(database);
        }
    }

    private SecurityPane? OpenSecurity(WorkbayServer? server, string? database = null)
    {
        if (!WorkspaceIdle || server is null || !server.Supports(DatabaseFeatures.Security) || !_servers.Contains(server))
        {
            return null;
        }
        var existing = _workspaceTabs.OfType<WorkspaceTabItem>()
            .FirstOrDefault(tab => tab.Server == server && tab.Content is SecurityPane);
        if (existing?.Content is SecurityPane pane)
        {
            QueryTabs.SelectedItem = existing;
            return pane;
        }

        var security = new SecurityPane(server, database);
        var tab = AddWorkspaceTab("Users and Permissions", security, server: server);
        tab.ToolTip = $"{server.Preferences.TargetName} · Users and Permissions";
        return security;
    }
}
