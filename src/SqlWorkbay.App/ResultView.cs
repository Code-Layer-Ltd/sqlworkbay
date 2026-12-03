using System.Collections.ObjectModel;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed class ResultView(IReadOnlyList<string> ColumnsArgument, StructuredValueStore? ValueStore = null)
{
    private readonly Dictionary<long, Dictionary<int, StoredCell>> AppliedEdits = [];

    internal IReadOnlyList<string> Columns { get; } = ColumnsArgument;
    public string Title { get; init; } = "";
    internal double[] InitialColumnWidths { get; } = new double[ColumnsArgument.Count];
    internal IReadOnlyList<ResultColumnOrigin?>? Origins { get; init; }
    internal IDatabaseSession? Session { get; init; }
    internal ObservableCollection<ResultGridRow> FirstPage { get; } = [];
    internal ResultPageStore Pages { get; } = new(ColumnsArgument.Count, ValueStore);
    internal ResultFinished? Completion { get; set; }
    internal long TotalRows { get; set; }
    internal bool RetentionCapped { get; set; }
    internal int PageCount { get; set; } = 1;
    internal int SelectedPage { get; set; }
    internal bool HasEdits { get; set; }
    internal bool EditsRequireRefresh { get; set; }
    internal string? StaleNotice { get; set; }
    internal int EditRevision { get; private set; }
    internal Dictionary<(long Row, int Column), ResultEditChange> PendingEdits { get; } = [];
    internal string? EditError { get; set; }

    internal void UpdateStoredCell(long Row, int Column, StoredCell Value)
    {
        MarkSearchValuesChanged();
        if (!AppliedEdits.TryGetValue(Row, out var Cells))
        {
            AppliedEdits.Add(Row, Cells = []);
        }
        Cells[Column] = Value;
        if (Value.IsTruncated && Completion is { PreviewLimited: false } CompletionValue)
        {
            Completion = CompletionValue with { PreviewLimited = true };
        }
    }

    internal void MarkSearchValuesChanged() => EditRevision++;

    internal StoredCell GetStoredCell(ResultRow Original, long Row, int Column) =>
        AppliedEdits.TryGetValue(Row, out var Cells) && Cells.TryGetValue(Column, out var Cell)
            ? Cell : new StoredCell(Original[Column], Original.IsTruncated(Column));

    internal ResultRow GetStoredRow(ResultRow Original, long Row)
    {
        if (!AppliedEdits.TryGetValue(Row, out var Changes))
        {
            return Original;
        }

        var Values = new string?[Columns.Count];
        bool[]? Truncated = null;
        for (int Column = 0; Column < Values.Length; Column++)
        {
            var Cell = Changes.TryGetValue(Column, out var Changed) ? Changed :
                new StoredCell(Original[Column], Original.IsTruncated(Column));
            Values[Column] = Cell.Value;
            if (Cell.IsTruncated)
            {
                (Truncated ??= new bool[Values.Length])[Column] = true;
            }
        }
        return new ResultRow(Values, Truncated);
    }

    internal bool TryGetChangedCell(long Row, int Column, out StoredCell Cell)
    {
        if (PendingEdits.TryGetValue((Row, Column), out var Pending))
        {
            Cell = new StoredCell(Pending.Value, false);
            return true;
        }
        if (AppliedEdits.TryGetValue(Row, out var Changes) && Changes.TryGetValue(Column, out Cell))
        {
            return true;
        }
        Cell = default;
        return false;
    }

    internal Dictionary<(long Row, int Column), StoredCell> SnapshotChangedCells()
    {
        var Changes = new Dictionary<(long, int), StoredCell>();
        foreach (var (Row, Cells) in AppliedEdits)
        {
            foreach (var (Column, Cell) in Cells)
            {
                Changes[(Row, Column)] = Cell;
            }
        }
        foreach (var (Address, Change) in PendingEdits)
        {
            Changes[Address] = new StoredCell(Change.Value, false);
        }
        return Changes;
    }

    internal readonly record struct StoredCell(string? Value, bool IsTruncated, string? FullValue = null);
}
