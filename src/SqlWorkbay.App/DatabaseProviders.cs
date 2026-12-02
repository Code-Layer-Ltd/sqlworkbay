using SqlWorkbay.Core;
using SqlWorkbay.Drivers;
using SqlWorkbay.Mdb;
using SqlWorkbay.MongoDb;
using SqlWorkbay.MySql;
using SqlWorkbay.PostgreSql;
using SqlWorkbay.Sqlite;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

[Flags]
internal enum DatabaseFeatures
{
    None = 0,
    Schemas = 1 << 0,
    Views = 1 << 1,
    Routines = 1 << 2,
    TableDetails = 1 << 3,
    ObjectChanges = 1 << 4,
    TableDesigner = 1 << 5,
    Properties = 1 << 6,
    ProcessList = 1 << 7,
    Profiler = 1 << 8,
    Security = 1 << 9,
    DatabaseSecurity = 1 << 10,
    Diagnostics = 1 << 11,
    ExecutionPlans = 1 << 12,
    ResultEditing = 1 << 13,
    Indexes = 1 << 14
}

internal sealed record SqlDialect(
    Func<string, CancellationToken, SqlToken[]> Tokenize,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Functions,
    Func<string, string> Quote,
    Func<DatabaseObject, string> QualifiedName,
    Func<DatabaseObject, string>? Preview,
    Func<string, bool> MayChangeSchema,
    Func<string, int, CancellationToken, SqlTextSpan?>? FindCurrentStatement = null);

internal sealed record DatabaseProvider(
    DatabaseEngine Engine, string Name, ushort DefaultPort, SqlDialect Dialect, string Sample,
    DatabaseFeatures Features, Func<ConnectionRequest, DatabaseConnection> CreateConnection,
    bool WindowsAuthentication = false, string? FileFilter = null, string? ConnectionStringHint = null,
    bool DatabaseQualifier = false, bool AllowsDisabledTls = false, bool ReconnectToChangeDatabase = false,
    string? FixedSchema = null)
{
    internal bool IsFile => FileFilter is not null;
    internal bool UsesConnectionString => ConnectionStringHint is not null;
    internal bool HasServerFields => !IsFile && !UsesConnectionString;
    internal bool UsesSql => Engine != DatabaseEngine.MongoDb;
    internal string ConnectionStringTargetName => UsesSql ? "Driver connection" : "MongoDB connection";
    internal bool Supports(DatabaseFeatures Feature) => (Features & Feature) == Feature;
}

internal static class DatabaseProviders
{
    private const DatabaseFeatures ServerFeatures = DatabaseFeatures.Views | DatabaseFeatures.Routines |
        DatabaseFeatures.TableDetails | DatabaseFeatures.ObjectChanges | DatabaseFeatures.TableDesigner |
        DatabaseFeatures.Properties | DatabaseFeatures.ProcessList | DatabaseFeatures.Profiler |
        DatabaseFeatures.Security | DatabaseFeatures.Diagnostics | DatabaseFeatures.ExecutionPlans | DatabaseFeatures.ResultEditing;

    private static readonly SqlDialect DriverDialect = new(SqlServerEditorLanguage.Tokenize,
        ("ALTER AND AS BETWEEN BY CASE CREATE CROSS DELETE DESC DISTINCT DROP ELSE END EXISTS FROM GROUP HAVING " +
            "IN INNER INSERT INTO IS JOIN LEFT LIKE NOT NULL ON OR ORDER OUTER RIGHT SELECT SET THEN UNION UPDATE VALUES WHEN WHERE WITH")
            .Split(' '),
        [], DriverIdentifierQuoting.Ansi.Quote, DriverIdentifierQuoting.Ansi.QualifiedName, null, SqlServerLanguage.MayChangeSchema);

