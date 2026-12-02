using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed partial class WorkbayServer
{
    internal Task<ServerHealth> ReadServerHealthAsync(CancellationToken token) =>
        MySql?.ReadServerHealthAsync(token) ?? SqlServer!.ReadServerHealthAsync(token);

    internal Task<DiagnosticResult<ServerWait>> ReadServerWaitsAsync(CancellationToken token) =>
        MySql?.ReadServerWaitsAsync(token) ?? SqlServer!.ReadServerWaitsAsync(token);

    internal Task<DiagnosticResult<BlockingWait>> ReadBlockingAsync(CancellationToken token) =>
        MySql?.ReadBlockingAsync(token) ?? SqlServer!.ReadBlockingAsync(token);

    internal Task<DiagnosticResult<DeadlockReport>> ReadDeadlocksAsync(CancellationToken token) =>
        MySql?.ReadDeadlocksAsync(token) ?? SqlServer!.ReadDeadlocksAsync(token);

    internal Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? database, int hours, WorkloadRanking ranking,
        CancellationToken token) =>
        MySql?.ReadWorkloadAsync(database, token) ?? SqlServer!.ReadWorkloadAsync(database, hours, ranking, token);

    internal Task<QueryWorkloadDetail> ReadWorkloadDetailAsync(WorkloadQuery query, int hours, CancellationToken token) =>
        SqlServer!.ReadWorkloadDetailAsync(query.Database!, long.Parse(query.Key, CultureInfo.InvariantCulture), hours, token);
}
