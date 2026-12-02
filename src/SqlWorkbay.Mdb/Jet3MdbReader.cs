using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SqlWorkbay.Mdb;

// Jet 3 page and record layout: https://github.com/mdbtools/mdbtools/blob/dev/HACKING.md
internal sealed class Jet3MdbReader
{
    private static ReadOnlyMemory<byte> GetRecord(byte[] Page, int Slot, out int Flags)
    {
        int RowCount = BinaryPrimitives.ReadUInt16LittleEndian(Page.AsSpan(8));
        int DirectoryEnd = 10 + (RowCount * sizeof(ushort));
        if (DirectoryEnd > PageSize || Slot >= RowCount)
            throw new InvalidDataException("The Access database contains an invalid row directory.");

        int DirectoryOffset = 10 + (Slot * sizeof(ushort));
        int RawOffset = BinaryPrimitives.ReadUInt16LittleEndian(Page.AsSpan(DirectoryOffset));
        Flags = RawOffset & 0xc000;
        int Start = RawOffset & 0x1fff;
        int End = Slot == 0 ? PageSize : BinaryPrimitives.ReadUInt16LittleEndian(Page.AsSpan(DirectoryOffset - sizeof(ushort))) & 0x1fff;
        if (Start < DirectoryEnd || End < Start || End > PageSize)
            throw new InvalidDataException("The Access database contains an invalid row offset.");

        return Page.AsMemory(Start, End - Start);
    }

    private static void AddMappedPages(List<int> Pages, ReadOnlySpan<byte> Bitmap, int FirstPage)
    {
        for (int ByteIndex = 0; ByteIndex < Bitmap.Length; ByteIndex++)
        {
            for (int Bit = 0; Bit < 8 && (Bitmap[ByteIndex] >> Bit) != 0; Bit++)
            {
                if ((Bitmap[ByteIndex] & (1 << Bit)) != 0)
                    Pages.Add(checked(FirstPage + (ByteIndex * 8) + Bit));
            }
        }
    }

    private const int PageSize = 2048;
    internal const int TextPreviewLimit = 2048;
    internal const int BinaryPreviewLimit = 128;

    internal Jet3MdbReader(FileStream File, CancellationToken Token)
    {
        this.File = File;
        long Length = File.Length;
        if (Length < 3 * PageSize || Length % PageSize != 0)
            throw new InvalidDataException("The Access file does not contain complete Jet 3 pages.");
        PageCount = Length / PageSize;

        byte[] Header = new byte[PageSize];
        ReadPage(0, Header);
        if (Header[0] != 0 || !Header.AsSpan(4, 15).SequenceEqual("Standard Jet DB"u8) || Header[20] != 0)
            throw new NotSupportedException("Open an Access 97 (Jet 3) MDB file. This file uses a different database format.");

        // Jet 3 masks these header fields with a fixed sequence. No database password is used.
        ReadOnlySpan<byte> HeaderMask =
        [
            0xe4, 0xc3, 0x7b, 0x42, 0xfb, 0x8a, 0xbc, 0x4e, 0x86, 0xfb, 0xec, 0x37, 0x5d, 0x44,
            0x9c, 0xfa, 0xc6, 0x5e, 0x28, 0xe6, 0x13, 0xb6, 0x8a, 0x60, 0x54, 0x94, 0x7b, 0x36
        ];
        var Metadata = Header.AsSpan(0x3a, HeaderMask.Length);
        for (int Index = 0; Index < Metadata.Length; Index++)
            Metadata[Index] ^= HeaderMask[Index];

        if (Metadata[4..].ContainsAnyExcept((byte)0))
            throw new NotSupportedException("The Access file must be unencrypted and password-free.");

        int Collation = BinaryPrimitives.ReadUInt16LittleEndian(Metadata);
        int CodePage = BinaryPrimitives.ReadUInt16LittleEndian(Metadata[2..]);
        TextEncoding = CodePagesEncodingProvider.Instance.GetEncoding(CodePage)
            ?? throw new NotSupportedException($"Access code page {CodePage} is unsupported.");
        TextComparer = CultureInfo.GetCultureInfo(Collation).CompareInfo;

        foreach (var Row in ReadRows(ReadTable(2), Token))
        {
            if (Row["Type"] is (short)1 && Row["Name"] is string Name && Row["Id"] is int Id
                && Row["Flags"] is int Flags && (Flags & unchecked((int)0x80000002)) == 0)
            {
                TablePages.Add(Name, Id & 0x00ffffff);
            }
        }
    }

