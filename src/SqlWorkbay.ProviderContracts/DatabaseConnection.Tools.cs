using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal sealed record ActualPlanResult(QuerySummary? Summary, ExecutionPlan? Plan, string? Notice = null);

internal abstract partial class DatabaseConnection
{
    internal virtual Task<IReadOnlyList<DatabaseObject>> ListScriptObjectsAsync(string Database, string? Schema, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<string> ScriptCreateAsync(DatabaseObject Item, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<string> ScriptIndexCreateAsync(DatabaseObject Table, CatalogMember Index, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<string> ExportSchemaAsync(IReadOnlyList<DatabaseObject> Objects, CancellationToken Token) => throw new NotSupportedException();

    internal virtual Task<IReadOnlyList<DatabaseObject>> ListRoutinesAsync(string Database, string Schema, DatabaseObjectKind Kind, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<IReadOnlyList<DatabaseObject>> ListDatabaseRoutinesAsync(string Database, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<RoutineDefinition> ReadRoutineDefinitionAsync(DatabaseObject Item, bool ScriptChanges, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<RoutineDependencies> ReadRoutineDependenciesAsync(DatabaseObject Item, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<ServerHealth> ReadServerHealthAsync(CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<DiagnosticResult<ServerWait>> ReadServerWaitsAsync(CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<DiagnosticResult<BlockingWait>> ReadBlockingAsync(CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<DiagnosticResult<DeadlockReport>> ReadDeadlocksAsync(CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? Database, int Hours, WorkloadRanking Ranking, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<QueryWorkloadDetail> ReadWorkloadDetailAsync(WorkloadQuery Query, int Hours, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<DiagnosticResult<DiagnosticEventSession>> ListEventSessionsAsync(CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<DiagnosticResult<DiagnosticEvent>> ReadSessionEventsAsync(string Session, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<DatabaseProperties> ReadDatabasePropertiesAsync(string Database, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<ObjectProperties> ReadObjectPropertiesAsync(DatabaseObject Item, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<decimal> CountTableRowsAsync(DatabaseObject Table, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<SecurityPrincipals> ListSecurityPrincipalsAsync(string? Database, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<SecurityDetails> ReadSecurityDetailsAsync(string? Database, SecurityPrincipal Principal, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<IReadOnlyList<string>> ListPermissionChoicesAsync(string? Database, SecurityPermissionScope Scope, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<SecurityStatement> BuildSecurityStatementAsync(string? Database, SecurityChange Change, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task ExecuteSecurityStatementAsync(string? Database, SecurityStatement Statement, string? Password, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<IReadOnlyList<DatabaseObject>> ListSecurityObjectsAsync(string Database, SecurityPermissionScope Scope, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<IReadOnlyList<string>> ListSecurityColumnsAsync(DatabaseObject Table, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<ProcessSnapshot> ListProcessesAsync(CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<ITableDesign> ReadTableDesignAsync(DatabaseObject Table, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<ITableDesign> ReadNewTableDesignAsync(string Database, string? Schema, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task ExecuteDdlAsync(string? Database, string Sql, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<TableMaintenanceResult> RunTableMaintenanceAsync(DatabaseObject Table, TableMaintenanceAction Action, ObjectIndex? Index, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<IResultEdit> PrepareResultEditAsync(IDatabaseSession Session, IReadOnlyList<ResultColumnOrigin?> Origins, ResultRow Row, int Ordinal, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<ResultRowDraft> PrepareRowActionAsync(IDatabaseSession Session, IReadOnlyList<ResultColumnOrigin?> Origins,
        ResultRow? Row, ResultRowAction Action, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<bool> ApplyResultUpdatesAsync(IDatabaseSession Session, IReadOnlyList<IResultUpdate> Updates, Action<IResultUpdate> Applied, Action<IResultUpdate, ResultRow> ReadBack, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<ExecutionPlan> ExplainAsync(IDatabaseSession Session, string Sql, int RowLimit, CancellationToken Token) => throw new NotSupportedException();
    internal virtual Task<ActualPlanResult> CaptureActualPlanAsync(IDatabaseSession Session, string Sql, Func<QueryUpdate, ValueTask> Publish, int RowLimit, int FirstLine, CancellationToken Token,
        StructuredValueStore? ValueStore = null) => throw new NotSupportedException();

    internal virtual Func<ProfileMode, string?, CancellationToken, Task<ProfileSnapshot>> CreateProfiler() =>
        throw new NotSupportedException();

    internal virtual string CreateDatabaseSql(string Name) => throw new NotSupportedException();
    internal virtual string? RenameObjectSql(DatabaseObject Item, CatalogMember? Member, string Name) => null;
    internal virtual string? DropObjectSql(DatabaseObject Item, CatalogMember? Member) => null;
    internal virtual string? DropDatabaseSql(string Database) => null;
    internal virtual Task<string?> FindObjectNameAsync(DatabaseObject Item, CancellationToken Token) => Task.FromResult<string?>(null);

    internal virtual string TableMaintenanceSql(DatabaseObject Table, TableMaintenanceAction Action, ObjectIndex? Index) =>
        throw new NotSupportedException();

    internal virtual string ActualPlanHistorySql(string Sql, string Version) => Sql;
    internal virtual string EstimatedPlanHistorySql(string Sql) => Sql;
}
