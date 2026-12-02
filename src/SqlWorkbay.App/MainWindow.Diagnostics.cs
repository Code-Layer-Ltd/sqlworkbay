using System.Windows;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private void OpenServerDiagnosticsFromMenu(object sender, RoutedEventArgs e) =>
        OpenServerDiagnostics(GetContextNode(sender)?.Server);

    private void OpenServerDiagnostics(WorkbayServer? server)
    {
        if (!WorkspaceIdle || server is null || !server.Supports(DatabaseFeatures.Diagnostics) || !_servers.Contains(server))
        {
            return;
        }
        var existing = _workspaceTabs.OfType<WorkspaceTabItem>()
            .FirstOrDefault(tab => tab.Server == server && tab.Content is ServerDiagnosticsPane);
        if (existing is not null)
        {
            QueryTabs.SelectedItem = existing;
            return;
        }

        var pane = new ServerDiagnosticsPane(server);
        pane.OpenQueryRequested += query =>
        {
            if (WorkspaceIdle && _servers.Contains(server))
            {
                AddQuery(query.Statement, query.Database, server: server).Editor.Focus();
            }
        };
        var tab = AddWorkspaceTab("Server Diagnostics", pane, server: server);
        tab.ToolTip = $"{server.Preferences.TargetName} · Server Diagnostics";
    }
}
