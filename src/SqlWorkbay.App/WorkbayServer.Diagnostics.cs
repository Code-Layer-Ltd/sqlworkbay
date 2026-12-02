using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed partial class WorkbayServer
{
    internal Task<ServerHealth> ReadServerHealthAsync(CancellationToken Token) =>
        MySql?.ReadServerHealthAsync(Token) ?? SqlServer!.ReadServerHealthAsync(Token);

    internal Task<DiagnosticResult<ServerWait>> ReadServerWaitsAsync(CancellationToken Token) =>
        MySql?.ReadServerWaitsAsync(Token) ?? SqlServer!.ReadServerWaitsAsync(Token);

    internal Task<DiagnosticResult<BlockingWait>> ReadBlockingAsync(CancellationToken Token) =>
        MySql?.ReadBlockingAsync(Token) ?? SqlServer!.ReadBlockingAsync(Token);

    internal Task<DiagnosticResult<DeadlockReport>> ReadDeadlocksAsync(CancellationToken Token) =>
        MySql?.ReadDeadlocksAsync(Token) ?? SqlServer!.ReadDeadlocksAsync(Token);

    internal Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? Database, int Hours, WorkloadRanking Ranking,
        CancellationToken Token) =>
        MySql?.ReadWorkloadAsync(Database, Token) ?? SqlServer!.ReadWorkloadAsync(Database, Hours, Ranking, Token);

    internal Task<QueryWorkloadDetail> ReadWorkloadDetailAsync(WorkloadQuery Query, int Hours, CancellationToken Token) =>
        SqlServer!.ReadWorkloadDetailAsync(Query.Database!, long.Parse(Query.Key, CultureInfo.InvariantCulture), Hours, Token);
}
