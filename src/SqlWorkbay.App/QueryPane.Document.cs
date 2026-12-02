using System.IO;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class QueryPane
{
    private string? _savedSql;

    internal Guid DocumentId { get; }
    internal int DocumentNumber { get; }
    internal SqlFileReference? DocumentFile { get; private set; }
    internal string DefaultDocumentName => DocumentFile is { } file ? Path.GetFileName(file.Path) : $"Query {DocumentNumber}";
    internal string DocumentName => DocumentTitle ?? DefaultDocumentName;
    internal string? DocumentTitle { get; private set; }
    internal bool IsPinned { get; private set; }
    internal bool DocumentChangedSinceSave { get; private set; }
    internal bool HasUnsavedSql => Editor.Text != _savedSql;
    internal event Action? DocumentChanged;

    internal WorkbayServer? Server { get; private set; }
    internal DatabaseEngine Engine { get; private set; }
    internal string EngineName => DatabaseProviders.NameFor(Engine);
    internal Guid? ProfileId { get; private set; }
    internal string? Target { get; private set; }
    internal string? TargetLabel => DatabaseProviders.Get(Engine).UsesConnectionString
        ? Server?.TargetName ?? DisconnectedConnection?.TargetName ?? (Target is null ? null : "Driver connection")
        : Target;
    internal ConnectionPreferences? DisconnectedConnection { get; private set; }

    internal void RestoreContext(QueryDraft draft)
    {
        Engine = draft.Engine;
        ProfileId = draft.ProfileId;
        Target = draft.Target;
        Editor.Engine = Engine;
    }

    internal void AttachServer(WorkbayServer server)
    {
        if (Target is null && DocumentFile is null && !HasUnsavedSql && Engine != server.Engine &&
            Editor.Text == DatabaseProviders.Get(Engine).Sample)
        {
            Editor.Text = server.Provider.Sample;
            _savedSql = Editor.Text;
            DocumentChangedSinceSave = false;
        }
        Server = server;
        DisconnectedConnection = null;
        Engine = server.Engine;
        ProfileId = server.Preferences.ProfileId;
        Target = server.Preferences.Endpoint;
        Editor.Engine = Engine;
        Editor.QuoteIdentifier = server.Quote;
        DocumentChanged?.Invoke();
    }

    internal void DetachServer()
    {
        if (Server is { } server)
        {
            DisconnectedConnection = server.Preferences with { Database = Database ?? "" };
        }
        Server = null;
        Editor.QuoteIdentifier = null;
        Database = null;
        DocumentChanged?.Invoke();
    }

    internal QueryDraft CaptureDraft()
    {
        string sql = Editor.Text;
        DocumentChangedSinceSave = sql != _savedSql;
        return new QueryDraft(DocumentId, DocumentNumber, sql, DocumentFile, DocumentChangedSinceSave, DocumentTitle, IsPinned,
            Engine, ProfileId, Target, Database);
    }

    internal void RenameDocument(string? title)
    {
        string? normalized = title?.Trim();
        if (string.IsNullOrEmpty(normalized) || normalized == DefaultDocumentName)
        {
            normalized = null;
        }
        if (DocumentTitle != normalized)
        {
            DocumentTitle = normalized;
            DocumentChanged?.Invoke();
        }
    }

    internal void SetPinned(bool pinned)
    {
        IsPinned = pinned;
        DocumentChanged?.Invoke();
    }

    internal void MarkFileSaved(SqlFileReference file, string sql)
    {
        DocumentFile = file;
        _savedSql = sql;
        DocumentChangedSinceSave = HasUnsavedSql;
        DocumentChanged?.Invoke();
    }
}
