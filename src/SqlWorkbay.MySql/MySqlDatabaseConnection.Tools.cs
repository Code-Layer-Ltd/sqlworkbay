using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MySql;

internal partial class MySqlDatabaseConnection
{
    internal override Task<IReadOnlyList<DatabaseObject>> ListScriptObjectsAsync(string Database, string? Schema, CancellationToken Token) =>
        Catalog.ListScriptObjectsAsync(Database, Token);

    internal override Task<string> ScriptCreateAsync(DatabaseObject Item, CancellationToken Token) => Catalog.ScriptCreateAsync(Item, Token);

    internal override async Task<string> ScriptIndexCreateAsync(DatabaseObject Table, CatalogMember Index, CancellationToken Token)
    {
        var Design = await Catalog.ReadTableDesignAsync(Table, Token).ConfigureAwait(false);
        return Design.ScriptIndexCreate(Index.Name);
    }

    internal override Task<string> ExportSchemaAsync(IReadOnlyList<DatabaseObject> Objects, CancellationToken Token) =>
        Catalog.ExportSchemaAsync(Objects, Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListRoutinesAsync(string Database, string Schema, DatabaseObjectKind Kind, CancellationToken Token) =>
        Catalog.ListRoutinesAsync(Schema, Kind, Token);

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
        Catalog.ReadWorkloadAsync(Database, Token);

    internal override Task<DatabaseProperties> ReadDatabasePropertiesAsync(string Database, CancellationToken Token) =>
        Catalog.ReadDatabasePropertiesAsync(Database, Token);

    internal override Task<ObjectProperties> ReadObjectPropertiesAsync(DatabaseObject Item, CancellationToken Token) =>
        Catalog.ReadObjectPropertiesAsync(Item, Token);

    internal override Task<decimal> CountTableRowsAsync(DatabaseObject Table, CancellationToken Token) =>
        Catalog.CountTableRowsAsync(Table, Token);

    internal override Task<SecurityPrincipals> ListSecurityPrincipalsAsync(string? Database, CancellationToken Token) =>
        Catalog.ListSecurityPrincipalsAsync(Token);

    internal override Task<SecurityDetails> ReadSecurityDetailsAsync(string? Database, SecurityPrincipal Principal, CancellationToken Token) =>
        Catalog.ReadSecurityDetailsAsync(Principal, Token);

    internal override Task<IReadOnlyList<string>> ListPermissionChoicesAsync(string? Database, SecurityPermissionScope Scope, CancellationToken Token) =>
        Catalog.ListPermissionChoicesAsync(Scope, Token);

    internal override Task<SecurityStatement> BuildSecurityStatementAsync(string? Database, SecurityChange Change, CancellationToken Token) =>
        Catalog.BuildSecurityStatementAsync(Change, Token);

    internal override Task ExecuteSecurityStatementAsync(string? Database, SecurityStatement Statement, string? Password, CancellationToken Token) =>
        Catalog.ExecuteSecurityStatementAsync(Statement, Password, Token);

    internal override Task ExecuteDdlAsync(string? Database, string Sql, CancellationToken Token) =>
        Catalog.ExecuteDdlAsync(Sql, Token);

    internal override async Task<ProcessSnapshot> ListProcessesAsync(CancellationToken Token)
    {
        var Processes = await Catalog.ListProcessesAsync(Token).ConfigureAwait(false);
        return new ProcessSnapshot(Processes.Select(Process => new ServerProcess(Process.Id, Process.User,
            Process.Host, Process.Database, Process.Command, Process.Seconds, Process.State, Process.Statement)
            {
                IsIdle = Process.Command.Equals("Sleep", StringComparison.OrdinalIgnoreCase) ||
                    Process.Command.Equals("Idle", StringComparison.OrdinalIgnoreCase)
            }).ToArray());
    }

    internal override Func<ProfileMode, string?, CancellationToken, Task<ProfileSnapshot>> CreateProfiler()
    {
        var Profiler = new MySqlQueryProfiler(Options);
        return async (Mode, _, Token) =>
        {
            var Snapshot = await Profiler.ReadAsync((MySqlProfilerMode)Mode, Token).ConfigureAwait(false);
            return new ProfileSnapshot(Snapshot.Rows.Select(Row => new ProfileRow(Row.Key, Row.Database,
                Row.Statement, Row.ThreadId, Row.Executions, Row.TotalMilliseconds, Row.AverageMilliseconds,
                Row.RowsExamined, Row.RowsSent, Row.RowsAffected, Row.Errors, Row.ErrorMessage)).ToArray(),
                Snapshot.Source, Snapshot.UnavailableReason);
        };
    }

    internal override Task<IReadOnlyList<DatabaseObject>> ListSecurityObjectsAsync(
        string Database, SecurityPermissionScope Scope, CancellationToken Token) => Scope switch
        {
            SecurityPermissionScope.Procedure => Catalog.ListRoutinesAsync(Database, DatabaseObjectKind.Procedure, Token),
            SecurityPermissionScope.Function => Catalog.ListRoutinesAsync(Database, DatabaseObjectKind.Function, Token),
            _ => Catalog.ListObjectsAsync(Database, Token)
        };

    internal override async Task<IReadOnlyList<string>> ListSecurityColumnsAsync(DatabaseObject Table, CancellationToken Token) =>
        (await Catalog.ListColumnsAsync(Table.Schema, Table.Name, Token).ConfigureAwait(false)).Select(Column => Column.Name).ToArray();

    internal override string CreateDatabaseSql(string Name) => MySqlStatements.CreateDatabase(Name);
    internal override string? DropDatabaseSql(string Database) => MySqlStatements.DropDatabase(Database);
    internal override string? RenameObjectSql(DatabaseObject Item, CatalogMember? Member, string Name) => Member is null
        ? MySqlStatements.Rename(Item, Name) : MySqlStatements.RenameTableMember(Item, ToTableMember(Member), Name);
    internal override string? DropObjectSql(DatabaseObject Item, CatalogMember? Member) => Member is null
        ? MySqlStatements.Drop(Item) : MySqlStatements.DropTableMember(Item, ToTableMember(Member));
    internal override Task<string?> FindObjectNameAsync(DatabaseObject Item, CancellationToken Token) => Catalog.FindObjectNameAsync(Item, Token);

    private static MySqlTableMember ToTableMember(CatalogMember Member) =>
        new(Member.Name, (MySqlTableMemberKind)Member.Kind, Member.Definition);

    internal override async Task<ITableDesign> ReadTableDesignAsync(DatabaseObject Table, CancellationToken Token) =>
        new MySqlTableDesignAdapter(await Catalog.ReadTableDesignAsync(Table, Token).ConfigureAwait(false));
    internal override async Task<ITableDesign> ReadNewTableDesignAsync(string Database, string? Schema, CancellationToken Token) =>
        new MySqlTableDesignAdapter(await Catalog.ReadNewTableDesignAsync(Database, Token).ConfigureAwait(false));

    internal override string TableMaintenanceSql(DatabaseObject Table, TableMaintenanceAction Action, ObjectIndex? Index) => Action switch
    {
        TableMaintenanceAction.AnalyzeTable => MySqlCatalog.AnalyzeTableSql(Table),
        TableMaintenanceAction.OptimizeTable => MySqlCatalog.OptimizeTableSql(Table),
        _ => throw new ArgumentOutOfRangeException(nameof(Action))
    };

    internal override Task<TableMaintenanceResult> RunTableMaintenanceAsync(
        DatabaseObject Table, TableMaintenanceAction Action, ObjectIndex? Index, CancellationToken Token) => Action switch
    {
        TableMaintenanceAction.AnalyzeTable => Catalog.AnalyzeTableAsync(Table, Token),
        TableMaintenanceAction.OptimizeTable => Catalog.OptimizeTableAsync(Table, Token),
        _ => throw new ArgumentOutOfRangeException(nameof(Action))
    };

    internal override async Task<IResultEdit> PrepareResultEditAsync(IDatabaseSession Session, IReadOnlyList<ResultColumnOrigin?> Origins,
        ResultRow Row, int Ordinal, CancellationToken Token) =>
        await ((MySqlSession)Session).PrepareResultEditAsync(Origins, Row, Ordinal, Token).ConfigureAwait(false);

    internal override Task<ResultRowDraft> PrepareRowActionAsync(IDatabaseSession Session, IReadOnlyList<ResultColumnOrigin?> Origins,
        ResultRow? Row, ResultRowAction Action, CancellationToken Token) =>
        ((MySqlSession)Session).PrepareRowActionAsync(Origins, Row, Action, Token);

    internal override async Task<bool> ApplyResultUpdatesAsync(IDatabaseSession Session, IReadOnlyList<IResultUpdate> Updates,
        Action<IResultUpdate> Applied, Action<IResultUpdate, ResultRow> ReadBack, CancellationToken Token)
    {
        var ByProviderUpdate = Updates.Cast<MySqlResultUpdates.MySqlUpdate>().ToDictionary(Update => Update.Update);
        await ((MySqlSession)Session).ApplyResultUpdatesAsync(ByProviderUpdate.Keys.ToArray(), Update => Applied(ByProviderUpdate[Update]),
            Token, (Update, Row) => ReadBack(ByProviderUpdate[Update], Row)).ConfigureAwait(false);
        return false;
    }

    internal override string ActualPlanHistorySql(string Sql, string Version) => MySqlStatements.Analyze(Sql, Version);
    internal override string EstimatedPlanHistorySql(string Sql) => MySqlStatements.Explain(Sql);

    internal override async Task<ActualPlanResult> CaptureActualPlanAsync(IDatabaseSession Session, string Sql,
        Func<QueryUpdate, ValueTask> Publish, int RowLimit, int FirstLine, CancellationToken Token, StructuredValueStore? ValueStore = null) =>
        new(null, await ((MySqlSession)Session).CaptureActualPlanAsync(Sql, Token, RowLimit).ConfigureAwait(false));

    internal override async Task<ExecutionPlan> ExplainAsync(IDatabaseSession Session, string Sql, int RowLimit, CancellationToken Token) =>
        (await ((MySqlSession)Session).ExplainAsync(Sql, Token, RowLimit).ConfigureAwait(false)).ToExecutionPlan();
}
