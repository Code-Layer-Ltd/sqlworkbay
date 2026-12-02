using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal static class PlanDisplay
{
    internal static string Estimates(PlanOperator Operation) => Join(
        Operation.EstimatedRows is { } Rows ? $"{Rows} est. rows" : null,
        Operation.Cost is { } Cost ? $"Cost {Cost}" : null);

    internal static string Runtime(PlanOperator Operation, bool Mysql)
    {
        return Operation.Runtime switch
        {
            { WasSkipped: true } => "Did not run",
            { } Runtime => Join(
                Runtime.Rows is { } Rows ? $"{Number(Rows)} {(Mysql ? "rows/loop" : "actual rows")}" : null,
                Runtime.ElapsedMilliseconds is { } Elapsed ? $"{Number(Elapsed)} {(Mysql ? "ms/loop" : "ms")}" : null,
                Runtime.Executions is { } Executions ? $"{Executions:N0} {(Mysql ? "loops" : "executions")}" : null),
            _ => ""
        };
    }

    internal static string Describe(PlanOperator Operation, bool Mysql)
    {
        var Details = new List<string>();
        if (Operation.Detail is { } Detail && Detail != Operation.Name)
        {
            Details.Add(Detail);
            Details.Add("");
        }

        Add("Table", Operation.Table);
        Add("Index", Operation.Index);
        Add("Estimated rows", Operation.EstimatedRows);
        Add("Estimated cost", Operation.Cost);
        if (Operation.Runtime is { } Runtime)
        {
            if (Runtime.WasSkipped)
            {
                Details.Add("Did not run");
            }
            Add(Mysql ? "Actual rows per loop" : "Actual rows across workers", Number(Runtime.Rows));
            Add(Mysql ? "Loops" : "Executions across workers", Runtime.Executions?.ToString("N0", CultureInfo.CurrentCulture));
            Add("Time to first row per loop (ms)", Number(Runtime.FirstRowMilliseconds));
            Add(Mysql ? "Elapsed per loop (ms)" : "Longest worker elapsed (ms)", Number(Runtime.ElapsedMilliseconds));
            Add("CPU across workers (ms)", Number(Runtime.CpuMilliseconds));
            Add("Rows read across workers", Number(Runtime.RowsRead));
        }

        foreach (var Property in Operation.Properties)
        {
            Add(Property.Key.Replace('_', ' '), Property.Value);
        }
        return string.Join(Environment.NewLine, Details);

        void Add(string Name, string? Value)
        {
            if (!string.IsNullOrEmpty(Value))
            {
                Details.Add($"{Name}  {Value}");
            }
        }
    }

    private static string? Number(decimal? Value) => Value?.ToString("G29", CultureInfo.CurrentCulture);
    internal static string Join(params string?[] Values) => string.Join(" · ", Values.Where(Value => !string.IsNullOrEmpty(Value)));
}
