using System.IO;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class QueryPane
{
    private string? SavedSql;

    internal Guid DocumentId { get; }
    internal int DocumentNumber { get; }
    internal SqlFileReference? DocumentFile { get; private set; }
    internal string DefaultDocumentName => DocumentFile is { } File ? Path.GetFileName(File.Path) : $"Query {DocumentNumber}";
    internal string DocumentName => DocumentTitle ?? DefaultDocumentName;
    internal string? DocumentTitle { get; private set; }
    internal bool IsPinned { get; private set; }
    internal bool DocumentChangedSinceSave { get; private set; }
    internal bool HasUnsavedSql => Editor.Text != SavedSql;
    internal event Action? DocumentChanged;

    internal WorkbayServer? Server { get; private set; }
    internal DatabaseEngine Engine { get; private set; }
    internal string EngineName => DatabaseProviders.NameFor(Engine);
    internal Guid? ProfileId { get; private set; }
    internal string? Target { get; private set; }
    internal string? TargetLabel => DatabaseProviders.Get(Engine).UsesConnectionString
        ? Server?.TargetName ?? DisconnectedConnection?.TargetName ??
            (Target is null ? null : DatabaseProviders.Get(Engine).ConnectionStringTargetName)
        : Target;
    internal ConnectionPreferences? DisconnectedConnection { get; private set; }

    internal void RestoreContext(QueryDraft Draft)
    {
        Engine = Draft.Engine;
        ProfileId = Draft.ProfileId;
        Target = Draft.Target;
        Editor.Engine = Engine;
    }

    internal void AttachServer(WorkbayServer TargetServer)
    {
        if (Target is null && DocumentFile is null && !HasUnsavedSql && Engine != TargetServer.Engine &&
            Editor.Text == DatabaseProviders.Get(Engine).Sample)
        {
            Editor.Text = TargetServer.Provider.Sample;
            SavedSql = Editor.Text;
            DocumentChangedSinceSave = false;
        }
        Server = TargetServer;
        DisconnectedConnection = null;
        Engine = TargetServer.Engine;
        ProfileId = TargetServer.Preferences.ProfileId;
        Target = TargetServer.Preferences.Endpoint;
        Editor.Engine = Engine;
        Editor.QuoteIdentifier = TargetServer.Quote;
        DocumentChanged?.Invoke();
    }

    internal void DetachServer()
    {
        if (Server is { } TargetServer)
        {
            DisconnectedConnection = TargetServer.Preferences with { Database = Database ?? "" };
        }
        Server = null;
        Editor.QuoteIdentifier = null;
        Database = null;
        DocumentChanged?.Invoke();
    }

    internal QueryDraft CaptureDraft()
    {
        string Sql = Editor.Text;
        DocumentChangedSinceSave = Sql != SavedSql;
        return new QueryDraft(DocumentId, DocumentNumber, Sql, DocumentFile, DocumentChangedSinceSave, DocumentTitle, IsPinned,
            Engine, ProfileId, Target, Database);
    }

    internal void RenameDocument(string? Title)
    {
        string? Normalized = Title?.Trim();
        if (string.IsNullOrEmpty(Normalized) || Normalized == DefaultDocumentName)
        {
            Normalized = null;
        }
        if (DocumentTitle != Normalized)
        {
            DocumentTitle = Normalized;
            DocumentChanged?.Invoke();
        }
    }

    internal void SetPinned(bool Pinned)
    {
        IsPinned = Pinned;
        DocumentChanged?.Invoke();
    }

    internal void MarkFileSaved(SqlFileReference File, string Sql)
    {
        DocumentFile = File;
        SavedSql = Sql;
        DocumentChangedSinceSave = HasUnsavedSql;
        DocumentChanged?.Invoke();
    }
}
