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
    internal bool HasUnsavedSql => SqlText != SavedSql;
    internal event Action? DocumentChanged;

    internal WorkbayServer? Server
    {
        get;
        private set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                ExecutionContextRevision++;
                EditorControl?.RefreshTableDiagnostics();
            }
        }
    }
    internal DatabaseEngine Engine { get; private set; }
    internal DatabaseProvider Provider => Server?.Provider ?? DatabaseProviders.Get(Engine);
    internal string EngineName => Provider.Name;
    internal Guid? ProfileId { get; private set; }
    internal string? Target { get; private set; }
    internal bool RequireConnectionSelection { get; private set; }
    internal string? ConnectionIdentity { get; private set; }
    internal string? TargetLabel => Provider.UsesConnectionString
        ? Server?.TargetName ?? DisconnectedConnection?.TargetName ??
            (Target is null ? null : Provider.ConnectionStringTargetName)
        : Target;
    internal ConnectionPreferences? DisconnectedConnection { get; private set; }

    internal void AttachServer(WorkbayServer TargetServer)
    {
        if (Target is null && DocumentFile is null && !HasUnsavedSql && Engine != TargetServer.Engine &&
            SqlText == Provider.Sample)
        {
            if (PendingSql is not null)
            {
                PendingSql = TargetServer.Provider.Sample;
            }
            else
            {
                EditorControl.Text = TargetServer.Provider.Sample;
            }
            SavedSql = SqlText;
            DocumentChangedSinceSave = false;
        }
        Server = TargetServer;
        DisconnectedConnection = null;
        Engine = TargetServer.Engine;
        ProfileId = TargetServer.Preferences.ProfileId;
        Target = TargetServer.Preferences.Endpoint;
        RequireConnectionSelection = false;
        ConnectionIdentity = TargetServer.Preferences.QueryTargetFingerprint;
        if (EditorControl is { } EditorValue)
        {
            EditorValue.Engine = Engine;
            EditorValue.QuoteIdentifier = TargetServer.Quote;
        }
        DocumentChanged?.Invoke();
    }

    internal void DetachServer()
    {
        if (Server is { } TargetServer)
        {
            DisconnectedConnection = TargetServer.Preferences with { Database = Database ?? "" };
        }
        Server = null;
        if (EditorControl is { } EditorValue)
        {
            EditorValue.QuoteIdentifier = null;
        }
        Database = null;
        DocumentChanged?.Invoke();
    }

    internal void UpdateDisconnectedProfile(ConnectionPreferences Updated)
    {
        if (DisconnectedConnection != Updated)
        {
            DisconnectedConnection = Updated;
            DocumentChanged?.Invoke();
        }
    }

    internal QueryDraft CaptureDraft()
    {
        string Sql = SqlText;
        DocumentChangedSinceSave = Sql != SavedSql;
        return new QueryDraft(DocumentId, DocumentNumber, Sql, DocumentFile, DocumentChangedSinceSave, DocumentTitle, IsPinned,
            Engine, ProfileId, Target, Database, RequireConnectionSelection, ConnectionIdentity);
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
