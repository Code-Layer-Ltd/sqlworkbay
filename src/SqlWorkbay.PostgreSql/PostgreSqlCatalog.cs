using Npgsql;
using NpgsqlTypes;
using SqlWorkbay.Core;

namespace SqlWorkbay.PostgreSql;

public sealed class PostgreSqlCatalog(PostgreSqlConnectionOptions options)
{
    private const string UserSchema = """
        n.nspname <> 'information_schema' AND pg_catalog.left(n.nspname, 3) <> 'pg_' AND pg_catalog.has_schema_privilege(n.oid, 'USAGE')
        """;
    private const string RelationKinds = "c.relkind IN ('r', 'p', 'f', 'v', 'm')";

    public Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token) =>
        ReadAsync(null, """
            SELECT d.datname
            FROM pg_catalog.pg_database AS d
            WHERE d.datallowconn AND pg_catalog.has_database_privilege(d.oid, 'CONNECT')
            ORDER BY d.datname
            """, null, row => row.GetString(0), token);

    public Task<IReadOnlyList<string>> ListSchemasAsync(string database, CancellationToken token) =>
        ReadAsync(database, $"""
            SELECT n.nspname
            FROM pg_catalog.pg_namespace AS n
            WHERE {UserSchema}
            ORDER BY n.nspname
            """, null, row => row.GetString(0), token);

    public Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token) =>
        ReadAsync(database, $"""
            SELECT n.nspname, c.relname, c.relkind IN ('v', 'm')
            FROM pg_catalog.pg_class AS c
            JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
            WHERE {UserSchema} AND {RelationKinds}
            ORDER BY n.nspname, c.relname
            """, null, row => new DatabaseObject(row.GetString(0), row.GetString(1),
                row.GetBoolean(2) ? DatabaseObjectKind.View : DatabaseObjectKind.Table, database), token);

    public Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table,
        CancellationToken token) =>
        ReadAsync(database, $"""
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
            """, command =>
        {
            command.Parameters.Add("table", NpgsqlDbType.Text).Value = table;
            command.Parameters.Add("schema", NpgsqlDbType.Text).Value = (object?)schema ?? DBNull.Value;
        }, row => new CatalogColumn(row.GetString(0), row.GetString(1)), token);

    public Task<IReadOnlyList<CatalogMember>> ListIndexesAsync(DatabaseObject table, CancellationToken token) =>
        ReadAsync(table.DatabaseName, """
            SELECT idx.relname, i.indisunique
            FROM pg_catalog.pg_index AS i
            JOIN pg_catalog.pg_class AS t ON t.oid = i.indrelid
            JOIN pg_catalog.pg_namespace AS n ON n.oid = t.relnamespace
            JOIN pg_catalog.pg_class AS idx ON idx.oid = i.indexrelid
            WHERE n.nspname = @schema AND t.relname = @table
            ORDER BY idx.relname;
            """, command =>
        {
            command.Parameters.AddWithValue("schema", table.Schema);
            command.Parameters.AddWithValue("table", table.Name);
        }, row => new CatalogMember(row.GetString(0), CatalogMemberKind.Index,
            row.GetBoolean(1) ? "UNIQUE INDEX" : "INDEX"), token);

    private async Task<IReadOnlyList<T>> ReadAsync<T>(string? database, string sql, Action<NpgsqlCommand>? bind,
        Func<NpgsqlDataReader, T> read, CancellationToken token)
    {
        await using var connection = options.CreateConnection(database);
        await connection.OpenAsync(token).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        bind?.Invoke(command);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var rows = new List<T>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }
        return rows;
    }
}
