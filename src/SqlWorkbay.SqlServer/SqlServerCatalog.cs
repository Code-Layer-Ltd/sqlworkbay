using System.Data;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog(SqlServerConnectionOptions OptionsArgument)
{
    private const string TableFilter = "o.object_id = OBJECT_ID(QUOTENAME(@schema) + '.' + QUOTENAME(@name), N'U')";

    public Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) =>
        ReadAsync("master", "SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY name;",
            null, Row => Row.GetString(0), Token);

    public Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        ReadAsync(Database, """
            SELECT s.name, o.name, o.type
            FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
            WHERE o.type IN ('U','V') AND o.is_ms_shipped = 0
            ORDER BY s.name, o.name;
            """, null, Row => new DatabaseObject(Row.GetString(0), Row.GetString(1),
                Row.GetString(2).TrimEnd() == "V" ? DatabaseObjectKind.View : DatabaseObjectKind.Table, Database), Token);

    public Task<IReadOnlyList<string>> ListSchemasAsync(string Database, CancellationToken Token) =>
        ReadAsync(Database, """
            SELECT name FROM sys.schemas
            WHERE name = SCHEMA_NAME() OR name = 'dbo' OR schema_id BETWEEN 5 AND 16383
            ORDER BY name;
            """, null, Row => Row.GetString(0), Token);

    public async Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(DatabaseObject Table, CancellationToken Token)
    {
        var Columns = await ReadColumnsAsync(Table, TablesOnly: false, Token).ConfigureAwait(false);
        return Columns.Select(Column => new CatalogColumn(Column.Name, Column.TypeDeclaration)).ToArray();
    }

    public async Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table, CancellationToken Token)
    {
        if (Schema is not null)
        {
            return await ListColumnsAsync(new DatabaseObject(Schema, Table, DatabaseObjectKind.Table, Database), Token).ConfigureAwait(false);
        }

        return await ReadAsync(Database, """
            SELECT c.name, t.name FROM sys.columns AS c
            JOIN sys.types AS t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(QUOTENAME(@name)) ORDER BY c.column_id;
            """, Command => Command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = Table,
            Row => new CatalogColumn(Row.GetString(0), Row.GetString(1)), Token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject Table, CatalogPart Part, CancellationToken Token)
    {
        if (Part == CatalogPart.Columns)
        {
            var Columns = await ReadColumnsAsync(Table, TablesOnly: true, Token).ConfigureAwait(false);
            return Columns.Select(Column => new CatalogMember(Column.Name, CatalogMemberKind.Column, Column.TypeDeclaration)).ToArray();
        }

        string Sql = Part switch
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
            _ => throw new ArgumentOutOfRangeException(nameof(Part))
        };
        return await ReadAsync(Table.DatabaseName, Sql, Command => AddObjectParameters(Command, Table),
            Row => new CatalogMember(Row.GetString(0), Row.GetString(1).TrimEnd() switch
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
            }, Row.GetString(2).Replace('_', ' '), OptionalString(Row, 3)), Token).ConfigureAwait(false);
    }

    public async Task ExecuteDdlAsync(string Database, string Sql, CancellationToken Token)
    {
        await using var Connection = SqlServerSession.CreateConnection(OptionsArgument, Database);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var Command = new SqlCommand(Sql, Connection) { CommandTimeout = 30 };
        await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
    }

    public async Task<ProcessSnapshot> ListProcessesAsync(CancellationToken Token)
    {
        await using var Connection = SqlServerSession.CreateConnection(OptionsArgument, "master");
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var Check = new SqlCommand("SELECT HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER PERFORMANCE STATE');", Connection);
        bool ServerView = await Check.ExecuteScalarAsync(Token).ConfigureAwait(false) is 1;
        if (!ServerView)
        {
            return new ProcessSnapshot([], "This account can see only its inspection session. Instance-wide visibility requires VIEW SERVER PERFORMANCE STATE.");
        }

        await using var Command = new SqlCommand("""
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
            """, Connection) { CommandTimeout = 10 };
        var Processes = await ReadCommandAsync(Command,
            Row =>
            {
                string CommandText = Row.GetString(4);
                return new ServerProcess((ulong)Row.GetInt16(0), Row.GetString(1), OptionalString(Row, 2) ?? "", OptionalString(Row, 3),
                    CommandText, Row.IsDBNull(5) ? null : Row.GetInt64(5), OptionalString(Row, 6), OptionalString(Row, 7),
                    Row.IsDBNull(8) ? null : Row.GetInt32(8), Row.IsDBNull(9) || Row.GetInt32(9) == 0 ? null : Row.GetInt32(9))
                {
                    IsIdle = CommandText.Equals("Idle", StringComparison.OrdinalIgnoreCase) ||
                        CommandText.Equals("Sleep", StringComparison.OrdinalIgnoreCase)
                };
            },
            Token).ConfigureAwait(false);
        return new ProcessSnapshot(Processes);
    }

    internal async Task<IReadOnlyList<SqlServerColumn>> ReadColumnsAsync(DatabaseObject Table, bool TablesOnly, CancellationToken Token)
    {
        return await ReadAsync(Table.DatabaseName, ColumnsSql + (TablesOnly ? " AND o.type = 'U'" : " AND o.type IN ('U','V')") +
            " ORDER BY c.column_id;", Command => AddObjectParameters(Command, Table), ReadColumn, Token).ConfigureAwait(false);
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

    internal static SqlServerColumn ReadColumn(SqlDataReader Row) => new(Row.GetString(0), Row.GetString(1), Row.GetInt16(2),
        Row.GetByte(3), Row.GetByte(4), Row.GetBoolean(5), Row.GetBoolean(6), Row.GetBoolean(7), Row.GetByte(8),
        Row.GetBoolean(9), OptionalString(Row, 10), OptionalString(Row, 11), OptionalString(Row, 12), OptionalString(Row, 13),
        !Row.IsDBNull(14) && Row.GetBoolean(14), OptionalString(Row, 15), OptionalString(Row, 16), Row.GetInt32(17) != 0,
        Row.GetBoolean(18), Row.GetString(19), Row.GetBoolean(20), Row.GetInt32(21), Row.GetInt32(22), Row.GetInt32(23), Row.GetInt32(24));

    internal async Task<IReadOnlyList<T>> ReadAsync<T>(string Database, string Sql, Action<SqlCommand>? Configure,
        Func<SqlDataReader, T> Read, CancellationToken Token, string Application = SqlServerSession.ApplicationName)
    {
        await using var Connection = SqlServerSession.CreateConnection(OptionsArgument, Database, Application);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var Command = new SqlCommand(Sql, Connection) { CommandTimeout = 10 };
        Configure?.Invoke(Command);
        return await ReadCommandAsync(Command, Read, Token).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<T>> ReadCommandAsync<T>(SqlCommand Command, Func<SqlDataReader, T> Read, CancellationToken Token)
    {
        var ListValue = new List<T>();
        await using var Reader = await Command.ExecuteReaderAsync(Token).ConfigureAwait(false);
        while (await Reader.ReadAsync(Token).ConfigureAwait(false))
        {
            ListValue.Add(Read(Reader));
        }
        return ListValue;
    }

    internal static void AddObjectParameters(SqlCommand Command, DatabaseObject Table)
    {
        Command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = Table.Schema;
        Command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = Table.Name;
    }

    internal static string? OptionalString(SqlDataReader Row, int Ordinal) => Row.IsDBNull(Ordinal) ? null : Row.GetString(Ordinal);
}

internal sealed record SqlServerColumn(string Name, string Type, short Length, byte Precision, byte Scale,
    bool Nullable, bool Identity, bool Computed, byte Generated, bool Hidden, string? Collation, string? DefaultName,
    string? DefaultExpression, string? ComputedExpression, bool Persisted, string? Seed, string? Increment,
    bool Encrypted, bool UserDefined, string TypeSchema, bool Sparse, int XmlCollection,
    int KeyOrdinal, int Ordinal, int ObjectId)
{
    internal bool IsText => Type is "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext";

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
