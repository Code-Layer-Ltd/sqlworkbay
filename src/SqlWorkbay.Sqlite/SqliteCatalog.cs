using System.Data.Common;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using SqlWorkbay.Core;

namespace SqlWorkbay.Sqlite;

public sealed class SqliteCatalog
{
    private const string SchemaName = "main";
    private readonly string ConnectionString;

    public SqliteCatalog(string FilePath) : this(FilePath, ReadOnly: false)
    {
    }

    internal SqliteCatalog(string FilePath, bool ReadOnly)
    {
        string FullPath = Path.GetFullPath(FilePath);
        DatabaseName = Path.GetFileName(FullPath);
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FullPath,
            Mode = ReadOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false
        }.ToString();
    }

    public string DatabaseName { get; }

    public Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) => Task.Run<IDatabaseSession>(() =>
    {
        if (!string.IsNullOrEmpty(Database))
        {
            ValidateDatabase(Database);
        }

        var Connection = new SqliteConnection(ConnectionString);
        try
        {
            Connection.Open();
            using var Command = Connection.CreateCommand();
            Command.CommandText = "PRAGMA main.schema_version;";
            Command.ExecuteScalar();
            Token.ThrowIfCancellationRequested();
            return new DbQuerySession(Connection, DatabaseName, _ => Task.FromResult(ReadTransactionState(Connection)),
                CancelCommand: RunningCommand =>
            {
                if (RunningCommand.Connection is SqliteConnection { Handle: { } Handle })
                {
                    raw.sqlite3_interrupt(Handle);
                }
            }, SplitStatements: SqliteStatements.SplitStatements, RollsBack: SqliteStatements.RollsBack,
                LocateSyntaxError: LocateSyntaxError);
        }
        catch
        {
            Connection.Dispose();
            throw;
        }
    }, Token);

    private static SqlTextSpan? LocateSyntaxError(DbException Error, string Sql)
    {
        if (Error is not SqliteException { SqliteErrorCode: raw.SQLITE_ERROR })
        {
            return null;
        }

        string Message = Error.Message;
        if (Message.EndsWith("'incomplete input'.", StringComparison.Ordinal))
        {
            return SqlErrorLocation.AtOffset(Sql, SqliteStatements.TokenizeSql(Sql, default), Sql.Length);
        }
        const string Near = "near \"";
        const string Unrecognized = "unrecognized token: \"";
        int Start = Message.IndexOf(Near, StringComparison.Ordinal);
        int End = Message.LastIndexOf("\": syntax error", StringComparison.Ordinal);
        if (Start >= 0)
        {
            Start += Near.Length;
        }
        else if ((Start = Message.IndexOf(Unrecognized, StringComparison.Ordinal)) >= 0)
        {
            Start += Unrecognized.Length;
            End = Message.LastIndexOf('"');
        }
        return Start >= 0 && End > Start
            ? SqlErrorLocation.FindUniqueToken(Sql, SqliteStatements.TokenizeSql(Sql, default), Message.AsSpan(Start, End - Start)) : null;
    }

    private static TransactionState ReadTransactionState(SqliteConnection Connection)
    {
        return Connection.Handle is not { } Handle ? TransactionState.Unknown :
            raw.sqlite3_get_autocommit(Handle) == 0 ? TransactionState.Open : TransactionState.None;
    }

    public Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>([DatabaseName]);
    }

    public async Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token)
    {
        ValidateDatabase(Database);
        var Entries = await ReadAsync("PRAGMA main.table_list;", Reader =>
            (Name: Reader.GetString(1), Type: Reader.GetString(2)), Token).ConfigureAwait(false);
        return Entries.Where(Entry => Entry.Type is "table" or "view" or "virtual" &&
                !Entry.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
            .OrderBy(Entry => Entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(Entry => new DatabaseObject(SchemaName, Entry.Name,
                Entry.Type == "view" ? DatabaseObjectKind.View : DatabaseObjectKind.Table, DatabaseName))
            .ToArray();
    }

    public Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        ValidateDatabase(Database);
        if (Table.Contains('\0') ||
            (!string.IsNullOrEmpty(Schema) && !string.Equals(Schema, SchemaName, StringComparison.OrdinalIgnoreCase)))
        {
            return Task.FromResult<IReadOnlyList<CatalogColumn>>([]);
        }

        string QuotedTable = SqliteStatements.QuoteIdentifier(Table);
        return ReadAsync($"PRAGMA main.table_xinfo({QuotedTable});", Reader =>
        {
            string Type = Reader.GetString(2);
            return new CatalogColumn(Reader.GetString(1), Type.Length > 0 ? Type : "untyped");
        }, Token);
    }

    public Task<IReadOnlyList<CatalogMember>> ListIndexesAsync(DatabaseObject Table, CancellationToken Token)
    {
        ValidateDatabase(Table.DatabaseName);
        string QuotedTable = SqliteStatements.QuoteIdentifier(Table.Name);
        return ReadAsync($"PRAGMA main.index_list({QuotedTable});", Reader =>
            new CatalogMember(Reader.GetString(1), CatalogMemberKind.Index,
                Reader.GetBoolean(2) ? "UNIQUE INDEX" : "INDEX"), Token);
    }

    private Task<IReadOnlyList<T>> ReadAsync<T>(string Sql, Func<SqliteDataReader, T> Read, CancellationToken Token) =>
        Task.Run<IReadOnlyList<T>>(() =>
    {
        using var Connection = new SqliteConnection(ConnectionString);
        Connection.Open();
        using var Command = Connection.CreateCommand();
        Command.CommandText = Sql;
        using var Reader = Command.ExecuteReader();
        var Rows = new List<T>();
        while (Reader.Read())
        {
            Token.ThrowIfCancellationRequested();
            Rows.Add(Read(Reader));
        }

        Token.ThrowIfCancellationRequested();
        return Rows;
    }, Token);

    private void ValidateDatabase(string Database)
    {
        if (!string.Equals(DatabaseName, Database, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("This connection can only open its selected SQLite file.");
        }
    }
}
