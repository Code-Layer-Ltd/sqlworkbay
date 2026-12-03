using Npgsql;
using NpgsqlTypes;
using SqlWorkbay.Core;

namespace SqlWorkbay.PostgreSql;

public sealed class PostgreSqlCatalog(PostgreSqlConnectionOptions Options)
{
    private const string UserSchema = """
        n.nspname <> 'information_schema' AND pg_catalog.left(n.nspname, 3) <> 'pg_' AND pg_catalog.has_schema_privilege(n.oid, 'USAGE')
        """;
    private const string RelationKinds = "c.relkind IN ('r', 'p', 'f', 'v', 'm')";

    public Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) =>
        ReadAsync(null, """
            SELECT d.datname
            FROM pg_catalog.pg_database AS d
            WHERE d.datallowconn AND pg_catalog.has_database_privilege(d.oid, 'CONNECT')
            ORDER BY d.datname
            """, null, Row => Row.GetString(0), Token);

    public Task<IReadOnlyList<string>> ListSchemasAsync(string Database, CancellationToken Token) =>
        ReadAsync(Database, $"""
            SELECT n.nspname
            FROM pg_catalog.pg_namespace AS n
            WHERE {UserSchema}
            ORDER BY n.nspname
            """, null, Row => Row.GetString(0), Token);

    public Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        ReadAsync(Database, $"""
            SELECT n.nspname, c.relname, c.relkind IN ('v', 'm')
            FROM pg_catalog.pg_class AS c
            JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
            WHERE {UserSchema} AND {RelationKinds}
            ORDER BY n.nspname, c.relname
            """, null, Row => new DatabaseObject(Row.GetString(0), Row.GetString(1),
                Row.GetBoolean(2) ? DatabaseObjectKind.View : DatabaseObjectKind.Table, Database), Token);

    public Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) =>
        ReadAsync(Database, $"""
            WITH target AS (
                SELECT c.oid
                FROM pg_catalog.pg_class AS c
                JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
                WHERE {RelationKinds} AND c.relname IN (@table, pg_catalog.lower(@table))
                    AND CASE WHEN @schema IS NULL THEN pg_catalog.pg_table_is_visible(c.oid)
                        ELSE n.nspname IN (@schema, pg_catalog.lower(@schema)) AND pg_catalog.has_schema_privilege(n.oid, 'USAGE')
                    END
                ORDER BY c.relname = @table DESC, n.nspname = @schema DESC
                LIMIT 1
            )
            SELECT a.attname, pg_catalog.format_type(a.atttypid, a.atttypmod)
            FROM pg_catalog.pg_attribute AS a
            JOIN target ON target.oid = a.attrelid
            WHERE a.attnum > 0 AND NOT a.attisdropped
            ORDER BY a.attnum
            """, Command =>
        {
            Command.Parameters.Add("table", NpgsqlDbType.Text).Value = Table;
            Command.Parameters.Add("schema", NpgsqlDbType.Text).Value = (object?)Schema ?? DBNull.Value;
        }, Row => new CatalogColumn(Row.GetString(0), Row.GetString(1)), Token);

    public Task<IReadOnlyList<CatalogMember>> ListIndexesAsync(DatabaseObject Table, CancellationToken Token) =>
        ReadAsync(Table.DatabaseName, """
            SELECT idx.relname, i.indisunique
            FROM pg_catalog.pg_index AS i
            JOIN pg_catalog.pg_class AS t ON t.oid = i.indrelid
            JOIN pg_catalog.pg_namespace AS n ON n.oid = t.relnamespace
            JOIN pg_catalog.pg_class AS idx ON idx.oid = i.indexrelid
            WHERE n.nspname = @schema AND t.relname = @table
            ORDER BY idx.relname;
            """, Command =>
        {
            Command.Parameters.AddWithValue("schema", Table.Schema);
            Command.Parameters.AddWithValue("table", Table.Name);
        }, Row => new CatalogMember(Row.GetString(0), CatalogMemberKind.Index,
            Row.GetBoolean(1) ? "UNIQUE INDEX" : "INDEX"), Token);

    internal Task<IReadOnlyList<CatalogMemberPath>> ListMemberPathsAsync(string Database, CancellationToken Token) =>
        ReadAsync(Database, $"""
            WITH relations AS (
                SELECT c.oid, n.nspname, c.relname, c.relkind IN ('v', 'm') AS is_view
                FROM pg_catalog.pg_class AS c
                JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
                WHERE {UserSchema} AND {RelationKinds}
            )
            SELECT r.nspname, r.relname, r.is_view, {(int)CatalogPart.Columns} AS part, a.attname AS member
            FROM relations AS r JOIN pg_catalog.pg_attribute AS a ON a.attrelid = r.oid
            WHERE a.attnum > 0 AND NOT a.attisdropped
            UNION ALL
            SELECT r.nspname, r.relname, r.is_view, {(int)CatalogPart.Indexes}, idx.relname
            FROM relations AS r
            JOIN pg_catalog.pg_index AS i ON i.indrelid = r.oid
            JOIN pg_catalog.pg_class AS idx ON idx.oid = i.indexrelid
            WHERE NOT r.is_view
            ORDER BY 1, 2, 4, 5;
            """, null, Row => new CatalogMemberPath(new DatabaseObject(Row.GetString(0), Row.GetString(1),
                Row.GetBoolean(2) ? DatabaseObjectKind.View : DatabaseObjectKind.Table, Database),
                (CatalogPart)Row.GetInt32(3), Row.GetString(4)), Token);

    private async Task<IReadOnlyList<T>> ReadAsync<T>(string? Database, string Sql, Action<NpgsqlCommand>? Bind,
        Func<NpgsqlDataReader, T> Read, CancellationToken Token)
    {
        await using var Connection = Options.CreateConnection(Database);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var Command = new NpgsqlCommand(Sql, Connection);
        Bind?.Invoke(Command);
        await using var Reader = await Command.ExecuteReaderAsync(Token).ConfigureAwait(false);
        var Rows = new List<T>();
        while (await Reader.ReadAsync(Token).ConfigureAwait(false))
        {
            Rows.Add(Read(Reader));
        }
        return Rows;
    }
}
