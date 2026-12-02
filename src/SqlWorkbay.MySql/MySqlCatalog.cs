using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog(MySqlConnectionOptions Options)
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

    public Task<IReadOnlyList<string>> ListSchemasAsync(CancellationToken Token) =>
        ReadMetadataAsync("SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA ORDER BY SCHEMA_NAME",
            Configure: null, Reader => Reader.GetString(0), Token);

    public Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Schema, CancellationToken Token) =>
        ReadMetadataAsync("""
            SELECT TABLE_NAME, TABLE_TYPE
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = ?schema
              AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
            ORDER BY TABLE_NAME
            """,
            Command => Command.Parameters.AddWithValue("schema", Schema),
            Reader => new DatabaseObject(Schema, Reader.GetString(0),
                Reader.GetString(1) is "VIEW" or "SYSTEM VIEW" ? DatabaseObjectKind.View : DatabaseObjectKind.Table),
            Token);

    public async Task<string?> FindObjectNameAsync(DatabaseObject Item, CancellationToken Token)
    {
        var Names = await ReadMetadataAsync("""
            SELECT TABLE_NAME
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = ?schema AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
              AND (CAST(TABLE_NAME AS BINARY) = CAST(?table AS BINARY)
                OR (@@lower_case_table_names <> 0
                  AND CAST(LOWER(TABLE_NAME) AS BINARY) = CAST(LOWER(?table) AS BINARY)))
            """, Command =>
        {
            Command.Parameters.AddWithValue("schema", Item.Schema);
            Command.Parameters.AddWithValue("table", Item.Name);
        }, Row => Row.GetString(0), Token).ConfigureAwait(false);
        return Names.SingleOrDefault();
    }

    public Task<IReadOnlyList<MySqlProcess>> ListProcessesAsync(CancellationToken Token) =>
        ReadMetadataAsync("SHOW FULL PROCESSLIST", Configure: null, Reader => new MySqlProcess(
            Reader.GetUInt64(0), Reader.GetString(1), Reader.GetString(2),
            ReadOptionalString(Reader, 3), Reader.GetString(4), Reader.IsDBNull(5) ? null : Reader.GetInt64(5),
            ReadOptionalString(Reader, 6), ReadOptionalString(Reader, 7)),
            Token, ExcludeListingSession: true);

    public Task<IReadOnlyList<MySqlColumnDefinition>> ListColumnsAsync(string Schema, string Table, CancellationToken Token) =>
        ReadColumnsAsync(Schema, Table, TableFilter, Token);

    public async Task<IReadOnlyList<CatalogColumn>> ListCompletionColumnsAsync(string Schema, string Table, CancellationToken Token)
    {
        var Columns = await ReadColumnsAsync(Schema, Table, CompletionTableFilter, Token).ConfigureAwait(false);
        return Columns.Select(Column => new CatalogColumn(Column.Name, Column.Definition)).ToArray();
    }

    private Task<IReadOnlyList<MySqlColumnDefinition>> ReadColumnsAsync(string Schema, string Table, string Filter,
        CancellationToken Token) =>
        ReadMetadataAsync($"""
            SELECT COLUMN_NAME, COLUMN_TYPE FROM INFORMATION_SCHEMA.COLUMNS
            {Filter}
            ORDER BY ORDINAL_POSITION
            """, Command =>
        {
            Command.Parameters.AddWithValue("schema", Schema);
            Command.Parameters.AddWithValue("table", Table);
        }, Row => new MySqlColumnDefinition(Row.GetString(0), Row.GetString(1)), Token);

    public async Task<IReadOnlyList<string>> ListTablePartsAsync(
        DatabaseObject Table, TablePartKind Kind, CancellationToken Token) =>
        (await ListTableMembersAsync(Table, Kind, Token).ConfigureAwait(false))
            .Select(Member => Member.DisplayName).ToArray();

    public async Task<IReadOnlyList<MySqlTableMember>> ListTableMembersAsync(
        DatabaseObject Table, TablePartKind Kind, CancellationToken Token)
    {
        if (Kind == TablePartKind.Columns)
        {
            var Columns = await ListColumnsAsync(Table.Schema, Table.Name, Token).ConfigureAwait(false);
            return Columns.Select(Column => new MySqlTableMember(Column.Name, MySqlTableMemberKind.Column, Column.Definition)).ToArray();
        }

        (string Sql, Func<MySqlDataReader, MySqlTableMember> Read) Query = Kind switch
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
                """, Row => new MySqlTableMember(Row.GetString(0), MySqlTableMemberKind.Trigger, $"{Row.GetString(1)} {Row.GetString(2)}")),
            TablePartKind.Indexes => ($"""
                SELECT DISTINCT INDEX_NAME, INDEX_TYPE, NON_UNIQUE FROM INFORMATION_SCHEMA.STATISTICS
                {TableFilter}
                ORDER BY INDEX_NAME
                """, Row => new MySqlTableMember(Row.GetString(0),
                    Row.GetString(0) == "PRIMARY" ? MySqlTableMemberKind.PrimaryKey : MySqlTableMemberKind.Index,
                    $"{(Row.GetInt32(2) == 0 ? "UNIQUE " : "")}{Row.GetString(1)}")),
            _ => throw new ArgumentOutOfRangeException(nameof(Kind))
        };

        return await ReadMetadataAsync(Query.Sql, Command =>
        {
            Command.Parameters.AddWithValue("schema", Table.Schema);
            Command.Parameters.AddWithValue("table", Table.Name);
        }, Query.Read, Token).ConfigureAwait(false);
    }

    private static MySqlTableMember ReadConstraint(MySqlDataReader Row)
    {
        string Type = Row.GetString(1);
        return new MySqlTableMember(Row.GetString(0), Type switch
        {
            "PRIMARY KEY" => MySqlTableMemberKind.PrimaryKey,
            "FOREIGN KEY" => MySqlTableMemberKind.ForeignKey,
            "UNIQUE" => MySqlTableMemberKind.Index,
            "CHECK" => MySqlTableMemberKind.CheckConstraint,
            _ => MySqlTableMemberKind.Unknown
        }, Type);
    }

    public async Task ExecuteDdlAsync(string Sql, CancellationToken Token)
    {
        await using var Connection = MySqlSession.CreateConnection(Options, TargetDatabase: null);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var Command = new MySqlCommand(Sql, Connection);
        await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
    }

    public async Task<MySqlTableDesign> ReadTableDesignAsync(DatabaseObject Table, CancellationToken Token)
    {
        await using var Connection = MySqlSession.CreateConnection(Options, TargetDatabase: null);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        string Mode = await ReadSqlModeAsync(Connection, Token).ConfigureAwait(false);
        await using var QuoteCommand = new MySqlCommand("SET SESSION sql_quote_show_create = ON", Connection) { CommandTimeout = 10 };
        await QuoteCommand.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
        await using var CreateCommand = new MySqlCommand(
            $"SHOW CREATE TABLE {MySqlStatements.QualifiedName(Table.Schema, Table.Name)}", Connection)
        { CommandTimeout = 10 };
        await using var Reader = await CreateCommand.ExecuteReaderAsync(Token).ConfigureAwait(false);
        if (!await Reader.ReadAsync(Token).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The table definition is unavailable.");
        }

        return MySqlTableDesign.Parse(Table, Reader.GetString(1), Mode);
    }

    public async Task<MySqlTableDesign> ReadNewTableDesignAsync(string Schema, CancellationToken Token)
    {
        await using var Connection = MySqlSession.CreateConnection(Options, TargetDatabase: null);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        string Mode = await ReadSqlModeAsync(Connection, Token).ConfigureAwait(false);
        return MySqlTableDesign.ForNewTable(Schema, Mode);
    }

    private static async Task<string> ReadSqlModeAsync(MySqlConnection Connection, CancellationToken Token)
    {
        await using var Command = new MySqlCommand("SELECT @@SESSION.sql_mode", Connection) { CommandTimeout = 10 };
        return (string)(await Command.ExecuteScalarAsync(Token).ConfigureAwait(false))!;
    }

    private async Task<IReadOnlyList<T>> ReadMetadataAsync<T>(
        string Sql, Action<MySqlCommand>? Configure, Func<MySqlDataReader, T> Read, CancellationToken Token,
        bool ExcludeListingSession = false, bool FreshTableStatistics = false)
    {
        await using var Connection = MySqlSession.CreateConnection(Options, TargetDatabase: null);
        await Connection.OpenAsync(Token).ConfigureAwait(false);

        if (FreshTableStatistics)
        {
            await using var Setting = new MySqlCommand("SET SESSION information_schema_stats_expiry = 0", Connection) { CommandTimeout = 10 };
            await Setting.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
        }

        await using var Command = new MySqlCommand(Sql, Connection) { CommandTimeout = 10 };
        Configure?.Invoke(Command);
        await using var Reader = await Command.ExecuteReaderAsync(Token).ConfigureAwait(false);

        var Items = new List<T>();
        while (await Reader.ReadAsync(Token).ConfigureAwait(false))
        {
            if (!ExcludeListingSession || Reader.GetUInt64(0) != (ulong)Connection.ServerThread)
            {
                Items.Add(Read(Reader));
            }
        }

        return Items;
    }

    private static string? ReadOptionalString(MySqlDataReader Reader, int Ordinal) =>
        Reader.IsDBNull(Ordinal) ? null : Reader.GetString(Ordinal);
}

public sealed record MySqlProcess(
    ulong Id, string User, string Host, string? Database, string Command, long? Seconds, string? State, string? Statement);

public enum TablePartKind { Columns, Keys, Constraints, Triggers, Indexes }
