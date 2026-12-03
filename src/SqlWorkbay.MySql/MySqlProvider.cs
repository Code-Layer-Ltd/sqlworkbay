using MySqlConnector;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MySql;

internal static class MySqlProvider
{
    private static readonly SqlFormattingRules FormattingRules = new(
        PreserveKeywordCase: new HashSet<string>(["END", "FULL", "OFFSET"], StringComparer.OrdinalIgnoreCase),
        SelectModifiers: new(["ALL", "DISTINCT", "DISTINCTROW", "HIGH_PRIORITY", "STRAIGHT_JOIN", "SQL_SMALL_RESULT",
            "SQL_BIG_RESULT", "SQL_BUFFER_RESULT", "SQL_NO_CACHE", "SQL_CALC_FOUND_ROWS"], StringComparer.OrdinalIgnoreCase),
        CanFormat: CanFormat);

    private static SecurityOptions Security { get; } = new("accounts", true, true, true, "Lock account", "Unlock account", "_Lock…", "_Unlock…", null,
        _ => [SecurityAction.CreateAccount, SecurityAction.CreateRole],
        [SecurityAction.AddRole, SecurityAction.RemoveRole, SecurityAction.DefaultAllRoles, SecurityAction.ClearDefaultRoles],
        [SecurityAction.Grant, SecurityAction.Revoke],
        _ => [SecurityPermissionScope.Database, SecurityPermissionScope.Object, SecurityPermissionScope.Column,
            SecurityPermissionScope.Procedure, SecurityPermissionScope.Function, SecurityPermissionScope.Server],
        Scope => Scope switch
        {
            SecurityPermissionScope.Object => "Table or view",
            SecurityPermissionScope.Server => "Global",
            _ => Scope.ToString()
        },
        (_, _) => SecurityPrincipalKind.Account,
        Item => Item.Host is not null, Item => Item.Host is not null, _ => true,
        Item => Item.Kind == SecurityPrincipalKind.SqlLogin || (Item.Type != "Assigned role" &&
            Item.Details is "caching_sha2_password" or "mysql_native_password" or "sha256_password"));

    private static IReadOnlyList<MaintenanceOption> Maintenance { get; } =
    [
        new(TableMaintenanceAction.AnalyzeTable, "Analyze Table", MaintenanceOption.StatisticsNote),
        new(TableMaintenanceAction.OptimizeTable, "Optimize Table",
            "MySQL may rebuild and lock the table to reclaim space. This command is logged for replication by default.")
    ];

    internal static DatabaseProvider Definition { get; } = new(DatabaseEngine.MySql, "MySQL", 3306,
        new(Tokenize, MySqlEditorLanguage.CompletionKeywords, MySqlEditorLanguage.CompletionFunctions,
            MySqlStatements.QuoteIdentifier, Item => MySqlStatements.QualifiedName(Item.Schema, Item.Name),
            Item => MySqlStatements.Preview(Item), MySqlEditorLanguage.MayChangeSchema, MySqlEditorLanguage.FindCurrentStatement,
            SqlQueryFormatter.Create(Tokenize, FormattingRules), AdditionalJoinKeyword: MySqlEditorLanguage.AdditionalJoinKeyword,
            AnalyzeSql: AnalyzeSql),
        "SELECT VERSION() AS mysql_version, DATABASE() AS current_database;",
        DatabaseFeatures.Views | DatabaseFeatures.Routines | DatabaseFeatures.TableDetails |
        DatabaseFeatures.ObjectChanges | DatabaseFeatures.TableDesigner | DatabaseFeatures.Properties |
        DatabaseFeatures.ProcessList | DatabaseFeatures.Profiler | DatabaseFeatures.Security |
        DatabaseFeatures.Diagnostics | DatabaseFeatures.ExecutionPlans | DatabaseFeatures.ResultEditing |
        DatabaseFeatures.EndUnknownTransaction | DatabaseFeatures.ObservedDeadlocks | DatabaseFeatures.IndexColumnStatistics |
        DatabaseFeatures.SchemaScripting,
        Request => new MySqlDatabaseConnection(Request), Icon: DatabaseIcon.Cylinder, DefaultAdministrationDatabase: "",
        Security: Security,
        TableDesigner: new(64, "MySQL type", "Size accepts length, precision and scale, or ENUM and SET values.",
            "Example: (`last_name`, `first_name`)"),
        Maintenance: Maintenance, CreateDatabaseNameRules: new(64, "Enter a MySQL name with 1 to 64 characters and no trailing space.", true),
        RenameObjectNameRules: new(64, "Enter a name with 1 to 64 characters and no trailing space.", true),
        PreviewLimitHelp: "MySQL applies the limit to SELECT queries without an explicit limit.",
        ResultEdits: MySqlResultUpdates.Options, ClassifyError: Error => ClassifyError(Error, "MySQL"));

