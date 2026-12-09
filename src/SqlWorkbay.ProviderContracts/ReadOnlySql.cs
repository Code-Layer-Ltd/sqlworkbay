using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal static class ReadOnlySql
{
    private static readonly HashSet<string> WriteOrSessionWords = new(
        ["ALTER", "ANALYZE", "ATTACH", "BACKUP", "BEGIN", "CALL", "COMMIT", "COPY", "CREATE", "DBCC", "DECLARE",
            "DELETE", "DELIMITER", "DENY", "DETACH", "DO", "DROP", "DUMPFILE", "EXEC", "EXECUTE", "FOR", "GO",
            "GRANT", "INSERT", "INTO", "KILL", "LOAD", "LOCK", "MERGE", "MODIFY", "OPERATOR", "OUTFILE",
            "PRAGMA", "PREPARE", "RECONFIGURE", "REINDEX", "RENAME", "REPLACE", "RESET", "RESTORE",
            "REVOKE", "ROLLBACK", "SAVEPOINT", "SET", "SHUTDOWN", "TRUNCATE", "UNLOCK", "UPDATE", "UPDLOCK",
            "USE", "VACUUM", "XLOCK"],
        StringComparer.OrdinalIgnoreCase);

    // Unknown functions can execute application code. Permit common expressions and known built-ins.
    private static readonly HashSet<string> BeforeParenthesis = new(
        ["ALL", "AND", "ANY", "AS", "BETWEEN", "BY", "CASE", "DISTINCT", "ELSE", "EXCEPT", "EXISTS",
            "FILTER", "FROM", "HAVING", "IN", "INTERSECT", "JOIN", "LATERAL", "LIKE", "LIMIT", "NOT",
            "OFFSET", "ON", "OR", "OVER", "PARTITION", "SELECT", "SOME", "THEN", "TOP", "UNION", "WHEN", "WHERE",
            "ABS", "AVG", "CAST", "CEIL", "CEILING", "CHAR_LENGTH", "COALESCE", "CONCAT", "CONVERT", "COUNT",
            "CURRENT_DATABASE", "CURRENT_SCHEMA", "DATABASE", "DATE_TRUNC", "DB_NAME", "DENSE_RANK", "EXTRACT",
            "FLOOR", "GREATEST", "IFNULL", "ISNULL", "LENGTH", "LOWER", "LTRIM", "MAX", "MIN", "NULLIF", "RANK",
            "ROUND", "ROW_NUMBER", "RTRIM", "SQLITE_VERSION", "SUBSTR", "SUBSTRING", "SUM", "TRIM", "UPPER", "VERSION",
            "CHAR", "DATETIME2", "DECIMAL", "NCHAR", "NUMERIC", "NVARCHAR", "VARCHAR"],
        StringComparer.OrdinalIgnoreCase);

    internal static bool Allows(string Sql, Func<string, CancellationToken, SqlToken[]> Tokenize, CancellationToken Token)
    {
        // Backslash escaping differs across engines and server settings.
        if (Sql.Any(Character => Character == '\\' || char.IsControl(Character) && Character is not ('\r' or '\n' or '\t')))
        {
            return false;
        }

        var Tokens = Tokenize(Sql, Token);
        var Words = WriteOrSessionWords.GetAlternateLookup<ReadOnlySpan<char>>();
        var Parentheses = BeforeParenthesis.GetAlternateLookup<ReadOnlySpan<char>>();
        int First = SqlStatementLocator.NextCodeToken(Tokens, -1);
        if (!SqlStatementLocator.IsWord(Sql, Tokens, First, "SELECT") &&
            !SqlStatementLocator.IsWord(Sql, Tokens, First, "WITH"))
        {
            return false;
        }

        bool Terminated = false;
        int Depth = 0;
        int Previous = -1;
        int BeforePrevious = -1;
        for (int Index = 0; Index < Tokens.Length; Index++)
        {
            Token.ThrowIfCancellationRequested();
            var Lexeme = Tokens[Index];
            var Text = Sql.AsSpan(Lexeme.Start, Lexeme.Length);
            if (Lexeme.Kind == SqlTokenKind.Comment)
            {
                if (!IsOrdinaryComment(Text))
                {
                    return false;
                }
                continue;
            }
            if (!Lexeme.Complete || Terminated || Lexeme.Kind == SqlTokenKind.BatchSeparator ||
                (IsWord(Lexeme) && Words.Contains(Text)) ||
                (Lexeme.Kind == SqlTokenKind.Variable && !Text.StartsWith("@@", StringComparison.Ordinal)) ||
                (Lexeme.Kind == SqlTokenKind.Symbol && Text.SequenceEqual(":=")))
            {
                return false;
            }
            switch (SqlStatementLocator.SymbolAt(Sql, Tokens, Index))
            {
                case ';':
                    if (Depth != 0)
                    {
                        return false;
                    }
                    Terminated = true;
                    break;
                case '(':
                    if (Previous >= 0 && (Tokens[Previous].Kind is SqlTokenKind.QuotedIdentifier or SqlTokenKind.String ||
                        (IsWord(Tokens[Previous]) && (!Parentheses.Contains(Sql.AsSpan(Tokens[Previous].Start, Tokens[Previous].Length)) ||
                            SqlStatementLocator.SymbolAt(Sql, Tokens, BeforePrevious) == '.'))))
                    {
                        return false;
                    }
                    Depth++;
                    break;
                case ')':
                    if (--Depth < 0)
                    {
                        return false;
                    }
                    break;
                case '{' or '}' or '#' or ':':
                    return false;
            }
            BeforePrevious = Previous;
            Previous = Index;
        }
        return Depth == 0;
    }

    private static bool IsWord(SqlToken Lexeme) => Lexeme.Kind is SqlTokenKind.Identifier or SqlTokenKind.Keyword or SqlTokenKind.Function;

    private static bool IsOrdinaryComment(ReadOnlySpan<char> Text)
    {
        if (Text.StartsWith("--", StringComparison.Ordinal))
        {
            return Text.Length == 2 || Text[2] is ' ' or '\t' or '\r' or '\n';
        }
        // Executable comments and nested comments are interpreted differently across SQL engines.
        return Text.StartsWith("/*", StringComparison.Ordinal) && Text.EndsWith("*/", StringComparison.Ordinal) &&
            Text.Length >= 4 && Text[2] is not ('!' or '+') &&
            !Text.StartsWith("/*M!", StringComparison.OrdinalIgnoreCase) &&
            !Text[2..^2].Contains("/*", StringComparison.Ordinal);
    }
}
