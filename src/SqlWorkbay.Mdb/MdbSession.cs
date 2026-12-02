using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Mdb;

public sealed class MdbSession : IDatabaseSession
{
    private const int ColumnLimit = 256;
    private const int RowsPerBatch = 64;
    private const int BytesPerBatch = 2 * 1024 * 1024;
    private readonly FileStream File;
    private readonly Jet3MdbReader Reader;
    private readonly string Database;
    private readonly SemaphoreSlim Gate = new(1, 1);
    private bool Disposed;

    internal MdbSession(FileStream FileArgument, Jet3MdbReader ReaderArgument, string TargetDatabase)
    {
        File = FileArgument;
        Reader = ReaderArgument;
        Database = TargetDatabase;
    }

    public string ServerVersion => "Jet 3 (Access 97)";
    public string? CurrentDatabase => IsConnected ? Database : null;
    public bool IsConnected => !Volatile.Read(ref Disposed);

    public Task ChangeDatabaseAsync(string TargetDatabase, CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(!IsConnected, this);
        MdbCatalog.ValidateDatabase(Database, TargetDatabase);
        return Task.CompletedTask;
    }

    public async Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit = null)
    {
        await Gate.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            return await Task.Run(() => ReadAsync(Sql, Publish, Token, DefaultSelectLimit), Token)
                .ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Disposed)
            {
                Volatile.Write(ref Disposed, true);
                await File.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<QuerySummary> ReadAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit)
    {
        var Select = MdbSelect.Parse(Sql, Token);
        var Columns = Reader.ReadColumns(Select.Table);
        if (Columns.Count == 0)
        {
            throw new InvalidDataException($"Access table '{Select.Table}' was not found.");
        }

        var ByName = Columns.ToDictionary(Column => Column.Name, StringComparer.OrdinalIgnoreCase);
        var All = Select.Projection.Count == 0
            ? Columns.Select(Column => (Column: Column, Alias: (string?)null)).ToArray()
            : Select.Projection.Select(Item => (Column: Resolve(Item.Column), Item.Alias)).ToArray();
        var Projected = All.Take(ColumnLimit).ToArray();
        var Filters = Select.Where.Select(Predicate => BindPredicate(Resolve(Predicate.Column), Predicate, Token)).ToArray();
        var Sort = Select.OrderBy.Select(Item =>
        {
            var Column = Resolve(Item.Column);
            EnsureComparable(Column);
            return (Column.Name, Item.Descending);
        }).ToArray();

        // An explicit TOP controls the query. Otherwise the workspace's default limits the preview.
        int? Limit = Select.Top ?? (DefaultSelectLimit is > 0 ? DefaultSelectLimit : null);
        var Sorted = Sort.Length == 0 ? null :
            new PriorityQueue<ResultRow, SortKey>(Comparer<SortKey>.Create((Left, Right) => CompareKeys(Right, Left)));
        var Batch = new List<ResultRow>(RowsPerBatch);
        int BatchBytes = 0;
        long PublishedRows = 0;
        bool Shortened = Projected.Length < All.Length;
        if (Select.Where.Any(Predicate => Predicate.Comparison is MdbComparison.Like or MdbComparison.NotLike))
        {
            await Publish(new QueryWarning("MDB LIKE uses a C# pattern matcher with % and _ wildcards. Matches may differ from native SQL LIKE."))
                .ConfigureAwait(false);
        }
        await Publish(new ResultStarted(Projected.Select(Item => Item.Alias ?? Item.Column.Name).ToArray()))
            .ConfigureAwait(false);

        long Matched = 0;
        foreach (var Row in Reader.ReadRows(Select.Table, Token))
        {
            if (!Filters.All(Filter => Filter(Row)))
            {
                continue;
            }

            Matched++;
            if (Sorted is null)
            {
                if (Matched > Limit)
                {
                    if (Select.Top is not null)
                    {
                        break;
                    }
                    continue;
                }
                await PublishRowAsync(FormatRow(Row)).ConfigureAwait(false);
            }
            else
            {
                var Key = new SortKey(Sort.Select(Item => Row[Item.Name]).ToArray(), Matched);
                if (Sorted.Count == Limit && Sorted.TryPeek(out _, out var Last))
                {
                    if (CompareKeys(Key, Last) >= 0)
                    {
                        continue;
                    }
                    Sorted.Dequeue();
                }
                Sorted.Enqueue(FormatRow(Row), Key);
            }
        }

        if (Sorted is not null)
        {
            var Ordered = new ResultRow[Sorted.Count];
            for (int Index = Ordered.Length - 1; Index >= 0; Index--)
            {
                Token.ThrowIfCancellationRequested();
                Ordered[Index] = Sorted.Dequeue();
            }
            foreach (var Row in Ordered)
            {
                await PublishRowAsync(Row).ConfigureAwait(false);
            }
        }

        if (Batch.Count > 0)
        {
            await Publish(new RowsReceived(Batch.ToArray())).ConfigureAwait(false);
        }
        Token.ThrowIfCancellationRequested();
        long RowsRead = Select.Top is null ? Matched : PublishedRows;
        long? Retained = RowsRead > PublishedRows ? PublishedRows : null;
        await Publish(new ResultFinished(RowsRead, Shortened, Retained)).ConfigureAwait(false);
        return new QuerySummary(RowsRead, 1, null, Shortened, Retained);

        Jet3Column Resolve(MdbColumnReference Reference)
        {
            if (Reference.Qualifier is not null &&
                !string.Equals(Reference.Qualifier, Select.Alias ?? Select.Table, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Access table or alias '{Reference.Qualifier}' was not found.");
            }
            return ByName.TryGetValue(Reference.Name, out var Column) ? Column :
                throw new InvalidDataException($"Access column '{Reference.Name}' was not found in '{Select.Table}'.");
        }

        int CompareKeys(SortKey Left, SortKey Right)
        {
            for (int Index = 0; Index < Sort.Length; Index++)
            {
                int Order = Sort[Index].Descending
                    ? CompareValues(Right.Values[Index], Left.Values[Index])
                    : CompareValues(Left.Values[Index], Right.Values[Index]);
                if (Order != 0)
                {
                    return Order;
                }
            }
            return Left.Position.CompareTo(Right.Position);
        }

        ResultRow FormatRow(Jet3Row Row)
        {
            var Values = new string?[Projected.Length];
            bool[]? Truncated = null;
            for (int Index = 0; Index < Projected.Length; Index++)
            {
                Values[Index] = FormatValue(Row[Projected[Index].Column.Name], out bool Partial);
                if (Partial)
                {
                    (Truncated ??= new bool[Projected.Length])[Index] = true;
                }
            }
            return new ResultRow(Values, Truncated);
        }

        async ValueTask PublishRowAsync(ResultRow Row)
        {
            Token.ThrowIfCancellationRequested();
            PublishedRows++;
            Shortened |= Enumerable.Range(0, Projected.Length).Any(Row.IsTruncated);
            Batch.Add(Row);
            BatchBytes += Row.EstimatedBytes;
            if (PublishedRows == 1 || Batch.Count == RowsPerBatch || BatchBytes >= BytesPerBatch)
            {
                await Publish(new RowsReceived(Batch.ToArray())).ConfigureAwait(false);
                Batch.Clear();
                BatchBytes = 0;
            }
        }
    }

    private Func<Jet3Row, bool> BindPredicate(Jet3Column Column, MdbPredicate Predicate, CancellationToken Token)
    {
        if (Predicate.Comparison is MdbComparison.IsNull or MdbComparison.IsNotNull)
        {
            bool IsNull = Predicate.Comparison == MdbComparison.IsNull;
            return Row => (Row[Column.Name] == DBNull.Value) == IsNull;
        }

        if (Predicate.Comparison is MdbComparison.Like or MdbComparison.NotLike)
        {
            if (Column.Type is not (0x0a or 0x0c))
            {
                throw new NotSupportedException($"MDB LIKE requires an Access Text or Memo column. '{Column.Name}' is {Column.TypeName}.");
            }
            string Pattern = (string)Predicate.Literal!;
            bool Negate = Predicate.Comparison == MdbComparison.NotLike;
            return Row => Row.ReadPatternText(Column.Name) is { } Value && MatchesLike(Value, Pattern, Token) != Negate;
        }

        EnsureComparable(Column);
        object Comparison = CoerceLiteral(Column, Predicate.Literal);
        return Row =>
        {
            object Value = Row[Column.Name];
            if (Value == DBNull.Value)
            {
                return false;
            }
            int Order = CompareValues(Value, Comparison);
            return Predicate.Comparison switch
            {
                MdbComparison.Equal => Order == 0,
                MdbComparison.NotEqual => Order != 0,
                MdbComparison.Less => Order < 0,
                MdbComparison.AtMost => Order <= 0,
                MdbComparison.Greater => Order > 0,
                MdbComparison.AtLeast => Order >= 0,
                _ => throw new InvalidOperationException()
            };
        };
    }

    private static bool MatchesLike(ReadOnlySpan<char> Value, ReadOnlySpan<char> Pattern, CancellationToken Token)
    {
        int TextIndex = 0;
        int PatternIndex = 0;
        int LastWildcard = -1;
        int WildcardEnd = 0;
        int Steps = 0;
        while (TextIndex < Value.Length)
        {
            if ((Steps++ & 4095) == 0)
            {
                Token.ThrowIfCancellationRequested();
            }
            if (PatternIndex < Pattern.Length)
            {
                char Next = Pattern[PatternIndex];
                if (Next == '%')
                {
                    LastWildcard = PatternIndex++;
                    WildcardEnd = TextIndex;
                    continue;
                }
                if (Next == '_' || Value.Slice(TextIndex, 1).Equals(Pattern.Slice(PatternIndex, 1), StringComparison.OrdinalIgnoreCase))
                {
                    TextIndex++;
                    PatternIndex++;
                    continue;
                }
            }
            if (LastWildcard < 0)
            {
                return false;
            }
            // Let the most recent % absorb one more character before retrying the suffix.
            PatternIndex = LastWildcard + 1;
            TextIndex = ++WildcardEnd;
        }
        return Pattern[PatternIndex..].IndexOfAnyExcept('%') < 0;
    }

    private static void EnsureComparable(Jet3Column Column)
    {
        if (!Column.IsComparable)
        {
            throw new NotSupportedException($"Access MDB comparisons and sorting do not support {Column.TypeName} fields.");
        }
    }

    private static object CoerceLiteral(Jet3Column Column, object? Literal)
    {
        return (Column.Type, literal: Literal) switch
        {
            (0x01, bool Value) => Value,
            ( >= 0x02 and <= 0x05, MdbNumber Number) when decimal.TryParse(Number.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out decimal Value) => Value,
            (0x06, MdbNumber Number) when float.TryParse(Number.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out float Value) && float.IsFinite(Value) => Value,
            (0x07, MdbNumber Number) when double.TryParse(Number.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out double Value) && double.IsFinite(Value) => Value,
            (0x08, DateTime Value) => Value,
            (0x0a, string Value) => Value,
            (0x0f, string Value) when Guid.TryParse(Value, out var Id) => Id,
            _ => throw new InvalidDataException($"The comparison value does not match '{Column.Name}' ({Column.TypeName}).")
        };
    }

    private int CompareValues(object Left, object Right)
    {
        if (ReferenceEquals(Left, Right))
        {
            return 0;
        }
        if (Left == DBNull.Value)
        {
            return -1;
        }
        if (Right == DBNull.Value)
        {
            return 1;
        }
        if (Left is string First && Right is string Second)
        {
            return Reader.CompareText(First, Second);
        }
        if (Right is decimal Target)
        {
            return Convert.ToDecimal(Left, CultureInfo.InvariantCulture).CompareTo(Target);
        }
        return ((IComparable)Left).CompareTo(Right);
    }

    private static string? FormatValue(object Value, out bool Truncated)
    {
        Truncated = false;
        if (Value is Jet3LongValue LongValue)
        {
            Truncated = LongValue.Truncated;
            return LongValue.Text;
        }
        if (Value is byte[] Bytes)
        {
            Truncated = Bytes.Length > Jet3MdbReader.BinaryPreviewLimit;
            return "0x" + Convert.ToHexString(Bytes.AsSpan(0, Math.Min(Bytes.Length, Jet3MdbReader.BinaryPreviewLimit)));
        }
        return Value switch
        {
            DBNull => null,
            DateTime Date => Date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            IFormattable Formattable => Formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => Value.ToString()
        };
    }

    private readonly record struct SortKey(object[] Values, long Position);
}
