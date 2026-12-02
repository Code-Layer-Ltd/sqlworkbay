using System.Buffers.Binary;
using System.IO;
using System.Text;
using SqlWorkbay.Core;
using SqlWorkbay.Mdb;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckMdbAsync()
    {
        string DirectoryPath = Directory.CreateTempSubdirectory("SqlWorkbayMdb-").FullName;
        try
        {
            string FilePath = WriteMdbFixture(DirectoryPath);
            byte[] Original = await File.ReadAllBytesAsync(FilePath);
            var Catalog = new MdbCatalog(FilePath);
            string Database = (await Catalog.ListDatabasesAsync(default)).Single();
            var Table = (await Catalog.ListObjectsAsync(Database, default)).Single();
            var Columns = await Catalog.ListColumnsAsync(Database, "inventory LIST", default);
            Check(Table.Name == "Inventory list" && Table.DatabaseName == Database &&
                Columns.Select(Column => Column.Name).SequenceEqual(["Item ID", "Label", "Created", "Notes", "Payload"]) &&
                (await Catalog.ListColumnsAsync(Database, "missing", default)).Count == 0,
                "MDB must expose local table names and typed columns without system or linked tables.");

            await using var Session = await Catalog.ConnectAsync(Database, default);
            var (Preview, _, Rows, PreviewWarnings) = await ReadAsync(MdbStatements.SelectRows(Table, 2));
            Check(Preview.RowsRead == 2 && Preview.RowsRetained is null && Preview.PreviewLimited && Rows.Length == 2 &&
                Rows[0][1] == "Tea's blend" && Rows[0][3] == "Short note" && Rows[0][4]?.StartsWith("0x", StringComparison.Ordinal) == true &&
                Rows[0].IsTruncated(4) && Rows[1][3]?.Length == 2048 && Rows[1].IsTruncated(3) && PreviewWarnings.Length == 0,
                "MDB preview must stream selected rows and correctly cap inline, single-page, and chained long values.");

            var (_, Headers, Filtered, _) = await ReadAsync("""
                SELECT TOP 2 i.[Item ID] AS [ID] FROM [Inventory list] AS i
                WHERE i.Created >= #2026-01-01# AND i.Label IS NOT NULL ORDER BY i.[Item ID] DESC;
                """);
            Check(Headers.SequenceEqual(["ID"]) && Filtered.Select(Row => Row[0]).SequenceEqual(["2", "1"]),
                "MDB SELECT must resolve aliases, compare dates, and order by a column.");

            var (_, _, Selected, _) = await ReadAsync("SELECT [Item ID] FROM [Inventory list] WHERE Label = 'tea''s blend';");
            Check(Selected.Single()[0] == "1", "MDB must unescape text literals and compare text case-insensitively.");
            var (_, _, Matched, Warnings) = await ReadAsync("""
                SELECT [Item ID] FROM [Inventory list] AS i
                WHERE i.Label LIKE 'TEA''S%%bl_nd' AND i.Label NOT LIKE 'c%';
                """);
            Check(Matched.Single()[0] == "1" && Warnings is [{ Text: var Warning }] &&
                Warning.Contains("C# pattern matcher", StringComparison.Ordinal),
                "MDB LIKE must handle case, quoted text, both wildcards, and a single warning for the query.");
            var (_, _, Negated, _) = await ReadAsync("SELECT [Item ID] FROM [Inventory list] WHERE Label NOT LIKE 'T%';");
            Check(Negated.Select(Row => Row[0]).SequenceEqual(["2"]), "MDB NOT LIKE must exclude NULL values.");
            var (_, _, Absent, EmptyWarnings) = await ReadAsync("SELECT [Item ID] FROM [Inventory list] WHERE Label LIKE 'e';");
            Check(Absent.Length == 0 && EmptyWarnings.Length == 1, "MDB LIKE must match the whole value and warn even with no matches.");
            var (_, _, FullMemo, _) = await ReadAsync("SELECT [Item ID] FROM [Inventory list] WHERE Notes LIKE '%end marker';");
            Check(FullMemo.Single()[0] == "2", "MDB LIKE must match memo text beyond the result preview cutoff.");
            var (_, _, SortedMatch, _) = await ReadAsync("""
                SELECT TOP 1 [Item ID] FROM [Inventory list] WHERE Label LIKE '%e%' ORDER BY [Item ID] DESC;
                """);
            Check(SortedMatch.Single()[0] == "2", "MDB LIKE must filter before sorting and applying TOP.");
            var (Limited, _, Retained, _) = await ReadAsync("SELECT [Item ID] FROM [Inventory list] ORDER BY [Item ID] DESC;", 1);
            Check(Limited.RowsRead == 3 && Limited.RowsRetained == 1 && Retained.Single()[0] == "3",
                "MDB must enforce the configured preview limit after sorting the matching rows.");

            await ExpectAsync<NotSupportedException>(() => ReadAsync("DELETE FROM [Inventory list];"));
            await ExpectAsync<NotSupportedException>(() => ReadAsync("SELECT * FROM [Inventory list] WHERE [Item ID] LIKE '%';"));
            await ExpectAsync<NotSupportedException>(() => ReadAsync("SELECT * FROM [Inventory list] WHERE Label LIKE 3;"));
            await ExpectAsync<NotSupportedException>(() => ReadAsync("SELECT * FROM [Inventory list]; DELETE FROM [Inventory list];"));
            using var Cancel = new CancellationTokenSource();
            await ExpectAsync<OperationCanceledException>(() => Session.ExecuteAsync(
                "SELECT * FROM [Inventory list]", _ => new ValueTask(Cancel.CancelAsync()), Cancel.Token));
            Check((await File.ReadAllBytesAsync(FilePath)).AsSpan().SequenceEqual(Original),
                "MDB catalog browsing and query execution must leave the database file unchanged.");

            string Unsupported = Path.Combine(DirectoryPath, "unsupported.mdb");
            Original[0x14] = 1;
            await File.WriteAllBytesAsync(Unsupported, Original);
            await ExpectAsync<NotSupportedException>(() => new MdbCatalog(Unsupported).ConnectAsync(null, default));
            Original[0x14] = 0;
            Original[0x55] ^= 1;
            await File.WriteAllBytesAsync(Unsupported, Original);
            await ExpectAsync<NotSupportedException>(() => new MdbCatalog(Unsupported).ConnectAsync(null, default));
            Console.WriteLine("PASS Access 97 catalog, read-only SELECT, LIKE warnings, long values, cancellation, and unsupported files");

            async Task<(QuerySummary Summary, IReadOnlyList<string> Columns, ResultRow[] Rows, QueryWarning[] Warnings)> ReadAsync(
                string Sql, int? Limit = null)
            {
                var Updates = new List<QueryUpdate>();
                var Summary = await Session.ExecuteAsync(Sql, Update =>
                {
                    Updates.Add(Update);
                    return ValueTask.CompletedTask;
                }, default, Limit);
                return (Summary, Updates.OfType<ResultStarted>().Single().Columns,
                    Updates.OfType<RowsReceived>().SelectMany(Batch => Batch.Rows).ToArray(), Updates.OfType<QueryWarning>().ToArray());
            }
        }
        finally
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    internal static string WriteMdbFixture(string Directory)
    {
        const int PageSize = 2048;
        var Fixture = new byte[8 * PageSize];
        "Standard Jet DB"u8.CopyTo(Fixture.AsSpan(4));
        Convert.FromHexString("EDC79F46FB8ABC4E86FBEC375D449CFAC65E28E613B68A6054947B36").CopyTo(Fixture, 0x3a);

        WriteDataPage(1, 0, [0, 0, 0, 0, 0, 1 << 3], [0, 0, 0, 0, 0, 1 << 5]);
        WriteTable(2, 0x100, (0x03, "Type", true, 0, 2), (0x04, "Id", true, 2, 4),
            (0x04, "Flags", true, 6, 4), (0x0a, "Name", false, 0, 64));
        WriteDataPage(3, 2, CatalogRow(1, 4, 0, "Inventory list"), CatalogRow(1, 2, int.MinValue, "MSysObjects"),
            CatalogRow(6, 0, 0, "Linked inventory"));
        WriteTable(4, 0x101, (0x04, "Item ID", true, 0, 4), (0x0a, "Label", false, 0, 50),
            (0x08, "Created", true, 4, 8), (0x0c, "Notes", false, 1, 0), (0x0b, "Payload", false, 2, 0));

        WriteDataPage(5, 4, InventoryRow(1, "Tea's blend", LongValue(0x80000000, 10, 0, "Short note"u8.ToArray()),
                LongValue(0x40000000, 140, 0x701)),
            InventoryRow(2, "Coffee", LongValue(0, 2300, 0x600), null),
            InventoryRow(3, null, null, null));
        WriteDataPage(6, 0x4c41564c, ChainRecord(0x700, 1900));
        var MemoTail = ChainRecord(0, 400);
        "end marker"u8.CopyTo(MemoTail.AsSpan(MemoTail.Length - "end marker"u8.Length));
        WriteDataPage(7, 0x4c41564c, MemoTail, Enumerable.Repeat((byte)0xab, 140).ToArray());

        string FilePath = Path.Combine(Directory, "fixture.mdb");
        File.WriteAllBytes(FilePath, Fixture);
        return FilePath;

        void WriteTable(int Number, int UsageMap, params (byte Type, string Name, bool Fixed, short Offset, short Size)[] Columns)
        {
            var Page = Fixture.AsSpan(Number * PageSize, PageSize);
            Page[0] = 2;
            BinaryPrimitives.WriteInt16LittleEndian(Page[23..], (short)Columns.Count(Column => !Column.Fixed));
            BinaryPrimitives.WriteInt16LittleEndian(Page[25..], (short)Columns.Length);
            BinaryPrimitives.WriteInt32LittleEndian(Page[35..], UsageMap);
            int NamePosition = 43 + (18 * Columns.Length);
            for (int Index = 0; Index < Columns.Length; Index++)
            {
                var Column = Columns[Index];
                var Entry = Page[(43 + (18 * Index))..];
                Entry[0] = Column.Type;
                BinaryPrimitives.WriteInt16LittleEndian(Entry[1..], (short)Index);
                Entry[13] = Column.Fixed ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteInt16LittleEndian(Entry[(Column.Fixed ? 14 : 3)..], Column.Offset);
                BinaryPrimitives.WriteInt16LittleEndian(Entry[16..], Column.Size);
                Page[NamePosition++] = (byte)Column.Name.Length;
                NamePosition += Encoding.ASCII.GetBytes(Column.Name, Page[NamePosition..]);
            }
            BinaryPrimitives.WriteInt32LittleEndian(Page[8..], NamePosition - 8);
        }

        void WriteDataPage(int Number, int Owner, params byte[][] Records)
        {
            var Page = Fixture.AsSpan(Number * PageSize, PageSize);
            Page[0] = 1;
            BinaryPrimitives.WriteInt32LittleEndian(Page[4..], Owner);
            BinaryPrimitives.WriteInt16LittleEndian(Page[8..], (short)Records.Length);
            int End = PageSize;
            for (int Index = 0; Index < Records.Length; Index++)
            {
                End -= Records[Index].Length;
                Records[Index].CopyTo(Page[End..]);
                BinaryPrimitives.WriteInt16LittleEndian(Page[(10 + (Index * 2))..], (short)End);
            }
        }

        static byte[] CatalogRow(short Type, int Id, int Flags, string Name)
        {
            byte[] Fields = new byte[10];
            BinaryPrimitives.WriteInt16LittleEndian(Fields, Type);
            BinaryPrimitives.WriteInt32LittleEndian(Fields.AsSpan(2), Id);
            BinaryPrimitives.WriteInt32LittleEndian(Fields.AsSpan(6), Flags);
            return Row(4, Fields, 0b1111, Encoding.ASCII.GetBytes(Name));
        }

        static byte[] InventoryRow(int Id, string? Label, byte[]? Notes, byte[]? Payload)
        {
            byte[] Fields = new byte[12];
            BinaryPrimitives.WriteInt32LittleEndian(Fields, Id);
            BinaryPrimitives.WriteDoubleLittleEndian(Fields.AsSpan(4), new DateTime(2026, 1, Id).ToOADate());
            byte Mask = (byte)(0b00101 | (Label is null ? 0 : 0b00010) | (Notes is null ? 0 : 0b01000) |
                (Payload is null ? 0 : 0b10000));
            return Row(5, Fields, Mask, Label is null ? null : Encoding.ASCII.GetBytes(Label), Notes, Payload);
        }

        static byte[] Row(byte Columns, byte[] FixedFields, byte Mask, params byte[]?[] VariableFields)
        {
            var RowValue = new List<byte> { Columns };
            RowValue.AddRange(FixedFields);
            var Offsets = new List<byte>();
            foreach (var Field in VariableFields)
            {
                Offsets.Add((byte)RowValue.Count);
                RowValue.AddRange(Field ?? []);
            }
            Offsets.Add((byte)RowValue.Count);
            Offsets.Reverse();
            RowValue.AddRange(Offsets);
            RowValue.Add((byte)VariableFields.Length);
            RowValue.Add(Mask);
            return RowValue.ToArray();
        }

        static byte[] LongValue(uint Flags, uint Length, uint Pointer, byte[]? Inline = null)
        {
            var Field = new byte[12 + (Inline?.Length ?? 0)];
            BinaryPrimitives.WriteUInt32LittleEndian(Field, Flags | Length);
            BinaryPrimitives.WriteUInt32LittleEndian(Field.AsSpan(4), Pointer);
            Inline?.CopyTo(Field, 12);
            return Field;
        }

        static byte[] ChainRecord(uint Next, int Length)
        {
            var Field = new byte[Length + 4];
            BinaryPrimitives.WriteUInt32LittleEndian(Field, Next);
            Field.AsSpan(4).Fill((byte)'m');
            return Field;
        }
    }
}
