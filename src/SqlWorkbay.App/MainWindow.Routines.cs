using System.Windows;
using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private async void OpenSelectedExplorerItem(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None &&
            ObjectTree.SelectedItem is ExplorerNode node)
        {
            if (node.Kind == ExplorerNodeKind.Routine)
            {
                e.Handled = true;
                await OpenRoutineDefinitionAsync(node, scriptChanges: false);
            }
            else if (node.Kind == ExplorerNodeKind.Security)
            {
                e.Handled = true;
                OpenSecurity(node.Server);
            }
            else if (node.Kind == ExplorerNodeKind.ServerDiagnostics)
            {
                e.Handled = true;
                OpenServerDiagnostics(node.Server);
            }
        }
    }

    private async void OpenRoutineDefinitionFromMenu(object sender, RoutedEventArgs e) =>
        await OpenRoutineDefinitionAsync(GetContextNode(sender), scriptChanges: false);

    private async void ScriptRoutineChangesFromMenu(object sender, RoutedEventArgs e) =>
        await OpenRoutineDefinitionAsync(GetContextNode(sender), scriptChanges: true);

    private async Task OpenRoutineDefinitionAsync(ExplorerNode? node, bool scriptChanges)
    {
        if (!WorkspaceIdle || node is not { Kind: ExplorerNodeKind.Routine, Server: { } server, Item: { } routine })
        {
            return;
        }

        RoutineDefinition? definition = null;
        await RunOperationAsync(null, "Reading routine definition…", async token =>
        {
            definition = await server.ReadRoutineDefinitionAsync(routine, scriptChanges, token);
            _workspaceActivity = "Ready";
        });
        if (definition is null || !WorkspaceIdle || !_servers.Contains(server))
        {
            return;
        }

        if (scriptChanges && definition.Sql is { } sql)
        {
            var query = AddQuery(sql, routine.DatabaseName, server: server);
            query.RenameDocument($"Change · {routine.Name}");
            query.Editor.Focus();
        }
        else
        {
            string title = scriptChanges ? "Script Changes" : "Definition";
            AddRoutineInspector(title, server, routine, new RoutineInspectorPane(server.QualifiedName(routine), definition));
        }
    }

    private async void OpenRoutineDependenciesFromMenu(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceIdle || GetContextNode(sender) is not
            { Kind: ExplorerNodeKind.Routine, Server: { } server, Item: { } routine })
        {
            return;
        }

        RoutineDependencies? dependencies = null;
        await RunOperationAsync(null, "Reading routine dependencies…", async token =>
        {
            dependencies = await server.ReadRoutineDependenciesAsync(routine, token);
            _workspaceActivity = "Ready";
        });
        if (dependencies is not null && WorkspaceIdle && _servers.Contains(server))
        {
            AddRoutineInspector("Dependencies", server, routine,
                new RoutineInspectorPane(server.QualifiedName(routine), dependencies, server.Quote));
        }
    }

    private void AddRoutineInspector(string title, WorkbayServer server, DatabaseObject routine, RoutineInspectorPane pane)
    {
        var tab = AddWorkspaceTab($"{title} · {routine.Name}", pane, server: server);
        tab.ToolTip = $"{server.Preferences.TargetName} · {server.QualifiedName(routine)} · {title}";
    }
}
