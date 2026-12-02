using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog(MySqlConnectionOptions options)
{
    private const string TableFilter = """
        WHERE TABLE_SCHEMA = ?schema AND TABLE_NAME = ?table
          AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
          AND CAST(TABLE_NAME AS BINARY) = CAST(?table AS BINARY)
        """;

    private const string CompletionTableFilter = """
        WHERE TABLE_SCHEMA = ?schema AND TABLE_NAME = ?table
          AND ((CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
            AND CAST(TABLE_NAME AS BINARY) = CAST(?table AS BINARY))
            OR (@@lower_case_table_names <> 0
              AND CAST(LOWER(TABLE_SCHEMA) AS BINARY) = CAST(LOWER(?schema) AS BINARY)
              AND CAST(LOWER(TABLE_NAME) AS BINARY) = CAST(LOWER(?table) AS BINARY)))
        """;

    public Task<IReadOnlyList<string>> ListSchemasAsync(CancellationToken cancellationToken) =>
        ReadMetadataAsync("SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA ORDER BY SCHEMA_NAME",
            configure: null, reader => reader.GetString(0), cancellationToken);

    public Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string schema, CancellationToken cancellationToken) =>
        ReadMetadataAsync("""
            SELECT TABLE_NAME, TABLE_TYPE
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = ?schema
              AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
            ORDER BY TABLE_NAME
            """,
            command => command.Parameters.AddWithValue("schema", schema),
            reader => new DatabaseObject(schema, reader.GetString(0),
                reader.GetString(1) is "VIEW" or "SYSTEM VIEW" ? DatabaseObjectKind.View : DatabaseObjectKind.Table),
            cancellationToken);

    public async Task<string?> FindObjectNameAsync(DatabaseObject item, CancellationToken cancellationToken)
    {
        var names = await ReadMetadataAsync("""
            SELECT TABLE_NAME
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = ?schema AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
              AND (CAST(TABLE_NAME AS BINARY) = CAST(?table AS BINARY)
                OR (@@lower_case_table_names <> 0
                  AND CAST(LOWER(TABLE_NAME) AS BINARY) = CAST(LOWER(?table) AS BINARY)))
            """, command =>
        {
            command.Parameters.AddWithValue("schema", item.Schema);
            command.Parameters.AddWithValue("table", item.Name);
        }, row => row.GetString(0), cancellationToken).ConfigureAwait(false);
        return names.SingleOrDefault();
    }

    public Task<IReadOnlyList<MySqlProcess>> ListProcessesAsync(CancellationToken cancellationToken) =>
        ReadMetadataAsync("SHOW FULL PROCESSLIST", configure: null, reader => new MySqlProcess(
            reader.GetUInt64(0), reader.GetString(1), reader.GetString(2),
            ReadOptionalString(reader, 3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt64(5),
            ReadOptionalString(reader, 6), ReadOptionalString(reader, 7)),
            cancellationToken, excludeListingSession: true);

    public Task<IReadOnlyList<MySqlColumnDefinition>> ListColumnsAsync(string schema, string table, CancellationToken cancellationToken) =>
        ReadColumnsAsync(schema, table, TableFilter, cancellationToken);

    public async Task<IReadOnlyList<CatalogColumn>> ListCompletionColumnsAsync(string schema, string table, CancellationToken cancellationToken)
    {
        var columns = await ReadColumnsAsync(schema, table, CompletionTableFilter, cancellationToken).ConfigureAwait(false);
        return columns.Select(column => new CatalogColumn(column.Name, column.Definition)).ToArray();
    }

    private Task<IReadOnlyList<MySqlColumnDefinition>> ReadColumnsAsync(string schema, string table, string filter,
        CancellationToken cancellationToken) =>
        ReadMetadataAsync($"""
            SELECT COLUMN_NAME, COLUMN_TYPE FROM INFORMATION_SCHEMA.COLUMNS
            {filter}
            ORDER BY ORDINAL_POSITION
            """, command =>
        {
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("table", table);
        }, row => new MySqlColumnDefinition(row.GetString(0), row.GetString(1)), cancellationToken);

    public async Task<IReadOnlyList<string>> ListTablePartsAsync(
        DatabaseObject table, TablePartKind kind, CancellationToken cancellationToken) =>
        (await ListTableMembersAsync(table, kind, cancellationToken).ConfigureAwait(false))
            .Select(member => member.DisplayName).ToArray();

    public async Task<IReadOnlyList<MySqlTableMember>> ListTableMembersAsync(
        DatabaseObject table, TablePartKind kind, CancellationToken cancellationToken)
    {
        if (kind == TablePartKind.Columns)
        {
            var columns = await ListColumnsAsync(table.Schema, table.Name, cancellationToken).ConfigureAwait(false);
            return columns.Select(column => new MySqlTableMember(column.Name, MySqlTableMemberKind.Column, column.Definition)).ToArray();
        }

        (string Sql, Func<MySqlDataReader, MySqlTableMember> Read) query = kind switch
        {
            TablePartKind.Keys => ($"""
                SELECT CONSTRAINT_NAME, CONSTRAINT_TYPE FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS
                {TableFilter} AND CONSTRAINT_TYPE IN ('PRIMARY KEY', 'FOREIGN KEY', 'UNIQUE')
                ORDER BY CASE WHEN CONSTRAINT_TYPE = 'PRIMARY KEY' THEN 0 ELSE 1 END, CONSTRAINT_NAME
                """, ReadConstraint),
            TablePartKind.Constraints => ($"""
                SELECT CONSTRAINT_NAME, CONSTRAINT_TYPE FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS
                {TableFilter}
                ORDER BY CONSTRAINT_NAME
                """, ReadConstraint),
            TablePartKind.Triggers => ("""
                SELECT TRIGGER_NAME, ACTION_TIMING, EVENT_MANIPULATION FROM INFORMATION_SCHEMA.TRIGGERS
                WHERE EVENT_OBJECT_SCHEMA = ?schema AND EVENT_OBJECT_TABLE = ?table
                  AND CAST(EVENT_OBJECT_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
                  AND CAST(EVENT_OBJECT_TABLE AS BINARY) = CAST(?table AS BINARY)
                ORDER BY TRIGGER_NAME
                """, row => new MySqlTableMember(row.GetString(0), MySqlTableMemberKind.Trigger, $"{row.GetString(1)} {row.GetString(2)}")),
            TablePartKind.Indexes => ($"""
                SELECT DISTINCT INDEX_NAME, INDEX_TYPE, NON_UNIQUE FROM INFORMATION_SCHEMA.STATISTICS
                {TableFilter}
                ORDER BY INDEX_NAME
                """, row => new MySqlTableMember(row.GetString(0),
                    row.GetString(0) == "PRIMARY" ? MySqlTableMemberKind.PrimaryKey : MySqlTableMemberKind.Index,
                    $"{(row.GetInt32(2) == 0 ? "UNIQUE " : "")}{row.GetString(1)}")),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        return await ReadMetadataAsync(query.Sql, command =>
        {
            command.Parameters.AddWithValue("schema", table.Schema);
            command.Parameters.AddWithValue("table", table.Name);
        }, query.Read, cancellationToken).ConfigureAwait(false);
    }

    private static MySqlTableMember ReadConstraint(MySqlDataReader row)
    {
        string type = row.GetString(1);
        return new MySqlTableMember(row.GetString(0), type switch
        {
            "PRIMARY KEY" => MySqlTableMemberKind.PrimaryKey,
            "FOREIGN KEY" => MySqlTableMemberKind.ForeignKey,
            "UNIQUE" => MySqlTableMemberKind.Index,
            "CHECK" => MySqlTableMemberKind.CheckConstraint,
            _ => MySqlTableMemberKind.Unknown
        }, type);
    }

    public async Task ExecuteDdlAsync(string sql, CancellationToken cancellationToken)
    {
        await using var connection = MySqlSession.CreateConnection(options, database: null);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MySqlTableDesign> ReadTableDesignAsync(DatabaseObject table, CancellationToken cancellationToken)
    {
        await using var connection = MySqlSession.CreateConnection(options, database: null);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        string mode = await ReadSqlModeAsync(connection, cancellationToken).ConfigureAwait(false);
        using var quoteCommand = new MySqlCommand("SET SESSION sql_quote_show_create = ON", connection) { CommandTimeout = 10 };
        await quoteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        using var createCommand = new MySqlCommand(
            $"SHOW CREATE TABLE {MySqlStatements.QualifiedName(table.Schema, table.Name)}", connection) { CommandTimeout = 10 };
        await using var reader = await createCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The table definition is unavailable.");
        }

        return MySqlTableDesign.Parse(table, reader.GetString(1), mode);
    }

    public async Task<MySqlTableDesign> ReadNewTableDesignAsync(string schema, CancellationToken cancellationToken)
    {
        await using var connection = MySqlSession.CreateConnection(options, database: null);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        string mode = await ReadSqlModeAsync(connection, cancellationToken).ConfigureAwait(false);
        return MySqlTableDesign.ForNewTable(schema, mode);
    }

    private static async Task<string> ReadSqlModeAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        using var command = new MySqlCommand("SELECT @@SESSION.sql_mode", connection) { CommandTimeout = 10 };
        return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private async Task<IReadOnlyList<T>> ReadMetadataAsync<T>(
        string sql, Action<MySqlCommand>? configure, Func<MySqlDataReader, T> read, CancellationToken cancellationToken,
        bool excludeListingSession = false, bool freshTableStatistics = false)
    {
        await using var connection = MySqlSession.CreateConnection(options, database: null);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (freshTableStatistics)
        {
            using var setting = new MySqlCommand("SET SESSION information_schema_stats_expiry = 0", connection) { CommandTimeout = 10 };
            await setting.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        using var command = new MySqlCommand(sql, connection) { CommandTimeout = 10 };
        configure?.Invoke(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var items = new List<T>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!excludeListingSession || reader.GetUInt64(0) != (ulong)connection.ServerThread)
            {
                items.Add(read(reader));
            }
        }

        return items;
    }

    private static string? ReadOptionalString(MySqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}

public sealed record MySqlProcess(
    ulong Id, string User, string Host, string? Database, string Command, long? Seconds, string? State, string? Statement);

public enum TablePartKind { Columns, Keys, Constraints, Triggers, Indexes }
