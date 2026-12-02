using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal static class PlanDisplay
{
    internal static string Estimates(PlanOperator Operation) => Join(
        Operation.EstimatedRows is { } Rows ? $"{Rows} est. rows" : null,
        Operation.Cost is { } Cost ? $"Cost {Cost}" : null);

    internal static string Runtime(PlanOperator Operation, PlanRuntimeLabels Labels)
    {
        return Operation.Runtime switch
        {
            { WasSkipped: true } => "Did not run",
            { } Runtime => Join(
                Runtime.Rows is { } Rows ? $"{Number(Rows)} {Labels.RowUnit}" : null,
                Runtime.ElapsedMilliseconds is { } Elapsed ? $"{Number(Elapsed)} {Labels.ElapsedUnit}" : null,
                Runtime.Executions is { } Executions ? $"{Executions:N0} {Labels.ExecutionUnit}" : null),
            _ => ""
        };
    }

    internal static string Describe(PlanOperator Operation, PlanRuntimeLabels Labels)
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
            Add(Labels.Rows, Number(Runtime.Rows));
            Add(Labels.Executions, Runtime.Executions?.ToString("N0", CultureInfo.CurrentCulture));
            Add(Labels.FirstRow, Number(Runtime.FirstRowMilliseconds));
            Add(Labels.Elapsed, Number(Runtime.ElapsedMilliseconds));
            Add(Labels.Cpu, Number(Runtime.CpuMilliseconds));
            Add(Labels.RowsRead, Number(Runtime.RowsRead));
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