    internal IEnumerable<string> TableNames => TablePages.Keys;

    internal IReadOnlyList<Jet3Column> ReadColumns(string Table) => TablePages.ContainsKey(Table)
        ? GetTable(Table).Columns.Values.OrderBy(Column => Column.Slot).ToArray()
        : [];

    internal IEnumerable<Jet3Row> ReadRows(string Table, CancellationToken Token) =>
        ReadRows(GetTable(Table), Token);

    internal int CompareText(string Left, string Right) =>
        TextComparer.Compare(Left, Right, CompareOptions.IgnoreCase);

    private TableDefinition GetTable(string TableName)
    {
        if (Tables.TryGetValue(TableName, out var Table))
            return Table;
        if (!TablePages.TryGetValue(TableName, out int Page))
            throw new InvalidDataException($"Access table '{TableName}' was not found.");

        Table = ReadTable(Page);
        Tables.Add(TableName, Table);
        return Table;
    }

    private TableDefinition ReadTable(int PageNumber)
    {
        byte[] Page = new byte[PageSize];
        ReadPage(PageNumber, Page);
        if (Page[0] != 2)
            throw new InvalidDataException("The Access catalog contains an invalid table page.");

        int Length = BinaryPrimitives.ReadInt32LittleEndian(Page.AsSpan(8));
        int ColumnCount = BinaryPrimitives.ReadUInt16LittleEndian(Page.AsSpan(25));
        int IndexCount = BinaryPrimitives.ReadInt32LittleEndian(Page.AsSpan(31));
        int ColumnStart = 43 + (8 * IndexCount);
        int NameStart = ColumnStart + (18 * ColumnCount);
        if (ColumnCount is < 1 or > byte.MaxValue || IndexCount is < 0 or > byte.MaxValue
            || Length < NameStart - 8 || Length > ushort.MaxValue)
        {
            throw new InvalidDataException("The Access database contains an invalid table definition.");
        }

        var Definition = new byte[Length + 8];
        Page.AsSpan(0, Math.Min(PageSize, Definition.Length)).CopyTo(Definition);
        for (int Offset = PageSize; Offset < Definition.Length;)
        {
            int NextPage = BinaryPrimitives.ReadInt32LittleEndian(Page.AsSpan(4));
            if (NextPage == 0)
                throw new InvalidDataException("The Access table definition is incomplete.");

            ReadPage(NextPage, Page);
            if (Page[0] != 2)
                throw new InvalidDataException("The Access table definition has an invalid continuation page.");

            int Count = Math.Min(PageSize - 8, Definition.Length - Offset);
            Page.AsSpan(8, Count).CopyTo(Definition.AsSpan(Offset));
            Offset += Count;
        }

        int NameOffset = NameStart;
        var Columns = new Dictionary<string, Jet3Column>(ColumnCount, StringComparer.OrdinalIgnoreCase);
        bool HasVariableColumns = BinaryPrimitives.ReadUInt16LittleEndian(Definition.AsSpan(23)) > 0;
        for (int Index = 0; Index < ColumnCount; Index++)
        {
            if (NameOffset >= Definition.Length)
                throw new InvalidDataException("The Access table has a missing column name.");

            int NameLength = Definition[NameOffset++];
            if (NameLength == 0 || NameLength > Definition.Length - NameOffset)
                throw new InvalidDataException("The Access table contains an invalid column name.");

            string Name = TextEncoding.GetString(Definition, NameOffset, NameLength);
            NameOffset += NameLength;
            var Entry = Definition.AsSpan(ColumnStart + (18 * Index), 18);
            int Type = Entry[0];
            int Slot = BinaryPrimitives.ReadUInt16LittleEndian(Entry[1..]);
            if (Slot >= byte.MaxValue)
                throw new InvalidDataException("The Access table contains an invalid column slot.");

            bool IsFixed = (Entry[13] & 1) != 0;
            int ValueOffset = BinaryPrimitives.ReadUInt16LittleEndian(IsFixed ? Entry[14..] : Entry[3..]);
            int Size = BinaryPrimitives.ReadUInt16LittleEndian(Entry[16..]);
            int CodePage = BinaryPrimitives.ReadUInt16LittleEndian(Entry[11..]);
            Encoding Encoding = (Type is 0x0a or 0x0c) && CodePage != 0 && CodePage != TextEncoding.CodePage
                ? CodePagesEncodingProvider.Instance.GetEncoding(CodePage) ?? throw new NotSupportedException($"Access code page {CodePage} is unsupported.")
                : TextEncoding;
            Columns.Add(Name, new Jet3Column(Name, Type, Slot, IsFixed, ValueOffset, Size, Encoding));
        }

        uint UsageMap = BinaryPrimitives.ReadUInt32LittleEndian(Definition.AsSpan(35));
        return new TableDefinition(PageNumber, UsageMap, HasVariableColumns, Columns);
    }

