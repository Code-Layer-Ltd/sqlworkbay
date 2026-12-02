namespace SqlWorkbay.Core;

public abstract record QueryUpdate;

public sealed record ResultColumnOrigin(string Schema, string Table, string Column, string TableAlias, string? Database = null);

public sealed record QueryMessage(string Text) : QueryUpdate;
public sealed record QueryWarning(string Text) : QueryUpdate;

public sealed record ResultStarted(
    IReadOnlyList<string> Columns, IReadOnlyList<ResultColumnOrigin?>? Origins = null) : QueryUpdate;

public sealed record RowsReceived(IReadOnlyList<ResultRow> Rows) : QueryUpdate;

public sealed record ResultFinished(long RowsRead, bool PreviewLimited, long? RowsRetained = null) : QueryUpdate;

public sealed class ResultRow(string?[] values, bool[]? truncated = null)
{
    public string? this[int index] => values[index];
    public bool IsTruncated(int index) => truncated?[index] == true;
    public int EstimatedBytes { get; } = 32 + values.Length * IntPtr.Size +
        values.Sum(value => value is null ? 0 : 24 + value.Length * sizeof(char)) +
        (truncated is null ? 0 : 24 + truncated.Length);
}

public sealed record QuerySummary(long RowsRead, int ResultSetCount, long? RowsAffected, bool PreviewLimited, long? RowsRetained = null);
