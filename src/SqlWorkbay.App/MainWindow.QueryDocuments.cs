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
    public static RoutedUICommand OpenQueryFileCommand { get; } = new("Open SQL File", nameof(OpenQueryFileCommand), typeof(MainWindow));
    public static RoutedUICommand SaveQueryFileCommand { get; } = new("Save SQL File", nameof(SaveQueryFileCommand), typeof(MainWindow));
    public static RoutedUICommand SaveQueryFileAsCommand { get; } = new("Save SQL File As", nameof(SaveQueryFileAsCommand), typeof(MainWindow));

    private const string SqlFileFilter = "SQL files (*.sql)|*.sql|All files (*.*)|*.*";
    internal const string MySqlSample = "SELECT VERSION() AS mysql_version, DATABASE() AS current_database;";
    internal const string SqlServerSample = "SELECT @@VERSION AS sql_server_version, DB_NAME() AS current_database;";
    private readonly QueryDraftStore _draftStore;
    private readonly Func<string, MessageBoxResult> _confirmCloseQueryDocument;
    private readonly DispatcherTimer _draftDebounce = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
    private bool _trackDrafts;
    private long _draftRevision;
    private long _submittedDraftRevision;
    private long _savedDraftRevision;
    private (long Revision, QueryWorkspace Workspace)? _nextCheckpoint;
    private Task _draftWrites = Task.CompletedTask;
    private string? _draftSaveError;

    private void RestoreQueryDocuments()
    {
        QueryWorkspace? workspace = null;
        string? error;
        try
        {
            workspace = _draftStore.Load();
            error = _draftStore.ReadError;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = exception.Message;
        }

        if (workspace is null)
        {
            var engine = _lastConnection?.Engine ?? DatabaseEngine.MySql;
            AddQuery(new QueryDraft(Guid.NewGuid(), ++_queryNumber, DatabaseProviders.Get(engine).Sample,
                Engine: engine));
        }
        else
        {
            _startupConnections = workspace.ConnectedServers;
            _queryNumber = workspace.Documents.Select(document => document.Number).DefaultIfEmpty().Max();
            var tabNumbers = new HashSet<int>();
            foreach (var document in workspace.Documents)
            {
                var draft = tabNumbers.Add(document.Number) ? document : document with { Number = ++_queryNumber };
                AddQuery(draft, activate: false);
            }

            var preferred = _workspaceTabs.FirstOrDefault(tab => tab.Content is QueryPane query &&
                query.DocumentId == workspace.ActiveDocument);
            QueryTabs.SelectedItem = preferred ?? _workspaceTabs.FirstOrDefault();
        }

        if (error is not null)
        {
            ReportStartupIssue("Query draft recovery failed", error);
        }
        _draftDebounce.Tick += (_, _) => SaveQueryDraftsAsync();
        _trackDrafts = true;
    }

    private void ReportStartupIssue(string activity, string message)
    {
        if (ActiveQuery is { } query)
        {
            Report(query, activity, message, showMessages: true);
        }
        else
        {
            _workspaceActivity = $"{activity}. {message}";
        }
    }

    private static void UpdateQueryDocumentCaption(WorkspaceTabItem tab, QueryPane query)
    {
        tab.Header = query.DocumentChangedSinceSave ? $"{query.DocumentName} *" : query.DocumentName;
        tab.IsPinned = query.IsPinned;
        tab.ToolTip = query.DocumentFile is { } file
            ? query.DocumentTitle is { } title ? $"{title}{Environment.NewLine}{file.Path}" : file.Path
            : query.DocumentName;
        if (query.TargetLabel is { } target)
        {
            tab.ToolTip += $"{Environment.NewLine}{query.EngineName} · {target}";
        }
    }

    private void QueueDraftCheckpoint()
    {
        if (_trackDrafts)
        {
            _draftRevision++;
            _draftDebounce.Stop();
            if (!_closing)
            {
                _draftDebounce.Start();
            }
        }
    }

    private Task SaveQueryDraftsAsync()
    {
        _draftDebounce.Stop();
        if (_draftRevision == _savedDraftRevision ||
            (!_draftWrites.IsCompleted && _draftRevision == _submittedDraftRevision))
        {
            return _draftWrites;
        }

        var documents = new List<QueryDraft>();
        foreach (var tab in _workspaceTabs.OfType<WorkspaceTabItem>())
        {
            if (tab.Content is QueryPane query)
            {
                documents.Add(query.CaptureDraft());
                UpdateQueryDocumentCaption(tab, query);
            }
        }
        _submittedDraftRevision = _draftRevision;
        _nextCheckpoint = (_draftRevision, new QueryWorkspace(ActiveQuery?.DocumentId, documents.ToArray(),
            ConnectedServers: _servers.Select(server => server.Preferences).ToArray()));
        if (_draftWrites.IsCompleted)
        {
            _draftWrites = WriteDraftCheckpointsAsync();
        }
        return _draftWrites;
    }

    private async Task WriteDraftCheckpointsAsync()
    {
        while (_nextCheckpoint is { } next)
        {
            _nextCheckpoint = null;
            string? previousError = _draftSaveError;
            try
            {
                await Task.Run(() => _draftStore.SaveAsync(next.Workspace));
                _savedDraftRevision = next.Revision;
                _draftSaveError = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                _draftSaveError = $"Could not save query drafts. {exception.Message}";
            }
            if (previousError != _draftSaveError)
            {
                UpdateActivity();
            }
        }
    }

    private void CanSaveQueryFile(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = WorkspaceIdle && ActiveQuery is not null;

    private async void OpenQueryFile(object sender, ExecutedRoutedEventArgs e)
    {
        if (!WorkspaceIdle)
        {
            return;
        }

        var dialog = new OpenFileDialog { Filter = SqlFileFilter, Multiselect = true };
        if (dialog.ShowDialog(this) == true)
        {
            await OpenQueryFilesAsync(dialog.FileNames);
        }
    }

    internal async Task OpenQueryFilesAsync(IReadOnlyList<string> paths)
    {
        await RunOperationAsync(null, "Opening SQL files…", async token =>
        {
            var errors = new List<string>();
            foreach (string path in paths)
            {
                try
                {
                    string fullPath = Path.GetFullPath(path);
                    var existing = _workspaceTabs.FirstOrDefault(tab => tab.Content is QueryPane query && IsDocumentPath(query, fullPath));
                    if (existing is not null)
                    {
                        QueryTabs.SelectedItem = existing;
                        continue;
                    }

                    var opened = await Task.Run(() => SqlQueryFile.ReadAsync(fullPath, token), token);
                    AddQuery(opened.Sql, file: opened.File);
                }
                catch (Exception exception) when (IsQueryFileError(exception))
                {
                    errors.Add($"{Path.GetFileName(path)}{Environment.NewLine}{exception.Message}");
                }
            }

            _workspaceActivity = errors.Count == 0 ? "Ready" : "Could not open SQL files";
            if (errors.Count > 0)
            {
                MessageBox.Show(this, string.Join(Environment.NewLine + Environment.NewLine, errors), "Could not open SQL files",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            ActiveQuery?.Editor.Focus();
        });
    }

    private async void SaveQueryFile(object sender, ExecutedRoutedEventArgs e)
    {
        if (WorkspaceIdle && ActiveQuery is { } query)
        {
            bool saveAs = e.Command == SaveQueryFileAsCommand || query.DocumentFile is null;
            if (ChooseSavePath(query, saveAs) is { } path)
            {
                await SaveQueryFileAsync(query, path, saveAs);
            }
        }
    }

    internal Task SaveQueryFileAsync(QueryPane query, string path, bool saveAs = false) =>
        RunOperationAsync(null, "Saving SQL file…", async token =>
        {
            bool saved = await TrySaveQueryFileAsync(query, path, saveAs, token);
            _workspaceActivity = saved ? "SQL file saved" : "Could not save SQL file";
        }, canCancel: false);

    private string? ChooseSavePath(QueryPane query, bool saveAs)
    {
        if (!saveAs)
        {
            return query.DocumentFile?.Path;
        }

        var dialog = new SaveFileDialog
        {
            Filter = SqlFileFilter,
            DefaultExt = ".sql",
            FileName = query.DocumentFile is null ? $"{query.DefaultDocumentName}.sql" : query.DefaultDocumentName,
            InitialDirectory = query.DocumentFile is { } file ? Path.GetDirectoryName(file.Path) : null
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private async Task<bool> TrySaveQueryFileAsync(QueryPane query, string path, bool saveAs, CancellationToken token)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            if (Queries.Any(other => !ReferenceEquals(other, query) && IsDocumentPath(other, fullPath)))
            {
                throw new IOException("This SQL file is already open in another tab.");
            }
            string sql = query.Editor.Text;
            var original = !saveAs && IsDocumentPath(query, fullPath) ? query.DocumentFile : null;
            var saved = await Task.Run(() => SqlQueryFile.SaveAsync(fullPath, sql, original, token), token);
            query.MarkFileSaved(saved, sql);
            return true;
        }
        catch (Exception exception) when (IsQueryFileError(exception))
        {
            MessageBox.Show(this, exception.Message, "Could not save SQL file", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private async Task<bool> ConfirmCloseQueryDocumentsAsync(QueryPane[] queries, CancellationToken token)
    {
        foreach (var query in queries.Where(query => query.HasUnsavedSql))
        {
            var decision = _confirmCloseQueryDocument(query.DocumentName);
            if (decision == MessageBoxResult.Cancel)
            {
                return false;
            }
            if (decision == MessageBoxResult.Yes)
            {
                bool saveAs = query.DocumentFile is null;
                string? path = ChooseSavePath(query, saveAs);
                if (path is null || !await TrySaveQueryFileAsync(query, path, saveAs, token))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private MessageBoxResult ConfirmCloseQueryDocument(string name) =>
        MessageBox.Show(this, $"Save changes to {name} before closing the tab?", "Unsaved SQL",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);

    private static bool IsDocumentPath(QueryPane query, string path) =>
        string.Equals(query.DocumentFile?.Path, path, StringComparison.OrdinalIgnoreCase);

    private static bool IsQueryFileError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
