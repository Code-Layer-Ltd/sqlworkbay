using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace SqlWorkbay.Core;

public sealed class StructuredValueBudget(long Limit)
{
    private long Used;

    public bool TryReserve(int Bytes)
    {
        while (true)
        {
            long Previous = Volatile.Read(ref Used);
            if (Bytes > Limit - Previous)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref Used, Previous + Bytes, Previous) == Previous)
            {
                return true;
            }
        }
    }

    public void Release(long Bytes) => Interlocked.Add(ref Used, -Bytes);
}

public sealed class StructuredValueStore(StructuredValueBudget Budget) : IDisposable
{
    private readonly Lock Sync = new();
    private FileStream? Stream;
    private long BytesWritten;
    private bool Disposed;
    public bool CaptureEnabled { get; set; } = true;

    internal long Position
    {
        get { lock (Sync) { return BytesWritten; } }
    }

    // Each store has one producer. Reads use offsets and can run while results are arriving.
    internal bool TryAppend(ReadOnlySpan<char> Text)
    {
        var Bytes = MemoryMarshal.AsBytes(Text);
        lock (Sync)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (!Budget.TryReserve(Bytes.Length))
            {
                return false;
            }
            try
            {
                Stream ??= new FileStream(Path.Combine(Path.GetTempPath(), $"sqlworkbay-values-{Guid.NewGuid():N}.tmp"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
                RandomAccess.Write(Stream.SafeFileHandle, Bytes, BytesWritten);
                BytesWritten += Bytes.Length;
                return true;
            }
            catch
            {
                Budget.Release(Bytes.Length);
                throw;
            }
        }
    }

    internal void Discard(long Offset)
    {
        lock (Sync)
        {
            if (!Disposed && Offset < BytesWritten)
            {
                Stream!.SetLength(Offset);
                Budget.Release(BytesWritten - Offset);
                BytesWritten = Offset;
            }
        }
    }

    internal string Read(long Offset, int Length) => string.Create(Length, (Store: this, Offset), static (Chars, State) =>
    {
        var Bytes = MemoryMarshal.AsBytes(Chars);
        lock (State.Store.Sync)
        {
            ObjectDisposedException.ThrowIf(State.Store.Disposed, State.Store);
            var Handle = State.Store.Stream!.SafeFileHandle;
            long Position = State.Offset;
            while (!Bytes.IsEmpty)
            {
                int Count = RandomAccess.Read(Handle, Bytes, Position);
                if (Count == 0)
                {
                    throw new EndOfStreamException();
                }
                Position += Count;
                Bytes = Bytes[Count..];
            }
        }
    });

    public StoredStructuredValue? Store(string Value)
    {
        if (!CaptureEnabled || Value.Length > StructuredResultValue.MaxCharacters)
        {
            return null;
        }
        long Offset = Position;
        return TryAppend(Value) ? new(this, Offset, Value.Length) : null;
    }

    // The producer appends values in row order before publishing each batch.
    // The discarded rows form a suffix of that batch, so their file space can be returned immediately.
    public void DiscardUnretainedRows(IReadOnlyList<ResultRow> Rows, int RetainedRows, int Columns)
    {
        long Offset = long.MaxValue;
        for (int Row = RetainedRows; Row < Rows.Count; Row++)
        {
            if (!Rows[Row].HasStoredValues)
            {
                continue;
            }
            for (int Column = 0; Column < Columns; Column++)
            {
                if (Rows[Row].GetStoredValue(Column) is { } Value && ReferenceEquals(Value.Store, this))
                {
                    Offset = Math.Min(Offset, Value.Offset);
                }
            }
        }
        if (Offset != long.MaxValue)
        {
            Discard(Offset);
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
                Stream?.Dispose();
            }
            finally
            {
                Budget.Release(BytesWritten);
            }
        }
    }
}

public sealed record StoredStructuredValue(StructuredValueStore Store, long Offset, int Length)
{
    public string Read() => Store.Read(Offset, Length);
}

public sealed class StructuredValueWriter(int PreviewCharacters, StructuredValueStore? Store, CancellationToken Token = default) : TextWriter
{
    private readonly StringBuilder Preview = new(PreviewCharacters + 1);
    private readonly long Offset = Store?.Position ?? 0;
    private StringBuilder? Buffered;
    private int Characters;
    private bool Limited = Store is { CaptureEnabled: false };
    private bool Completed;

    public override Encoding Encoding => Encoding.Unicode;
    public bool CanCapture => !Limited;

    public override void Write(char Value) => Write(new ReadOnlySpan<char>(in Value));

    public override void Write(char[] Buffer, int Index, int Count) => Write(Buffer.AsSpan(Index, Count));

    public override void Write(string? Value) => Write(Value.AsSpan());

    public override void Write(ReadOnlySpan<char> Text)
    {
        Token.ThrowIfCancellationRequested();
        int PreviousPrefix = Preview.Length;
        int Prefix = Math.Min(PreviewCharacters + 1 - Preview.Length, Text.Length);
        Preview.Append(Text[..Prefix]);
        if (Limited)
        {
            return;
        }
        if (Text.Length <= PreviewCharacters - Characters)
        {
            Characters += Text.Length;
            return;
        }
        bool FirstWrite = Characters <= PreviewCharacters;
        if (Text.Length > StructuredResultValue.MaxCharacters - Characters || (Store is not null &&
            ((FirstWrite && PreviousPrefix > 0 && !Store.TryAppend(Preview.ToString(0, PreviousPrefix))) || !Store.TryAppend(Text))))
        {
            Limited = true;
            Store?.Discard(Offset);
            Buffered = null;
            return;
        }
        if (Store is null)
        {
            Buffered ??= new StringBuilder();
            if (FirstWrite && PreviousPrefix > 0)
            {
                Buffered.Append(Preview, 0, PreviousPrefix);
            }
            Buffered.Append(Text);
        }
        Characters += Text.Length;
    }

    public (string Preview, string? Full, StoredStructuredValue? Stored) Complete()
    {
        string Text = Preview.ToString();
        if (Text.Length > PreviewCharacters && !Limited && Characters > 0)
        {
            Completed = true;
            return (Text, Buffered?.ToString(), Store is null ? null : new(Store, Offset, Characters));
        }
        return (Text, null, null);
    }

    protected override void Dispose(bool Disposing)
    {
        if (Disposing && !Completed)
        {
            Store?.Discard(Offset);
        }
        base.Dispose(Disposing);
    }

    public static async ValueTask<(string? Full, StoredStructuredValue? Stored)> ReadAsync(TextReader Reader,
        ReadOnlyMemory<char> Prefix, StructuredValueStore? Store, CancellationToken Token)
    {
        if (Store is { CaptureEnabled: false })
        {
            return default;
        }
        using var Writer = new StructuredValueWriter(Prefix.Length - 1, Store, Token);
        Writer.Write(Prefix.Span);
        var Buffer = ArrayPool<char>.Shared.Rent(16 * 1024);
        try
        {
            while (Writer.CanCapture)
            {
                int Count = await Reader.ReadAsync(Buffer.AsMemory(), Token).ConfigureAwait(false);
                if (Count == 0)
                {
                    break;
                }
                Writer.Write(Buffer.AsSpan(0, Count));
            }
            var Value = Writer.Complete();
            return (Value.Full, Value.Stored);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(Buffer, clearArray: true);
        }
    }
}
