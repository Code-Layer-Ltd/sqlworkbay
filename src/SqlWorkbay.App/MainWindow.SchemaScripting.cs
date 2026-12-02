using System.IO;
using System.Windows;
using Microsoft.Win32;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private async void ScriptExplorerCreateAsync(object Sender, RoutedEventArgs E)
    {
        if (!WorkspaceIdle || GetContextNode(Sender) is not { Server: { } Server, Item: { } Item } Node ||
            !Server.Supports(DatabaseFeatures.SchemaScripting))
        {
            return;
        }

        var Index = Node.IsIndex ? Node.Member : null;
        string? Sql = null;
        await RunSchemaScriptingAsync(Server, "Script as CREATE", "Reading object definition…", async Token =>
        {
            Sql = Index is null ? await Server.Connection.ScriptCreateAsync(Item, Token) :
                await Server.Connection.ScriptIndexCreateAsync(Item, Index, Token);
            WorkspaceActivity = "Ready";
        });
        if (Sql is not null && WorkspaceIdle && Servers.Contains(Server))
        {
            var Query = AddQuery(Sql, Item.DatabaseName, Server: Server);
            Query.RenameDocument($"Create · {Index?.Name ?? Item.Name}");
            Query.Editor.Focus();
        }
    }

    private async void ExportExplorerSchemaAsync(object Sender, RoutedEventArgs E)
    {
        if (!WorkspaceIdle || GetContextNode(Sender) is not { Server: { } Server, DatabaseName: { } Database } Node ||
            Node.Kind is not (ExplorerNodeKind.Database or ExplorerNodeKind.Schema) ||
            !Server.Supports(DatabaseFeatures.SchemaScripting))
        {
            return;
        }

        string? Schema = Node.Kind == ExplorerNodeKind.Schema ? Node.Schema : null;
        IReadOnlyList<DatabaseObject>? Objects = null;
        await RunSchemaScriptingAsync(Server, "Export Schema", "Reading exportable objects…", async Token =>
        {
            Objects = await Server.Connection.ListScriptObjectsAsync(Database, Schema, Token);
            WorkspaceActivity = "Ready";
        });
        if (Objects is null || !WorkspaceIdle || !Servers.Contains(Server))
        {
            return;
        }
        if (Objects.Count == 0)
        {
            MessageBox.Show(this, "There are no visible tables, views, or routines to export.", "Export Schema",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var Selection = new SchemaExportDialog(Server, Database, Schema, Objects) { Owner = this };
        if (Selection.ShowDialog() != true)
        {
            return;
        }
        var Save = new SaveFileDialog { Filter = QueryFileType.Sql.Filter, DefaultExt = ".sql", FileName = "schema.sql" };
        if (Save.ShowDialog(this) != true || !WorkspaceIdle || !Servers.Contains(Server))
        {
            return;
        }

        var Selected = Selection.SelectedObjects;
        await RunSchemaScriptingAsync(Server, "Export Schema", $"Scripting {Selected.Length:N0} objects…", async Token =>
        {
            if (Queries.Any(Query => IsDocumentPath(Query, Save.FileName)))
            {
                throw new IOException("The destination file is already open in a query tab.");
            }
            string Sql = await Server.Connection.ExportSchemaAsync(Selected, Token);
            await SaveSchemaExportAsync(Server.Provider, Save.FileName, Sql, Token);
            WorkspaceActivity = $"Exported {Selected.Length:N0} objects to {Save.SafeFileName}";
        });
    }

    internal static async Task SaveSchemaExportAsync(DatabaseProvider Provider, string Path, string Sql, CancellationToken Token)
    {
        string Formatted = await Task.Run(() => Provider.FormatSql(Sql, 0, 0)?.Text ?? Sql, Token);
        await SqlQueryFile.SaveAsync(Path, Formatted, Original: null, Token);
    }

    private async Task RunSchemaScriptingAsync(WorkbayServer Server, string Title, string Activity, Func<CancellationToken, Task> Work)
    {
        string? Failure = null;
        await RunOperationAsync(null, Activity, async Token =>
        {
            try
            {
                await Work(Token);
            }
            catch (Exception Error) when (Error is not OperationCanceledException)
            {
                Failure = DatabaseProviders.DescribeError(Error, Server.Provider).Message;
                throw;
            }
        });
        if (Failure is not null && !IsClosing)
        {
            MessageBox.Show(this, Failure, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