    private static SqlToken[] Tokenize(string Sql, CancellationToken Token) =>
        MySqlEditorLanguage.ToSharedTokens(MySqlEditorLanguage.Tokenize(Sql, Token));

    private static SqlAnalysis AnalyzeSql(string Sql, CancellationToken Token)
    {
        var Analysis = Check(AnsiQuotes: false, NoBackslashEscapes: false);
        // SQL modes can change which quotes and punctuation are part of a string.
        if (Analysis != default && ((Sql.Contains('\\') && Analysis != Check(AnsiQuotes: false, NoBackslashEscapes: true)) ||
            ((Sql.Contains('"') || Sql.Contains('\\')) && Analysis != Check(AnsiQuotes: true, NoBackslashEscapes: false))))
        {
            return default;
        }
        return Analysis;

        SqlAnalysis Check(bool AnsiQuotes, bool NoBackslashEscapes)
        {
            var Tokens = MySqlEditorLanguage.ToSharedTokens(MySqlEditorLanguage.Tokenize(Sql, AnsiQuotes, NoBackslashEscapes, Token));
            if (Tokens.Any(Lexeme => Lexeme.Kind == SqlTokenKind.Comment &&
                (Sql.AsSpan(Lexeme.Start).StartsWith("/*!", StringComparison.Ordinal) ||
                    Sql.AsSpan(Lexeme.Start).StartsWith("/*M!", StringComparison.OrdinalIgnoreCase))))
            {
                return default;
            }
            var Error = SqlSyntaxChecks.FindError(Sql, Tokens, Token, CheckIdentifierBeforeFrom: true);
            return Error.HasValue ? new(Error) : MySqlDeleteSyntax.Analyze(Sql, Tokens);
        }
    }

    private static bool CanFormat(string Sql, SqlToken[] Tokens)
    {
        int End = 0;
        bool StatementStart = true;
        foreach (var Token in Tokens)
        {
            var Gap = Sql.AsSpan(End, Token.Start - End);
            End = Token.End;
            if (Token.Kind == SqlTokenKind.Comment)
            {
                continue;
            }

            var Text = Sql.AsSpan(Token.Start, Token.Length);
            if (((StatementStart || Gap.ContainsAny('\r', '\n')) && SqlStatementLocator.IsWord(Sql, Token, "DELIMITER")) ||
                (Token.Kind == SqlTokenKind.Symbol && Text.SequenceEqual("\\")) ||
                (Token.Kind == SqlTokenKind.String && SqlQueryFormatter.HasBackslashEscapedQuote(Text)))
            {
                return false;
            }
            StatementStart = (Token.Kind == SqlTokenKind.Symbol && Text.SequenceEqual(";")) || Token.Kind == SqlTokenKind.BatchSeparator;
        }
        return true;
    }

    internal static DatabaseOperationError? ClassifyError(Exception Error, string EngineName) => Error is MySqlException Mysql
        ? new(Mysql.SqlState is { } State ? $"{EngineName} {Mysql.Number} ({State}): {Mysql.Message}" : Mysql.Message,
            Mysql.ErrorCode == MySqlErrorCode.CommandTimeoutExpired)
        : null;
}
