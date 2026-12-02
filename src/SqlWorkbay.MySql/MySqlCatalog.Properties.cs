using System.Globalization;
using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    public async Task<DatabaseProperties> ReadDatabasePropertiesAsync(string Database, CancellationToken Token)
    {
        var Schemas = await ReadMetadataAsync("""
            SELECT DEFAULT_COLLATION_NAME FROM INFORMATION_SCHEMA.SCHEMATA
            WHERE SCHEMA_NAME = ?schema AND CAST(SCHEMA_NAME AS BINARY) = CAST(?schema AS BINARY)
            """, Command => Command.Parameters.AddWithValue("schema", Database), Row => Row.GetString(0), Token).ConfigureAwait(false);
        if (Schemas.SingleOrDefault() is not { } Collation)
        {
            throw new InvalidOperationException("The database is no longer visible. Refresh Object Explorer.");
        }

        var Tables = await ReadMetadataAsync("""
            SELECT TABLE_NAME, TABLE_ROWS, DATA_LENGTH, INDEX_LENGTH
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = ?schema AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
              AND TABLE_TYPE = 'BASE TABLE'
            ORDER BY TABLE_NAME
            """, Command => Command.Parameters.AddWithValue("schema", Database),
            Row => new TableSpace(new DatabaseObject(Database, Row.GetString(0), DatabaseObjectKind.Table), ReadMySqlSpace(Row, 1)),
            Token, FreshTableStatistics: true).ConfigureAwait(false);
        return new DatabaseProperties(Tables, [], Collation, DateTimeOffset.UtcNow,
            "Totals cover visible tables. InnoDB data size includes clustered indexes, and its estimates can lag changes.");
    }

    public async Task<ObjectProperties> ReadObjectPropertiesAsync(DatabaseObject Item, CancellationToken Token)
    {
        var Rows = await ReadMetadataAsync($"""
            SELECT TABLE_TYPE, TABLE_ROWS, DATA_LENGTH, INDEX_LENGTH, ENGINE, ROW_FORMAT, TABLE_COLLATION
            FROM INFORMATION_SCHEMA.TABLES
            {TableFilter}
            """, Command => BindPropertiesTable(Command, Item), Row => new MySqlTablePropertiesHeader(
                Row.GetString(0) is "VIEW" or "SYSTEM VIEW", ReadMySqlSpace(Row, 1), ReadOptionalString(Row, 4),
                ReadOptionalString(Row, 5), ReadOptionalString(Row, 6)), Token,
            FreshTableStatistics: Item.Kind == DatabaseObjectKind.Table).ConfigureAwait(false);
        var Header = Rows.SingleOrDefault();
        if (Header is null || Header.IsView != (Item.Kind == DatabaseObjectKind.View))
        {
            throw new InvalidOperationException("The object is no longer visible under this name. Refresh Object Explorer.");
        }

        if (Header.IsView)
        {
            var Columns = await ListColumnsAsync(Item.Schema, Item.Name, Token).ConfigureAwait(false);
            string? Definition = null;
            try
            {
                var Definitions = await ReadMetadataAsync("SHOW CREATE VIEW " + MySqlStatements.QualifiedName(Item.Schema, Item.Name),
                    null, Row => Row.GetString(1), Token).ConfigureAwait(false);
                Definition = Definitions.SingleOrDefault();
            }
            catch (MySqlException Exception) when (IsAccessDenied(Exception))
            {
                // Column metadata is still useful when SHOW VIEW is restricted.
            }

            return new ObjectProperties(new ObjectSpace(null, null, null), null, null, null, [], [],
                Columns.Select(Column => new CatalogColumn(Column.Name, Column.Definition)).ToArray(), Definition, DateTimeOffset.UtcNow,
                Definition is null ? "The view definition requires SHOW VIEW permission." : null);
        }

        var Partitions = await ReadMetadataAsync($"""
            SELECT PARTITION_NAME, SUBPARTITION_NAME, TABLE_ROWS, DATA_LENGTH, INDEX_LENGTH
            FROM INFORMATION_SCHEMA.PARTITIONS
            {TableFilter} AND PARTITION_NAME IS NOT NULL
            ORDER BY PARTITION_ORDINAL_POSITION, SUBPARTITION_ORDINAL_POSITION
            """, Command => BindPropertiesTable(Command, Item),
            Row => new ObjectPartition(Row.IsDBNull(1) ? Row.GetString(0) : $"{Row.GetString(0)} / {Row.GetString(1)}",
                ReadMySqlSpace(Row, 2)), Token, FreshTableStatistics: true).ConfigureAwait(false);
        var (Indexes, Note) = await ReadPropertiesIndexesAsync(Item, Header.Engine, Partitions.Count, Token).ConfigureAwait(false);
        string Source = Header.Engine == "InnoDB"
            ? "InnoDB data size includes the clustered index. Catalog estimates can lag changes."
            : "Storage and row counts use catalog estimates.";
        return new ObjectProperties(Header.Space, Header.Engine, Header.RowFormat, Header.Collation, Partitions, Indexes, [], null,
            DateTimeOffset.UtcNow, Note is null ? Source : $"{Source} {Note}");
    }

    public async Task<decimal> CountTableRowsAsync(DatabaseObject Table, CancellationToken Token)
    {
        if (Table.Kind != DatabaseObjectKind.Table)
        {
            throw new ArgumentException("Choose a table to count its rows.", nameof(Table));
        }
        await using var Connection = MySqlSession.CreateConnection(Options, TargetDatabase: null);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var Command = new MySqlCommand($"SELECT COUNT(*) FROM {MySqlStatements.QualifiedName(Table.Schema, Table.Name)}", Connection)
        {
            CommandTimeout = 0
        };
        object? Count = await Command.ExecuteScalarAsync(Token).ConfigureAwait(false);
        return Count is null or DBNull ? throw new InvalidOperationException("MySQL returned no row count.") :
            Convert.ToDecimal(Count, CultureInfo.InvariantCulture);
    }

    private async Task<(IReadOnlyList<ObjectIndex> Rows, string? Note)> ReadPropertiesIndexesAsync(
        DatabaseObject Table, string? Engine, int Partitions, CancellationToken Token)
    {
        var Keys = await ReadMetadataAsync($"""
            SELECT INDEX_NAME, INDEX_TYPE, NON_UNIQUE, IS_VISIBLE, SEQ_IN_INDEX,
                   COALESCE(COLUMN_NAME, EXPRESSION), COLLATION, SUB_PART, CARDINALITY
            FROM INFORMATION_SCHEMA.STATISTICS
            {TableFilter}
            ORDER BY INDEX_NAME, SEQ_IN_INDEX
            """, Command => BindPropertiesTable(Command, Table), Row => new MySqlIndexKey(
                Row.GetString(0), Row.GetString(1), Row.GetInt32(2) == 0, Row.GetString(3) == "YES",
                new ObjectIndexColumn(ReadOptionalString(Row, 5) ?? "Unavailable", Row.GetInt32(4), "Key",
                    ReadOptionalString(Row, 6) switch { "A" => "Ascending", "D" => "Descending", _ => null },
                    Row.IsDBNull(7) ? null : Row.GetInt32(7), ReadPropertiesNumber(Row, 8))), Token,
            FreshTableStatistics: true).ConfigureAwait(false);

        var Sizes = new Dictionary<string, MySqlIndexSize>(StringComparer.OrdinalIgnoreCase);
        string? Note = null;
        if (Keys.Count > 0 && string.Equals(Engine, "InnoDB", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var Stats = await ReadMetadataAsync("""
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
                    """, Command =>
                    {
                        BindPropertiesTable(Command, Table);
                        Command.Parameters.AddWithValue("partitioned", Partitions > 0 ? 1 : 0);
                    }, Row => new MySqlIndexSize(Row.GetString(0), Convert.ToDecimal(Row.GetValue(1), CultureInfo.InvariantCulture),
                        Row.IsDBNull(2) ? null : Row.GetDateTime(2), Row.GetInt64(3)), Token).ConfigureAwait(false);
                Sizes = Stats.Where(Stat => Stat.Partitions == Math.Max(1, Partitions))
                    .ToDictionary(Stat => Stat.Name, StringComparer.OrdinalIgnoreCase);
            }
            catch (MySqlException Exception) when (IsAccessDenied(Exception) || Exception.Number == 1146)
            {
                Note = "Per-index sizes require access to InnoDB persistent statistics.";
            }
        }

        var Indexes = Keys.GroupBy(Key => Key.Name, StringComparer.OrdinalIgnoreCase).Select(Group =>
        {
            var Index = Group.First();
            var Size = Sizes.GetValueOrDefault(Index.Name);
            return new ObjectIndex(Index.Name, Index.Type, Index.IsUnique, Index.Name == "PRIMARY",
                Group.Select(Key => Key.Column).ToArray(), Size?.Bytes, IsVisible: Index.IsVisible,
                StatisticsUpdated: Size?.Updated);
        }).ToArray();
        return (Indexes, Note);
    }

    private static void BindPropertiesTable(MySqlCommand Command, DatabaseObject Table)
    {
        Command.Parameters.AddWithValue("schema", Table.Schema);
        Command.Parameters.AddWithValue("table", Table.Name);
    }

    private static decimal? ReadPropertiesNumber(MySqlDataReader Row, int Ordinal) =>
        Row.IsDBNull(Ordinal) ? null : Convert.ToDecimal(Row.GetValue(Ordinal), CultureInfo.InvariantCulture);

    private static ObjectSpace ReadMySqlSpace(MySqlDataReader Row, int Start) =>
        new(ReadPropertiesNumber(Row, Start), ReadPropertiesNumber(Row, Start + 1), ReadPropertiesNumber(Row, Start + 2));

    private sealed record MySqlTablePropertiesHeader(bool IsView, ObjectSpace Space, string? Engine, string? RowFormat, string? Collation);
    private sealed record MySqlIndexKey(string Name, string Type, bool IsUnique, bool IsVisible, ObjectIndexColumn Column);
    private sealed record MySqlIndexSize(string Name, decimal Bytes, DateTime? Updated, long Partitions);
}
