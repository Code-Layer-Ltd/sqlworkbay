namespace SqlWorkbay.Core;

public sealed record PlanOperator(
    string Name, string? Table, string? Index, string? EstimatedRows, string? Cost,
    IReadOnlyList<KeyValuePair<string, string>> Properties, IReadOnlyList<PlanOperator> Children,
    PlanRuntime? Runtime = null, string? Detail = null)
{
    public PlanOperatorComparison? Comparison { get; init; }
}

public enum PlanGrouping { None, Always, AcrossFormats }

public sealed record PlanOperatorComparison(
    PlanGrouping Grouping = PlanGrouping.None, string? CrossFormatName = null, string? Table = null, string? Index = null,
    (string? Database, string? Schema) Source = default, IReadOnlyList<KeyValuePair<string, string>>? Details = null);

public sealed record PlanRuntime(
    decimal? Rows, long? Executions, decimal? ElapsedMilliseconds, decimal? FirstRowMilliseconds = null,
    decimal? CpuMilliseconds = null, decimal? RowsRead = null, bool WasSkipped = false);

public sealed record ExecutionPlan(
    string Raw, string Format, PlanOperator? Root, bool GraphLimited, bool IsActual = false, string? Note = null)
{
    public PlanRuntimeLabels RuntimeLabels { get; init; } = new();
}

public sealed record PlanRuntimeLabels(
    string Rows = "Actual rows", string RowUnit = "actual rows",
    string Executions = "Executions", string ExecutionUnit = "executions",
    string Elapsed = "Elapsed (ms)", string ElapsedUnit = "ms",
    string FirstRow = "Time to first row (ms)", string Cpu = "CPU (ms)", string RowsRead = "Rows read");