    private IEnumerable<Jet3Row> ReadRows(TableDefinition Table, CancellationToken Token)
    {
        var Record = new TableRecord(this, Table);
        // The current row is valid until the iterator moves to the next record.
        var Row = new Jet3Row((Name, Preview) => Record.GetValue(Name, Preview, Token));
        foreach (int PageNumber in GetMappedPages(Table.UsageMap, Token))
        {
            Token.ThrowIfCancellationRequested();
            if (!Record.LoadPage(PageNumber))
            {
                continue;
            }

            for (int Slot = 0; Slot < Record.RowCount; Slot++)
            {
                Token.ThrowIfCancellationRequested();
                if (Record.LoadSlot(Slot))
                {
                    yield return Row;
                }
            }
        }
    }

    private List<int> GetMappedPages(uint Pointer, CancellationToken Token)
    {
        byte[] Page = new byte[PageSize];
        ReadPage((int)(Pointer >> 8), Page);
        if (Page[0] != 1)
            throw new InvalidDataException("The Access database contains an invalid usage map page.");
        var Map = GetRecord(Page, (byte)Pointer, out _).Span;
        if (Map.Length < 5)
            throw new InvalidDataException("The Access database contains an incomplete page usage map.");

        var Pages = new List<int>();
        if (Map[0] == 0)
            AddMappedPages(Pages, Map[5..], BinaryPrimitives.ReadInt32LittleEndian(Map[1..]));
        else if (Map[0] == 1)
        {
            byte[] Bitmap = new byte[PageSize];
            for (int Offset = 1; Offset <= Map.Length - sizeof(int); Offset += sizeof(int))
            {
                Token.ThrowIfCancellationRequested();
                int MapPage = BinaryPrimitives.ReadInt32LittleEndian(Map[Offset..]);
                if (MapPage == 0)
                    continue;

                ReadPage(MapPage, Bitmap);
                if (Bitmap[0] != 5)
                    throw new InvalidDataException("The Access database contains an invalid allocation bitmap.");

                AddMappedPages(Pages, Bitmap.AsSpan(4), (Offset / sizeof(int)) * (PageSize - 4) * 8);
            }
        }
        else
            throw new NotSupportedException("The Access database uses an unsupported page usage map.");
        return Pages;
    }

    private void ReadPage(int PageNumber, byte[] Buffer)
    {
        if (PageNumber < 0 || PageNumber >= PageCount)
            throw new InvalidDataException("The Access database references a page outside the file.");

        File.Position = (long)PageNumber * PageSize;
        File.ReadExactly(Buffer);
    }

