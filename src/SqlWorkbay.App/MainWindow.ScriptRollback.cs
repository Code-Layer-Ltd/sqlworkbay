using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private static bool ScriptMayRollBack(DatabaseProvider Provider, string Sql, CancellationToken Token)
    {
        // SQLite reports these statements in order from its statement-by-statement execution.
        if (Provider.Engine is DatabaseEngine.Sqlite or DatabaseEngine.Mdb or DatabaseEngine.MongoDb ||
            (!Sql.Contains("ROLLBACK", StringComparison.OrdinalIgnoreCase) &&
                (Provider.Engine != DatabaseEngine.PostgreSql || !Sql.Contains("ABORT", StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }
        foreach (var Part in Provider.Dialect.Tokenize(Sql, Token))
        {
            var Text = Sql.AsSpan(Part.Start, Part.Length);
            if (Part.Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier &&
                (Text.Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase) ||
                    Provider.Engine == DatabaseEngine.PostgreSql && Text.Equals("ABORT", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            if (Part.Kind == SqlTokenKind.Comment && Provider.Engine is DatabaseEngine.MySql or DatabaseEngine.MariaDb &&
                (Text.StartsWith("/*!", StringComparison.Ordinal) || Text.StartsWith("/*M!", StringComparison.OrdinalIgnoreCase)) &&
                Text.Contains("ROLLBACK", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
