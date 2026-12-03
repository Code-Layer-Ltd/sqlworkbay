using System.IO;
using System.Text;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed class ResultPageStore(int ColumnCount, StructuredValueStore? ValueStore = null,
    StructuredValueBudget? PreviewBudget = null) : IDisposable
{
    internal static readonly StructuredValueBudget ValueBudget = new(256L * 1024 * 1024);
    private static readonly StructuredValueBudget SharedPreviewBudget = new(512L * 1024 * 1024);
    private const int RowsPerPage = 500;
    private const int BytesPerPage = 2 * 1024 * 1024;
    private readonly Lock Sync = new();
    private readonly List<Page> Pages = [new Page(0, 0)];
    private FileStream? Stream;
    private BinaryWriter? Writer;
    private StructuredValueStore? OwnedValueStore;
    private readonly Dictionary<(long Row, int Column), StoredStructuredValue> FullValues = [];
    private long TotalRows;
    private readonly StructuredValueBudget RowBudget = PreviewBudget ?? SharedPreviewBudget;
    private long ReservedBytes;
    private bool RetentionCapped;
    private bool Disposed;

    internal PageWrite Progress
    {
        get { lock (Sync) { return new(0, Pages.Count, TotalRows, RetentionCapped); } }
    }

    internal PageWrite Append(IReadOnlyList<ResultRow> Rows)
    {
        lock (Sync)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            int FirstPageRows = 0;
            int RetainedRows = ReserveRows(Rows);
            if (RetainedRows < Rows.Count)
            {
                ValueStore?.DiscardUnretainedRows(Rows, RetainedRows, ColumnCount);
            }
            for (int Index = 0; Index < RetainedRows; Index++)
            {
                var Row = Rows[Index];
                if (Row.HasFullValues)
                {
                    for (int Ordinal = 0; Ordinal < ColumnCount; Ordinal++)
                    {
                        var Stored = Row.GetStoredValue(Ordinal);
                        if (Stored is null && Row.GetFullValue(Ordinal) is { } Full)
                        {
                            Stored = (ValueStore ?? (OwnedValueStore ??= new(ValueBudget))).Store(Full);
                        }
                        if (Stored is not null)
                        {
                            FullValues.Add((TotalRows, Ordinal), Stored);
                        }
                    }
                }
                var PageValue = Pages[^1];
                if (PageValue.Count == RowsPerPage || (PageValue.Count > 0 && PageValue.Bytes + Row.EstimatedBytes > BytesPerPage))
                {
                    if (Stream is null)
                    {
                        string FilePath = Path.Combine(Path.GetTempPath(), $"sqlworkbay-result-{Guid.NewGuid():N}.tmp");
                        Stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                            bufferSize: 64 * 1024, FileOptions.DeleteOnClose);
                        Writer = new BinaryWriter(Stream, Encoding.UTF8, leaveOpen: true);
                    }

                    PageValue = new Page(TotalRows, Stream.Position);
                    Pages.Add(PageValue);
                }

                if (Writer is null)
                {
                    FirstPageRows++;
                }
                else
                {
                    for (int Ordinal = 0; Ordinal < ColumnCount; Ordinal++)
                    {
                        string? Value = Row[Ordinal];
                        Writer.Write(Value is null ? (byte)0 : Row.IsTruncated(Ordinal) ? (byte)2 : (byte)1);
                        if (Value is not null)
                        {
                            Writer.Write(Value);
                        }
                    }
                }

                PageValue.Count++;
                PageValue.Bytes += Row.EstimatedBytes;
                TotalRows++;
            }

            return new PageWrite(FirstPageRows, Pages.Count, TotalRows, RetentionCapped);
        }
    }

    private int ReserveRows(IReadOnlyList<ResultRow> Rows)
    {
        if (RetentionCapped)
        {
            return 0;
        }
        for (int Index = 0; Index < Rows.Count; Index++)
        {
            int Size = Rows[Index].EstimatedBytes;
            int Bytes = Size + Size / 2;
            if (!RowBudget.TryReserve(Bytes))
            {
                RetentionCapped = true;
                return Index;
            }
            ReservedBytes += Bytes;
        }
        return Rows.Count;
    }

    internal string? ReadFullValue(long Row, int Column, int MaxCharacters = StructuredResultValue.MaxCharacters)
    {
        lock (Sync)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            return FullValues.TryGetValue((Row, Column), out var Value) && Value.Length <= MaxCharacters ? Value.Read() : null;
        }
    }

    internal StoredPage ReadPage(int PageIndex)
    {
        lock (Sync)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            ArgumentOutOfRangeException.ThrowIfLessThan(PageIndex, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(PageIndex, Pages.Count);
            var StreamValue = Stream!;
            var Page = Pages[PageIndex];
            Writer!.Flush();
            long End = StreamValue.Position;
            try
            {
                StreamValue.Position = Page.FileOffset;
                using var Reader = new BinaryReader(StreamValue, Encoding.UTF8, leaveOpen: true);
                var Rows = new ResultRow[Page.Count];
                for (int Index = 0; Index < Rows.Length; Index++)
                {
                    var Values = new string?[ColumnCount];
                    bool[]? Truncated = null;
                    for (int Ordinal = 0; Ordinal < ColumnCount; Ordinal++)
                    {
                        byte Flags = Reader.ReadByte();
                        Values[Ordinal] = Flags == 0 ? null : Reader.ReadString();
                        if (Flags == 2)
                        {
                            (Truncated ??= new bool[ColumnCount])[Ordinal] = true;
                        }
                    }
                    Rows[Index] = new ResultRow(Values, Truncated);
                }

                return new StoredPage(Page.FirstRow, Rows);
            }
            finally
            {
                StreamValue.Position = End;
            }
        }
    }

    internal void Flush()
    {
        lock (Sync)
        {
            Writer?.Flush();
        }
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (Disposed)
            {
                return;
            }

            Disposed = true;
            try
            {
                Writer?.Dispose();
            }
            finally
            {
                try
                {
                    Stream?.Dispose();
                    OwnedValueStore?.Dispose();
                }
                finally
                {
                    RowBudget.Release(ReservedBytes);
                }
            }
        }
    }

    private sealed class Page(long FirstRowArgument, long FileOffsetArgument)
    {
        internal long FirstRow { get; } = FirstRowArgument;
        internal long FileOffset { get; } = FileOffsetArgument;
        internal int Count { get; set; }
        internal int Bytes { get; set; }
    }
}

internal readonly record struct PageWrite(int FirstPageRows, int PageCount, long TotalRows, bool RetentionCapped = false);
internal sealed record StoredPage(long FirstRow, IReadOnlyList<ResultRow> Rows);
