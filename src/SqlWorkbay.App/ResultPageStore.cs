using System.IO;
using System.Text;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed class ResultPageStore(int columnCount) : IDisposable
{
    private const int RowsPerPage = 500;
    private const int BytesPerPage = 2 * 1024 * 1024;
    private readonly Lock _sync = new();
    private readonly List<Page> _pages = [new Page(0, 0)];
    private FileStream? _stream;
    private BinaryWriter? _writer;
    private long _totalRows;
    private bool _disposed;

    internal PageWrite Append(IReadOnlyList<ResultRow> rows)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int firstPageRows = 0;
            foreach (var row in rows)
            {
                var page = _pages[^1];
                if (page.Count == RowsPerPage || page.Count > 0 && page.Bytes + row.EstimatedBytes > BytesPerPage)
                {
                    if (_stream is null)
                    {
                        string path = Path.Combine(Path.GetTempPath(), $"sqlworkbay-result-{Guid.NewGuid():N}.tmp");
                        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                            bufferSize: 64 * 1024, FileOptions.DeleteOnClose);
                        _writer = new BinaryWriter(_stream, Encoding.UTF8, leaveOpen: true);
                    }

                    page = new Page(_totalRows, _stream.Position);
                    _pages.Add(page);
                }

                if (_writer is null)
                {
                    firstPageRows++;
                }
                else
                {
                    for (int ordinal = 0; ordinal < columnCount; ordinal++)
                    {
                        string? value = row[ordinal];
                        _writer.Write(value is null ? (byte)0 : row.IsTruncated(ordinal) ? (byte)2 : (byte)1);
                        if (value is not null)
                        {
                            _writer.Write(value);
                        }
                    }
                }

                page.Count++;
                page.Bytes += row.EstimatedBytes;
                _totalRows++;
            }

            return new PageWrite(firstPageRows, _pages.Count, _totalRows);
        }
    }

    internal StoredPage ReadPage(int pageIndex)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentOutOfRangeException.ThrowIfLessThan(pageIndex, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, _pages.Count);
            var stream = _stream!;
            var page = _pages[pageIndex];
            _writer!.Flush();
            long end = stream.Position;
            try
            {
                stream.Position = page.FileOffset;
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
                var rows = new ResultRow[page.Count];
                for (int index = 0; index < rows.Length; index++)
                {
                    var values = new string?[columnCount];
                    bool[]? truncated = null;
                    for (int ordinal = 0; ordinal < columnCount; ordinal++)
                    {
                        byte flags = reader.ReadByte();
                        values[ordinal] = flags == 0 ? null : reader.ReadString();
                        if (flags == 2)
                        {
                            (truncated ??= new bool[columnCount])[ordinal] = true;
                        }
                    }
                    rows[index] = new ResultRow(values, truncated);
                }

                return new StoredPage(page.FirstRow, rows);
            }
            finally
            {
                stream.Position = end;
            }
        }
    }

    internal void Flush()
    {
        lock (_sync)
        {
            _writer?.Flush();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _writer?.Dispose();
            }
            finally
            {
                _stream?.Dispose();
            }
        }
    }

    private sealed class Page(long firstRow, long fileOffset)
    {
        internal long FirstRow { get; } = firstRow;
        internal long FileOffset { get; } = fileOffset;
        internal int Count { get; set; }
        internal int Bytes { get; set; }
    }
}

internal readonly record struct PageWrite(int FirstPageRows, int PageCount, long TotalRows);
internal sealed record StoredPage(long FirstRow, IReadOnlyList<ResultRow> Rows);
