using System.Data;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog(SqlServerConnectionOptions options)
{
    private const string TableFilter = "o.object_id = OBJECT_ID(QUOTENAME(@schema) + '.' + QUOTENAME(@name), N'U')";

    public Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token) =>
        ReadAsync("master", "SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY name;",
            null, row => row.GetString(0), token);

    public Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token) =>
        ReadAsync(database, """
            SELECT s.name, o.name, o.type
            FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
            WHERE o.type IN ('U','V') AND o.is_ms_shipped = 0
            ORDER BY s.name, o.name;
            """, null, row => new DatabaseObject(row.GetString(0), row.GetString(1),
                row.GetString(2).TrimEnd() == "V" ? DatabaseObjectKind.View : DatabaseObjectKind.Table, database), token);

    public Task<IReadOnlyList<string>> ListSchemasAsync(string database, CancellationToken token) =>
        ReadAsync(database, """
            SELECT name FROM sys.schemas
            WHERE name = SCHEMA_NAME() OR name = 'dbo' OR schema_id BETWEEN 5 AND 16383
            ORDER BY name;
            """, null, row => row.GetString(0), token);

    public async Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(DatabaseObject table, CancellationToken token)
    {
        var columns = await ReadColumnsAsync(table, tablesOnly: false, token).ConfigureAwait(false);
        return columns.Select(column => new CatalogColumn(column.Name, column.TypeDeclaration)).ToArray();
    }

    public async Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table, CancellationToken token)
    {
        if (schema is not null)
        {
            return await ListColumnsAsync(new DatabaseObject(schema, table, DatabaseObjectKind.Table, database), token).ConfigureAwait(false);
        }

        return await ReadAsync(database, """
            SELECT c.name, t.name FROM sys.columns AS c
            JOIN sys.types AS t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(QUOTENAME(@name)) ORDER BY c.column_id;
            """, command => command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = table,
            row => new CatalogColumn(row.GetString(0), row.GetString(1)), token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject table, CatalogPart part, CancellationToken token)
    {
        if (part == CatalogPart.Columns)
        {
            var columns = await ReadColumnsAsync(table, tablesOnly: true, token).ConfigureAwait(false);
            return columns.Select(column => new CatalogMember(column.Name, CatalogMemberKind.Column, column.TypeDeclaration)).ToArray();
        }

        string sql = part switch
        {
            CatalogPart.Keys => $"""
                SELECT child.name, child.type, child.type_desc, s.name
                FROM sys.objects AS o JOIN sys.objects AS child ON child.parent_object_id = o.object_id
                JOIN sys.schemas AS s ON child.schema_id = s.schema_id
                WHERE {TableFilter} AND child.type IN ('PK','F','UQ') ORDER BY child.name;
                """,
            CatalogPart.Constraints => $"""
                SELECT child.name, child.type, child.type_desc, s.name
                FROM sys.objects AS o JOIN sys.objects AS child ON child.parent_object_id = o.object_id
                JOIN sys.schemas AS s ON child.schema_id = s.schema_id
                WHERE {TableFilter} AND child.type IN ('PK','F','UQ','C','D') ORDER BY child.name;
                """,
            CatalogPart.Triggers => $"""
                SELECT child.name, child.type, child.type_desc, s.name
                FROM sys.objects AS o JOIN sys.objects AS child ON child.parent_object_id = o.object_id
                JOIN sys.schemas AS s ON child.schema_id = s.schema_id
                WHERE {TableFilter} AND child.type IN ('TR','TA') ORDER BY child.name;
                """,
            CatalogPart.Indexes => $"""
                SELECT i.name, CASE WHEN i.is_primary_key = 1 THEN 'PK' WHEN i.is_unique_constraint = 1 THEN 'UQ' ELSE 'IX' END,
                    CONCAT(CASE WHEN i.is_unique = 1 THEN 'UNIQUE ' ELSE '' END, i.type_desc), CAST(NULL AS sysname)
                FROM sys.objects AS o JOIN sys.indexes AS i ON i.object_id = o.object_id
                WHERE {TableFilter} AND i.name IS NOT NULL AND i.is_hypothetical = 0
                UNION ALL
                SELECT cat.name, 'FT', 'FULLTEXT', CAST(NULL AS sysname)
                FROM sys.objects AS o JOIN sys.fulltext_indexes AS f ON f.object_id = o.object_id
                JOIN sys.fulltext_catalogs AS cat ON cat.fulltext_catalog_id = f.fulltext_catalog_id
                WHERE {TableFilter}
                ORDER BY 1;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(part))
        };
        return await ReadAsync(table.DatabaseName, sql, command => AddObjectParameters(command, table),
            row => new CatalogMember(row.GetString(0), row.GetString(1).TrimEnd() switch
            {
                "PK" => CatalogMemberKind.PrimaryKey,
                "UQ" => CatalogMemberKind.UniqueConstraint,
                "F" => CatalogMemberKind.ForeignKey,
                "C" => CatalogMemberKind.CheckConstraint,
                "D" => CatalogMemberKind.DefaultConstraint,
                "TR" or "TA" => CatalogMemberKind.Trigger,
                "IX" => CatalogMemberKind.Index,
                "FT" => CatalogMemberKind.FullTextIndex,
                _ => CatalogMemberKind.Unknown
            }, row.GetString(2).Replace('_', ' '), OptionalString(row, 3)), token).ConfigureAwait(false);
    }

    public async Task ExecuteDdlAsync(string database, string sql, CancellationToken token)
    {
        await using var connection = SqlServerSession.CreateConnection(options, database);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public async Task<ProcessSnapshot> ListProcessesAsync(CancellationToken token)
    {
        await using var connection = SqlServerSession.CreateConnection(options, "master");
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var check = new SqlCommand("SELECT HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER PERFORMANCE STATE');", connection);
        bool serverView = await check.ExecuteScalarAsync(token).ConfigureAwait(false) is 1;
        if (!serverView)
        {
            return new ProcessSnapshot([], "This account can see only its inspection session. Instance-wide visibility requires VIEW SERVER PERFORMANCE STATE.");
        }

        using var command = new SqlCommand("""
            SELECT s.session_id, s.login_name, s.host_name, DB_NAME(COALESCE(r.database_id, s.database_id)),
                COALESCE(r.command, 'Idle'), CONVERT(bigint, r.total_elapsed_time) / 1000,
                COALESCE(r.wait_type, r.status, s.status),
                CASE WHEN t.text IS NULL OR r.statement_start_offset IS NULL THEN t.text
                     ELSE SUBSTRING(t.text, r.statement_start_offset / 2 + 1,
                          (CASE WHEN r.statement_end_offset = -1 THEN DATALENGTH(t.text) ELSE r.statement_end_offset END
                          - r.statement_start_offset) / 2 + 1) END,
                r.request_id, CONVERT(int, r.blocking_session_id)
            FROM sys.dm_exec_sessions AS s
            LEFT JOIN sys.dm_exec_requests AS r ON r.session_id = s.session_id
            OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) AS t
            WHERE s.session_id <> @@SPID AND s.is_user_process = 1
            ORDER BY s.session_id, r.request_id;
            """, connection) { CommandTimeout = 10 };
        var processes = await ReadCommandAsync(command,
            row => new ServerProcess((ulong)row.GetInt16(0), row.GetString(1), OptionalString(row, 2) ?? "", OptionalString(row, 3),
                row.GetString(4), row.IsDBNull(5) ? null : row.GetInt64(5), OptionalString(row, 6), OptionalString(row, 7),
                row.IsDBNull(8) ? null : row.GetInt32(8), row.IsDBNull(9) || row.GetInt32(9) == 0 ? null : row.GetInt32(9)),
            token).ConfigureAwait(false);
        return new ProcessSnapshot(processes);
    }

    internal async Task<IReadOnlyList<SqlServerColumn>> ReadColumnsAsync(DatabaseObject table, bool tablesOnly, CancellationToken token)
    {
        return await ReadAsync(table.DatabaseName, ColumnsSql + (tablesOnly ? " AND o.type = 'U'" : " AND o.type IN ('U','V')") +
            " ORDER BY c.column_id;", command => AddObjectParameters(command, table), ReadColumn, token).ConfigureAwait(false);
    }

    internal const string ColumnsSql = """
        SELECT c.name, t.name, c.max_length, c.precision, c.scale, c.is_nullable,
            c.is_identity, c.is_computed, c.generated_always_type, c.is_hidden,
            c.collation_name, dc.name, dc.definition, cc.definition, cc.is_persisted,
            CONVERT(nvarchar(128), ic.seed_value), CONVERT(nvarchar(128), ic.increment_value),
            CONVERT(int, ISNULL(c.encryption_type, 0)), t.is_user_defined, ts.name, c.is_sparse, c.xml_collection_id,
            CONVERT(int, ISNULL(pk.key_ordinal, 0)), c.column_id, o.object_id
        FROM sys.objects AS o
        JOIN sys.schemas AS s ON s.schema_id = o.schema_id
        JOIN sys.columns AS c ON c.object_id = o.object_id
        JOIN sys.types AS t ON t.user_type_id = c.user_type_id
        JOIN sys.schemas AS ts ON ts.schema_id = t.schema_id
        LEFT JOIN sys.default_constraints AS dc ON dc.object_id = c.default_object_id
        LEFT JOIN sys.computed_columns AS cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
        LEFT JOIN sys.identity_columns AS ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
        LEFT JOIN (
            SELECT i.object_id, ix.column_id, ix.key_ordinal
            FROM sys.indexes AS i JOIN sys.index_columns AS ix ON ix.object_id = i.object_id AND ix.index_id = i.index_id
            WHERE i.is_primary_key = 1
        ) AS pk ON pk.object_id = o.object_id AND pk.column_id = c.column_id
        WHERE s.name = @schema AND o.name = @name
        """;

    internal static SqlServerColumn ReadColumn(SqlDataReader row) => new(row.GetString(0), row.GetString(1), row.GetInt16(2),
        row.GetByte(3), row.GetByte(4), row.GetBoolean(5), row.GetBoolean(6), row.GetBoolean(7), row.GetByte(8),
        row.GetBoolean(9), OptionalString(row, 10), OptionalString(row, 11), OptionalString(row, 12), OptionalString(row, 13),
        !row.IsDBNull(14) && row.GetBoolean(14), OptionalString(row, 15), OptionalString(row, 16), row.GetInt32(17) != 0,
        row.GetBoolean(18), row.GetString(19), row.GetBoolean(20), row.GetInt32(21), row.GetInt32(22), row.GetInt32(23), row.GetInt32(24));

    internal async Task<IReadOnlyList<T>> ReadAsync<T>(string database, string sql, Action<SqlCommand>? configure,
        Func<SqlDataReader, T> read, CancellationToken token, string application = SqlServerSession.ApplicationName)
    {
        await using var connection = SqlServerSession.CreateConnection(options, database, application);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 10 };
        configure?.Invoke(command);
        return await ReadCommandAsync(command, read, token).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<T>> ReadCommandAsync<T>(SqlCommand command, Func<SqlDataReader, T> read, CancellationToken token)
    {
        var list = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            list.Add(read(reader));
        }
        return list;
    }

    internal static void AddObjectParameters(SqlCommand command, DatabaseObject table)
    {
        command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = table.Schema;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = table.Name;
    }

    internal static string? OptionalString(SqlDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetString(ordinal);
}

internal sealed record SqlServerColumn(string Name, string Type, short Length, byte Precision, byte Scale,
    bool Nullable, bool Identity, bool Computed, byte Generated, bool Hidden, string? Collation, string? DefaultName,
    string? DefaultExpression, string? ComputedExpression, bool Persisted, string? Seed, string? Increment,
    bool Encrypted, bool UserDefined, string TypeSchema, bool Sparse, int XmlCollection,
    int KeyOrdinal, int Ordinal, int ObjectId)
{
    internal string TypeDeclaration => UserDefined ? $"{SqlServerLanguage.QuoteIdentifier(TypeSchema)}.{SqlServerLanguage.QuoteIdentifier(Type)}" :
        Type + (Type switch
        {
            "varchar" or "char" or "varbinary" or "binary" => $"({(Length == -1 ? "max" : Length)})",
            "nvarchar" or "nchar" => $"({(Length == -1 ? "max" : Length / 2)})",
            "decimal" or "numeric" => $"({Precision},{Scale})",
            "datetime2" or "time" or "datetimeoffset" => $"({Scale})",
            "float" => $"({Precision})",
            _ => ""
        });
}