    private Jet3LongValue ReadLongValue(ReadOnlySpan<byte> Field, Jet3Column Column, bool Preview, CancellationToken Token)
    {
        const int HeaderSize = 12;
        if (Field.Length < HeaderSize)
        {
            throw new InvalidDataException("The Access database contains an incomplete long value header.");
        }

        uint LengthAndFlags = BinaryPrimitives.ReadUInt32LittleEndian(Field);
        int Length = (int)(LengthAndFlags & 0x3fffffff);
        bool IsText = Column.Type == 0x0c;
        int MaxBytes = IsText ? (Preview ? Column.Encoding.GetMaxByteCount(TextPreviewLimit) : Length) : BinaryPreviewLimit;
        int BytesToRead = Math.Min(Length, MaxBytes);
        var Data = new ArrayBufferWriter<byte>();

        if ((LengthAndFlags & 0x80000000) != 0)
        {
            if (Length > Field.Length - HeaderSize)
            {
                throw new InvalidDataException("The Access database contains an incomplete inline long value.");
            }
            Data.Write(Field.Slice(HeaderSize, BytesToRead));
        }
        else
        {
            bool SingleRecord = (LengthAndFlags & 0x40000000) != 0;
            uint Pointer = BinaryPrimitives.ReadUInt32LittleEndian(Field[4..]);
            var Page = new byte[PageSize];
            var Visited = new HashSet<uint>();
            while (Data.WrittenCount < BytesToRead)
            {
                Token.ThrowIfCancellationRequested();
                if (Pointer == 0 || !Visited.Add(Pointer))
                {
                    throw new InvalidDataException("The Access database contains an incomplete or cyclic long value.");
                }
                ReadPage((int)(Pointer >> 8), Page);
                if (Page[0] != 1 || !Page.AsSpan(4, 4).SequenceEqual("LVAL"u8))
                {
                    throw new InvalidDataException("The Access database contains an invalid long value page.");
                }
                var Record = GetRecord(Page, (byte)Pointer, out _).Span;
                if (!SingleRecord)
                {
                    if (Record.Length <= sizeof(uint))
                    {
                        throw new InvalidDataException("The Access database contains an incomplete long value record.");
                    }
                    Pointer = BinaryPrimitives.ReadUInt32LittleEndian(Record);
                    Record = Record[sizeof(uint)..];
                }
                else
                {
                    Pointer = 0;
                }

                int Count = Math.Min(Record.Length, BytesToRead - Data.WrittenCount);
                Data.Write(Record[..Count]);
            }
        }

        string Text = IsText ? Column.Encoding.GetString(Data.WrittenSpan) : "0x" + Convert.ToHexString(Data.WrittenSpan);
        bool ClippedText = Preview && IsText && Text.Length > TextPreviewLimit;
        return new Jet3LongValue(ClippedText ? Text[..TextPreviewLimit] : Text, Length > BytesToRead || ClippedText);
    }

    private readonly FileStream File;
    private readonly long PageCount;
    private readonly Encoding TextEncoding;
    private readonly CompareInfo TextComparer;
    private readonly Dictionary<string, int> TablePages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TableDefinition> Tables = new(StringComparer.OrdinalIgnoreCase);

    private sealed record TableDefinition(int PageNumber, uint UsageMap, bool HasVariableColumns,
        Dictionary<string, Jet3Column> Columns);

    private sealed class TableRecord(Jet3MdbReader Reader, TableDefinition Table)
    {
        internal bool LoadPage(int PageNumber)
        {
            if (PageNumber == DataPage)
                return true;
            Reader.ReadPage(PageNumber, Page);
            if (!IsTablePage(Page))
            {
                DataPage = -1;
                return false;
            }
            DataPage = PageNumber;
            return true;
        }

        internal bool LoadSlot(int Slot)
        {
            int RawOffset = 10 + (Slot * sizeof(ushort));
            if (RawOffset >= PageSize - 1)
                throw new InvalidDataException("The Access database contains an invalid row count.");
            if ((Page[RawOffset + 1] & 0x80) != 0)
                return false;

            var Record = GetRecord(Page, Slot, out int Flags);
            if (Flags == 0x4000)
            {
                if (Record.Length < sizeof(uint))
                    throw new InvalidDataException("The Access database contains an incomplete overflow pointer.");

                uint Pointer = BinaryPrimitives.ReadUInt32LittleEndian(Record.Span);
                int TargetPage = (int)(Pointer >> 8);
                if (TargetPage != CachedOverflowPage)
                {
                    Reader.ReadPage(TargetPage, OverflowPage);
                    if (!IsTablePage(OverflowPage))
                        throw new InvalidDataException("The Access database contains an invalid overflow page.");
                    CachedOverflowPage = TargetPage;
                }
                Record = GetRecord(OverflowPage, (byte)Pointer, out int TargetFlags);
                if (TargetFlags != 0x8000)
                    throw new InvalidDataException("The Access database contains an invalid overflow row.");
            }

            SetBytes(Record);
            return true;
        }

        internal object GetValue(string Name, bool Preview, CancellationToken Token)
        {
            if (!Table.Columns.TryGetValue(Name, out var Column))
                throw new IndexOutOfRangeException($"Access column '{Name}' was not found.");

            var Record = Bytes.Span;
            if (Column.Slot >= Record[0])
                return Column.Type == 1 ? false : DBNull.Value;

