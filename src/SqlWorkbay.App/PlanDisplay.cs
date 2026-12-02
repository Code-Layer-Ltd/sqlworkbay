using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal static class PlanDisplay
{
    internal static string Estimates(PlanOperator operation) => Join(
        operation.EstimatedRows is { } rows ? $"{rows} est. rows" : null,
        operation.Cost is { } cost ? $"Cost {cost}" : null);

    internal static string Runtime(PlanOperator operation, bool mysql)
    {
        return operation.Runtime switch
        {
            { WasSkipped: true } => "Did not run",
            { } runtime => Join(
                runtime.Rows is { } rows ? $"{Number(rows)} {(mysql ? "rows/loop" : "actual rows")}" : null,
                runtime.ElapsedMilliseconds is { } elapsed ? $"{Number(elapsed)} {(mysql ? "ms/loop" : "ms")}" : null,
                runtime.Executions is { } executions ? $"{executions:N0} {(mysql ? "loops" : "executions")}" : null),
            _ => ""
        };
    }

    internal static string Describe(PlanOperator operation, bool mysql)
    {
        var details = new List<string>();
        if (operation.Detail is { } detail && detail != operation.Name)
        {
            details.Add(detail);
            details.Add("");
        }

        Add("Table", operation.Table);
        Add("Index", operation.Index);
        Add("Estimated rows", operation.EstimatedRows);
        Add("Estimated cost", operation.Cost);
        if (operation.Runtime is { } runtime)
        {
            if (runtime.WasSkipped)
            {
                details.Add("Did not run");
            }
            Add(mysql ? "Actual rows per loop" : "Actual rows across workers", Number(runtime.Rows));
            Add(mysql ? "Loops" : "Executions across workers", runtime.Executions?.ToString("N0", CultureInfo.CurrentCulture));
            Add("Time to first row per loop (ms)", Number(runtime.FirstRowMilliseconds));
            Add(mysql ? "Elapsed per loop (ms)" : "Longest worker elapsed (ms)", Number(runtime.ElapsedMilliseconds));
            Add("CPU across workers (ms)", Number(runtime.CpuMilliseconds));
            Add("Rows read across workers", Number(runtime.RowsRead));
        }

        foreach (var property in operation.Properties)
        {
            Add(property.Key.Replace('_', ' '), property.Value);
        }
        return string.Join(Environment.NewLine, details);

        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                details.Add($"{name}  {value}");
            }
        }
    }

    private static string? Number(decimal? value) => value?.ToString("G29", CultureInfo.CurrentCulture);
    internal static string Join(params string?[] values) => string.Join(" · ", values.Where(value => !string.IsNullOrEmpty(value)));
}
