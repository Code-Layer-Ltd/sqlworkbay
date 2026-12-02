using Microsoft.Data.SqlClient;
using MySqlConnector;
using SqlWorkbay.Core;
using SqlWorkbay.Drivers;
using SqlWorkbay.Mdb;
using SqlWorkbay.MongoDb;
using SqlWorkbay.MySql;
using SqlWorkbay.PostgreSql;
using SqlWorkbay.Sqlite;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.Providers;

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
    Indexes = 1 << 14,
    EndUnknownTransaction = 1 << 15,
    ProcessRequests = 1 << 16,
    ProfilerResourceMetrics = 1 << 17,
    ProfileDatabaseFilter = 1 << 18,
    DiagnosticEvents = 1 << 19,
    WorkloadHistory = 1 << 20,
    ObservedDeadlocks = 1 << 21,
    WaitSignalTime = 1 << 22,
    DatabaseFiles = 1 << 23,
    ReservedStorage = 1 << 24,
    IndexColumnStatistics = 1 << 25,
    FullTextIndexProperties = 1 << 26
}

public enum DatabaseIcon { None, Cylinder, Stack, File, Connection }

internal sealed record QueryFileType(string Label, string Extension)
{
    internal static QueryFileType Sql { get; } = new("SQL files", ".sql");
    internal string Pattern => "*" + Extension;
    internal string Filter => $"{Label} ({Pattern})|{Pattern}";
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
    string? FixedSchema = null, bool SupportsSqlFormatting = true, bool SupportsSqlCompletion = true,
    QueryFileType? QueryFile = null, string ConnectionStringLabel = "Connection _string",
    string ConnectionStringTargetName = "Driver connection", string ObjectFolderName = "Tables",
    DatabaseObjectKind PrimaryObjectKind = DatabaseObjectKind.Table, string? PreviewLabel = null,
    bool PreviewRequiresActiveDatabase = false, DatabaseIcon Icon = DatabaseIcon.None,
    string HostLabel = "_Host", bool SupportsNamedInstances = false, bool SupportsCertificateName = false,
    string? DefaultAdministrationDatabase = null, SecurityOptions? Security = null,
    TableDesignerOptions? TableDesigner = null, IReadOnlyList<MaintenanceOption>? Maintenance = null,
    IdentifierRules? CreateDatabaseNameRules = null, IdentifierRules? RenameObjectNameRules = null, string? DefaultEventSession = null,
    string? PreviewLimitHelp = null, bool SupportsSyntaxHighlighting = true)
{
    internal bool IsFile => FileFilter is not null;
    internal bool UsesConnectionString => ConnectionStringHint is not null;
    internal bool HasServerFields => !IsFile && !UsesConnectionString;
    internal QueryFileType FileType => QueryFile ?? QueryFileType.Sql;
    internal string PreviewMenuLabel => PreviewLabel ?? (Dialect.Preview is not null ? "Select Top _100 Rows" : "Open _SELECT");
    internal (string Text, int Caret)? FormatSql(string Sql, int Start, int Length) =>
        SupportsSqlFormatting ? SqlQueryFormatter.Format(Sql, Engine, Start, Length) : null;
    internal string Preview(DatabaseObject Item, Func<DatabaseObject, string> QualifiedName) =>
        Dialect.Preview?.Invoke(Item) ?? $"SELECT * FROM {QualifiedName(Item)};";
    internal bool Supports(DatabaseFeatures Feature) => (Features & Feature) == Feature;
}

