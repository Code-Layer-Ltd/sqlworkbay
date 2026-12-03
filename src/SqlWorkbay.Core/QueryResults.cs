namespace SqlWorkbay.Core;

public abstract record QueryUpdate;

public sealed record ResultColumnOrigin(string Schema, string Table, string Column, string TableAlias, string? Database = null);

public sealed record QueryMessage(string Text) : QueryUpdate;
public sealed record QueryWarning(string Text) : QueryUpdate;
// The range is relative to the SQL submitted to the session.
public sealed record QuerySyntaxError(SqlTextSpan Range, string Message) : QueryUpdate;
public sealed record ResultsRolledBack(int FirstResultSet) : QueryUpdate;

public sealed record ResultStarted(
    IReadOnlyList<string> Columns, IReadOnlyList<ResultColumnOrigin?>? Origins = null) : QueryUpdate;

public sealed record RowsReceived(IReadOnlyList<ResultRow> Rows) : QueryUpdate;

public sealed record ResultFinished(long RowsRead, bool PreviewLimited, long? RowsRetained = null) : QueryUpdate;

public sealed class ResultRow(string?[] Values, bool[]? Truncated = null, string?[]? FullValues = null,
    StoredStructuredValue?[]? StoredValues = null)
{
    public string? this[int Index] => Values[Index];
    public bool IsTruncated(int Index) => Truncated?[Index] == true;
    public string? GetFullValue(int Index) => FullValues?[Index] ?? StoredValues?[Index]?.Read();
    public StoredStructuredValue? GetStoredValue(int Index) => StoredValues?[Index];
    internal bool HasStoredValues => StoredValues is not null;
    public bool HasFullValues => FullValues is not null || StoredValues is not null;
    public ResultRow PreviewOnly() => HasFullValues ? new ResultRow(Values, Truncated) : this;
    public ResultRow WithFullValues(int ColumnCount, Func<int, string?> Read)
    {
        string?[]? Full = null;
        for (int Column = 0; Column < ColumnCount; Column++)
        {
            if (IsTruncated(Column) && Read(Column) is { } Value)
            {
                (Full ??= new string?[ColumnCount])[Column] = Value;
            }
        }
        return Full is null ? this : new ResultRow(Values, Truncated, Full);
    }
    public long FullValueBytes { get; } = FullValues?.Sum(Value => (long)(Value?.Length ?? 0) * sizeof(char)) ?? 0;
    public int EstimatedBytes { get; } = 32 + (Values.Length * IntPtr.Size) +
        Values.Sum(Value => Value is null ? 0 : 24 + (Value.Length * sizeof(char))) +
        (Truncated is null ? 0 : 24 + Truncated.Length);
}

public static class StructuredResultValue
{
    public const int MaxCharacters = 2 * 1024 * 1024;

    public static bool LooksStructured(ReadOnlySpan<char> Text)
    {
        Text = Text.TrimStart();
        return !Text.IsEmpty && Text[0] is '{' or '[' or '<' or '"';
    }
}

public sealed record QuerySummary(long RowsRead, int ResultSetCount, long? RowsAffected, bool PreviewLimited, long? RowsRetained = null);
