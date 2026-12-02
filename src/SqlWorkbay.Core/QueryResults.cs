namespace SqlWorkbay.Core;

public abstract record QueryUpdate;

public sealed record ResultColumnOrigin(string Schema, string Table, string Column, string TableAlias, string? Database = null);

public sealed record QueryMessage(string Text) : QueryUpdate;
public sealed record QueryWarning(string Text) : QueryUpdate;

public sealed record ResultStarted(
    IReadOnlyList<string> Columns, IReadOnlyList<ResultColumnOrigin?>? Origins = null) : QueryUpdate;

public sealed record RowsReceived(IReadOnlyList<ResultRow> Rows) : QueryUpdate;

public sealed record ResultFinished(long RowsRead, bool PreviewLimited, long? RowsRetained = null) : QueryUpdate;

public sealed class ResultRow(string?[] Values, bool[]? Truncated = null)
{
    public string? this[int Index] => Values[Index];
    public bool IsTruncated(int Index) => Truncated?[Index] == true;
    public int EstimatedBytes { get; } = 32 + (Values.Length * IntPtr.Size) +
        Values.Sum(Value => Value is null ? 0 : 24 + (Value.Length * sizeof(char))) +
        (Truncated is null ? 0 : 24 + Truncated.Length);
}

public sealed record QuerySummary(long RowsRead, int ResultSetCount, long? RowsAffected, bool PreviewLimited, long? RowsRetained = null);
