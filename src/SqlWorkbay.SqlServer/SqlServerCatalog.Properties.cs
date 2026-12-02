using System.Data;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    private const string PropertiesObjectFilter = "o.object_id = OBJECT_ID(QUOTENAME(@schema) + '.' + QUOTENAME(@name))";
    private const decimal BytesPerPage = 8192;
    private const string PartitionPermissionNote =
        "Allocation sizes require VIEW DATABASE PERFORMANCE STATE and VIEW SECURITY DEFINITION in this database.";

    public async Task<DatabaseProperties> ReadDatabasePropertiesAsync(string Database, CancellationToken Token)
    {
        var Collations = await ReadAsync(Database, "SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'));",
            null, Row => OptionalString(Row, 0), Token).ConfigureAwait(false);
        var Files = await ReadAsync(Database, """
            SELECT name, type_desc, CONVERT(bigint, size),
                CASE WHEN type = 0 THEN CONVERT(bigint, FILEPROPERTY(name, 'SpaceUsed')) END
            FROM sys.database_files ORDER BY file_id;
            """, null, Row =>
            {
                string Type = Row.GetString(1);
                return new DatabaseStorageFile(Row.GetString(0), Type, Row.GetInt64(2) * BytesPerPage, PageBytes(Row, 3))
                {
                    AllocationLabel = Type switch { "ROWS" => "Data files", "LOG" => "Log files", _ => Type }
                };
            }, Token).ConfigureAwait(false);
        var Objects = await ListObjectsAsync(Database, Token).ConfigureAwait(false);
        var (Partitions, Note) = await ReadPropertiesPartitionsAsync(Database, Table: null, Token).ConfigureAwait(false);
        var Storage = Partitions.ToLookup(Partition => (Partition.Schema, Partition.Name));
        var Tables = Objects.Where(Item => Item.Kind == DatabaseObjectKind.Table).Select(Item =>
            new TableSpace(Item, ReadObjectSpace(Storage[(Item.Schema, Item.Name)]))).ToArray();
        return new DatabaseProperties(Tables, Files, Collations.SingleOrDefault(), DateTimeOffset.UtcNow,
            JoinNote(Note, "Table sizes cover reported on-disk partitions. File allocation includes data and log files."));
    }

    public async Task<ObjectProperties> ReadObjectPropertiesAsync(DatabaseObject Item, CancellationToken Token)
    {
        var Headers = await ReadAsync(Item.DatabaseName, $"""
            SELECT o.type, ISNULL(t.is_memory_optimized, 0),
                   CASE WHEN o.type = 'V' THEN OBJECT_DEFINITION(o.object_id) END,
                   CAST(CASE WHEN t.filestream_data_space_id > 0 THEN 1 ELSE 0 END AS bit)
            FROM sys.objects AS o LEFT JOIN sys.tables AS t ON o.object_id = t.object_id
            WHERE {PropertiesObjectFilter} AND o.type IN ('U','V');
            """, Command => AddObjectParameters(Command, Item), Row => new SqlObjectPropertiesHeader(
                Row.GetString(0).TrimEnd() == "V", Row.GetBoolean(1), OptionalString(Row, 2), Row.GetBoolean(3)), Token).ConfigureAwait(false);
        var Header = Headers.SingleOrDefault();
        if (Header is null || Header.IsView != (Item.Kind == DatabaseObjectKind.View))
        {
            throw new InvalidOperationException("The object is no longer visible under this name. Refresh Object Explorer.");
        }

        var (Stats, PermissionNote) = await ReadPropertiesPartitionsAsync(Item.DatabaseName, Item, Token).ConfigureAwait(false);
        var Indexes = await ReadPropertiesIndexesAsync(Item, Stats, Token).ConfigureAwait(false);
        var BasePartitions = Stats.Where(Partition => Partition.IndexId <= 1).ToArray();
        var Partitions = BasePartitions.Select(Partition => new ObjectPartition($"Partition {Partition.Number}",
            new ObjectSpace(Partition.Rows, Partition.Used, null, Partition.Reserved), Partition.Compression)).ToArray();
        string? Kind = Header.IsMemoryOptimized ? "Memory optimized" :
            Indexes.FirstOrDefault(Index => Index.Type.StartsWith("CLUSTERED", StringComparison.Ordinal))?.Type ??
            (Header.IsView ? null : "Heap");
        var Columns = Header.IsView ? await ListColumnsAsync(Item, Token).ConfigureAwait(false) : [];
        string? Note = Header.IsView && Header.Definition is null ? "The view definition is restricted or encrypted." : null;
        if (Header.IsMemoryOptimized || Header.HasFileStream || Indexes.Any(Index => Index.Type is "XML" or "SPATIAL" or "FULLTEXT" or "JSON"))
        {
            Note = JoinNote(Note, "Storage totals cover reported on-disk partitions. Special storage may be accounted for separately.");
        }
        return new ObjectProperties(ReadObjectSpace(Stats), Kind, null, null, Partitions, Indexes, Columns, Header.Definition,
            DateTimeOffset.UtcNow, JoinNote(PermissionNote, Note));
    }

    public async Task<decimal> CountTableRowsAsync(DatabaseObject Table, CancellationToken Token)
    {
        if (Table.Kind != DatabaseObjectKind.Table)
        {
            throw new ArgumentException("Choose a table to count its rows.", nameof(Table));
        }
        await using var Connection = SqlServerSession.CreateConnection(OptionsArgument, Table.DatabaseName);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var Command = new SqlCommand($"SELECT COUNT_BIG(*) FROM {SqlServerLanguage.QualifiedName(Table)};", Connection)
        {
            CommandTimeout = 0
        };
        return await Command.ExecuteScalarAsync(Token).ConfigureAwait(false) is long Count
            ? Count : throw new InvalidOperationException("SQL Server returned no row count.");
    }

    private async Task<(IReadOnlyList<SqlPartitionSpace> Rows, string? Note)> ReadPropertiesPartitionsAsync(
        string Database, DatabaseObject? Table, CancellationToken Token)
    {
        try
        {
            return (await ReadPartitionsAsync(IncludeAllocation: true).ConfigureAwait(false), null);
        }
        catch (SqlException Exception) when (Exception.Number is 229 or 297 or 300)
        {
            return (await ReadPartitionsAsync(IncludeAllocation: false).ConfigureAwait(false), PartitionPermissionNote);
        }

        Task<IReadOnlyList<SqlPartitionSpace>> ReadPartitionsAsync(bool IncludeAllocation)
        {
            string Values = IncludeAllocation ? "d.row_count, d.used_page_count, d.reserved_page_count" :
                "p.rows, CAST(NULL AS bigint), CAST(NULL AS bigint)";
            string Join = IncludeAllocation ? "LEFT JOIN sys.dm_db_partition_stats AS d ON p.partition_id = d.partition_id" : "";
            string Scope = Table is null ? "o.is_ms_shipped = 0 AND o.type = 'U'" : PropertiesObjectFilter;
            return ReadAsync(Database, $"""
                SELECT s.name, o.name, p.index_id, p.partition_number, p.data_compression_desc, {Values}
                FROM sys.partitions AS p
                JOIN sys.objects AS o ON p.object_id = o.object_id
                JOIN sys.schemas AS s ON o.schema_id = s.schema_id
                JOIN sys.indexes AS i ON i.object_id = p.object_id AND i.index_id = p.index_id
                LEFT JOIN sys.tables AS t ON t.object_id = o.object_id
                {Join}
                WHERE {Scope} AND i.is_hypothetical = 0 AND ISNULL(t.is_memory_optimized, 0) = 0
                ORDER BY s.name, o.name, p.index_id, p.partition_number;
                """, Table is null ? null : Command => AddObjectParameters(Command, Table),
                Row => new SqlPartitionSpace(Row.GetString(0), Row.GetString(1), Row.GetInt32(2), Row.GetInt32(3),
                    Row.GetString(4), Row.IsDBNull(5) ? null : Row.GetInt64(5), PageBytes(Row, 6), PageBytes(Row, 7)), Token);
        }
    }

    private async Task<IReadOnlyList<ObjectIndex>> ReadPropertiesIndexesAsync(
        DatabaseObject Table, IReadOnlyList<SqlPartitionSpace> Partitions, CancellationToken Token)
    {
        var Keys = await ReadAsync(Table.DatabaseName, $"""
            SELECT i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_disabled, i.filter_definition,
                   c.name, CAST(ic.key_ordinal AS int), ic.is_included_column, ic.is_descending_key, ic.index_column_id,
                   CASE WHEN i.data_space_id > 0 THEN i.allow_page_locks END, i.is_unique_constraint
            FROM sys.objects AS o JOIN sys.indexes AS i ON i.object_id = o.object_id
            LEFT JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            LEFT JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE {PropertiesObjectFilter} AND i.index_id > 0 AND i.is_hypothetical = 0
            UNION ALL
            SELECT -1, cat.name, N'FULLTEXT', CAST(0 AS bit), CAST(0 AS bit),
                   CAST(CASE WHEN f.is_enabled = 1 THEN 0 ELSE 1 END AS bit), NULL,
                   c.name, 0, CAST(0 AS bit), CAST(0 AS bit), fc.column_id, CAST(NULL AS bit), CAST(0 AS bit)
            FROM sys.objects AS o JOIN sys.fulltext_indexes AS f ON f.object_id = o.object_id
            JOIN sys.fulltext_catalogs AS cat ON cat.fulltext_catalog_id = f.fulltext_catalog_id
            LEFT JOIN sys.fulltext_index_columns AS fc ON fc.object_id = o.object_id
            LEFT JOIN sys.columns AS c ON c.object_id = fc.object_id AND c.column_id = fc.column_id
            WHERE {PropertiesObjectFilter}
            ORDER BY 2, 12;
            """, Command => AddObjectParameters(Command, Table), Row =>
        {
            string Type = Row.GetString(2);
            int Position = Row.IsDBNull(8) ? 0 : Row.GetInt32(8);
            string? Name = OptionalString(Row, 7);
            bool Included = !Row.IsDBNull(9) && Row.GetBoolean(9) && !Type.Contains("COLUMNSTORE", StringComparison.Ordinal);
            var Column = Name is null ? null : new ObjectIndexColumn(Name, Position > 0 ? Position : null,
                Position > 0 ? "Key" : Included ? "Included" : "Column",
                Position > 0 ? (Row.GetBoolean(10) ? "Descending" : "Ascending") : null);
            return new SqlIndexPart(Row.GetInt32(0), Row.GetString(1), Type, Row.GetBoolean(3), Row.GetBoolean(4),
                Row.GetBoolean(5), OptionalString(Row, 6), Column, Row.IsDBNull(12) ? null : Row.GetBoolean(12), Row.GetBoolean(13));
        }, Token).ConfigureAwait(false);

        var IndexStorage = Partitions.ToLookup(Partition => Partition.IndexId);
        return Keys.GroupBy(Key => Key.Id).Select(Group =>
        {
            var Index = Group.First();
            var Space = IndexStorage[Index.Id].ToArray();
            var Columns = Group.Select(Key => Key.Column).OfType<ObjectIndexColumn>().OrderBy(Column => Column.KeyPosition ?? int.MaxValue).ToArray();
            return new ObjectIndex(Index.Name, Index.Type, Index.IsUnique, Index.IsPrimary, Columns,
                Space.Length == 0 ? null : SumAvailable(Space.Select(Partition => Partition.Used)),
                Space.Length == 0 ? null : SumAvailable(Space.Select(Partition => Partition.Reserved)),
                IsDisabled: Index.IsDisabled, Filter: Index.Filter, AllowsPageLocks: Index.AllowsPageLocks)
            {
                IsUniqueConstraint = Index.IsUniqueConstraint
            };
        }).ToArray();
    }

    private static ObjectSpace ReadObjectSpace(IEnumerable<SqlPartitionSpace> Source)
    {
        var Partitions = Source.ToArray();
        var Data = Partitions.Where(Partition => Partition.IndexId <= 1).ToArray();
        if (Data.Length == 0)
        {
            return new ObjectSpace(null, null, null);
        }
        decimal? BaseBytes = SumAvailable(Data.Select(Partition => Partition.Used));
        return new ObjectSpace(SumAvailable(Data.Select(Partition => Partition.Rows)),
            BaseBytes, BaseBytes is null ? null : SumAvailable(Partitions.Where(Partition => Partition.IndexId > 1).Select(Partition => Partition.Used)),
            SumAvailable(Partitions.Select(Partition => Partition.Reserved)));
    }

    private static decimal? SumAvailable(IEnumerable<decimal?> Values)
    {
        decimal? Sum = 0;
        foreach (var Value in Values)
        {
            Sum += Value;
        }
        return Sum;
    }

    private static decimal? PageBytes(SqlDataReader Row, int Field) => Row.IsDBNull(Field) ? null : Row.GetInt64(Field) * BytesPerPage;
    private static string? JoinNote(string? First, string? Second) => First is null ? Second : Second is null ? First : $"{First} {Second}";

    private sealed record SqlObjectPropertiesHeader(bool IsView, bool IsMemoryOptimized, string? Definition, bool HasFileStream);
    private sealed record SqlPartitionSpace(string Schema, string Name, int IndexId, int Number, string Compression,
        decimal? Rows, decimal? Used, decimal? Reserved);
    private sealed record SqlIndexPart(int Id, string Name, string Type, bool IsUnique, bool IsPrimary, bool IsDisabled,
        string? Filter, ObjectIndexColumn? Column, bool? AllowsPageLocks, bool IsUniqueConstraint);
}
