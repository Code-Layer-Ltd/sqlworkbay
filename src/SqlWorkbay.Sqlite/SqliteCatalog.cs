using Microsoft.Data.Sqlite;
using SQLitePCL;
using SqlWorkbay.Core;

namespace SqlWorkbay.Sqlite;

public sealed class SqliteCatalog
{
    private const string SchemaName = "main";
    private readonly string _connectionString;

    public SqliteCatalog(string filePath)
    {
        string fullPath = Path.GetFullPath(filePath);
        DatabaseName = Path.GetFileName(fullPath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false
        }.ToString();
    }

    public string DatabaseName { get; }

    public Task<IDatabaseSession> ConnectAsync(string? database, CancellationToken token) => Task.Run<IDatabaseSession>(() =>
    {
        if (!string.IsNullOrEmpty(database))
        {
            ValidateDatabase(database);
        }

        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA main.schema_version;";
            command.ExecuteScalar();
            token.ThrowIfCancellationRequested();
            return new DbQuerySession(connection, DatabaseName, _ => Task.FromResult(ReadTransactionState(connection)),
                cancelCommand: runningCommand =>
            {
                if (runningCommand.Connection is SqliteConnection { Handle: { } handle })
                {
                    raw.sqlite3_interrupt(handle);
                }
            }, splitStatements: SqliteStatements.SplitStatements);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }, token);

    private static TransactionState ReadTransactionState(SqliteConnection connection)
    {
        return connection.Handle is not { } handle ? TransactionState.Unknown :
            raw.sqlite3_get_autocommit(handle) == 0 ? TransactionState.Open : TransactionState.None;
    }

    public Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>([DatabaseName]);
    }

    public async Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token)
    {
        ValidateDatabase(database);
        var entries = await ReadAsync("PRAGMA main.table_list;", reader =>
            (Name: reader.GetString(1), Type: reader.GetString(2)), token).ConfigureAwait(false);
        return entries.Where(entry => entry.Type is "table" or "view" or "virtual" &&
                !entry.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry => new DatabaseObject(SchemaName, entry.Name,
                entry.Type == "view" ? DatabaseObjectKind.View : DatabaseObjectKind.Table, DatabaseName))
            .ToArray();
    }

    public Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateDatabase(database);
        if (table.Contains('\0') ||
            (!string.IsNullOrEmpty(schema) && !string.Equals(schema, SchemaName, StringComparison.OrdinalIgnoreCase)))
        {
            return Task.FromResult<IReadOnlyList<CatalogColumn>>([]);
        }

        string quotedTable = SqliteStatements.QuoteIdentifier(table);
        return ReadAsync($"PRAGMA main.table_xinfo({quotedTable});", reader =>
        {
            string type = reader.GetString(2);
            return new CatalogColumn(reader.GetString(1), type.Length > 0 ? type : "untyped");
        }, token);
    }

    public Task<IReadOnlyList<CatalogMember>> ListIndexesAsync(DatabaseObject table, CancellationToken token)
    {
        ValidateDatabase(table.DatabaseName);
        string quotedTable = SqliteStatements.QuoteIdentifier(table.Name);
        return ReadAsync($"PRAGMA main.index_list({quotedTable});", reader =>
            new CatalogMember(reader.GetString(1), CatalogMemberKind.Index,
                reader.GetBoolean(2) ? "UNIQUE INDEX" : "INDEX"), token);
    }

    private Task<IReadOnlyList<T>> ReadAsync<T>(string sql, Func<SqliteDataReader, T> read, CancellationToken token) =>
        Task.Run<IReadOnlyList<T>>(() =>
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            rows.Add(read(reader));
        }

        token.ThrowIfCancellationRequested();
        return rows;
    }, token);

    private void ValidateDatabase(string database)
    {
        if (!string.Equals(DatabaseName, database, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("This connection can only open its selected SQLite file.");
        }
    }
}
