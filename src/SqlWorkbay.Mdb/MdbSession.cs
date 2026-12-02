using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Mdb;

public sealed class MdbSession : IDatabaseSession
{
    private const int ColumnLimit = 256;
    private const int RowsPerBatch = 64;
    private const int BytesPerBatch = 2 * 1024 * 1024;
    private readonly FileStream _file;
    private readonly Jet3MdbReader _reader;
    private readonly string _database;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    internal MdbSession(FileStream file, Jet3MdbReader reader, string database)
    {
        _file = file;
        _reader = reader;
        _database = database;
    }

    public string ServerVersion => "Jet 3 (Access 97)";
    public string? CurrentDatabase => IsConnected ? _database : null;
    public bool IsConnected => !Volatile.Read(ref _disposed);

    public Task ChangeDatabaseAsync(string database, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(!IsConnected, this);
        MdbCatalog.ValidateDatabase(_database, database);
        return Task.CompletedTask;
    }

    public async Task<QuerySummary> ExecuteAsync(string sql, Func<QueryUpdate, ValueTask> publish,
        CancellationToken cancellationToken, int? defaultSelectLimit = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() => ReadAsync(sql, publish, cancellationToken, defaultSelectLimit), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed)
            {
                Volatile.Write(ref _disposed, true);
                await _file.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<QuerySummary> ReadAsync(string sql, Func<QueryUpdate, ValueTask> publish,
        CancellationToken token, int? defaultSelectLimit)
    {
        var select = MdbSelect.Parse(sql, token);
        var columns = _reader.ReadColumns(select.Table);
        if (columns.Count == 0)
        {
            throw new InvalidDataException($"Access table '{select.Table}' was not found.");
        }

        var byName = columns.ToDictionary(column => column.Name, StringComparer.OrdinalIgnoreCase);
        var all = select.Projection.Count == 0
            ? columns.Select(column => (Column: column, Alias: (string?)null)).ToArray()
            : select.Projection.Select(item => (Column: Resolve(item.Column), item.Alias)).ToArray();
        var projected = all.Take(ColumnLimit).ToArray();
        var filters = select.Where.Select(predicate => BindPredicate(Resolve(predicate.Column), predicate, token)).ToArray();
        var sort = select.OrderBy.Select(item =>
        {
            var column = Resolve(item.Column);
            EnsureComparable(column);
            return (column.Name, item.Descending);
        }).ToArray();

        // An explicit TOP controls the query. Otherwise the workspace's default limits the preview.
        int? limit = select.Top ?? (defaultSelectLimit is > 0 ? defaultSelectLimit : null);
        var sorted = sort.Length == 0 ? null :
            new PriorityQueue<ResultRow, SortKey>(Comparer<SortKey>.Create((left, right) => CompareKeys(right, left)));
        var batch = new List<ResultRow>(RowsPerBatch);
        int batchBytes = 0;
        long publishedRows = 0;
        bool shortened = projected.Length < all.Length;
        if (select.Where.Any(predicate => predicate.Comparison is MdbComparison.Like or MdbComparison.NotLike))
        {
            await publish(new QueryWarning("MDB LIKE uses a C# pattern matcher with % and _ wildcards. Matches may differ from native SQL LIKE."))
                .ConfigureAwait(false);
        }
        await publish(new ResultStarted(projected.Select(item => item.Alias ?? item.Column.Name).ToArray()))
            .ConfigureAwait(false);

        long matched = 0;
        foreach (var row in _reader.ReadRows(select.Table, token))
        {
            if (!filters.All(filter => filter(row)))
            {
                continue;
            }

            matched++;
            if (sorted is null)
            {
                if (matched > limit)
                {
                    if (select.Top is not null)
                    {
                        break;
                    }
                    continue;
                }
                await PublishRowAsync(FormatRow(row)).ConfigureAwait(false);
            }
            else
            {
                var key = new SortKey(sort.Select(item => row[item.Name]).ToArray(), matched);
                if (sorted.Count == limit && sorted.TryPeek(out _, out var last))
                {
                    if (CompareKeys(key, last) >= 0)
                    {
                        continue;
                    }
                    sorted.Dequeue();
                }
                sorted.Enqueue(FormatRow(row), key);
            }
        }

        if (sorted is not null)
        {
            var ordered = new ResultRow[sorted.Count];
            for (int index = ordered.Length - 1; index >= 0; index--)
            {
                token.ThrowIfCancellationRequested();
                ordered[index] = sorted.Dequeue();
            }
            foreach (var row in ordered)
            {
                await PublishRowAsync(row).ConfigureAwait(false);
            }
        }

        if (batch.Count > 0)
        {
            await publish(new RowsReceived(batch.ToArray())).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        long rowsRead = select.Top is null ? matched : publishedRows;
        long? retained = rowsRead > publishedRows ? publishedRows : null;
        await publish(new ResultFinished(rowsRead, shortened, retained)).ConfigureAwait(false);
        return new QuerySummary(rowsRead, 1, null, shortened, retained);

        Jet3Column Resolve(MdbColumnReference reference)
        {
            if (reference.Qualifier is not null &&
                !string.Equals(reference.Qualifier, select.Alias ?? select.Table, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Access table or alias '{reference.Qualifier}' was not found.");
            }
            return byName.TryGetValue(reference.Name, out var column) ? column :
                throw new InvalidDataException($"Access column '{reference.Name}' was not found in '{select.Table}'.");
        }

        int CompareKeys(SortKey left, SortKey right)
        {
            for (int index = 0; index < sort.Length; index++)
            {
                int order = sort[index].Descending
                    ? CompareValues(right.Values[index], left.Values[index])
                    : CompareValues(left.Values[index], right.Values[index]);
                if (order != 0)
                {
                    return order;
                }
            }
            return left.Position.CompareTo(right.Position);
        }

        ResultRow FormatRow(Jet3Row row)
        {
            var values = new string?[projected.Length];
            bool[]? truncated = null;
            for (int index = 0; index < projected.Length; index++)
            {
                values[index] = FormatValue(row[projected[index].Column.Name], out bool partial);
                if (partial)
                {
                    (truncated ??= new bool[projected.Length])[index] = true;
                }
            }
            return new ResultRow(values, truncated);
        }

        async ValueTask PublishRowAsync(ResultRow row)
        {
            token.ThrowIfCancellationRequested();
            publishedRows++;
            shortened |= Enumerable.Range(0, projected.Length).Any(row.IsTruncated);
            batch.Add(row);
            batchBytes += row.EstimatedBytes;
            if (publishedRows == 1 || batch.Count == RowsPerBatch || batchBytes >= BytesPerBatch)
            {
                await publish(new RowsReceived(batch.ToArray())).ConfigureAwait(false);
                batch.Clear();
                batchBytes = 0;
            }
        }
    }

    private Func<Jet3Row, bool> BindPredicate(Jet3Column column, MdbPredicate predicate, CancellationToken token)
    {
        if (predicate.Comparison is MdbComparison.IsNull or MdbComparison.IsNotNull)
        {
            bool isNull = predicate.Comparison == MdbComparison.IsNull;
            return row => (row[column.Name] == DBNull.Value) == isNull;
        }

        if (predicate.Comparison is MdbComparison.Like or MdbComparison.NotLike)
        {
            if (column.Type is not (0x0a or 0x0c))
            {
                throw new NotSupportedException($"MDB LIKE requires an Access Text or Memo column. '{column.Name}' is {column.TypeName}.");
            }
            string pattern = (string)predicate.Literal!;
            bool negate = predicate.Comparison == MdbComparison.NotLike;
            return row => row.ReadPatternText(column.Name) is { } value && MatchesLike(value, pattern, token) != negate;
        }

        EnsureComparable(column);
        object comparison = CoerceLiteral(column, predicate.Literal);
        return row =>
        {
            object value = row[column.Name];
            if (value == DBNull.Value)
            {
                return false;
            }
            int order = CompareValues(value, comparison);
            return predicate.Comparison switch
            {
                MdbComparison.Equal => order == 0,
                MdbComparison.NotEqual => order != 0,
                MdbComparison.Less => order < 0,
                MdbComparison.AtMost => order <= 0,
                MdbComparison.Greater => order > 0,
                MdbComparison.AtLeast => order >= 0,
                _ => throw new InvalidOperationException()
            };
        };
    }

    private static bool MatchesLike(ReadOnlySpan<char> value, ReadOnlySpan<char> pattern, CancellationToken token)
    {
        int textIndex = 0;
        int patternIndex = 0;
        int lastWildcard = -1;
        int wildcardEnd = 0;
        int steps = 0;
        while (textIndex < value.Length)
        {
            if ((steps++ & 4095) == 0)
            {
                token.ThrowIfCancellationRequested();
            }
            if (patternIndex < pattern.Length)
            {
                char next = pattern[patternIndex];
                if (next == '%')
                {
                    lastWildcard = patternIndex++;
                    wildcardEnd = textIndex;
                    continue;
                }
                if (next == '_' || value.Slice(textIndex, 1).Equals(pattern.Slice(patternIndex, 1), StringComparison.OrdinalIgnoreCase))
                {
                    textIndex++;
                    patternIndex++;
                    continue;
                }
            }
            if (lastWildcard < 0)
            {
                return false;
            }
            // Let the most recent % absorb one more character before retrying the suffix.
            patternIndex = lastWildcard + 1;
            textIndex = ++wildcardEnd;
        }
        return pattern[patternIndex..].IndexOfAnyExcept('%') < 0;
    }

    private static void EnsureComparable(Jet3Column column)
    {
        if (!column.IsComparable)
        {
            throw new NotSupportedException($"Access MDB comparisons and sorting do not support {column.TypeName} fields.");
        }
    }

    private static object CoerceLiteral(Jet3Column column, object? literal)
    {
        return (column.Type, literal) switch
        {
            (0x01, bool value) => value,
            (>= 0x02 and <= 0x05, MdbNumber number) when decimal.TryParse(number.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out decimal value) => value,
            (0x06, MdbNumber number) when float.TryParse(number.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out float value) && float.IsFinite(value) => value,
            (0x07, MdbNumber number) when double.TryParse(number.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) => value,
            (0x08, DateTime value) => value,
            (0x0a, string value) => value,
            (0x0f, string value) when Guid.TryParse(value, out var id) => id,
            _ => throw new InvalidDataException($"The comparison value does not match '{column.Name}' ({column.TypeName}).")
        };
    }

    private int CompareValues(object left, object right)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }
        if (left == DBNull.Value)
        {
            return -1;
        }
        if (right == DBNull.Value)
        {
            return 1;
        }
        if (left is string first && right is string second)
        {
            return _reader.CompareText(first, second);
        }
        if (right is decimal target)
        {
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture).CompareTo(target);
        }
        return ((IComparable)left).CompareTo(right);
    }

    private static string? FormatValue(object value, out bool truncated)
    {
        truncated = false;
        if (value is Jet3LongValue longValue)
        {
            truncated = longValue.Truncated;
            return longValue.Text;
        }
        if (value is byte[] bytes)
        {
            truncated = bytes.Length > Jet3MdbReader.BinaryPreviewLimit;
            return "0x" + Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, Jet3MdbReader.BinaryPreviewLimit)));
        }
        return value switch
        {
            DBNull => null,
            DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }

    private readonly record struct SortKey(object[] Values, long Position);
}
