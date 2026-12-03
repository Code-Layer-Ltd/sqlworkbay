using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal enum ResultRowAction { Insert, Duplicate, Delete }
internal enum ResultValueMode { Default, Source, Value, Null }

internal sealed record ResultRowColumn(string Name, string Type, bool AllowsNull, bool HasDefault, bool AllowsValue, bool IsKey);
internal sealed record ResultRowInput(ResultValueMode Mode, string? Value);
internal sealed record ResultRowWrite(string Sql, Func<CancellationToken, Task> ApplyAsync);

internal sealed record ResultRowDraft(IReadOnlyList<ResultRowColumn> Columns, ResultRowAction Action,
    Func<IReadOnlyList<ResultRowInput>, ResultRowWrite> CreateWrite)
{
    internal ResultRowWrite Build(IReadOnlyList<ResultRowInput> Inputs)
    {
        if (Inputs.Count != Columns.Count)
        {
            throw new InvalidOperationException("The selected columns changed.");
        }
        for (int Index = 0; Index < Inputs.Count; Index++)
        {
            var Column = Columns[Index];
            var Input = Inputs[Index];
            bool Valid = Input.Mode switch
            {
                ResultValueMode.Default => Column.HasDefault || Column.AllowsNull,
                ResultValueMode.Source => Action == ResultRowAction.Duplicate,
                ResultValueMode.Null => Column.AllowsNull,
                ResultValueMode.Value => Column.AllowsValue && Input.Value is not null,
                _ => false
            };
            if (!Valid)
            {
                throw new InvalidOperationException($"Choose a value for {Column.Name}.");
            }
        }
        return CreateWrite(Inputs);
    }

    internal static void RequirePrimaryKey(IReadOnlyList<string> Keys, Dictionary<string, string?> Values,
        Func<string, bool> IsSupported)
    {
        if (Keys.Count == 0 || Keys.Any(Key => !Values.TryGetValue(Key, out var Value) || Value is null || !IsSupported(Key)))
        {
            throw new InvalidOperationException("Select the complete primary key to duplicate or delete a row.");
        }
    }

    internal static void RequireDeleteSnapshot(IEnumerable<string> Required, IReadOnlyCollection<string> CheckedColumns,
        IReadOnlyCollection<string> Keys)
    {
        if (!CheckedColumns.Any(Column => !Keys.Contains(Column)) ||
            Required.Any(Column => !CheckedColumns.Contains(Column)))
        {
            throw new InvalidOperationException("Delete Row needs the complete original row with comparable values or a rowversion. Rerun with all columns selected, or use explicit SQL.");
        }
    }
}

internal static class ResultRowSource
{
    internal static ResultColumnOrigin? Find(IReadOnlyList<ResultColumnOrigin?>? Origins)
    {
        var Source = Origins?.OfType<ResultColumnOrigin>().FirstOrDefault();
        return Source is not null && Origins!.All(Origin => Origin is null || Origin == Source with { Column = Origin.Column })
            ? Source : null;
    }

    internal static Dictionary<string, string?> ReadProjectedValues(IReadOnlyList<ResultColumnOrigin?> Origins, ResultRow Row)
    {
        var Values = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (int Ordinal = 0; Ordinal < Origins.Count; Ordinal++)
        {
            if (Origins[Ordinal] is { } Origin)
            {
                if (!Row.IsTruncated(Ordinal))
                {
                    Values.TryAdd(Origin.Column, Row[Ordinal]);
                }
                else if (Row.GetFullValue(Ordinal) is { Length: <= 64 * 1024 } Full)
                {
                    Values.TryAdd(Origin.Column, Full);
                }
            }
        }
        return Values;
    }
}
