using System.Collections.ObjectModel;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed class ResultView(IReadOnlyList<string> columns)
{
    private readonly Dictionary<long, Dictionary<int, StoredCell>> _appliedEdits = [];

    internal IReadOnlyList<string> Columns { get; } = columns;
    internal double[] InitialColumnWidths { get; } = new double[columns.Count];
    internal IReadOnlyList<ResultColumnOrigin?>? Origins { get; init; }
    internal IDatabaseSession? Session { get; init; }
    internal ObservableCollection<ResultGridRow> FirstPage { get; } = [];
    internal ResultPageStore Pages { get; } = new(columns.Count);
    internal ResultFinished? Completion { get; set; }
    internal long TotalRows { get; set; }
    internal int PageCount { get; set; } = 1;
    internal int SelectedPage { get; set; }
    internal bool HasEdits { get; set; }
    internal bool EditsRequireRefresh { get; set; }
    internal Dictionary<(long Row, int Column), ResultEditChange> PendingEdits { get; } = [];
    internal string? EditError { get; set; }

    internal void UpdateStoredCell(long row, int column, StoredCell value)
    {
        if (!_appliedEdits.TryGetValue(row, out var cells))
        {
            _appliedEdits.Add(row, cells = []);
        }
        cells[column] = value;
        if (value.IsTruncated && Completion is { PreviewLimited: false } completion)
        {
            Completion = completion with { PreviewLimited = true };
        }
    }

    internal StoredCell GetStoredCell(ResultRow original, long row, int column) =>
        _appliedEdits.TryGetValue(row, out var cells) && cells.TryGetValue(column, out var cell)
            ? cell : new StoredCell(original[column], original.IsTruncated(column));

    internal ResultRow GetStoredRow(ResultRow original, long row)
    {
        if (!_appliedEdits.TryGetValue(row, out var changes))
        {
            return original;
        }

        var values = new string?[Columns.Count];
        bool[]? truncated = null;
        for (int column = 0; column < values.Length; column++)
        {
            var cell = changes.TryGetValue(column, out var changed) ? changed :
                new StoredCell(original[column], original.IsTruncated(column));
            values[column] = cell.Value;
            if (cell.IsTruncated)
            {
                (truncated ??= new bool[values.Length])[column] = true;
            }
        }
        return new ResultRow(values, truncated);
    }

    internal readonly record struct StoredCell(string? Value, bool IsTruncated);
}
