namespace SqlWorkbay.Core;

public enum DatabaseEngine
{
    MySql,
    SqlServer,
    Mdb,
    Odbc,
    OleDb,
    PostgreSql,
    Sqlite,
    MongoDb,
    MariaDb,
    RdsDataPostgreSql,
    RdsDataMySql
}

public interface IDatabaseSession : IAsyncDisposable
{
    string ServerVersion { get; }
    string? CurrentDatabase { get; }
    bool IsConnected { get; }

    Task ChangeDatabaseAsync(string Database, CancellationToken Token);
    Task<QuerySummary> ExecuteAsync(
        string Sql,
        Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token,
        int? DefaultSelectLimit = null);

    Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish, CancellationToken Token,
        int? DefaultSelectLimit, StructuredValueStore? ValueStore) =>
        ExecuteAsync(Sql, Publish, Token, DefaultSelectLimit);
}

public interface ITransactionSession : IDatabaseSession
{
    Task<TransactionState> ReadTransactionStateAsync(CancellationToken Token);
    Task EndTransactionAsync(bool Commit, CancellationToken Token);
}

public enum TransactionState
{
    Unknown,
    None,
    Open,
    RollbackOnly
}

public enum DatabaseObjectKind
{
    Table,
    View,
    Procedure,
    Function,
    Collection
}

public sealed record DatabaseObject(string Schema, string Name, DatabaseObjectKind Kind, string? Database = null)
{
    public string DatabaseName => Database ?? Schema;
}
