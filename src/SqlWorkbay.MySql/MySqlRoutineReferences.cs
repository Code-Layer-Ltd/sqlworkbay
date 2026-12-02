using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

internal sealed record MySqlRoutineReference(string? Schema, string Name, DatabaseObjectKind? RoutineKind);

internal sealed class MySqlRoutineReferences(string sql, MySqlToken[] tokens)
{
    internal static IReadOnlyCollection<MySqlRoutineReference> Find(string sql, string sqlMode, CancellationToken token,
        bool includesDeclaration = false)
    {
        var modes = sqlMode.Split(',');
        var tokens = MySqlEditorLanguage.Tokenize(sql, modes.Contains("ANSI_QUOTES"), modes.Contains("NO_BACKSLASH_ESCAPES"), token)
            .Where(item => item.Kind != MySqlTokenKind.Comment).ToArray();
        var scanner = new MySqlRoutineReferences(sql, tokens);
        int start = includesDeclaration ? scanner.AfterParameters() : 0;
        return scanner.Scan(start, token);
    }

    private int AfterParameters()
    {
        for (int index = 0; index < tokens.Length; index++)
        {
            if (SymbolAt(index, '('))
            {
                return AfterParentheses(index, tokens.Length);
            }
        }
        return tokens.Length;
    }

    private IReadOnlyCollection<MySqlRoutineReference> Scan(int start, CancellationToken token)
    {
        var references = new HashSet<MySqlRoutineReference>();
        while (start < tokens.Length)
        {
            token.ThrowIfCancellationRequested();
            int end = start;
            while (end < tokens.Length && !SymbolAt(end, ';'))
            {
                end++;
            }
            ScanStatement(start, end, references);
            start = end + 1;
        }
        return references;
    }

    private void ScanStatement(int start, int end, HashSet<MySqlRoutineReference> references)
    {
        var ctes = ReadCteNames(start, end);
        var clauses = new Stack<(bool CanReadFrom, bool InFrom)>();
        bool canReadFrom = false;
        bool inFrom = false;
        for (int index = start; index < end; index++)
        {
            if (SymbolAt(index, '('))
            {
                clauses.Push((canReadFrom, inFrom));
                canReadFrom = inFrom = false;
            }
            else if (SymbolAt(index, ')') && clauses.TryPop(out var outer))
            {
                (canReadFrom, inFrom) = outer;
            }
            else if (WordAt(index, "SELECT") || WordAt(index, "DELETE"))
            {
                canReadFrom = true;
                inFrom = false;
            }
            else if ((canReadFrom && WordAt(index, "FROM")) || WordAt(index, "JOIN") ||
                     WordAt(index, "STRAIGHT_JOIN") || (inFrom && SymbolAt(index, ',')))
            {
                inFrom = true;
                AddReference(index + 1, null, tableSource: true, ref index);
            }
            else if (WordAt(index, "WHERE") || WordAt(index, "GROUP") || WordAt(index, "ORDER") ||
                     WordAt(index, "HAVING") || WordAt(index, "LIMIT") || WordAt(index, "UNION") ||
                     WordAt(index, "SET") || WordAt(index, "ON") || WordAt(index, "WINDOW"))
            {
                inFrom = false;
            }
            else if (WordAt(index, "CALL"))
            {
                AddReference(index + 1, DatabaseObjectKind.Procedure, tableSource: false, ref index);
            }
            else if ((WordAt(index, "UPDATE") && !WordAt(index - 1, "FOR") && !WordAt(index - 1, "KEY")) ||
                     WordAt(index, "INSERT") || WordAt(index, "REPLACE"))
            {
                int target = index + 1;
                while (WordAt(target, "LOW_PRIORITY") || WordAt(target, "HIGH_PRIORITY") ||
                       WordAt(target, "DELAYED") || WordAt(target, "IGNORE") || WordAt(target, "INTO"))
                {
                    target++;
                }
                AddReference(target, null, tableSource: false, ref index);
            }
            else if (!SymbolAt(index - 1, '.') && ReadName(index, end, out var schema, out var name, out int next) &&
                     SymbolAt(next, '(') && (schema is not null ||
                     tokens[index].Kind is MySqlTokenKind.Identifier or MySqlTokenKind.QuotedIdentifier && !ctes.Contains(name)))
            {
                references.Add(new MySqlRoutineReference(schema, name, DatabaseObjectKind.Function));
                index = next - 1;
            }
        }

        void AddReference(int target, DatabaseObjectKind? kind, bool tableSource, ref int index)
        {
            if (!ReadName(target, end, out var schema, out var name, out int next))
            {
                return;
            }
            if ((!tableSource || !SymbolAt(next, '(')) && (kind is not null || schema is not null || !ctes.Contains(name)))
            {
                references.Add(new MySqlRoutineReference(schema, name, kind));
                index = next - 1;
            }
        }
    }

    private HashSet<string> ReadCteNames(int start, int end)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = start; index < end; index++)
        {
            if (!WordAt(index, "WITH"))
            {
                continue;
            }
            int next = WordAt(index + 1, "RECURSIVE") ? index + 2 : index + 1;
            while (next < end && IsIdentifier(tokens[next]))
            {
                string name = Identifier(tokens[next++]);
                next = AfterParentheses(next, end);
                if (!WordAt(next, "AS") || !SymbolAt(next + 1, '('))
                {
                    break;
                }
                names.Add(name);
                next = AfterParentheses(next + 1, end);
                if (!SymbolAt(next++, ','))
                {
                    break;
                }
            }
        }
        return names;
    }

    private int AfterParentheses(int start, int end)
    {
        if (!SymbolAt(start, '('))
        {
            return start;
        }
        int depth = 1;
        for (int index = start + 1; index < end; index++)
        {
            if (SymbolAt(index, '('))
            {
                depth++;
            }
            else if (SymbolAt(index, ')') && --depth == 0)
            {
                return index + 1;
            }
        }
        return end;
    }

    private bool ReadName(int index, int end, out string? schema, out string name, out int next)
    {
        schema = null;
        name = "";
        next = index;
        if (index >= end || !IsIdentifier(tokens[index]))
        {
            return false;
        }
        name = Identifier(tokens[index]);
        next = index + 1;
        if (next + 1 < end && SymbolAt(next, '.') && IsIdentifier(tokens[next + 1]))
        {
            schema = name;
            name = Identifier(tokens[next + 1]);
            next += 2;
        }
        return true;
    }

    private static bool IsIdentifier(MySqlToken token) => token.Complete && token.Kind is
        MySqlTokenKind.Identifier or MySqlTokenKind.QuotedIdentifier or MySqlTokenKind.Keyword or MySqlTokenKind.Function;

    private string Identifier(MySqlToken token)
    {
        if (token.Kind != MySqlTokenKind.QuotedIdentifier)
        {
            return sql[token.Start..token.End];
        }
        string quote = sql[token.Start].ToString();
        return sql[(token.Start + 1)..(token.End - 1)].Replace(quote + quote, quote, StringComparison.Ordinal);
    }

    private bool SymbolAt(int index, char symbol) => (uint)index < (uint)tokens.Length &&
        tokens[index].Kind == MySqlTokenKind.Symbol && sql[tokens[index].Start] == symbol;

    private bool WordAt(int index, string word) => (uint)index < (uint)tokens.Length &&
        tokens[index].Kind is MySqlTokenKind.Identifier or MySqlTokenKind.Keyword &&
        sql.AsSpan(tokens[index].Start, tokens[index].Length).Equals(word, StringComparison.OrdinalIgnoreCase);
}
