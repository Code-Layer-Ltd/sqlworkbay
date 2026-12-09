using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal sealed class ReadOnlyConnection(DatabaseConnection Inner, SqlDialect Dialect,
    Func<string, CancellationToken, bool>? ValidateReadQuery) : DatabaseConnection, IDisposable
{
    internal override async Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) =>
        new Session(this, await Inner.ConnectAsync(Database, Token).ConfigureAwait(false));

    internal override Task<QuerySummary> ExecuteAsync(IDatabaseSession Session, string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int DefaultSelectLimit, int FirstLine, StructuredValueStore? ValueStore = null)
    {
        Validate(Sql, Token);
        return Inner.ExecuteAsync(Unwrap(Session), Sql, Publish, Token, DefaultSelectLimit, FirstLine, ValueStore);
    }

    private IDatabaseSession Unwrap(IDatabaseSession Session) => Session is Session ReadSession && ReadSession.Owner == this
        ? ReadSession.Inner : throw new InvalidOperationException("The read-only query session does not belong to this connection.");

    internal override Task<ExecutionPlan> ExplainAsync(IDatabaseSession Session, string Sql, int RowLimit, CancellationToken Token)
    {
        Validate(Sql, Token);
        return Inner.ExplainAsync(Unwrap(Session), Sql, RowLimit, Token);
    }

    internal override Task<ActualPlanResult> CaptureActualPlanAsync(IDatabaseSession Session, string Sql, Func<QueryUpdate, ValueTask> Publish,
        int RowLimit, int FirstLine, CancellationToken Token, StructuredValueStore? ValueStore = null)
    {
        Validate(Sql, Token);
        return Inner.CaptureActualPlanAsync(Unwrap(Session), Sql, Publish, RowLimit, FirstLine, Token, ValueStore);
    }

    internal override string ActualPlanHistorySql(string Sql, string Version) => Inner.ActualPlanHistorySql(Sql, Version);
    internal override string EstimatedPlanHistorySql(string Sql) => Inner.EstimatedPlanHistorySql(Sql);

    private void Validate(string Sql, CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        if (!ReadOnlySql.Allows(Sql, Dialect.Tokenize, Token) || ValidateReadQuery?.Invoke(Sql, Token) == false)
        {
            throw new InvalidOperationException(
                "This connection is read-only. Run one SELECT or read-only WITH query at a time. Writes and unsupported SQL are blocked.");
        }
    }

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) =>
        Inner.ListDatabasesAsync(Token);
    internal override Task<IReadOnlyList<string>> ListSchemasAsync(string Database, CancellationToken Token) =>
        Inner.ListSchemasAsync(Database, Token);
    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Inner.ListObjectsAsync(Database, Token);
    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table, CancellationToken Token) =>
        Inner.ListColumnsAsync(Database, Schema, Table, Token);
    internal override Task<IReadOnlyList<CatalogColumn>> ListCompletionColumnsAsync(string Database, string? Schema, string Table, CancellationToken Token) =>
        Inner.ListCompletionColumnsAsync(Database, Schema, Table, Token);
    internal override Task<IReadOnlyList<CatalogMemberPath>?> ListMemberPathsAsync(string Database, CancellationToken Token) =>
        Inner.ListMemberPathsAsync(Database, Token);
    internal override Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject Table, CatalogPart Part, CancellationToken Token) =>
        Inner.ListTableMembersAsync(Table, Part, Token);
    internal override string? QuoteIdentifier(string Identifier) => Inner.QuoteIdentifier(Identifier);
    internal override string? QualifiedName(DatabaseObject Item) => Inner.QualifiedName(Item);
    internal override bool SupportsQueryPreview => Inner.SupportsQueryPreview;
    internal override string? BoundedPreviewSql(string Sql, int Limit, int FirstLine) => Inner.BoundedPreviewSql(Sql, Limit, FirstLine);

    internal override Task<IReadOnlyList<DatabaseObject>> ListRoutinesAsync(string Database, string Schema, DatabaseObjectKind Kind, CancellationToken Token) =>
        Inner.ListRoutinesAsync(Database, Schema, Kind, Token);
    internal override Task<IReadOnlyList<DatabaseObject>> ListDatabaseRoutinesAsync(string Database, CancellationToken Token) =>
        Inner.ListDatabaseRoutinesAsync(Database, Token);
    internal override Task<RoutineDefinition> ReadRoutineDefinitionAsync(DatabaseObject Item, bool ScriptChanges, CancellationToken Token) =>
        Inner.ReadRoutineDefinitionAsync(Item, ScriptChanges, Token);
    internal override Task<RoutineDependencies> ReadRoutineDependenciesAsync(DatabaseObject Item, CancellationToken Token) =>
        Inner.ReadRoutineDependenciesAsync(Item, Token);
    internal override Task<IReadOnlyList<DatabaseObject>> ListScriptObjectsAsync(string Database, string? Schema, CancellationToken Token) =>
        Inner.ListScriptObjectsAsync(Database, Schema, Token);
    internal override Task<string> ScriptCreateAsync(DatabaseObject Item, CancellationToken Token) =>
        Inner.ScriptCreateAsync(Item, Token);
    internal override Task<string> ScriptIndexCreateAsync(DatabaseObject Table, CatalogMember Index, CancellationToken Token) =>
        Inner.ScriptIndexCreateAsync(Table, Index, Token);
    internal override Task<string> ExportSchemaAsync(IReadOnlyList<DatabaseObject> Objects, CancellationToken Token) =>
        Inner.ExportSchemaAsync(Objects, Token);
    internal override Task<DatabaseProperties> ReadDatabasePropertiesAsync(string Database, CancellationToken Token) =>
        Inner.ReadDatabasePropertiesAsync(Database, Token);
    internal override Task<ObjectProperties> ReadObjectPropertiesAsync(DatabaseObject Item, CancellationToken Token) =>
        Inner.ReadObjectPropertiesAsync(Item, Token);
    internal override Task<decimal> CountTableRowsAsync(DatabaseObject Table, CancellationToken Token) =>
        Inner.CountTableRowsAsync(Table, Token);
    internal override Task<ProcessSnapshot> ListProcessesAsync(CancellationToken Token) => Inner.ListProcessesAsync(Token);
    internal override Task<ServerHealth> ReadServerHealthAsync(CancellationToken Token) => Inner.ReadServerHealthAsync(Token);
    internal override Task<DiagnosticResult<ServerWait>> ReadServerWaitsAsync(CancellationToken Token) =>
        Inner.ReadServerWaitsAsync(Token);
    internal override Task<DiagnosticResult<BlockingWait>> ReadBlockingAsync(CancellationToken Token) => Inner.ReadBlockingAsync(Token);
    internal override Task<DiagnosticResult<DeadlockReport>> ReadDeadlocksAsync(CancellationToken Token) => Inner.ReadDeadlocksAsync(Token);
    internal override Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? Database, int Hours, WorkloadRanking Ranking, CancellationToken Token) =>
        Inner.ReadWorkloadAsync(Database, Hours, Ranking, Token);
    internal override Task<QueryWorkloadDetail> ReadWorkloadDetailAsync(WorkloadQuery Query, int Hours, CancellationToken Token) =>
        Inner.ReadWorkloadDetailAsync(Query, Hours, Token);
    internal override Task<DiagnosticResult<DiagnosticEventSession>> ListEventSessionsAsync(CancellationToken Token) =>
        Inner.ListEventSessionsAsync(Token);
    internal override Task<DiagnosticResult<DiagnosticEvent>> ReadSessionEventsAsync(string Name, CancellationToken Token) =>
        Inner.ReadSessionEventsAsync(Name, Token);

    public void Dispose() => (Inner as IDisposable)?.Dispose();

    private sealed class Session(ReadOnlyConnection OwnerArgument, IDatabaseSession InnerArgument) : IDatabaseSession
    {
        internal ReadOnlyConnection Owner { get; } = OwnerArgument;
        internal IDatabaseSession Inner { get; } = InnerArgument;
        public string ServerVersion => Inner.ServerVersion;
        public string? CurrentDatabase => Inner.CurrentDatabase;
        public bool IsConnected => Inner.IsConnected;

        public Task ChangeDatabaseAsync(string Database, CancellationToken Token) => Inner.ChangeDatabaseAsync(Database, Token);

        public Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
            CancellationToken Token, int? DefaultSelectLimit = null) =>
            ExecuteAsync(Sql, Publish, Token, DefaultSelectLimit, null);

        public Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
            CancellationToken Token, int? DefaultSelectLimit, StructuredValueStore? ValueStore)
        {
            Owner.Validate(Sql, Token);
            return Inner.ExecuteAsync(Sql, Publish, Token, DefaultSelectLimit, ValueStore);
        }

        public ValueTask DisposeAsync() => Inner.DisposeAsync();
    }
}
