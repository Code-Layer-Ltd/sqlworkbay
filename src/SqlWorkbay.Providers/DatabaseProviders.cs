using SqlWorkbay.Core;
using SqlWorkbay.MariaDb;
using SqlWorkbay.Mdb;
using SqlWorkbay.MongoDb;
using SqlWorkbay.MySql;
using SqlWorkbay.Odbc;
using SqlWorkbay.OleDb;
using SqlWorkbay.PostgreSql;
using SqlWorkbay.Sqlite;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.Providers;

internal static class DatabaseProviders
{
    internal const DatabaseEngine DefaultEngine = DatabaseEngine.MySql;

    internal static IReadOnlyList<DatabaseProvider> All { get; } = Array.AsReadOnly<DatabaseProvider>(
    [
        MySqlProvider.Definition,
        MariaDbProvider.Definition,
        SqlServerProvider.Definition,
        MdbProvider.Definition,
        OdbcProvider.Definition,
        OleDbProvider.Definition,
        PostgreSqlProvider.Definition,
        SqliteProvider.Definition,
        MongoDbProvider.Definition
    ]);

    private static readonly Dictionary<DatabaseEngine, DatabaseProvider> ByEngine =
        All.ToDictionary(Provider => Provider.Engine);

    private static readonly Func<Exception, DatabaseOperationError?>[] ErrorClassifiers =
        All.Select(Provider => Provider.ClassifyError).OfType<Func<Exception, DatabaseOperationError?>>().ToArray();

    internal static DatabaseProvider Get(DatabaseEngine Engine) => ByEngine[Engine];

    internal static bool TryGet(DatabaseEngine Engine, out DatabaseProvider Provider) =>
        ByEngine.TryGetValue(Engine, out Provider!);

    internal static string NameFor(DatabaseEngine Engine) => TryGet(Engine, out var Provider) ? Provider.Name : Engine.ToString();

    internal static (string Label, string Message) DescribeError(Exception Error, DatabaseProvider? Provider = null)
    {
        if (Provider?.ClassifyError?.Invoke(Error) is { } ProviderError)
        {
            return Describe(ProviderError);
        }

        foreach (var Classify in ErrorClassifiers)
        {
            if (Classify(Error) is { } OperationError)
            {
                return Describe(OperationError);
            }
        }
        return ("Operation failed", Error.Message);

        static (string Label, string Message) Describe(DatabaseOperationError OperationError) =>
            (OperationError.IsTimeout ? "Operation timed out" : "Operation failed", OperationError.Message);
    }
}
