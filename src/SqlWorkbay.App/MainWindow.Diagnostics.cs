using System.Windows;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private void OpenServerDiagnosticsFromMenu(object Sender, RoutedEventArgs E) =>
        OpenServerDiagnostics(GetContextNode(Sender)?.Server);

    private void OpenServerDiagnostics(WorkbayServer? Server)
    {
        if (!WorkspaceIdle || Server?.Supports(DatabaseFeatures.Diagnostics) != true || !Servers.Contains(Server))
        {
            return;
        }
        var Existing = WorkspaceTabs.OfType<WorkspaceTabItem>()
            .FirstOrDefault(Tab => Tab.Server == Server && Tab.Content is ServerDiagnosticsPane);
        if (Existing is not null)
        {
            QueryTabs.SelectedItem = Existing;
            return;
        }

        var Pane = new ServerDiagnosticsPane(Server);
        Pane.OpenQueryRequested += Query =>
        {
            if (WorkspaceIdle && Servers.Contains(Server))
            {
                AddQuery(Query.Statement, Query.Database, Server: Server).Editor.Focus();
            }
        };
        var Tab = AddWorkspaceTab("Server Diagnostics", Pane, TargetServer: Server);
        Tab.ToolTip = $"{Server.Preferences.TargetName} · Server Diagnostics";
    }
}
