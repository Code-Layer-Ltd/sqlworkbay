using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed class WorkbayServer
{
    internal DatabaseConnection Connection { get; }
    internal DatabaseProvider Provider { get; }
    internal WorkbayServer(ConnectionRequest Request)
    {
        Preferences = Request.Preferences;
        var EngineProvider = DatabaseProviders.Get(Preferences.Engine);
        Provider = Preferences.ReadOnly ? EngineProvider.RestrictWriteFeatures() : EngineProvider;
        Connection = Provider.CreateConnection(Request);
    }

    internal ConnectionPreferences Preferences { get; private set; }
    internal DatabaseEngine Engine => Preferences.Engine;
    internal string Name => Provider.Name;
    internal string Version { get; set; } = "";
    internal string? Database { get; set; }
    internal string TargetName => Provider.UsesConnectionString && Preferences.Name is null && Database is { Length: > 0 } TargetDatabase
        ? TargetDatabase : Preferences.TargetName;
    internal string AccessModeLabel => Preferences.ReadOnly ? " · Read-only" : "";
    internal string ConnectionLabel => (Provider.UsesConnectionString ? TargetName :
        Preferences.ConnectionLabel(Preferences.IntegratedSecurity ? Environment.UserName : Preferences.User)) + AccessModeLabel;
    internal ExplorerNode? Root { get; set; }
    internal Dictionary<string, ExplorerNode> DatabaseNodes { get; } = new(StringComparer.Ordinal);
    internal CancellationTokenSource? ExplorerLifetime { get; set; }
    internal SqlCompletionCatalog? Completion { get; set; }
    internal TabItem? ProcessTab { get; set; }
    internal TabItem? ProfilerTab { get; set; }
    internal Dictionary<DatabaseObject, TabItem> DesignerTabs { get; } = [];

    internal bool Supports(DatabaseFeatures Features) => Provider.Supports(Features);
    internal string NameWithVersion(string? ServerVersion) => string.IsNullOrEmpty(ServerVersion) ? Name : $"{Name} {ServerVersion}";
    internal void DisposeConnection() => (Connection as IDisposable)?.Dispose();

    internal void ApplyProfileDetails(ConnectionPreferences Updated)
    {
        if (Preferences != Updated)
        {
            Preferences = Updated;
            Root?.ApplyRename($"{Name} · {TargetName}{AccessModeLabel}");
        }
    }

    internal Task<IDatabaseSession> ConnectAsync(string? TargetDatabase, CancellationToken Token) =>
        Connection.ConnectAsync(TargetDatabase ?? Database, Token);

    internal Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) =>
        Connection.ListDatabasesAsync(Token);

    internal Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Connection.ListObjectsAsync(Database, Token);

    internal Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject Table, CatalogPart Part, CancellationToken Token) =>
        Table.Kind == DatabaseObjectKind.View && Part == CatalogPart.Columns ? Connection.ListColumnMembersAsync(Table, Token) :
            Connection.ListTableMembersAsync(Table, Part, Token);

    internal IReadOnlyList<CatalogPart> TableParts(DatabaseObjectKind Kind)
    {
        if (Kind == DatabaseObjectKind.Collection)
        {
            return [];
        }
        if (Kind == DatabaseObjectKind.View)
        {
            return [CatalogPart.Columns];
        }
        return Supports(DatabaseFeatures.TableDetails) ? Enum.GetValues<CatalogPart>() :
            Supports(DatabaseFeatures.Indexes) ? [CatalogPart.Columns, CatalogPart.Indexes] : [CatalogPart.Columns];
    }

    internal string Quote(string Part) => Connection.QuoteIdentifier(Part) ?? Provider.Dialect.Quote(Part);

    internal string QualifiedName(DatabaseObject Item) => Connection.QualifiedName(Item) ?? Provider.Dialect.QualifiedName(Item);

    internal string Preview(DatabaseObject Item) => Provider.Preview(Item, QualifiedName);
}
