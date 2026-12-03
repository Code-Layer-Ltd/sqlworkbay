namespace SqlWorkbay.App;

internal readonly record struct ResultSearchMatch(int Page, long Row, int Column);

internal sealed class ResultSearch(ResultView Result)
{
    private readonly StoredPage First = new(0, Result.FirstPage.Select(Row => Row.Original).ToArray());
    private readonly int ColumnCount = Result.Columns.Count;
    private readonly int PageCount = Result.PageCount;
    private readonly Dictionary<(long Row, int Column), ResultView.StoredCell> Changes = Result.SnapshotChangedCells();
    private readonly Dictionary<(long Row, int Column), bool> FullMatches = [];
    private string? CachedText;
    private (int Index, StoredPage Page)? CachedPage;
    private readonly Lock CacheLock = new();

    internal ResultSearchMatch? Find(string Text, int FirstPage, ResultSearchMatch? Position, bool Backward, CancellationToken Token)
    {
        lock (CacheLock)
        {
            if (CachedText != Text)
            {
                FullMatches.Clear();
                CachedText = Text;
            }
        }
        int Direction = Backward ? -1 : 1;
        int Count = PageCount + (Position is null ? 0 : 1);
        for (int Step = 0; Step < Count; Step++)
        {
            Token.ThrowIfCancellationRequested();
            int Index = (int)((FirstPage + (long)Step * Direction + PageCount) % PageCount);
            var Page = ReadPage(Index);
            int CellCount = Page.Rows.Count * ColumnCount;
            int Cell = Backward ? CellCount - 1 : 0;
            int Limit = Backward ? -1 : CellCount;
            if (Position is { } Start && Index == Start.Page)
            {
                int Selected = checked((int)(Start.Row - Page.FirstRow) * ColumnCount + Start.Column);
                if (Step == 0)
                {
                    Cell = Selected + Direction;
                }
                else
                {
                    Limit = Selected + Direction;
                }
            }
            for (; Cell != Limit; Cell += Direction)
            {
                Token.ThrowIfCancellationRequested();
                int Row = Cell / ColumnCount;
                int Column = Cell % ColumnCount;
                long RowNumber = Page.FirstRow + Row;
                string? Value;
                if (Changes.TryGetValue((RowNumber, Column), out var Changed))
                {
                    Value = Changed.FullValue ?? Changed.Value;
                }
                else
                {
                    var Original = Page.Rows[Row];
                    Value = Original[Column];
                    if (Original.IsTruncated(Column) &&
                        (Text.Contains('…') || Value?.Contains(Text, StringComparison.OrdinalIgnoreCase) != true))
                    {
                        if (FullMatch(Text, RowNumber, Column, Value))
                        {
                            return new ResultSearchMatch(Index, RowNumber, Column);
                        }
                        continue;
                    }
                }
                if (Value?.Contains(Text, StringComparison.OrdinalIgnoreCase) == true)
                {
                    return new ResultSearchMatch(Index, RowNumber, Column);
                }
            }
        }
        return null;
    }

    private StoredPage ReadPage(int Index)
    {
        if (Index == 0)
        {
            return First;
        }
        lock (CacheLock)
        {
            if (CachedPage is not { } Cached || Cached.Index != Index)
            {
                Cached = (Index, Result.Pages.ReadPage(Index));
                CachedPage = Cached;
            }
            return Cached.Page;
        }
    }

    private bool FullMatch(string Text, long Row, int Column, string? Preview)
    {
        lock (CacheLock)
        {
            if (CachedText == Text && FullMatches.TryGetValue((Row, Column), out bool Cached))
            {
                return Cached;
            }
            string? Value = Result.Pages.ReadFullValue(Row, Column);
            bool Matched = (Value ?? Preview)?.Contains(Text, StringComparison.OrdinalIgnoreCase) == true;
            if (CachedText == Text && Value is not null)
            {
                FullMatches[(Row, Column)] = Matched;
            }
            return Matched;
        }
    }
}
