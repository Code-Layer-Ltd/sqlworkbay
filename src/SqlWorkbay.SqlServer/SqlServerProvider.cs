using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.SqlServer;

internal static class SqlServerProvider
{
    private static SecurityOptions Security { get; } = new("principals", false, false, false, "Disable login", "Enable login", "Disa_ble…", "_Enable…", 128,
        Database => Database is null ? [SecurityAction.CreateSqlLogin, SecurityAction.CreateWindowsLogin, SecurityAction.CreateRole] :
            [SecurityAction.CreateDatabaseUser, SecurityAction.CreateUserWithoutLogin, SecurityAction.CreateRole],
        [SecurityAction.AddRole, SecurityAction.RemoveRole], [SecurityAction.Grant, SecurityAction.Deny, SecurityAction.Revoke],
        Database => Database is null ? [SecurityPermissionScope.Server] : [SecurityPermissionScope.Database,
            SecurityPermissionScope.Schema, SecurityPermissionScope.Object, SecurityPermissionScope.Column],
        Scope => Scope.ToString(),
        (Action, Database) => Action switch
        {
            SecurityAction.CreateSqlLogin => SecurityPrincipalKind.SqlLogin,
            SecurityAction.CreateWindowsLogin => SecurityPrincipalKind.WindowsLogin,
            SecurityAction.CreateRole => Database is null ? SecurityPrincipalKind.ServerRole : SecurityPrincipalKind.DatabaseRole,
            _ => SecurityPrincipalKind.DatabaseUser
        },
        Item => Item.Kind is SecurityPrincipalKind.ServerRole or SecurityPrincipalKind.DatabaseRole && Item.Name != "public",
        _ => true, Item => Item.Type != "WINDOWS GROUP", Item => Item.Kind == SecurityPrincipalKind.SqlLogin);

    private static IReadOnlyList<MaintenanceOption> Maintenance { get; } =
    [
        new(TableMaintenanceAction.UpdateStatistics, "Update Statistics", MaintenanceOption.StatisticsNote),
        new(TableMaintenanceAction.ReorganizeIndex, "Reorganize Index", "Reorganizes the selected index online.",
            Index => SqlServerCatalog.CanMaintainIndex(Index, Rebuild: false)),
        new(TableMaintenanceAction.RebuildIndex, "Rebuild Index",
            "Rebuilds the selected index. It can block access to the table and require extra disk space.",
            Index => SqlServerCatalog.CanMaintainIndex(Index, Rebuild: true))
    ];

    internal static DatabaseProvider Definition { get; } = new(DatabaseEngine.SqlServer, "SQL Server", 0,
        new(SqlServerEditorLanguage.Tokenize, SqlServerEditorLanguage.Keywords, SqlServerEditorLanguage.Functions,
            SqlServerLanguage.QuoteIdentifier, SqlServerLanguage.QualifiedName, Item => SqlServerLanguage.Preview(Item),
            SqlServerLanguage.MayChangeSchema, SqlServerLanguage.FindCurrentStatement,
            SqlQueryFormatter.Create(SqlServerEditorLanguage.Tokenize, new(Top: true, CanFormat: CanFormat)),
            FindSyntaxError: SqlServerLanguage.FindSyntaxError),
        "SELECT @@VERSION AS sql_server_version, DB_NAME() AS current_database;",
        DatabaseFeatures.Views | DatabaseFeatures.Routines | DatabaseFeatures.TableDetails | DatabaseFeatures.SchemaScripting |
        DatabaseFeatures.ObjectChanges | DatabaseFeatures.TableDesigner | DatabaseFeatures.Properties |
        DatabaseFeatures.ProcessList | DatabaseFeatures.Profiler | DatabaseFeatures.Security |
        DatabaseFeatures.Diagnostics | DatabaseFeatures.ExecutionPlans | DatabaseFeatures.ResultEditing |
        DatabaseFeatures.Schemas | DatabaseFeatures.DatabaseSecurity | DatabaseFeatures.ProcessRequests |
        DatabaseFeatures.ProfilerResourceMetrics | DatabaseFeatures.ProfileDatabaseFilter | DatabaseFeatures.DiagnosticEvents |
        DatabaseFeatures.WorkloadHistory | DatabaseFeatures.WaitSignalTime | DatabaseFeatures.DatabaseFiles |
        DatabaseFeatures.ReservedStorage | DatabaseFeatures.FullTextIndexProperties,
        Request => new SqlServerDatabaseConnection(Request), WindowsAuthentication: true, DatabaseQualifier: true,
        Icon: DatabaseIcon.Stack, SupportsCertificateName: true,
        HostOptions: new("_Host or named instance", "Enter a SQL Server host or named instance.", ValidateHostAndPort),
        DefaultAdministrationDatabase: "master", Security: Security, Maintenance: Maintenance,
        TableDesigner: new(128, "SQL Server type",
            "Size accepts length or precision and scale. Use Attributes for identity, defaults, and collation.",
            "Enter a key list such as ([LastName]) or a key list with INCLUDE and WHERE."),
        CreateDatabaseNameRules: new(128, "Enter a SQL Server name with 1 to 128 characters."),
        RenameObjectNameRules: new(64, "Enter a name with 1 to 64 characters and no trailing space.", true), DefaultEventSession: "system_health",
        Diagnostics: new("Extended Events", "Extended Events session", "Query Store History", "Reading Query Store intervals…",
            Query => $"{Query.Database} · Query {Query.Key}"),
        PreviewLimitHelp: "SQL Server caps retained rows for eligible SELECT batches without TOP or FETCH.",
        ResultEdits: new(SqlServerResultEdit.CountRows, SqlServerResultEdit.BuildUpdates, "\r\nGO\r\n\r\n"), ClassifyError: ClassifyError);

    private static string? ValidateHostAndPort(string Host, ushort Port) =>
        Port > 0 && (Host.Contains('\\') || Host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            ? "With an explicit TCP port, enter the host name by itself." : null;

    private static bool CanFormat(string Sql, SqlToken[] Tokens)
    {
        foreach (var Token in Tokens)
        {
            if (Token.Kind == SqlTokenKind.Comment)
            {
                continue;
            }

            var Text = Sql.AsSpan(Token.Start, Token.Length);
            if ((Token.Kind == SqlTokenKind.Symbol && Text.SequenceEqual(":")) || Text.StartsWith("$(", StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static DatabaseOperationError? ClassifyError(Exception Error) =>
        Error is SqlServerQueryException { IsTimeout: true } or SqlException { Number: -2 }
            ? new(Error.Message, IsTimeout: true) : null;
}
