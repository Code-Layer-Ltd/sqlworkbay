using System.Globalization;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.SqlServer;

internal sealed partial class SqlServerDatabaseConnection
{
    internal override Task<IReadOnlyList<DatabaseObject>> ListScriptObjectsAsync(string Database, string? Schema, CancellationToken Token) =>
        Catalog.ListScriptObjectsAsync(Database, Schema, Token);

    internal override Task<string> ScriptCreateAsync(DatabaseObject Item, CancellationToken Token) => Catalog.ScriptCreateAsync(Item, Token);

    internal override Task<string> ScriptIndexCreateAsync(DatabaseObject Table, CatalogMember Index, CancellationToken Token) =>
        Catalog.ScriptIndexCreateAsync(Table, Index, Token);

    internal override Task<string> ExportSchemaAsync(IReadOnlyList<DatabaseObject> Objects, CancellationToken Token) =>
        Catalog.ExportSchemaAsync(Objects, Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListRoutinesAsync(string Database, string Schema, DatabaseObjectKind Kind, CancellationToken Token) =>
        Catalog.ListRoutinesAsync(Database, Schema, Kind, Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListDatabaseRoutinesAsync(string Database, CancellationToken Token) =>
        Catalog.ListDatabaseRoutinesAsync(Database, Token);

    internal override Task<RoutineDefinition> ReadRoutineDefinitionAsync(DatabaseObject Item, bool ScriptChanges, CancellationToken Token) =>
        Catalog.ReadRoutineDefinitionAsync(Item, ScriptChanges, Token);

    internal override Task<RoutineDependencies> ReadRoutineDependenciesAsync(DatabaseObject Item, CancellationToken Token) =>
        Catalog.ReadRoutineDependenciesAsync(Item, Token);

    internal override Task<ServerHealth> ReadServerHealthAsync(CancellationToken Token) =>
        Catalog.ReadServerHealthAsync(Token);

    internal override Task<DiagnosticResult<ServerWait>> ReadServerWaitsAsync(CancellationToken Token) =>
        Catalog.ReadServerWaitsAsync(Token);

    internal override Task<DiagnosticResult<BlockingWait>> ReadBlockingAsync(CancellationToken Token) =>
        Catalog.ReadBlockingAsync(Token);

    internal override Task<DiagnosticResult<DeadlockReport>> ReadDeadlocksAsync(CancellationToken Token) =>
        Catalog.ReadDeadlocksAsync(Token);

    internal override Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? Database, int Hours, WorkloadRanking Ranking, CancellationToken Token) =>
        Catalog.ReadWorkloadAsync(Database, Hours, Ranking, Token);

    internal override Task<QueryWorkloadDetail> ReadWorkloadDetailAsync(WorkloadQuery Query, int Hours, CancellationToken Token) =>
        Catalog.ReadWorkloadDetailAsync(Query.Database!, long.Parse(Query.Key, CultureInfo.InvariantCulture), Hours, Token);

    internal override Task<DiagnosticResult<DiagnosticEventSession>> ListEventSessionsAsync(CancellationToken Token) =>
        Catalog.ListEventSessionsAsync(Token);

    internal override Task<DiagnosticResult<DiagnosticEvent>> ReadSessionEventsAsync(string Session, CancellationToken Token) =>
        Catalog.ReadSessionEventsAsync(Session, Token);

    internal override Task<DatabaseProperties> ReadDatabasePropertiesAsync(string Database, CancellationToken Token) =>
        Catalog.ReadDatabasePropertiesAsync(Database, Token);

    internal override Task<ObjectProperties> ReadObjectPropertiesAsync(DatabaseObject Item, CancellationToken Token) =>
        Catalog.ReadObjectPropertiesAsync(Item, Token);

    internal override Task<decimal> CountTableRowsAsync(DatabaseObject Table, CancellationToken Token) =>
        Catalog.CountTableRowsAsync(Table, Token);

    internal override Task<SecurityPrincipals> ListSecurityPrincipalsAsync(string? Database, CancellationToken Token) =>
        Catalog.ListSecurityPrincipalsAsync(Database, Token);

    internal override Task<SecurityDetails> ReadSecurityDetailsAsync(string? Database, SecurityPrincipal Principal, CancellationToken Token) =>
        Catalog.ReadSecurityDetailsAsync(Database, Principal, Token);

    internal override Task<IReadOnlyList<string>> ListPermissionChoicesAsync(string? Database, SecurityPermissionScope Scope, CancellationToken Token) =>
        Catalog.ListPermissionChoicesAsync(Database, Scope, Token);

    internal override Task<SecurityStatement> BuildSecurityStatementAsync(string? Database, SecurityChange Change, CancellationToken Token) =>
        Catalog.BuildSecurityStatementAsync(Database, Change, Token);

    internal override Task ExecuteSecurityStatementAsync(string? Database, SecurityStatement Statement, string? Password, CancellationToken Token) =>
        Catalog.ExecuteSecurityStatementAsync(Database, Statement, Password, Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListSecurityObjectsAsync(string Database, SecurityPermissionScope Scope, CancellationToken Token) =>
        Catalog.ListSecurityObjectsAsync(Database, Token);

    internal override Task<ProcessSnapshot> ListProcessesAsync(CancellationToken Token) =>
        Catalog.ListProcessesAsync(Token);

    internal override Task ExecuteDdlAsync(string? Database, string Sql, CancellationToken Token) =>
        Catalog.ExecuteDdlAsync(Database ?? "master", Sql, Token);

    internal override Func<ProfileMode, string?, CancellationToken, Task<ProfileSnapshot>> CreateProfiler() =>
        new SqlServerProfiler(Options).ReadAsync;

    internal override async Task<IReadOnlyList<string>> ListSecurityColumnsAsync(DatabaseObject Table, CancellationToken Token) =>
        (await Catalog.ListColumnsAsync(Table, Token).ConfigureAwait(false)).Select(Column => Column.Name).ToArray();

    internal override string CreateDatabaseSql(string Name) => SqlServerStatements.CreateDatabase(Name);
    internal override string? DropDatabaseSql(string Database) => SqlServerStatements.DropDatabase(Database);
    internal override string? RenameObjectSql(DatabaseObject Item, CatalogMember? Member, string Name) =>
        SqlServerStatements.Rename(Item, Name, Member);
    internal override string? DropObjectSql(DatabaseObject Item, CatalogMember? Member) => SqlServerStatements.Drop(Item, Member);

    internal override async Task<ITableDesign> ReadTableDesignAsync(DatabaseObject Table, CancellationToken Token) =>
        await Catalog.ReadTableDesignAsync(Table, Token).ConfigureAwait(false);
    internal override async Task<ITableDesign> ReadNewTableDesignAsync(string Database, string? Schema, CancellationToken Token) =>
        await Catalog.ReadNewTableDesignAsync(Database, Schema, Token).ConfigureAwait(false);

    internal override string TableMaintenanceSql(DatabaseObject Table, TableMaintenanceAction Action, ObjectIndex? Index) => Action switch
    {
        TableMaintenanceAction.UpdateStatistics => SqlServerCatalog.UpdateStatisticsSql(Table),
        TableMaintenanceAction.ReorganizeIndex or TableMaintenanceAction.RebuildIndex when Index is not null =>
            SqlServerCatalog.IndexMaintenanceSql(Table, Index, Rebuild: Action == TableMaintenanceAction.RebuildIndex),
        _ => throw new ArgumentException("Choose a maintenance action and its target.", nameof(Action))
    };

    internal override Task<TableMaintenanceResult> RunTableMaintenanceAsync(
        DatabaseObject Table, TableMaintenanceAction Action, ObjectIndex? Index, CancellationToken Token) => Action switch
    {
        TableMaintenanceAction.UpdateStatistics => Catalog.UpdateStatisticsAsync(Table, Token),
        TableMaintenanceAction.ReorganizeIndex or TableMaintenanceAction.RebuildIndex when Index is not null =>
            Catalog.MaintainIndexAsync(Table, Index, Rebuild: Action == TableMaintenanceAction.RebuildIndex, Token),
        _ => throw new ArgumentException("Choose a maintenance action and its target.", nameof(Action))
    };

    internal override async Task<IResultEdit> PrepareResultEditAsync(IDatabaseSession Session, IReadOnlyList<ResultColumnOrigin?> Origins,
        ResultRow Row, int Ordinal, CancellationToken Token) =>
        await ((SqlServerSession)Session).PrepareResultEditAsync(Origins, Row, Ordinal, Token).ConfigureAwait(false);

    internal override Task<ResultRowDraft> PrepareRowActionAsync(IDatabaseSession Session, IReadOnlyList<ResultColumnOrigin?> Origins,
        ResultRow? Row, ResultRowAction Action, CancellationToken Token) =>
        ((SqlServerSession)Session).PrepareRowActionAsync(Origins, Row, Action, Token);

    internal override Task<bool> ApplyResultUpdatesAsync(IDatabaseSession Session, IReadOnlyList<IResultUpdate> Updates,
        Action<IResultUpdate> Applied, Action<IResultUpdate, ResultRow> ReadBack, CancellationToken Token) =>
        ((SqlServerSession)Session).ApplyResultUpdatesAsync(Updates.Cast<SqlServerResultUpdate>().ToArray(),
            Update => Applied(Update), Token, (Update, Row) => ReadBack(Update, Row));

    internal override async Task<ActualPlanResult> CaptureActualPlanAsync(IDatabaseSession Session, string Sql,
        Func<QueryUpdate, ValueTask> Publish, int RowLimit, int FirstLine, CancellationToken Token, StructuredValueStore? ValueStore = null)
    {
        var (Summary, Plan, Note) = await ((SqlServerSession)Session).ExecuteWithActualPlanAsync(Sql, Publish, Token, RowLimit, FirstLine, ValueStore)
            .ConfigureAwait(false);
        return new(Summary, Plan, Note);
    }

    internal override Task<ExecutionPlan> ExplainAsync(IDatabaseSession Session, string Sql, int RowLimit, CancellationToken Token) =>
        ((SqlServerSession)Session).ExplainAsync(Sql, Token);
}
