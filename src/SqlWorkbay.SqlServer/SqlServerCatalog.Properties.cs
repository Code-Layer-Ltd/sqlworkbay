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

    public async Task<DatabaseProperties> ReadDatabasePropertiesAsync(string database, CancellationToken token)
    {
        var collations = await ReadAsync(database, "SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'));",
            null, row => OptionalString(row, 0), token).ConfigureAwait(false);
        var files = await ReadAsync(database, """
            SELECT name, type_desc, CONVERT(bigint, size),
                CASE WHEN type = 0 THEN CONVERT(bigint, FILEPROPERTY(name, 'SpaceUsed')) END
            FROM sys.database_files ORDER BY file_id;
            """, null, row => new DatabaseStorageFile(row.GetString(0), row.GetString(1),
                row.GetInt64(2) * BytesPerPage, PageBytes(row, 3)), token).ConfigureAwait(false);
        var objects = await ListObjectsAsync(database, token).ConfigureAwait(false);
        var (partitions, note) = await ReadPropertiesPartitionsAsync(database, table: null, token).ConfigureAwait(false);
        var storage = partitions.ToLookup(partition => (partition.Schema, partition.Name));
        var tables = objects.Where(item => item.Kind == DatabaseObjectKind.Table).Select(item =>
            new TableSpace(item, ReadObjectSpace(storage[(item.Schema, item.Name)]))).ToArray();
        return new DatabaseProperties(tables, files, collations.SingleOrDefault(), DateTimeOffset.UtcNow,
            JoinNote(note, "Table sizes cover reported on-disk partitions. File allocation includes data and log files."));
    }

    public async Task<ObjectProperties> ReadObjectPropertiesAsync(DatabaseObject item, CancellationToken token)
    {
        var headers = await ReadAsync(item.DatabaseName, $"""
            SELECT o.type, ISNULL(t.is_memory_optimized, 0),
                   CASE WHEN o.type = 'V' THEN OBJECT_DEFINITION(o.object_id) END,
                   CAST(CASE WHEN t.filestream_data_space_id > 0 THEN 1 ELSE 0 END AS bit)
            FROM sys.objects AS o LEFT JOIN sys.tables AS t ON o.object_id = t.object_id
            WHERE {PropertiesObjectFilter} AND o.type IN ('U','V');
            """, command => AddObjectParameters(command, item), row => new SqlObjectPropertiesHeader(
                row.GetString(0).TrimEnd() == "V", row.GetBoolean(1), OptionalString(row, 2), row.GetBoolean(3)), token).ConfigureAwait(false);
        var header = headers.SingleOrDefault();
        if (header is null || header.IsView != (item.Kind == DatabaseObjectKind.View))
        {
            throw new InvalidOperationException("The object is no longer visible under this name. Refresh Object Explorer.");
        }

        var (stats, permissionNote) = await ReadPropertiesPartitionsAsync(item.DatabaseName, item, token).ConfigureAwait(false);
        var indexes = await ReadPropertiesIndexesAsync(item, stats, token).ConfigureAwait(false);
        var basePartitions = stats.Where(partition => partition.IndexId <= 1).ToArray();
        var partitions = basePartitions.Select(partition => new ObjectPartition($"Partition {partition.Number}",
            new ObjectSpace(partition.Rows, partition.Used, null, partition.Reserved), partition.Compression)).ToArray();
        string? kind = header.IsMemoryOptimized ? "Memory optimized" :
            indexes.FirstOrDefault(index => index.Type.StartsWith("CLUSTERED", StringComparison.Ordinal))?.Type ??
            (header.IsView ? null : "Heap");
        var columns = header.IsView ? await ListColumnsAsync(item, token).ConfigureAwait(false) : [];
        string? note = header.IsView && header.Definition is null ? "The view definition is restricted or encrypted." : null;
        if (header.IsMemoryOptimized || header.HasFileStream || indexes.Any(index => index.Type is "XML" or "SPATIAL" or "FULLTEXT" or "JSON"))
        {
            note = JoinNote(note, "Storage totals cover reported on-disk partitions. Special storage may be accounted for separately.");
        }
        return new ObjectProperties(ReadObjectSpace(stats), kind, null, null, partitions, indexes, columns, header.Definition,
            DateTimeOffset.UtcNow, JoinNote(permissionNote, note));
    }

    public async Task<decimal> CountTableRowsAsync(DatabaseObject table, CancellationToken token)
    {
        if (table.Kind != DatabaseObjectKind.Table)
        {
            throw new ArgumentException("Choose a table to count its rows.", nameof(table));
        }
        await using var connection = SqlServerSession.CreateConnection(options, table.DatabaseName);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = new SqlCommand($"SELECT COUNT_BIG(*) FROM {SqlServerLanguage.QualifiedName(table)};", connection)
        {
            CommandTimeout = 0
        };
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is long count
            ? count : throw new InvalidOperationException("SQL Server returned no row count.");
    }

    private async Task<(IReadOnlyList<SqlPartitionSpace> Rows, string? Note)> ReadPropertiesPartitionsAsync(
        string database, DatabaseObject? table, CancellationToken token)
    {
        try
        {
            return (await ReadPartitionsAsync(includeAllocation: true).ConfigureAwait(false), null);
        }
        catch (SqlException exception) when (exception.Number is 229 or 297 or 300)
        {
            return (await ReadPartitionsAsync(includeAllocation: false).ConfigureAwait(false), PartitionPermissionNote);
        }

        Task<IReadOnlyList<SqlPartitionSpace>> ReadPartitionsAsync(bool includeAllocation)
        {
            string values = includeAllocation ? "d.row_count, d.used_page_count, d.reserved_page_count" :
                "p.rows, CAST(NULL AS bigint), CAST(NULL AS bigint)";
            string join = includeAllocation ? "LEFT JOIN sys.dm_db_partition_stats AS d ON p.partition_id = d.partition_id" : "";
            string scope = table is null ? "o.is_ms_shipped = 0 AND o.type = 'U'" : PropertiesObjectFilter;
            return ReadAsync(database, $"""
                SELECT s.name, o.name, p.index_id, p.partition_number, p.data_compression_desc, {values}
                FROM sys.partitions AS p
                JOIN sys.objects AS o ON p.object_id = o.object_id
                JOIN sys.schemas AS s ON o.schema_id = s.schema_id
                JOIN sys.indexes AS i ON i.object_id = p.object_id AND i.index_id = p.index_id
                LEFT JOIN sys.tables AS t ON t.object_id = o.object_id
                {join}
                WHERE {scope} AND i.is_hypothetical = 0 AND ISNULL(t.is_memory_optimized, 0) = 0
                ORDER BY s.name, o.name, p.index_id, p.partition_number;
                """, table is null ? null : command => AddObjectParameters(command, table),
                row => new SqlPartitionSpace(row.GetString(0), row.GetString(1), row.GetInt32(2), row.GetInt32(3),
                    row.GetString(4), row.IsDBNull(5) ? null : row.GetInt64(5), PageBytes(row, 6), PageBytes(row, 7)), token);
        }
    }

    private async Task<IReadOnlyList<ObjectIndex>> ReadPropertiesIndexesAsync(
        DatabaseObject table, IReadOnlyList<SqlPartitionSpace> partitions, CancellationToken token)
    {
        var keys = await ReadAsync(table.DatabaseName, $"""
            SELECT i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_disabled, i.filter_definition,
                   c.name, CAST(ic.key_ordinal AS int), ic.is_included_column, ic.is_descending_key, ic.index_column_id,
                   CASE WHEN i.data_space_id > 0 THEN i.allow_page_locks END
            FROM sys.objects AS o JOIN sys.indexes AS i ON i.object_id = o.object_id
            LEFT JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            LEFT JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE {PropertiesObjectFilter} AND i.index_id > 0 AND i.is_hypothetical = 0
            UNION ALL
            SELECT -1, cat.name, N'FULLTEXT', CAST(0 AS bit), CAST(0 AS bit),
                   CAST(CASE WHEN f.is_enabled = 1 THEN 0 ELSE 1 END AS bit), NULL,
                   c.name, 0, CAST(0 AS bit), CAST(0 AS bit), fc.column_id, CAST(NULL AS bit)
            FROM sys.objects AS o JOIN sys.fulltext_indexes AS f ON f.object_id = o.object_id
            JOIN sys.fulltext_catalogs AS cat ON cat.fulltext_catalog_id = f.fulltext_catalog_id
            LEFT JOIN sys.fulltext_index_columns AS fc ON fc.object_id = o.object_id
            LEFT JOIN sys.columns AS c ON c.object_id = fc.object_id AND c.column_id = fc.column_id
            WHERE {PropertiesObjectFilter}
            ORDER BY 2, 12;
            """, command => AddObjectParameters(command, table), row =>
        {
            string type = row.GetString(2);
            int position = row.IsDBNull(8) ? 0 : row.GetInt32(8);
            string? name = OptionalString(row, 7);
            bool included = !row.IsDBNull(9) && row.GetBoolean(9) && !type.Contains("COLUMNSTORE", StringComparison.Ordinal);
            var column = name is null ? null : new ObjectIndexColumn(name, position > 0 ? position : null,
                position > 0 ? "Key" : included ? "Included" : "Column",
                position > 0 ? (row.GetBoolean(10) ? "Descending" : "Ascending") : null);
            return new SqlIndexPart(row.GetInt32(0), row.GetString(1), type, row.GetBoolean(3), row.GetBoolean(4),
                row.GetBoolean(5), OptionalString(row, 6), column, row.IsDBNull(12) ? null : row.GetBoolean(12));
        }, token).ConfigureAwait(false);

        var indexStorage = partitions.ToLookup(partition => partition.IndexId);
        return keys.GroupBy(key => key.Id).Select(group =>
        {
            var index = group.First();
            var space = indexStorage[index.Id].ToArray();
            var columns = group.Select(key => key.Column).OfType<ObjectIndexColumn>().OrderBy(column => column.KeyPosition ?? int.MaxValue).ToArray();
            return new ObjectIndex(index.Name, index.Type, index.IsUnique, index.IsPrimary, columns,
                space.Length == 0 ? null : SumAvailable(space.Select(partition => partition.Used)),
                space.Length == 0 ? null : SumAvailable(space.Select(partition => partition.Reserved)),
                IsDisabled: index.IsDisabled, Filter: index.Filter, AllowsPageLocks: index.AllowsPageLocks);
        }).ToArray();
    }

    private static ObjectSpace ReadObjectSpace(IEnumerable<SqlPartitionSpace> source)
    {
        var partitions = source.ToArray();
        var data = partitions.Where(partition => partition.IndexId <= 1).ToArray();
        if (data.Length == 0)
        {
            return new ObjectSpace(null, null, null);
        }
        decimal? baseBytes = SumAvailable(data.Select(partition => partition.Used));
        return new ObjectSpace(SumAvailable(data.Select(partition => partition.Rows)),
            baseBytes, baseBytes is null ? null : SumAvailable(partitions.Where(partition => partition.IndexId > 1).Select(partition => partition.Used)),
            SumAvailable(partitions.Select(partition => partition.Reserved)));
    }

    private static decimal? SumAvailable(IEnumerable<decimal?> values)
    {
        decimal? sum = 0;
        foreach (var value in values)
        {
            sum += value;
        }
        return sum;
    }

    private static decimal? PageBytes(SqlDataReader row, int field) => row.IsDBNull(field) ? null : row.GetInt64(field) * BytesPerPage;
    private static string? JoinNote(string? first, string? second) => first is null ? second : second is null ? first : $"{first} {second}";

    private sealed record SqlObjectPropertiesHeader(bool IsView, bool IsMemoryOptimized, string? Definition, bool HasFileStream);
    private sealed record SqlPartitionSpace(string Schema, string Name, int IndexId, int Number, string Compression,
        decimal? Rows, decimal? Used, decimal? Reserved);
    private sealed record SqlIndexPart(int Id, string Name, string Type, bool IsUnique, bool IsPrimary, bool IsDisabled,
        string? Filter, ObjectIndexColumn? Column, bool? AllowsPageLocks);
}
