using System.Text.Json;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.MariaDb;

internal static class MariaDbPlan
{
    private static readonly PlanRuntimeLabels RuntimeLabels = new(
        Rows: "Actual rows per loop", RowUnit: "rows/loop", Executions: "Loops", ExecutionUnit: "loops",
        Elapsed: "Total elapsed (ms)");
    private static readonly MySqlPlanMetrics Estimates = new("rows", ReadRuntime: null);
    private static readonly MySqlPlanMetrics Actual = new("rows", ReadRuntime);

    internal static ExecutionPlan Read(string Json, bool IsActual) =>
        MySqlExecutionPlan.FromJson(Json, IsActual ? Actual : Estimates).ToExecutionPlan() with
        {
            IsActual = IsActual,
            RuntimeLabels = RuntimeLabels
        };

    private static PlanRuntime? ReadRuntime(JsonElement Element)
    {
        decimal? Rows = Number(Element, "r_rows");
        long? Loops = Element.ValueKind == JsonValueKind.Object && Element.TryGetProperty("r_loops", out var Value) &&
            Value.ValueKind == JsonValueKind.Number && Value.TryGetInt64(out long Count) ? Count : null;
        decimal? Elapsed = Number(Element, "r_total_time_ms");
        decimal? TableTime = Number(Element, "r_table_time_ms");
        decimal? OtherTime = Number(Element, "r_other_time_ms");
        if (Elapsed is null && (TableTime is not null || OtherTime is not null))
        {
            Elapsed = TableTime.GetValueOrDefault() + OtherTime.GetValueOrDefault();
        }
        return Rows is null && Loops is null && Elapsed is null ? null :
            new PlanRuntime(Rows, Loops, Elapsed, WasSkipped: Loops == 0);
    }

    private static decimal? Number(JsonElement Element, string Name) =>
        Element.ValueKind == JsonValueKind.Object && Element.TryGetProperty(Name, out var Value) &&
        Value.ValueKind == JsonValueKind.Number && Value.TryGetDecimal(out decimal Number) ? Number : null;
}
