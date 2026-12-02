namespace SqlWorkbay.Core;

public sealed record PlanOperator(
    string Name, string? Table, string? Index, string? EstimatedRows, string? Cost,
    IReadOnlyList<KeyValuePair<string, string>> Properties, IReadOnlyList<PlanOperator> Children,
    PlanRuntime? Runtime = null, string? Detail = null);

public sealed record PlanRuntime(
    decimal? Rows, long? Executions, decimal? ElapsedMilliseconds, decimal? FirstRowMilliseconds = null,
    decimal? CpuMilliseconds = null, decimal? RowsRead = null, bool WasSkipped = false);

public sealed record ExecutionPlan(
    string Raw, string Format, PlanOperator? Root, bool GraphLimited, bool IsActual = false, string? Note = null);
