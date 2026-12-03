using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand OpenQueryFileCommand { get; } = new("Open Query File", nameof(OpenQueryFileCommand), typeof(MainWindow));
    public static RoutedUICommand SaveQueryFileCommand { get; } = new("Save Query File", nameof(SaveQueryFileCommand), typeof(MainWindow));
    public static RoutedUICommand SaveQueryFileAsCommand { get; } = new("Save Query File As", nameof(SaveQueryFileAsCommand), typeof(MainWindow));

    private const string AllFilesFilter = "All files (*.*)|*.*";
    private readonly QueryDraftStore DraftStore;
    private readonly Func<string, MessageBoxResult> RequestCloseDocumentConfirmation;
    private readonly DispatcherTimer DraftDebounce = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
    private bool TrackDrafts;
    private long DraftRevision;
    private long SubmittedDraftRevision;
    private long SavedDraftRevision;
    private (long Revision, QueryWorkspace Workspace)? NextCheckpoint;
    private Task DraftWrites = Task.CompletedTask;
    private string? DraftSaveError;

    private void RestoreQueryDocuments()
    {
        QueryWorkspace? Workspace = null;
        string? Error;
        try
        {
            Workspace = DraftStore.Load();
            Error = DraftStore.ReadError;
        }
        catch (Exception ExceptionValue) when (ExceptionValue is IOException or UnauthorizedAccessException)
        {
            Error = ExceptionValue.Message;
        }

        if (Workspace is null)
        {
            var Engine = LastConnection?.Engine ?? DatabaseProviders.DefaultEngine;
            AddQuery(new QueryDraft(Guid.NewGuid(), ++QueryNumber, DatabaseProviders.Get(Engine).Sample,
                Engine: Engine), Activate: false);
        }
        else
        {
            StartupConnections = Workspace.ConnectedServers;
            QueryNumber = Workspace.Documents.Select(Document => Document.Number).DefaultIfEmpty().Max();
            var TabNumbers = new HashSet<int>();
            foreach (var Document in Workspace.Documents)
            {
                var Draft = TabNumbers.Add(Document.Number) ? Document : Document with { Number = ++QueryNumber };
                AddQuery(Draft, Activate: false);
            }
        }

        var Preferred = WorkspaceTabs.FirstOrDefault(Tab => Tab.Content is QueryPane Query &&
            Query.DocumentId == Workspace?.ActiveDocument);
        // Publish the full tab list, then initialize the selected editor through the normal selection path.
        QueryTabs.ItemsSource = WorkspaceTabs;
        QueryTabs.SelectedItem = Preferred ?? WorkspaceTabs.FirstOrDefault();
        if (Error is not null)
        {
            ReportStartupIssue("Query draft recovery failed", Error);
        }
        DraftDebounce.Tick += (_, _) => SaveQueryDraftsAsync();
        TrackDrafts = true;
    }

    private void ReportStartupIssue(string Activity, string Message)
    {
        if (ActiveQuery is { } Query)
        {
            Report(Query, Activity, Message, ShowMessages: true);
        }
        else
        {
            WorkspaceActivity = $"{Activity}. {Message}";
        }
    }

    private static void UpdateQueryDocumentCaption(WorkspaceTabItem Tab, QueryPane Query)
    {
        Tab.Header = Query.DocumentChangedSinceSave ? $"{Query.DocumentName} *" : Query.DocumentName;
        Tab.IsPinned = Query.IsPinned;
        Tab.ToolTip = Query.DocumentFile is { } File
            ? Query.DocumentTitle is { } Title ? $"{Title}{Environment.NewLine}{File.Path}" : File.Path
            : Query.DocumentName;
        if (Query.TargetLabel is { } Target)
        {
            Tab.ToolTip += $"{Environment.NewLine}{Query.EngineName} · {Target}";
        }
    }

    private void QueueDraftCheckpoint()
    {
        if (TrackDrafts)
        {
            DraftRevision++;
            DraftDebounce.Stop();
            if (!IsClosing)
            {
                DraftDebounce.Start();
            }
        }
    }

    private Task SaveQueryDraftsAsync()
    {
        DraftDebounce.Stop();
        if (DraftRevision == SavedDraftRevision ||
            (!DraftWrites.IsCompleted && DraftRevision == SubmittedDraftRevision))
        {
            return DraftWrites;
        }

        var Documents = new List<QueryDraft>();
        foreach (var Tab in WorkspaceTabs.OfType<WorkspaceTabItem>())
        {
            if (Tab.Content is QueryPane Query)
            {
                Documents.Add(Query.CaptureDraft());
                UpdateQueryDocumentCaption(Tab, Query);
            }
        }
        SubmittedDraftRevision = DraftRevision;
        NextCheckpoint = (DraftRevision, new QueryWorkspace(ActiveQuery?.DocumentId, Documents.ToArray(),
            ConnectedServers: Servers.Select(Server => Server.Preferences).ToArray()));
        if (DraftWrites.IsCompleted)
        {
            DraftWrites = WriteDraftCheckpointsAsync();
        }
        return DraftWrites;
    }

    private async Task WriteDraftCheckpointsAsync()
    {
        while (NextCheckpoint is { } Next)
        {
            NextCheckpoint = null;
            string? PreviousError = DraftSaveError;
            try
            {
                await Task.Run(() => DraftStore.SaveAsync(Next.Workspace));
                SavedDraftRevision = Next.Revision;
                DraftSaveError = null;
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
            {
                DraftSaveError = $"Could not save query drafts. {Error.Message}";
            }
            if (PreviousError != DraftSaveError)
            {
                UpdateActivity();
            }
        }
    }

    private void CanSaveQueryFile(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = WorkspaceIdle && ActiveQuery is not null;

    private async void OpenQueryFileAsync(object Sender, ExecutedRoutedEventArgs E)
    {
        if (!WorkspaceIdle)
        {
            return;
        }

        var Dialog = new OpenFileDialog
        {
            Filter = QueryOpenFilter(),
            Multiselect = true
        };
        if (Dialog.ShowDialog(this) == true)
        {
            await OpenQueryFilesAsync(Dialog.FileNames);
        }
    }

    private static string QueryOpenFilter()
    {
        var Types = DatabaseProviders.All.Select(Provider => Provider.FileType).Distinct().ToArray();
        string Patterns = string.Join(";", Types.Select(Type => Type.Pattern));
        return $"Query files ({Patterns})|{Patterns}|" + string.Join("|", Types.Select(Type => Type.Filter).Append(AllFilesFilter));
    }

    internal async Task OpenQueryFilesAsync(IReadOnlyList<string> Paths)
    {
        await RunOperationAsync(null, "Opening query files…", async Token =>
        {
            var Errors = new List<string>();
            var Server = CurrentServer;
            foreach (string FilePath in Paths)
            {
                try
                {
                    string FullPath = Path.GetFullPath(FilePath);
                    var Existing = WorkspaceTabs.FirstOrDefault(Tab => Tab.Content is QueryPane Query && IsDocumentPath(Query, FullPath));
                    if (Existing is not null)
                    {
                        QueryTabs.SelectedItem = Existing;
                        continue;
                    }

                    var Opened = await Task.Run(() => SqlQueryFile.ReadAsync(FullPath, Token), Token);
                    var Matching = DatabaseProviders.All.Where(Provider => FullPath.EndsWith(Provider.FileType.Extension,
                        StringComparison.OrdinalIgnoreCase)).OrderByDescending(Provider => Provider.FileType.Extension.Length).FirstOrDefault();
                    var FileType = Matching?.FileType ?? QueryFileType.Sql;
                    var Target = Server?.Provider.FileType == FileType ? Server : null;
                    var Engine = Target?.Engine ?? (ActiveQuery is { } Query && Query.Provider.FileType == FileType
                        ? Query.Engine : Matching?.Engine ?? DatabaseProviders.DefaultEngine);
                    AddQuery(new QueryDraft(Guid.NewGuid(), ++QueryNumber, Opened.Sql, Opened.File, Engine: Engine), Server: Target);
                }
                catch (Exception Error) when (IsQueryFileError(Error))
                {
                    Errors.Add($"{Path.GetFileName(FilePath)}{Environment.NewLine}{Error.Message}");
                }
            }

            WorkspaceActivity = Errors.Count == 0 ? "Ready" : "Could not open query files";
            if (Errors.Count > 0)
            {
                MessageBox.Show(this, string.Join(Environment.NewLine + Environment.NewLine, Errors), "Could not open query files",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            ActiveQuery?.Editor.Focus();
        });
    }

    private async void OnSaveQueryFileAsync(object Sender, ExecutedRoutedEventArgs E)
    {
        if (WorkspaceIdle && ActiveQuery is { } Query)
        {
            bool SaveAs = E.Command == SaveQueryFileAsCommand || Query.DocumentFile is null;
            if (ChooseSavePath(Query, SaveAs) is { } Path)
            {
                await SaveQueryFileAsync(Query, Path, SaveAs);
            }
        }
    }

    internal Task SaveQueryFileAsync(QueryPane Query, string Path, bool SaveAs = false) =>
        RunOperationAsync(null, "Saving query file…", async Token =>
        {
            bool Saved = await TrySaveQueryFileAsync(Query, Path, SaveAs, Token);
            WorkspaceActivity = Saved ? "Query file saved" : "Could not save query file";
        }, CanCancel: false);

    private string? ChooseSavePath(QueryPane Query, bool SaveAs)
    {
        if (!SaveAs)
        {
            return Query.DocumentFile?.Path;
        }

        var FileType = Query.Provider.FileType;
        var Dialog = new SaveFileDialog
        {
            Filter = FileType.Filter + "|" + AllFilesFilter,
            DefaultExt = FileType.Extension,
            FileName = Query.DocumentFile is null ? Query.DefaultDocumentName + FileType.Extension : Query.DefaultDocumentName,
            InitialDirectory = Query.DocumentFile is { } File ? Path.GetDirectoryName(File.Path) : null
        };
        return Dialog.ShowDialog(this) == true ? Dialog.FileName : null;
    }

    private async Task<bool> TrySaveQueryFileAsync(QueryPane Query, string FilePath, bool SaveAs, CancellationToken Token)
    {
        try
        {
            string FullPath = Path.GetFullPath(FilePath);
            if (Queries.Any(Other => !ReferenceEquals(Other, Query) && IsDocumentPath(Other, FullPath)))
            {
                throw new IOException("This query file is already open in another tab.");
            }
            string Sql = Query.SqlText;
            var Original = !SaveAs && IsDocumentPath(Query, FullPath) ? Query.DocumentFile : null;
            var Saved = await Task.Run(() => SqlQueryFile.SaveAsync(FullPath, Sql, Original, Token), Token);
            Query.MarkFileSaved(Saved, Sql);
            return true;
        }
        catch (Exception Error) when (IsQueryFileError(Error))
        {
            MessageBox.Show(this, Error.Message, "Could not save query file", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private async Task<bool> ConfirmCloseQueryDocumentsAsync(QueryPane[] Queries, CancellationToken Token)
    {
        foreach (var Query in Queries.Where(Query => Query.HasUnsavedSql))
        {
            var Decision = RequestCloseDocumentConfirmation(Query.DocumentName);
            if (Decision == MessageBoxResult.Cancel)
            {
                return false;
            }
            if (Decision == MessageBoxResult.Yes)
            {
                bool SaveAs = Query.DocumentFile is null;
                string? Path = ChooseSavePath(Query, SaveAs);
                if (Path is null || !await TrySaveQueryFileAsync(Query, Path, SaveAs, Token))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private MessageBoxResult ConfirmCloseQueryDocument(string Name) =>
        MessageBox.Show(this, $"Save changes to {Name} before closing the tab?", "Unsaved query",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);

    private static bool IsDocumentPath(QueryPane Query, string Path) =>
        string.Equals(Query.DocumentFile?.Path, Path, StringComparison.OrdinalIgnoreCase);

    private static bool IsQueryFileError(Exception Error) =>
        Error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
