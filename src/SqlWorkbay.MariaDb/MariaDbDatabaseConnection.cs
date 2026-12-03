using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MariaDb;

internal sealed class MariaDbDatabaseConnection(ConnectionRequest Request) : MySqlDatabaseConnection(Request)
{
    private static readonly MySqlGuardRules GuardRules = new(MariaDbProvider.ExecutableComment,
        Version => Version is >= 50700 and <= 99999, ExecutingPlanKeyword: "ANALYZE");

    internal override async Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token)
    {
        var Session = await MySqlSession.ConnectAsync(Options, Database ?? Options.Database, Token, ObserveTransactions: false)
            .ConfigureAwait(false);
        if (Session.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
        {
            return Session;
        }

        await Session.DisposeAsync().ConfigureAwait(false);
        throw new InvalidOperationException("The server did not identify itself as MariaDB. Select the matching database engine.");
    }

    internal override Task<bool> RequiresConfirmationAsync(string Sql, string Version, int FirstLine)
    {
        // Some handshakes prepend a version solely for compatibility with old clients.
        string Release = Version.StartsWith("5.5.5-", StringComparison.Ordinal) ? Version[6..] : Version;
        return Task.FromResult(MySqlUpdateGuard.RequiresConfirmation(Sql, Release, GuardRules));
    }

    internal override string EstimatedPlanHistorySql(string Sql) =>
        MySqlUpdateGuard.IsExplainableStatement(Sql, GuardRules) ? $"EXPLAIN FORMAT=JSON\n{Sql}" :
            throw new InvalidOperationException("Select one SQL statement to explain.");

    internal override string ActualPlanHistorySql(string Sql, string Version) =>
        MySqlUpdateGuard.IsAnalyzableSelect(Sql, GuardRules) ? $"ANALYZE FORMAT=JSON\n{Sql}" :
            throw new InvalidOperationException("Select one SELECT statement without INTO to capture a MariaDB actual plan. A WITH clause is supported.");

    internal override Task<ExecutionPlan> ExplainAsync(IDatabaseSession Session, string Sql, int RowLimit, CancellationToken Token) =>
        ReadPlanAsync(Session, EstimatedPlanHistorySql(Sql), IsActual: false, RowLimit, Token);

    internal override async Task<ActualPlanResult> CaptureActualPlanAsync(IDatabaseSession Session, string Sql,
        Func<QueryUpdate, ValueTask> Publish, int RowLimit, int FirstLine, CancellationToken Token, StructuredValueStore? ValueStore = null) =>
        new(null, await ReadPlanAsync(Session, ActualPlanHistorySql(Sql, Session.ServerVersion), IsActual: true, RowLimit, Token)
            .ConfigureAwait(false));

    private static async Task<ExecutionPlan> ReadPlanAsync(IDatabaseSession Session, string Sql, bool IsActual, int RowLimit, CancellationToken Token)
    {
        string Json = await ((MySqlSession)Session).ReadPlanDocumentAsync(Sql, "MariaDB did not return a JSON execution plan.", Token, RowLimit)
            .ConfigureAwait(false);
        return MariaDbPlan.Read(Json, IsActual);
    }
}
