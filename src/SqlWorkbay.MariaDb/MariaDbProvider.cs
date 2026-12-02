using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MariaDb;

internal static class MariaDbProvider
{
    internal const string ExecutableComment = "/*M!";
    private static readonly SqlDialect SharedDialect = MySqlProvider.Definition.Dialect;

    internal static DatabaseProvider Definition { get; } = new(DatabaseEngine.MariaDb, "MariaDB", 3306,
        SharedDialect with
        {
            Keywords = [.. SharedDialect.Keywords, "ANALYZE", "RETURNING", "SEQUENCE"],
            FindCurrentStatement = (Sql, Caret, Token) => MySqlEditorLanguage.FindCurrentStatement(Sql, Caret, Token, ExecutableComment),
            MayChangeSchema = Sql => SharedDialect.MayChangeSchema(Sql) || HasExecutableComment(Sql),
            Format = (Sql, Start, Length) => HasExecutableComment(Sql) ? null : SharedDialect.Format?.Invoke(Sql, Start, Length)
        },
        "SELECT VERSION() AS mariadb_version, DATABASE() AS current_database;",
        DatabaseFeatures.Views | DatabaseFeatures.TableDetails | DatabaseFeatures.ProcessList |
        DatabaseFeatures.ExecutionPlans | DatabaseFeatures.EndUnknownTransaction | DatabaseFeatures.SchemaScripting,
        Request => new MariaDbDatabaseConnection(Request), Icon: DatabaseIcon.Cylinder,
        PreviewLimitHelp: "MariaDB applies the limit to SELECT queries without an explicit limit.",
        ClassifyError: Error => MySqlProvider.ClassifyError(Error, "MariaDB"));

    private static bool HasExecutableComment(string Sql) =>
        Sql.Contains(ExecutableComment, StringComparison.OrdinalIgnoreCase) && SharedDialect.Tokenize(Sql, default).Any(Token =>
            Token.Kind == SqlTokenKind.Comment && Sql.AsSpan(Token.Start, Token.Length)
                .StartsWith(ExecutableComment, StringComparison.OrdinalIgnoreCase));
}
