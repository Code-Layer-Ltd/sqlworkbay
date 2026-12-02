using System.Windows;
using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private async void OpenSelectedExplorerItemAsync(object Sender, KeyEventArgs E)
    {
        if (E.Key == Key.Escape && ExplorerSearchInput.Text.Length > 0)
        {
            ClearExplorerSearch(Sender, E);
            E.Handled = true;
            return;
        }

        if (E.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None &&
            ObjectTree.SelectedItem is ExplorerNode Node)
        {
            if (Node.Kind == ExplorerNodeKind.Routine)
            {
                E.Handled = true;
                await OpenRoutineDefinitionAsync(Node, ScriptChanges: false);
            }
            else if (Node.Kind == ExplorerNodeKind.Security)
            {
                E.Handled = true;
                OpenSecurity(Node.Server);
            }
            else if (Node.Kind == ExplorerNodeKind.ServerDiagnostics)
            {
                E.Handled = true;
                OpenServerDiagnostics(Node.Server);
            }
        }
    }

    private async void OpenRoutineDefinitionFromMenuAsync(object Sender, RoutedEventArgs E) =>
        await OpenRoutineDefinitionAsync(GetContextNode(Sender), ScriptChanges: false);

    private async void ScriptRoutineChangesFromMenuAsync(object Sender, RoutedEventArgs E) =>
        await OpenRoutineDefinitionAsync(GetContextNode(Sender), ScriptChanges: true);

    private async Task OpenRoutineDefinitionAsync(ExplorerNode? Node, bool ScriptChanges)
    {
        if (!WorkspaceIdle || Node is not { Kind: ExplorerNodeKind.Routine, Server: { } Server, Item: { } Routine })
        {
            return;
        }

        RoutineDefinition? Definition = null;
        await RunOperationAsync(null, "Reading routine definition…", async Token =>
        {
            Definition = await Server.Connection.ReadRoutineDefinitionAsync(Routine, ScriptChanges, Token);
            WorkspaceActivity = "Ready";
        });
        if (Definition is null || !WorkspaceIdle || !Servers.Contains(Server))
        {
            return;
        }

        if (ScriptChanges && Definition.Sql is { } Sql)
        {
            var Query = AddQuery(Sql, Routine.DatabaseName, Server: Server);
            Query.RenameDocument($"Change · {Routine.Name}");
            Query.Editor.Focus();
        }
        else
        {
            string Title = ScriptChanges ? "Script Changes" : "Definition";
            AddRoutineInspector(Title, Server, Routine, new RoutineInspectorPane(Server.QualifiedName(Routine), Definition));
        }
    }

    private async void OpenRoutineDependenciesFromMenuAsync(object Sender, RoutedEventArgs E)
    {
        if (!WorkspaceIdle || GetContextNode(Sender) is not
            { Kind: ExplorerNodeKind.Routine, Server: { } Server, Item: { } Routine })
        {
            return;
        }

        RoutineDependencies? Dependencies = null;
        await RunOperationAsync(null, "Reading routine dependencies…", async Token =>
        {
            Dependencies = await Server.Connection.ReadRoutineDependenciesAsync(Routine, Token);
            WorkspaceActivity = "Ready";
        });
        if (Dependencies is not null && WorkspaceIdle && Servers.Contains(Server))
        {
            AddRoutineInspector("Dependencies", Server, Routine,
                new RoutineInspectorPane(Server.QualifiedName(Routine), Dependencies, Server.Quote));
        }
    }

    private void AddRoutineInspector(string Title, WorkbayServer Server, DatabaseObject Routine, RoutineInspectorPane Pane)
    {
        var Tab = AddWorkspaceTab($"{Title} · {Routine.Name}", Pane, TargetServer: Server);
        Tab.ToolTip = $"{Server.Preferences.TargetName} · {Server.QualifiedName(Routine)} · {Title}";
    }
}
