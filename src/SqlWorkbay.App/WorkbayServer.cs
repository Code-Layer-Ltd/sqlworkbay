using System.Windows.Controls;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

internal sealed record ConnectionRequest(ConnectionPreferences Preferences, string Secret)
{
    public override string ToString() => $"Connection request for {Preferences.EngineName}";
}

internal sealed partial class WorkbayServer
{
    internal DatabaseConnection Connection { get; }
    internal DatabaseProvider Provider { get; }
    internal WorkbayServer(ConnectionRequest Request)
    {
        Preferences = Request.Preferences;
        Provider = DatabaseProviders.Get(Preferences.Engine);
        Connection = Provider.CreateConnection(Request);
    }

    internal ConnectionPreferences Preferences { get; }
    internal DatabaseEngine Engine => Preferences.Engine;
    internal string Name => Provider.Name;
    internal string Version { get; set; } = "";
    internal string? Database { get; set; }
    internal string TargetName => Provider.UsesConnectionString && Preferences.Name is null && Database is { Length: > 0 } TargetDatabase
        ? TargetDatabase : Preferences.TargetName;
    internal string ConnectionLabel => Provider.UsesConnectionString ? TargetName :
        Preferences.ConnectionLabel(Preferences.IntegratedSecurity ? Environment.UserName : Preferences.User);
    internal MySqlCatalog? MySql => (Connection as MySqlDatabaseConnection)?.Catalog;
    internal SqlServerCatalog? SqlServer => (Connection as SqlServerDatabaseConnection)?.Catalog;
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

    internal Task<IDatabaseSession> ConnectAsync(string? TargetDatabase, CancellationToken Token) =>
        Connection.ConnectAsync(TargetDatabase ?? Database, Token);

    internal Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) =>
        Connection.ListDatabasesAsync(Token);

    internal Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Connection.ListObjectsAsync(Database, Token);

    internal Task<IReadOnlyList<DatabaseObject>> ListRoutinesAsync(string Database, string Schema, DatabaseObjectKind Kind,
        CancellationToken Token) =>
        MySql?.ListRoutinesAsync(Schema, Kind, Token) ?? SqlServer!.ListRoutinesAsync(Database, Schema, Kind, Token);

    internal Task<RoutineDefinition> ReadRoutineDefinitionAsync(DatabaseObject Routine, bool ScriptChanges, CancellationToken Token) =>
        MySql?.ReadRoutineDefinitionAsync(Routine, ScriptChanges, Token) ??
        SqlServer!.ReadRoutineDefinitionAsync(Routine, ScriptChanges, Token);

    internal Task<RoutineDependencies> ReadRoutineDependenciesAsync(DatabaseObject Routine, CancellationToken Token) =>
        MySql?.ReadRoutineDependenciesAsync(Routine, Token) ?? SqlServer!.ReadRoutineDependenciesAsync(Routine, Token);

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

    internal async Task<ProcessSnapshot> ListProcessesAsync(CancellationToken Token)
    {
        if (MySql is { } Mysql)
        {
            var Processes = await Mysql.ListProcessesAsync(Token).ConfigureAwait(false);
            return new ProcessSnapshot(Processes.Select(Process => new ServerProcess(Process.Id, Process.User,
                Process.Host, Process.Database, Process.Command, Process.Seconds, Process.State, Process.Statement)).ToArray());
        }
        return await SqlServer!.ListProcessesAsync(Token).ConfigureAwait(false);
    }

    internal Func<ProfileMode, string?, CancellationToken, Task<ProfileSnapshot>> CreateProfiler()
    {
        if (Connection is MySqlDatabaseConnection Mysql)
        {
            var Profiler = new MySqlQueryProfiler(Mysql.Options);
            return async (Mode, _, Token) =>
            {
                var Snapshot = await Profiler.ReadAsync((MySqlProfilerMode)Mode, Token).ConfigureAwait(false);
                return new ProfileSnapshot(Snapshot.Rows.Select(Row => new ProfileRow(Row.Key, Row.Database,
                    Row.Statement, Row.ThreadId, Row.Executions, Row.TotalMilliseconds, Row.AverageMilliseconds,
                    Row.RowsExamined, Row.RowsSent, Row.RowsAffected, Row.Errors, Row.ErrorMessage)).ToArray(),
                    Snapshot.Source, Snapshot.UnavailableReason);
            };
        }
        return Connection is SqlServerDatabaseConnection SqlServer ? new SqlServerProfiler(SqlServer.Options).ReadAsync :
            throw new NotSupportedException($"{Name} does not expose a query profiler.");
    }

    internal string Quote(string Part) => Connection.QuoteIdentifier(Part) ?? Provider.Dialect.Quote(Part);

    internal string QualifiedName(DatabaseObject Item) => Connection.QualifiedName(Item) ?? Provider.Dialect.QualifiedName(Item);

    internal string Preview(DatabaseObject Item) => Provider.Dialect.Preview?.Invoke(Item) ?? $"SELECT * FROM {QualifiedName(Item)};";
}
