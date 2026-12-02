using System.Globalization;
using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    public async Task<DatabaseProperties> ReadDatabasePropertiesAsync(string database, CancellationToken token)
    {
        var schemas = await ReadMetadataAsync("""
            SELECT DEFAULT_COLLATION_NAME FROM INFORMATION_SCHEMA.SCHEMATA
            WHERE SCHEMA_NAME = ?schema AND CAST(SCHEMA_NAME AS BINARY) = CAST(?schema AS BINARY)
            """, command => command.Parameters.AddWithValue("schema", database), row => row.GetString(0), token).ConfigureAwait(false);
        if (schemas.SingleOrDefault() is not { } collation)
        {
            throw new InvalidOperationException("The database is no longer visible. Refresh Object Explorer.");
        }

        var tables = await ReadMetadataAsync("""
            SELECT TABLE_NAME, TABLE_ROWS, DATA_LENGTH, INDEX_LENGTH
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = ?schema AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
              AND TABLE_TYPE = 'BASE TABLE'
            ORDER BY TABLE_NAME
            """, command => command.Parameters.AddWithValue("schema", database),
            row => new TableSpace(new DatabaseObject(database, row.GetString(0), DatabaseObjectKind.Table), ReadMySqlSpace(row, 1)),
            token, freshTableStatistics: true).ConfigureAwait(false);
        return new DatabaseProperties(tables, [], collation, DateTimeOffset.UtcNow,
            "Totals cover visible tables. InnoDB data size includes clustered indexes, and its estimates can lag changes.");
    }

    public async Task<ObjectProperties> ReadObjectPropertiesAsync(DatabaseObject item, CancellationToken token)
    {
        var rows = await ReadMetadataAsync($"""
            SELECT TABLE_TYPE, TABLE_ROWS, DATA_LENGTH, INDEX_LENGTH, ENGINE, ROW_FORMAT, TABLE_COLLATION
            FROM INFORMATION_SCHEMA.TABLES
            {TableFilter}
            """, command => BindPropertiesTable(command, item), row => new MySqlTablePropertiesHeader(
                row.GetString(0) is "VIEW" or "SYSTEM VIEW", ReadMySqlSpace(row, 1), ReadOptionalString(row, 4),
                ReadOptionalString(row, 5), ReadOptionalString(row, 6)), token,
            freshTableStatistics: item.Kind == DatabaseObjectKind.Table).ConfigureAwait(false);
        var header = rows.SingleOrDefault();
        if (header is null || header.IsView != (item.Kind == DatabaseObjectKind.View))
        {
            throw new InvalidOperationException("The object is no longer visible under this name. Refresh Object Explorer.");
        }

        if (header.IsView)
        {
            var columns = await ListColumnsAsync(item.Schema, item.Name, token).ConfigureAwait(false);
            string? definition = null;
            try
            {
                var definitions = await ReadMetadataAsync("SHOW CREATE VIEW " + MySqlStatements.QualifiedName(item.Schema, item.Name),
                    null, row => row.GetString(1), token).ConfigureAwait(false);
                definition = definitions.SingleOrDefault();
            }
            catch (MySqlException exception) when (IsAccessDenied(exception))
            {
                // Column metadata is still useful when SHOW VIEW is restricted.
            }

            return new ObjectProperties(new ObjectSpace(null, null, null), null, null, null, [], [],
                columns.Select(column => new CatalogColumn(column.Name, column.Definition)).ToArray(), definition, DateTimeOffset.UtcNow,
                definition is null ? "The view definition requires SHOW VIEW permission." : null);
        }

        var partitions = await ReadMetadataAsync($"""
            SELECT PARTITION_NAME, SUBPARTITION_NAME, TABLE_ROWS, DATA_LENGTH, INDEX_LENGTH
            FROM INFORMATION_SCHEMA.PARTITIONS
            {TableFilter} AND PARTITION_NAME IS NOT NULL
            ORDER BY PARTITION_ORDINAL_POSITION, SUBPARTITION_ORDINAL_POSITION
            """, command => BindPropertiesTable(command, item),
            row => new ObjectPartition(row.IsDBNull(1) ? row.GetString(0) : $"{row.GetString(0)} / {row.GetString(1)}",
                ReadMySqlSpace(row, 2)), token, freshTableStatistics: true).ConfigureAwait(false);
        var (indexes, note) = await ReadPropertiesIndexesAsync(item, header.Engine, partitions.Count, token).ConfigureAwait(false);
        string source = header.Engine == "InnoDB"
            ? "InnoDB data size includes the clustered index. Catalog estimates can lag changes."
            : "Storage and row counts use catalog estimates.";
        return new ObjectProperties(header.Space, header.Engine, header.RowFormat, header.Collation, partitions, indexes, [], null,
            DateTimeOffset.UtcNow, note is null ? source : $"{source} {note}");
    }

    public async Task<decimal> CountTableRowsAsync(DatabaseObject table, CancellationToken token)
    {
        if (table.Kind != DatabaseObjectKind.Table)
        {
            throw new ArgumentException("Choose a table to count its rows.", nameof(table));
        }
        await using var connection = MySqlSession.CreateConnection(options, database: null);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = new MySqlCommand($"SELECT COUNT(*) FROM {MySqlStatements.QualifiedName(table.Schema, table.Name)}", connection)
        {
            CommandTimeout = 0
        };
        object? count = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        return count is null or DBNull ? throw new InvalidOperationException("MySQL returned no row count.") :
            Convert.ToDecimal(count, CultureInfo.InvariantCulture);
    }

    private async Task<(IReadOnlyList<ObjectIndex> Rows, string? Note)> ReadPropertiesIndexesAsync(
        DatabaseObject table, string? engine, int partitions, CancellationToken token)
    {
        var keys = await ReadMetadataAsync($"""
            SELECT INDEX_NAME, INDEX_TYPE, NON_UNIQUE, IS_VISIBLE, SEQ_IN_INDEX,
                   COALESCE(COLUMN_NAME, EXPRESSION), COLLATION, SUB_PART, CARDINALITY
            FROM INFORMATION_SCHEMA.STATISTICS
            {TableFilter}
            ORDER BY INDEX_NAME, SEQ_IN_INDEX
            """, command => BindPropertiesTable(command, table), row => new MySqlIndexKey(
                row.GetString(0), row.GetString(1), row.GetInt32(2) == 0, row.GetString(3) == "YES",
                new ObjectIndexColumn(ReadOptionalString(row, 5) ?? "Unavailable", row.GetInt32(4), "Key",
                    ReadOptionalString(row, 6) switch { "A" => "Ascending", "D" => "Descending", _ => null },
                    row.IsDBNull(7) ? null : row.GetInt32(7), ReadPropertiesNumber(row, 8))), token,
            freshTableStatistics: true).ConfigureAwait(false);

        var sizes = new Dictionary<string, MySqlIndexSize>(StringComparer.OrdinalIgnoreCase);
        string? note = null;
        if (keys.Count > 0 && string.Equals(engine, "InnoDB", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var stats = await ReadMetadataAsync("""
                    SELECT index_name, SUM(stat_value) * @@innodb_page_size, MIN(last_update), COUNT(*)
                    FROM mysql.innodb_index_stats AS s
                    WHERE database_name = ?schema AND CAST(database_name AS BINARY) = CAST(?schema AS BINARY)
                      AND stat_name = 'size'
                      AND (
                        (?partitioned = 0 AND CAST(table_name AS BINARY) = CAST(?table AS BINARY))
                        OR (?partitioned = 1 AND EXISTS (
                          SELECT 1 FROM INFORMATION_SCHEMA.PARTITIONS AS p
                          WHERE p.TABLE_SCHEMA = ?schema AND p.TABLE_NAME = ?table
                            AND CAST(p.TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
                            AND CAST(p.TABLE_NAME AS BINARY) = CAST(?table AS BINARY)
                            AND p.PARTITION_NAME IS NOT NULL
                            AND CAST(s.table_name AS BINARY) IN (
                              CAST(CONCAT(?table, '#p#', p.PARTITION_NAME, COALESCE(CONCAT('#sp#', p.SUBPARTITION_NAME), '')) AS BINARY),
                              CAST(CONCAT(?table, '#P#', p.PARTITION_NAME, COALESCE(CONCAT('#SP#', p.SUBPARTITION_NAME), '')) AS BINARY)
                            )
                        ))
                      )
                    GROUP BY index_name
                    """, command =>
                    {
                        BindPropertiesTable(command, table);
                        command.Parameters.AddWithValue("partitioned", partitions > 0 ? 1 : 0);
                    }, row => new MySqlIndexSize(row.GetString(0), Convert.ToDecimal(row.GetValue(1), CultureInfo.InvariantCulture),
                        row.IsDBNull(2) ? null : row.GetDateTime(2), row.GetInt64(3)), token).ConfigureAwait(false);
                sizes = stats.Where(stat => stat.Partitions == Math.Max(1, partitions))
                    .ToDictionary(stat => stat.Name, StringComparer.OrdinalIgnoreCase);
            }
            catch (MySqlException exception) when (IsAccessDenied(exception) || exception.Number == 1146)
            {
                note = "Per-index sizes require access to InnoDB persistent statistics.";
            }
        }

        var indexes = keys.GroupBy(key => key.Name, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var index = group.First();
            var size = sizes.GetValueOrDefault(index.Name);
            return new ObjectIndex(index.Name, index.Type, index.IsUnique, index.Name == "PRIMARY",
                group.Select(key => key.Column).ToArray(), size?.Bytes, IsVisible: index.IsVisible,
                StatisticsUpdated: size?.Updated);
        }).ToArray();
        return (indexes, note);
    }

    private static void BindPropertiesTable(MySqlCommand command, DatabaseObject table)
    {
        command.Parameters.AddWithValue("schema", table.Schema);
        command.Parameters.AddWithValue("table", table.Name);
    }

    private static decimal? ReadPropertiesNumber(MySqlDataReader row, int ordinal) =>
        row.IsDBNull(ordinal) ? null : Convert.ToDecimal(row.GetValue(ordinal), CultureInfo.InvariantCulture);

    private static ObjectSpace ReadMySqlSpace(MySqlDataReader row, int start) =>
        new(ReadPropertiesNumber(row, start), ReadPropertiesNumber(row, start + 1), ReadPropertiesNumber(row, start + 2));

    private sealed record MySqlTablePropertiesHeader(bool IsView, ObjectSpace Space, string? Engine, string? RowFormat, string? Collation);
    private sealed record MySqlIndexKey(string Name, string Type, bool IsUnique, bool IsVisible, ObjectIndexColumn Column);
    private sealed record MySqlIndexSize(string Name, decimal Bytes, DateTime? Updated, long Partitions);
}
