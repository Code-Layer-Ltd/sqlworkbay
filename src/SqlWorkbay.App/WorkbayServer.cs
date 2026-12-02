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
    internal WorkbayServer(ConnectionRequest request)
    {
        Preferences = request.Preferences;
        Provider = DatabaseProviders.Get(Preferences.Engine);
        Connection = Provider.CreateConnection(request);
    }

    internal ConnectionPreferences Preferences { get; }
    internal DatabaseEngine Engine => Preferences.Engine;
    internal string Name => Provider.Name;
    internal string Version { get; set; } = "";
    internal string? Database { get; set; }
    internal string TargetName => Provider.UsesConnectionString && Preferences.Name is null && Database is { Length: > 0 } database
        ? database : Preferences.TargetName;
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

    internal bool Supports(DatabaseFeatures features) => Provider.Supports(features);

    internal Task<IDatabaseSession> ConnectAsync(string? database, CancellationToken token) =>
        Connection.ConnectAsync(database ?? Database, token);

    internal Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token) =>
        Connection.ListDatabasesAsync(token);

    internal Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token) =>
        Connection.ListObjectsAsync(database, token);

    internal Task<IReadOnlyList<DatabaseObject>> ListRoutinesAsync(string database, string schema, DatabaseObjectKind kind,
        CancellationToken token) =>
        MySql?.ListRoutinesAsync(schema, kind, token) ?? SqlServer!.ListRoutinesAsync(database, schema, kind, token);

    internal Task<RoutineDefinition> ReadRoutineDefinitionAsync(DatabaseObject routine, bool scriptChanges, CancellationToken token) =>
        MySql?.ReadRoutineDefinitionAsync(routine, scriptChanges, token) ??
        SqlServer!.ReadRoutineDefinitionAsync(routine, scriptChanges, token);

    internal Task<RoutineDependencies> ReadRoutineDependenciesAsync(DatabaseObject routine, CancellationToken token) =>
        MySql?.ReadRoutineDependenciesAsync(routine, token) ?? SqlServer!.ReadRoutineDependenciesAsync(routine, token);

    internal Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject table, CatalogPart part, CancellationToken token) =>
        table.Kind == DatabaseObjectKind.View && part == CatalogPart.Columns ? Connection.ListColumnMembersAsync(table, token) :
            Connection.ListTableMembersAsync(table, part, token);

    internal IReadOnlyList<CatalogPart> TableParts(DatabaseObjectKind kind)
    {
        if (kind == DatabaseObjectKind.View)
        {
            return [CatalogPart.Columns];
        }
        return Supports(DatabaseFeatures.TableDetails) ? Enum.GetValues<CatalogPart>() :
            Supports(DatabaseFeatures.Indexes) ? [CatalogPart.Columns, CatalogPart.Indexes] : [CatalogPart.Columns];
    }

    internal async Task<ProcessSnapshot> ListProcessesAsync(CancellationToken token)
    {
        if (MySql is { } mysql)
        {
            var processes = await mysql.ListProcessesAsync(token).ConfigureAwait(false);
            return new ProcessSnapshot(processes.Select(process => new ServerProcess(process.Id, process.User,
                process.Host, process.Database, process.Command, process.Seconds, process.State, process.Statement)).ToArray());
        }
        return await SqlServer!.ListProcessesAsync(token).ConfigureAwait(false);
    }

    internal Func<ProfileMode, string?, CancellationToken, Task<ProfileSnapshot>> CreateProfiler()
    {
        if (Connection is MySqlDatabaseConnection mysql)
        {
            var profiler = new MySqlQueryProfiler(mysql.Options);
            return async (mode, _, token) =>
            {
                var snapshot = await profiler.ReadAsync((MySqlProfilerMode)mode, token).ConfigureAwait(false);
                return new ProfileSnapshot(snapshot.Rows.Select(row => new ProfileRow(row.Key, row.Database,
                    row.Statement, row.ThreadId, row.Executions, row.TotalMilliseconds, row.AverageMilliseconds,
                    row.RowsExamined, row.RowsSent, row.RowsAffected, row.Errors, row.ErrorMessage)).ToArray(),
                    snapshot.Source, snapshot.UnavailableReason);
            };
        }
        return Connection is SqlServerDatabaseConnection sqlServer ? new SqlServerProfiler(sqlServer.Options).ReadAsync :
            throw new NotSupportedException($"{Name} does not expose a query profiler.");
    }

    internal string Quote(string part) => Connection.QuoteIdentifier(part) ?? Provider.Dialect.Quote(part);

    internal string QualifiedName(DatabaseObject item) => Connection.QualifiedName(item) ?? Provider.Dialect.QualifiedName(item);

    internal string Preview(DatabaseObject item) => Provider.Dialect.Preview?.Invoke(item) ?? $"SELECT * FROM {QualifiedName(item)};";
}