    internal static IReadOnlyList<DatabaseProvider> All { get; } = Array.AsReadOnly<DatabaseProvider>(
    [
        new(DatabaseEngine.MySql, "MySQL", 3306,
            new((Sql, Token) => MySqlEditorLanguage.ToSharedTokens(MySqlEditorLanguage.Tokenize(Sql, Token)),
                MySqlEditorLanguage.CompletionKeywords, MySqlEditorLanguage.CompletionFunctions,
                MySqlStatements.QuoteIdentifier, Item => MySqlStatements.QualifiedName(Item.Schema, Item.Name),
                Item => MySqlStatements.Preview(Item), MySqlEditorLanguage.MayChangeSchema, MySqlEditorLanguage.FindCurrentStatement),
            MainWindow.MySqlSample, ServerFeatures, Request => new MySqlDatabaseConnection(Request)),
        new(DatabaseEngine.SqlServer, "SQL Server", 0,
            new(SqlServerEditorLanguage.Tokenize, SqlServerEditorLanguage.Keywords, SqlServerEditorLanguage.Functions,
                SqlServerLanguage.QuoteIdentifier, SqlServerLanguage.QualifiedName, Item => SqlServerLanguage.Preview(Item),
                SqlServerLanguage.MayChangeSchema, SqlServerLanguage.FindCurrentStatement),
            MainWindow.SqlServerSample, ServerFeatures | DatabaseFeatures.Schemas | DatabaseFeatures.DatabaseSecurity,
            Request => new SqlServerDatabaseConnection(Request), WindowsAuthentication: true, DatabaseQualifier: true),
        new(DatabaseEngine.Mdb, "Access MDB", 0,
            new(MdbEditorLanguage.Tokenize, MdbEditorLanguage.Keywords, MdbEditorLanguage.Functions,
                MdbStatements.QuoteIdentifier, Item => MdbStatements.QuoteIdentifier(Item.Name),
                Item => MdbStatements.SelectRows(Item, 100), _ => false, MdbEditorLanguage.FindCurrentStatement),
            "", DatabaseFeatures.None, Request => new MdbDatabaseConnection(Request),
            FileFilter: "Access database (*.mdb)|*.mdb"),
        new(DatabaseEngine.Odbc, "ODBC", 0, DriverDialect, "", DatabaseFeatures.Schemas | DatabaseFeatures.Views,
            Request => new DriverDatabaseConnection(() => DriverConnections.CreateOdbc(Request.Secret)),
            ConnectionStringHint: "Enter a DSN or an installed 64-bit ODBC driver and its connection settings."),
        new(DatabaseEngine.OleDb, "OLE DB", 0, DriverDialect, "", DatabaseFeatures.Schemas | DatabaseFeatures.Views,
            Request => new DriverDatabaseConnection(() => DriverConnections.CreateOleDb(Request.Secret)),
            ConnectionStringHint: "Enter an installed 64-bit OLE DB provider and its connection settings."),
        new(DatabaseEngine.PostgreSql, "PostgreSQL", 5432,
            new(PostgreSqlEditorLanguage.Tokenize, PostgreSqlEditorLanguage.Keywords, PostgreSqlEditorLanguage.Functions,
                PostgreSqlEditorLanguage.QuoteIdentifier, PostgreSqlEditorLanguage.QualifiedName,
                PostgreSqlEditorLanguage.Preview, PostgreSqlEditorLanguage.MayChangeSchema, PostgreSqlEditorLanguage.FindCurrentStatement),
            "SELECT version() AS version, current_database() AS current_database;",
            DatabaseFeatures.Schemas | DatabaseFeatures.Views | DatabaseFeatures.Indexes, Request => new PostgreSqlDatabaseConnection(Request),
            AllowsDisabledTls: true, ReconnectToChangeDatabase: true),
        new(DatabaseEngine.Sqlite, "SQLite", 0,
            new(SqlServerEditorLanguage.Tokenize, [.. DriverDialect.Keywords, "LIMIT", "OFFSET", "PRAGMA", "RETURNING"],
                ["AVG", "COALESCE", "COUNT", "DATE", "IFNULL", "LENGTH", "LOWER", "MAX", "MIN", "ROUND", "SQLITE_VERSION", "SUM", "UPPER"],
                SqliteStatements.QuoteIdentifier, SqliteStatements.QualifiedName,
                Item => $"SELECT * FROM {SqliteStatements.QualifiedName(Item)} LIMIT 100;",
                SqlServerLanguage.MayChangeSchema, SqliteStatements.FindCurrentStatement),
            "SELECT sqlite_version() AS sqlite_version;", DatabaseFeatures.Views | DatabaseFeatures.Indexes,
            Request => new SqliteDatabaseConnection(Request), FixedSchema: "main",
            FileFilter: "SQLite files (*.sqlite;*.sqlite3;*.db;*.db3)|*.sqlite;*.sqlite3;*.db;*.db3|All files (*.*)|*.*"),
        new(DatabaseEngine.MongoDb, "MongoDB", 0,
            new((_, _) => [], [], [], MongoDbQuery.Quote, Item => MongoDbQuery.Quote(Item.Name),
                Item => MongoDbQuery.Preview(Item.Name), _ => false),
            MongoDbQuery.Preview("collection"), DatabaseFeatures.None, Request => new MongoDbDatabaseConnection(Request),
            ConnectionStringHint: "Enter a mongodb:// or mongodb+srv:// URI. Include the database name in the URI to select it.")
    ]);

    private static readonly Dictionary<DatabaseEngine, DatabaseProvider> ByEngine =
        All.ToDictionary(Provider => Provider.Engine);

    internal static DatabaseProvider Get(DatabaseEngine Engine) => ByEngine[Engine];
    internal static bool TryGet(DatabaseEngine Engine, out DatabaseProvider Provider) =>
        ByEngine.TryGetValue(Engine, out Provider!);

    internal static string NameFor(DatabaseEngine Engine) => TryGet(Engine, out var Provider) ? Provider.Name : Engine.ToString();
}
