using SqlWorkbay.Core;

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
    FullTextIndexProperties = 1 << 26,
    SchemaScripting = 1 << 27
}

public enum DatabaseIcon { None, Cylinder, Stack, File, Connection }

internal sealed record QueryFileType(string Label, string Extension)
{
    internal static QueryFileType Sql { get; } = new("SQL files", ".sql");
    internal string Pattern => "*" + Extension;
    internal string Filter => $"{Label} ({Pattern})|{Pattern}";
}

internal readonly record struct SqlTableReference(string? Database, string Name, SqlTextSpan Range);
internal readonly record struct SqlAnalysis(SqlDiagnostic? SyntaxError, SqlTableReference? Table = null);

internal sealed record SqlDialect(
    Func<string, CancellationToken, SqlToken[]> Tokenize,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Functions,
    Func<string, string> Quote,
    Func<DatabaseObject, string> QualifiedName,
    Func<DatabaseObject, string>? Preview,
    Func<string, bool> MayChangeSchema,
    Func<string, int, CancellationToken, SqlTextSpan?>? FindCurrentStatement = null,
    Func<string, int, int, (string Text, int Caret)?>? Format = null, string? AdditionalJoinKeyword = null,
    Func<string, CancellationToken, SqlDiagnostic?>? FindSyntaxError = null,
    Func<string, CancellationToken, SqlAnalysis>? AnalyzeSql = null)
{
    internal bool SupportsSyntaxChecks => FindSyntaxError is not null || AnalyzeSql is not null;
    internal SqlAnalysis Analyze(string Sql, CancellationToken Token) =>
        AnalyzeSql?.Invoke(Sql, Token) ?? new(FindSyntaxError?.Invoke(Sql, Token));

    internal static IReadOnlyList<string> CommonKeywords { get; } =
        ("ALTER AND AS BETWEEN BY CASE CREATE CROSS DELETE DESC DISTINCT DROP ELSE END EXISTS FROM GROUP HAVING " +
            "IN INNER INSERT INTO IS JOIN LEFT LIKE NOT NULL ON OR ORDER OUTER RIGHT SELECT SET THEN UNION UPDATE VALUES WHEN WHERE WITH")
            .Split(' ');
}

internal sealed record DatabaseProvider(
    DatabaseEngine Engine, string Name, ushort DefaultPort, SqlDialect Dialect, string Sample,
    DatabaseFeatures Features, Func<ConnectionRequest, DatabaseConnection> OpenConnection,
    bool WindowsAuthentication = false, string? FileFilter = null, string? ConnectionStringHint = null,
    bool DatabaseQualifier = false, bool AllowsDisabledTls = false, bool ReconnectToChangeDatabase = false,
    string? FixedSchema = null, bool SupportsSqlCompletion = true,
    QueryFileType? QueryFile = null, string ConnectionStringLabel = "Connection _string",
    string ConnectionStringTargetName = "Driver connection", string ObjectFolderName = "Tables",
    DatabaseObjectKind PrimaryObjectKind = DatabaseObjectKind.Table, string? PreviewLabel = null,
    bool PreviewRequiresActiveDatabase = false, DatabaseIcon Icon = DatabaseIcon.None,
    ConnectionHostOptions? HostOptions = null, bool SupportsCertificateName = false,
    string? DefaultAdministrationDatabase = null, SecurityOptions? Security = null,
    TableDesignerOptions? TableDesigner = null, IReadOnlyList<MaintenanceOption>? Maintenance = null,
    IdentifierRules? CreateDatabaseNameRules = null, IdentifierRules? RenameObjectNameRules = null, string? DefaultEventSession = null,
    string? PreviewLimitHelp = null, bool SupportsSyntaxHighlighting = true,
    ResultEditingOptions? ResultEdits = null, Func<Exception, DatabaseOperationError?>? ClassifyError = null,
    Func<Exception, bool>? IsMetadataError = null, DiagnosticsPresentation? Diagnostics = null,
    bool UsesRdsData = false, Func<string, CancellationToken, bool>? ValidateReadQuery = null)
{
    internal DatabaseConnection CreateConnection(ConnectionRequest Request)
    {
        var Connection = OpenConnection(Request);
        return Request.Preferences.ReadOnly && Engine is not (DatabaseEngine.Mdb or DatabaseEngine.MongoDb)
            ? new ReadOnlyConnection(Connection, Dialect, ValidateReadQuery) : Connection;
    }

    internal DatabaseProvider RestrictWriteFeatures() => this with
    {
        Features = Features & ~(DatabaseFeatures.ObjectChanges | DatabaseFeatures.TableDesigner |
            DatabaseFeatures.ResultEditing | DatabaseFeatures.Security | DatabaseFeatures.DatabaseSecurity |
            DatabaseFeatures.Profiler | DatabaseFeatures.EndUnknownTransaction),
        Maintenance = null,
        ResultEdits = null
    };

    internal bool IsFile => FileFilter is not null;
    internal bool UsesConnectionString => ConnectionStringHint is not null;
    internal bool HasServerFields => !IsFile && !UsesConnectionString && !UsesRdsData;
    internal QueryFileType FileType => QueryFile ?? QueryFileType.Sql;
    internal string PreviewMenuLabel => PreviewLabel ?? (Dialect.Preview is not null ? "Select Top _100 Rows" : "Open _SELECT");
    internal bool SupportsSqlFormatting => Dialect.Format is not null;
    internal (string Text, int Caret)? FormatSql(string Sql, int Start, int Length) =>
        Dialect.Format?.Invoke(Sql, Start, Length);
    internal string Preview(DatabaseObject Item, Func<DatabaseObject, string> QualifiedName) =>
        Dialect.Preview?.Invoke(Item) ?? $"SELECT * FROM {QualifiedName(Item)};";
    internal bool Supports(DatabaseFeatures Feature) => (Features & Feature) == Feature;
}

internal sealed record DatabaseOperationError(string Message, bool IsTimeout = false);
