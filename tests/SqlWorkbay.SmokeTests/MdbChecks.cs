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
        string directory = Directory.CreateTempSubdirectory("SqlWorkbayMdb-").FullName;
        try
        {
            string path = WriteMdbFixture(directory);
            byte[] original = await File.ReadAllBytesAsync(path);
            var catalog = new MdbCatalog(path);
            string database = (await catalog.ListDatabasesAsync(default)).Single();
            var table = (await catalog.ListObjectsAsync(database, default)).Single();
            var columns = await catalog.ListColumnsAsync(database, "inventory LIST", default);
            Check(table.Name == "Inventory list" && table.DatabaseName == database &&
                columns.Select(column => column.Name).SequenceEqual(["Item ID", "Label", "Created", "Notes", "Payload"]) &&
                (await catalog.ListColumnsAsync(database, "missing", default)).Count == 0,
                "MDB must expose local table names and typed columns without system or linked tables.");

            await using var session = await catalog.ConnectAsync(database, default);
            var (preview, _, rows, previewWarnings) = await ReadAsync(MdbStatements.SelectRows(table, 2));
            Check(preview.RowsRead == 2 && preview.RowsRetained is null && preview.PreviewLimited && rows.Length == 2 &&
                rows[0][1] == "Tea's blend" && rows[0][3] == "Short note" && rows[0][4]?.StartsWith("0x", StringComparison.Ordinal) == true &&
                rows[0].IsTruncated(4) && rows[1][3]?.Length == 2048 && rows[1].IsTruncated(3) && previewWarnings.Length == 0,
                "MDB preview must stream selected rows and correctly cap inline, single-page, and chained long values.");

            var (_, headers, filtered, _) = await ReadAsync("""
                SELECT TOP 2 i.[Item ID] AS [ID] FROM [Inventory list] AS i
                WHERE i.Created >= #2026-01-01# AND i.Label IS NOT NULL ORDER BY i.[Item ID] DESC;
                """);
            Check(headers.SequenceEqual(["ID"]) && filtered.Select(row => row[0]).SequenceEqual(["2", "1"]),
                "MDB SELECT must resolve aliases, compare dates, and order by a column.");

            var (_, _, selected, _) = await ReadAsync("SELECT [Item ID] FROM [Inventory list] WHERE Label = 'tea''s blend';");
            Check(selected.Single()[0] == "1", "MDB must unescape text literals and compare text case-insensitively.");
            var (_, _, matched, warnings) = await ReadAsync("""
                SELECT [Item ID] FROM [Inventory list] AS i
                WHERE i.Label LIKE 'TEA''S%%bl_nd' AND i.Label NOT LIKE 'c%';
                """);
            Check(matched.Single()[0] == "1" && warnings is [{ Text: var warning }] &&
                warning.Contains("C# pattern matcher", StringComparison.Ordinal),
                "MDB LIKE must handle case, quoted text, both wildcards, and a single warning for the query.");
            var (_, _, negated, _) = await ReadAsync("SELECT [Item ID] FROM [Inventory list] WHERE Label NOT LIKE 'T%';");
            Check(negated.Select(row => row[0]).SequenceEqual(["2"]), "MDB NOT LIKE must exclude NULL values.");
            var (_, _, absent, emptyWarnings) = await ReadAsync("SELECT [Item ID] FROM [Inventory list] WHERE Label LIKE 'e';");
            Check(absent.Length == 0 && emptyWarnings.Length == 1, "MDB LIKE must match the whole value and warn even with no matches.");
            var (_, _, fullMemo, _) = await ReadAsync("SELECT [Item ID] FROM [Inventory list] WHERE Notes LIKE '%end marker';");
            Check(fullMemo.Single()[0] == "2", "MDB LIKE must match memo text beyond the result preview cutoff.");
            var (_, _, sortedMatch, _) = await ReadAsync("""
                SELECT TOP 1 [Item ID] FROM [Inventory list] WHERE Label LIKE '%e%' ORDER BY [Item ID] DESC;
                """);
            Check(sortedMatch.Single()[0] == "2", "MDB LIKE must filter before sorting and applying TOP.");
            var (limited, _, retained, _) = await ReadAsync("SELECT [Item ID] FROM [Inventory list] ORDER BY [Item ID] DESC;", 1);
            Check(limited.RowsRead == 3 && limited.RowsRetained == 1 && retained.Single()[0] == "3",
                "MDB must enforce the configured preview limit after sorting the matching rows.");

            await ExpectAsync<NotSupportedException>(() => ReadAsync("DELETE FROM [Inventory list];"));
            await ExpectAsync<NotSupportedException>(() => ReadAsync("SELECT * FROM [Inventory list] WHERE [Item ID] LIKE '%';"));
            await ExpectAsync<NotSupportedException>(() => ReadAsync("SELECT * FROM [Inventory list] WHERE Label LIKE 3;"));
            await ExpectAsync<NotSupportedException>(() => ReadAsync("SELECT * FROM [Inventory list]; DELETE FROM [Inventory list];"));
            using var cancel = new CancellationTokenSource();
            await ExpectAsync<OperationCanceledException>(() => session.ExecuteAsync(
                "SELECT * FROM [Inventory list]", _ =>
                {
                    cancel.Cancel();
                    return ValueTask.CompletedTask;
                }, cancel.Token));
            Check((await File.ReadAllBytesAsync(path)).AsSpan().SequenceEqual(original),
                "MDB catalog browsing and query execution must leave the database file unchanged.");

            string unsupported = Path.Combine(directory, "unsupported.mdb");
            original[0x14] = 1;
            await File.WriteAllBytesAsync(unsupported, original);
            await ExpectAsync<NotSupportedException>(() => new MdbCatalog(unsupported).ConnectAsync(null, default));
            original[0x14] = 0;
            original[0x55] ^= 1;
            await File.WriteAllBytesAsync(unsupported, original);
            await ExpectAsync<NotSupportedException>(() => new MdbCatalog(unsupported).ConnectAsync(null, default));
            Console.WriteLine("PASS Access 97 catalog, read-only SELECT, LIKE warnings, long values, cancellation, and unsupported files");

            async Task<(QuerySummary Summary, IReadOnlyList<string> Columns, ResultRow[] Rows, QueryWarning[] Warnings)> ReadAsync(
                string sql, int? limit = null)
            {
                var updates = new List<QueryUpdate>();
                var summary = await session.ExecuteAsync(sql, update =>
                {
                    updates.Add(update);
                    return ValueTask.CompletedTask;
                }, default, limit);
                return (summary, updates.OfType<ResultStarted>().Single().Columns,
                    updates.OfType<RowsReceived>().SelectMany(batch => batch.Rows).ToArray(), updates.OfType<QueryWarning>().ToArray());
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    internal static string WriteMdbFixture(string directory)
    {
        const int pageSize = 2048;
        var fixture = new byte[8 * pageSize];
        "Standard Jet DB"u8.CopyTo(fixture.AsSpan(4));
        Convert.FromHexString("EDC79F46FB8ABC4E86FBEC375D449CFAC65E28E613B68A6054947B36").CopyTo(fixture, 0x3a);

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
        var memoTail = ChainRecord(0, 400);
        "end marker"u8.CopyTo(memoTail.AsSpan(memoTail.Length - "end marker"u8.Length));
        WriteDataPage(7, 0x4c41564c, memoTail, Enumerable.Repeat((byte)0xab, 140).ToArray());

        string path = Path.Combine(directory, "fixture.mdb");
        File.WriteAllBytes(path, fixture);
        return path;

        void WriteTable(int number, int usageMap, params (byte Type, string Name, bool Fixed, short Offset, short Size)[] columns)
        {
            var page = fixture.AsSpan(number * pageSize, pageSize);
            page[0] = 2;
            BinaryPrimitives.WriteInt16LittleEndian(page[23..], (short)columns.Count(column => !column.Fixed));
            BinaryPrimitives.WriteInt16LittleEndian(page[25..], (short)columns.Length);
            BinaryPrimitives.WriteInt32LittleEndian(page[35..], usageMap);
            int namePosition = 43 + 18 * columns.Length;
            for (int index = 0; index < columns.Length; index++)
            {
                var column = columns[index];
                var entry = page[(43 + 18 * index)..];
                entry[0] = column.Type;
                BinaryPrimitives.WriteInt16LittleEndian(entry[1..], (short)index);
                entry[13] = column.Fixed ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteInt16LittleEndian(entry[(column.Fixed ? 14 : 3)..], column.Offset);
                BinaryPrimitives.WriteInt16LittleEndian(entry[16..], column.Size);
                page[namePosition++] = (byte)column.Name.Length;
                namePosition += Encoding.ASCII.GetBytes(column.Name, page[namePosition..]);
            }
            BinaryPrimitives.WriteInt32LittleEndian(page[8..], namePosition - 8);
        }

        void WriteDataPage(int number, int owner, params byte[][] records)
        {
            var page = fixture.AsSpan(number * pageSize, pageSize);
            page[0] = 1;
            BinaryPrimitives.WriteInt32LittleEndian(page[4..], owner);
            BinaryPrimitives.WriteInt16LittleEndian(page[8..], (short)records.Length);
            int end = pageSize;
            for (int index = 0; index < records.Length; index++)
            {
                end -= records[index].Length;
                records[index].CopyTo(page[end..]);
                BinaryPrimitives.WriteInt16LittleEndian(page[(10 + index * 2)..], (short)end);
            }
        }

        static byte[] CatalogRow(short type, int id, int flags, string name)
        {
            byte[] fields = new byte[10];
            BinaryPrimitives.WriteInt16LittleEndian(fields, type);
            BinaryPrimitives.WriteInt32LittleEndian(fields.AsSpan(2), id);
            BinaryPrimitives.WriteInt32LittleEndian(fields.AsSpan(6), flags);
            return Row(4, fields, 0b1111, Encoding.ASCII.GetBytes(name));
        }

        static byte[] InventoryRow(int id, string? label, byte[]? notes, byte[]? payload)
        {
            byte[] fields = new byte[12];
            BinaryPrimitives.WriteInt32LittleEndian(fields, id);
            BinaryPrimitives.WriteDoubleLittleEndian(fields.AsSpan(4), new DateTime(2026, 1, id).ToOADate());
            byte mask = (byte)(0b00101 | (label is null ? 0 : 0b00010) | (notes is null ? 0 : 0b01000) |
                (payload is null ? 0 : 0b10000));
            return Row(5, fields, mask, label is null ? null : Encoding.ASCII.GetBytes(label), notes, payload);
        }

        static byte[] Row(byte columns, byte[] fixedFields, byte mask, params byte[]?[] variableFields)
        {
            var row = new List<byte> { columns };
            row.AddRange(fixedFields);
            var offsets = new List<byte>();
            foreach (var field in variableFields)
            {
                offsets.Add((byte)row.Count);
                row.AddRange(field ?? []);
            }
            offsets.Add((byte)row.Count);
            offsets.Reverse();
            row.AddRange(offsets);
            row.Add((byte)variableFields.Length);
            row.Add(mask);
            return row.ToArray();
        }

        static byte[] LongValue(uint flags, uint length, uint pointer, byte[]? inline = null)
        {
            var field = new byte[12 + (inline?.Length ?? 0)];
            BinaryPrimitives.WriteUInt32LittleEndian(field, flags | length);
            BinaryPrimitives.WriteUInt32LittleEndian(field.AsSpan(4), pointer);
            inline?.CopyTo(field, 12);
            return field;
        }

        static byte[] ChainRecord(uint next, int length)
        {
            var field = new byte[length + 4];
            BinaryPrimitives.WriteUInt32LittleEndian(field, next);
            field.AsSpan(4).Fill((byte)'m');
            return field;
        }
    }
}
