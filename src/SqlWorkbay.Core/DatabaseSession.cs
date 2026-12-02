namespace SqlWorkbay.Core;

public enum DatabaseEngine
{
    MySql,
    SqlServer,
    Mdb,
    Odbc,
    OleDb,
    PostgreSql,
    Sqlite
}

public interface IDatabaseSession : IAsyncDisposable
{
    string ServerVersion { get; }
    string? CurrentDatabase { get; }
    bool IsConnected { get; }

    Task ChangeDatabaseAsync(string database, CancellationToken cancellationToken);
    Task<QuerySummary> ExecuteAsync(
        string sql,
        Func<QueryUpdate, ValueTask> publish,
        CancellationToken cancellationToken,
        int? defaultSelectLimit = null);
}

public interface ITransactionSession : IDatabaseSession
{
    Task<TransactionState> ReadTransactionStateAsync(CancellationToken cancellationToken);
    Task EndTransactionAsync(bool commit, CancellationToken cancellationToken);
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
    Function
}

public sealed record DatabaseObject(string Schema, string Name, DatabaseObjectKind Kind, string? Database = null)
{
    public string DatabaseName => Database ?? Schema;
}