            bool HasValue = (Record[NullMaskOffset + (Column.Slot / 8)] & (1 << (Column.Slot % 8))) != 0;
            if (Column.Type == 1)
                return HasValue;
            if (!HasValue)
                return DBNull.Value;

            ReadOnlySpan<byte> Value;
            if (Column.IsFixed)
            {
                int ValueOffset = Column.Offset + 1;
                if (Column.Size > NullMaskOffset - ValueOffset)
                    throw new InvalidDataException($"Access column '{Name}' is outside its data row.");
                Value = Record.Slice(ValueOffset, Column.Size);
            }
            else
            {
                if (VariableCount < 0)
                    ReadVariableOffsets();
                if (Column.Offset >= VariableCount)
                    return DBNull.Value;
                Value = Record[VariableOffsets[Column.Offset]..VariableOffsets[Column.Offset + 1]];
            }

            return Column.Type switch
            {
                0x02 => Value[0],
                0x03 => BinaryPrimitives.ReadInt16LittleEndian(Value),
                0x04 => BinaryPrimitives.ReadInt32LittleEndian(Value),
                0x05 => BinaryPrimitives.ReadInt64LittleEndian(Value) / 10000m,
                0x06 => BinaryPrimitives.ReadSingleLittleEndian(Value),
                0x07 => BinaryPrimitives.ReadDoubleLittleEndian(Value),
                0x08 => DateTime.FromOADate(BinaryPrimitives.ReadDoubleLittleEndian(Value)),
                0x09 => Value.ToArray(),
                0x0a => Column.Encoding.GetString(Value),
                0x0b or 0x0c => Reader.ReadLongValue(Value, Column, Preview, Token),
                0x0f => new Guid(Value),
                _ => throw new NotSupportedException($"Access column '{Name}' uses unsupported type 0x{Column.Type:X2}.")
            };
        }

        private bool IsTablePage(byte[] Page) => Page[0] == 1 && BinaryPrimitives.ReadInt32LittleEndian(Page.AsSpan(4)) == Table.PageNumber;

        private void SetBytes(ReadOnlyMemory<byte> Bytes)
        {
            if (Bytes.Length < 2 || Bytes.Span[0] == 0)
                throw new InvalidDataException("The Access database contains an incomplete data row.");

            this.Bytes = Bytes;
            int NullMaskLength = (Bytes.Span[0] + 7) / 8;
            NullMaskOffset = Bytes.Length - NullMaskLength;
            if (NullMaskOffset < 1)
                throw new InvalidDataException("The Access database contains an incomplete row null mask.");
            VariableCount = -1;
        }

        private void ReadVariableOffsets()
        {
            var Record = Bytes.Span;
            if (!Table.HasVariableColumns || NullMaskOffset < 2)
                throw new InvalidDataException("The Access database contains an invalid variable-length row.");

            VariableCount = Record[NullMaskOffset - 1];
            int JumpCount = (Record.Length - 1) / 256;
            int FirstOffset = NullMaskOffset - 2 - JumpCount;
            int DataEnd = FirstOffset - VariableCount;
            if (DataEnd < 1)
                throw new InvalidDataException("The Access database contains an incomplete variable offset table.");

            // Only the low byte of each offset is stored. Jump entries mark columns
            // where the high byte increments, and may include one padding entry.
            int UsedJumps = 0;
            int LastOffset = 1;
            for (int Index = 0; Index <= VariableCount; Index++)
            {
                while (UsedJumps < JumpCount && Record[NullMaskOffset - 2 - UsedJumps] == Index)
                    UsedJumps++;

                int Offset = Record[FirstOffset - Index] + (UsedJumps * 256);
                if (Offset < LastOffset || Offset > DataEnd)
                    throw new InvalidDataException("The Access database contains an invalid variable-length field.");

                VariableOffsets[Index] = Offset;
                LastOffset = Offset;
            }
        }

        internal int RowCount => BinaryPrimitives.ReadUInt16LittleEndian(Page.AsSpan(8));

        private readonly byte[] Page = new byte[PageSize];
        private readonly byte[] OverflowPage = new byte[PageSize];
        private readonly int[] VariableOffsets = new int[byte.MaxValue + 1];
        private ReadOnlyMemory<byte> Bytes;
        private int NullMaskOffset;
        private int VariableCount;
        private int DataPage = -1;
        private int CachedOverflowPage = -1;
    }
}