internal static class DatabaseProviders
{
    internal const DatabaseEngine DefaultEngine = DatabaseEngine.MySql;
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
            "SELECT VERSION() AS mysql_version, DATABASE() AS current_database;",
            ServerFeatures | DatabaseFeatures.EndUnknownTransaction | DatabaseFeatures.ObservedDeadlocks | DatabaseFeatures.IndexColumnStatistics,
            Request => new MySqlDatabaseConnection(Request), Icon: DatabaseIcon.Cylinder, DefaultAdministrationDatabase: "",
            Security: SecurityOptions.Accounts, TableDesigner: TableDesignerOptions.MySql, Maintenance: MaintenanceOption.MySql,
            CreateDatabaseNameRules: IdentifierRules.MySql, RenameObjectNameRules: IdentifierRules.Rename,
            PreviewLimitHelp: "MySQL applies the limit to SELECT queries without an explicit limit."),
        new(DatabaseEngine.SqlServer, "SQL Server", 0,
            new(SqlServerEditorLanguage.Tokenize, SqlServerEditorLanguage.Keywords, SqlServerEditorLanguage.Functions,
                SqlServerLanguage.QuoteIdentifier, SqlServerLanguage.QualifiedName, Item => SqlServerLanguage.Preview(Item),
                SqlServerLanguage.MayChangeSchema, SqlServerLanguage.FindCurrentStatement),
            "SELECT @@VERSION AS sql_server_version, DB_NAME() AS current_database;",
            ServerFeatures | DatabaseFeatures.Schemas | DatabaseFeatures.DatabaseSecurity | DatabaseFeatures.ProcessRequests |
            DatabaseFeatures.ProfilerResourceMetrics | DatabaseFeatures.ProfileDatabaseFilter | DatabaseFeatures.DiagnosticEvents |
            DatabaseFeatures.WorkloadHistory | DatabaseFeatures.WaitSignalTime | DatabaseFeatures.DatabaseFiles |
            DatabaseFeatures.ReservedStorage | DatabaseFeatures.FullTextIndexProperties,
            Request => new SqlServerDatabaseConnection(Request), WindowsAuthentication: true, DatabaseQualifier: true,
            Icon: DatabaseIcon.Stack, HostLabel: "_Host or named instance", SupportsNamedInstances: true, SupportsCertificateName: true,
            DefaultAdministrationDatabase: "master", Security: SecurityOptions.Logins, TableDesigner: TableDesignerOptions.SqlServer,
            Maintenance: MaintenanceOption.SqlServer, CreateDatabaseNameRules: IdentifierRules.SqlServer,
            RenameObjectNameRules: IdentifierRules.Rename, DefaultEventSession: "system_health",
            PreviewLimitHelp: "SQL Server caps retained rows for eligible SELECT batches without TOP or FETCH."),
        new(DatabaseEngine.Mdb, "Access MDB", 0,
            new(MdbEditorLanguage.Tokenize, MdbEditorLanguage.Keywords, MdbEditorLanguage.Functions,
                MdbStatements.QuoteIdentifier, Item => MdbStatements.QuoteIdentifier(Item.Name),
                Item => MdbStatements.SelectRows(Item, 100), _ => false, MdbEditorLanguage.FindCurrentStatement),
            "", DatabaseFeatures.None, Request => new MdbDatabaseConnection(Request),
            FileFilter: "Access database (*.mdb)|*.mdb", Icon: DatabaseIcon.File),
        new(DatabaseEngine.Odbc, "ODBC", 0, DriverDialect, "", DatabaseFeatures.Schemas | DatabaseFeatures.Views,
            Request => new DriverDatabaseConnection(() => DriverConnections.CreateOdbc(Request.Secret)),
            ConnectionStringHint: "Enter a DSN or an installed 64-bit ODBC driver and its connection settings.", Icon: DatabaseIcon.Connection),
        new(DatabaseEngine.OleDb, "OLE DB", 0, DriverDialect, "", DatabaseFeatures.Schemas | DatabaseFeatures.Views,
            Request => new DriverDatabaseConnection(() => DriverConnections.CreateOleDb(Request.Secret)),
            ConnectionStringHint: "Enter an installed 64-bit OLE DB provider and its connection settings.", Icon: DatabaseIcon.Connection),
        new(DatabaseEngine.PostgreSql, "PostgreSQL", 5432,
            new(PostgreSqlEditorLanguage.Tokenize, PostgreSqlEditorLanguage.Keywords, PostgreSqlEditorLanguage.Functions,
                PostgreSqlEditorLanguage.QuoteIdentifier, PostgreSqlEditorLanguage.QualifiedName,
                PostgreSqlEditorLanguage.Preview, PostgreSqlEditorLanguage.MayChangeSchema, PostgreSqlEditorLanguage.FindCurrentStatement),
            "SELECT version() AS version, current_database() AS current_database;",
            DatabaseFeatures.Schemas | DatabaseFeatures.Views | DatabaseFeatures.Indexes, Request => new PostgreSqlDatabaseConnection(Request),
            AllowsDisabledTls: true, ReconnectToChangeDatabase: true, PreviewRequiresActiveDatabase: true, Icon: DatabaseIcon.Cylinder),
        new(DatabaseEngine.Sqlite, "SQLite", 0,
            new(SqlServerEditorLanguage.Tokenize, [.. DriverDialect.Keywords, "LIMIT", "OFFSET", "PRAGMA", "RETURNING"],
                ["AVG", "COALESCE", "COUNT", "DATE", "IFNULL", "LENGTH", "LOWER", "MAX", "MIN", "ROUND", "SQLITE_VERSION", "SUM", "UPPER"],
                SqliteStatements.QuoteIdentifier, SqliteStatements.QualifiedName,
                Item => $"SELECT * FROM {SqliteStatements.QualifiedName(Item)} LIMIT 100;",
                SqlServerLanguage.MayChangeSchema, SqliteStatements.FindCurrentStatement),
            "SELECT sqlite_version() AS sqlite_version;", DatabaseFeatures.Views | DatabaseFeatures.Indexes,
            Request => new SqliteDatabaseConnection(Request), FixedSchema: "main",
            FileFilter: "SQLite files (*.sqlite;*.sqlite3;*.db;*.db3)|*.sqlite;*.sqlite3;*.db;*.db3|All files (*.*)|*.*", Icon: DatabaseIcon.File),
        new(DatabaseEngine.MongoDb, "MongoDB", 0,
            new((_, _) => [], [], [], MongoDbQuery.Quote, Item => MongoDbQuery.Quote(Item.Name),
                Item => MongoDbQuery.Preview(Item.Name), _ => false),
            MongoDbQuery.Preview("collection"), DatabaseFeatures.None, Request => new MongoDbDatabaseConnection(Request),
            ConnectionStringHint: "Enter a mongodb:// or mongodb+srv:// URI. Include the database name in the URI to select it.",
            SupportsSqlFormatting: false, SupportsSqlCompletion: false, QueryFile: new("MongoDB queries", ".mongo.json"),
            ConnectionStringLabel: "Connection _URI", ConnectionStringTargetName: "MongoDB connection",
            ObjectFolderName: "Collections", PrimaryObjectKind: DatabaseObjectKind.Collection, PreviewLabel: "Preview _100 Documents",
            PreviewRequiresActiveDatabase: true, SupportsSyntaxHighlighting: false,
            PreviewLimitHelp: "MongoDB applies the limit to queries without an explicit limit.")
    ]);

    private static readonly Dictionary<DatabaseEngine, DatabaseProvider> ByEngine =
        All.ToDictionary(Provider => Provider.Engine);

    internal static DatabaseProvider Get(DatabaseEngine Engine) => ByEngine[Engine];
    internal static bool TryGet(DatabaseEngine Engine, out DatabaseProvider Provider) =>
        ByEngine.TryGetValue(Engine, out Provider!);

    internal static string NameFor(DatabaseEngine Engine) => TryGet(Engine, out var Provider) ? Provider.Name : Engine.ToString();

    internal static bool IsDriverConnectionError(Exception Error) => Error is DriverConnectionException;

    internal static (string Label, string Message) DescribeError(Exception Error)
    {
        string Message = Error is MySqlException { SqlState: not null } Mysql
            ? $"MySQL {Mysql.Number} ({Mysql.SqlState}): {Mysql.Message}" : Error.Message;
        bool TimedOut = Error is MySqlException { ErrorCode: MySqlErrorCode.CommandTimeoutExpired } or
            SqlServerQueryException { IsTimeout: true } or SqlException { Number: -2 };
        return (TimedOut ? "Operation timed out" : "Operation failed", Message);
    }
}
