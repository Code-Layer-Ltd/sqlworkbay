using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed record SqlServerBatch(string Text, int FirstLine, int Repeat);

public static partial class SqlServerLanguage
{
    public static string QuoteIdentifier(string value) => "[" + value.Replace("]", "]]", StringComparison.Ordinal) + "]";

    public static string QualifiedName(DatabaseObject item) => item.Database is null
        ? $"{QuoteIdentifier(item.Schema)}.{QuoteIdentifier(item.Name)}"
        : $"{QuoteIdentifier(item.Database)}.{QuoteIdentifier(item.Schema)}.{QuoteIdentifier(item.Name)}";

    public static string Preview(DatabaseObject item) => $"SELECT TOP (100) * FROM {QualifiedName(item)};";

    internal static string UnicodeLiteral(string value) => "N'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    public static IReadOnlyList<SqlServerBatch> SplitBatches(string sql, int firstLine = 1) =>
        FindBatches(sql, firstLine).Select(batch =>
            new SqlServerBatch(sql[batch.Span.Start..batch.Span.End], batch.FirstLine, batch.Repeat)).ToArray();

    public static SqlTextSpan? FindCurrentStatement(string sql, int caret, CancellationToken token)
    {
        var batch = FindBatches(sql, firstLine: 1, token).FirstOrDefault(candidate =>
            caret >= candidate.Span.Start && caret <= candidate.Span.End);
        if (batch.Span.Length == 0)
        {
            return null;
        }

        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(sql[batch.Span.Start..batch.Span.End]), out var errors);
        token.ThrowIfCancellationRequested();
        if (errors.Count != 0 || fragment is not TSqlScript script)
        {
            return null;
        }

        // Inspect only top-level statements. The body of a routine, IF, or BEGIN block must stay attached to it.
        SqlTextSpan? match = null;
        foreach (var statement in script.Batches.SelectMany(section => section.Statements))
        {
            int start = batch.Span.Start + statement.StartOffset;
            if (start > caret)
            {
                break;
            }
            if (statement.FragmentLength > 0 && caret <= start + statement.FragmentLength)
            {
                match = new SqlTextSpan(start, statement.FragmentLength);
            }
        }
        return match;
    }

    private static IReadOnlyList<(SqlTextSpan Span, int FirstLine, int Repeat)> FindBatches(string sql, int firstLine,
        CancellationToken token = default)
    {
        var batches = new List<(SqlTextSpan Span, int FirstLine, int Repeat)>();
        int batchStart = 0;
        int batchLine = firstLine;
        int line = firstLine;
        int depth = 0;
        char quote = '\0';
        for (int start = 0; start < sql.Length; line++)
        {
            token.ThrowIfCancellationRequested();
            int breakAt = sql.IndexOfAny(['\n', '\r'], start);
            int end = breakAt < 0 ? sql.Length : breakAt;
            int next = end < sql.Length ? end + 1 : end;
            if (next < sql.Length && sql[end] == '\r' && sql[next] == '\n')
            {
                next++;
            }

            var raw = sql.AsSpan(start, end - start);
            if (depth == 0 && quote == '\0')
            {
                var trimmed = raw.TrimStart();
                if (trimmed.StartsWith(":", StringComparison.Ordinal) || trimmed.StartsWith("!!", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"SQLCMD directives are unavailable (line {line}).");
                }

                if (trimmed.StartsWith("GO", StringComparison.OrdinalIgnoreCase) &&
                    (trimmed.Length == 2 || char.IsWhiteSpace(trimmed[2]) || trimmed[2..].StartsWith("--") || trimmed[2..].StartsWith("/*")))
                {
                    var match = GoLine().Match(RemoveBatchComments(trimmed));
                    int repeat = 1;
                    if (!match.Success || (match.Groups[1].Success &&
                        (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out repeat) ||
                         repeat is < 1 or > 1000)))
                    {
                        throw new InvalidOperationException($"Enter GO or GO with a repeat count between 1 and 1000 (line {line}).");
                    }

                    AddBatch(start, repeat);
                    batchStart = next;
                    batchLine = line + 1;
                    start = next;
                    continue;
                }
            }

            ScanLine(raw, ref depth, ref quote);
            start = next;
        }

        AddBatch(sql.Length, 1);
        return batches;

        void AddBatch(int end, int repeat)
        {
            var text = sql.AsSpan(batchStart, end - batchStart);
            if (!text.IsWhiteSpace())
            {
                batches.Add((new SqlTextSpan(batchStart, end - batchStart), batchLine, repeat));
            }
        }
    }

    public static bool RequiresConfirmation(string sql, int firstLine = 1)
    {
        var visitor = new StatementVisitor();
        foreach (var batch in SplitBatches(sql, firstLine))
        {
            foreach (bool quotedIdentifiers in new[] { true, false })
            {
                var parser = new TSql170Parser(quotedIdentifiers);
                var fragment = parser.Parse(new StringReader(batch.Text), out var errors);
                if (errors.Count > 0 && parser.GetTokenStream(new StringReader(batch.Text), out _)
                    .Any(token => token.TokenType is TSqlTokenType.Update or TSqlTokenType.Delete or TSqlTokenType.Truncate or
                        TSqlTokenType.Drop or TSqlTokenType.Exec or TSqlTokenType.Execute))
                {
                    return true;
                }

                fragment.Accept(visitor);
                if (visitor.RequiresConfirmation)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsExplainable(string sql) =>
        SingleStatement(sql) is SelectStatement or InsertStatement or UpdateStatement or DeleteStatement or MergeStatement;

    internal static bool ChangesPlanMode(string sql)
    {
        var visitor = new PlanModeVisitor();
        foreach (bool quotedIdentifiers in new[] { true, false })
        {
            new TSql170Parser(quotedIdentifiers).Parse(new StringReader(sql), out _).Accept(visitor);
            if (visitor.ChangesMode)
            {
                return true;
            }
        }
        return false;
    }

    public static bool MayChangeSchema(string sql) => Tokenize(sql).Any(token =>
        token.TokenType is TSqlTokenType.Create or TSqlTokenType.Alter or TSqlTokenType.Drop ||
        token.Text?.Equals("sp_rename", StringComparison.OrdinalIgnoreCase) == true);

    internal static QuerySpecification? SimpleSelect(string sql) =>
        SingleStatement(sql) is SelectStatement { Into: null, QueryExpression: QuerySpecification query } &&
        query.ForClause is null && query.SelectElements.All(element => element is not SelectSetVariable) ? query : null;

    internal static TSqlStatement? SingleStatement(string sql)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var parsed = parser.Parse(new StringReader(sql), out var errors);
        return errors.Count == 0 && parsed is TSqlScript { Batches: [{ Statements: [var statement] }] }
            ? statement
            : null;
    }

    public static IReadOnlyList<TSqlParserToken> Tokenize(string text)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        return parser.GetTokenStream(new StringReader(text), out _).ToArray();
    }

    private static void ScanLine(ReadOnlySpan<char> text, ref int depth, ref char quote)
    {
        for (int index = 0; index < text.Length; index++)
        {
            char current = text[index];
            char next = index + 1 < text.Length ? text[index + 1] : '\0';
            if (quote != '\0')
            {
                if (current == quote)
                {
                    if (next == quote)
                    {
                        index++;
                    }
                    else
                    {
                        quote = '\0';
                    }
                }
            }
            else if (current == '/' && next == '*')
            {
                depth++;
                index++;
            }
            else if (depth > 0)
            {
                if (current == '*' && next == '/')
                {
                    depth--;
                    index++;
                }
            }
            else if (current == '-' && next == '-')
            {
                break;
            }
            else if (current is '\'' or '"' or '[')
            {
                quote = current == '[' ? ']' : current;
            }
        }
    }

    [GeneratedRegex(@"^GO(?:[ \t]+([0-9]+))?[ \t]*(?:--.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GoLine();

    private static string RemoveBatchComments(ReadOnlySpan<char> line)
    {
        int start = line.IndexOf("/*");
        if (start < 0 || (line.IndexOf("--") is >= 0 and var dash && dash < start))
        {
            return line.ToString();
        }

        var result = new System.Text.StringBuilder(line.Length);
        result.Append(line[..start]);
        int depth = 1;
        for (int index = start + 2; index < line.Length; index++)
        {
            var rest = line[index..];
            if (depth == 0 && rest.StartsWith("--"))
            {
                break;
            }
            if (rest.StartsWith("/*"))
            {
                depth++;
                index++;
            }
            else if (depth > 0 && rest.StartsWith("*/"))
            {
                depth--;
                index++;
                if (depth == 0)
                {
                    result.Append(' ');
                }
            }
            else if (depth == 0)
            {
                result.Append(rest[0]);
            }
        }
        return depth == 0 ? result.ToString() : line.ToString();
    }

    private sealed class StatementVisitor : TSqlFragmentVisitor
    {
        internal bool RequiresConfirmation { get; private set; }

        public override void Visit(TSqlStatement node)
        {
            if (node.FirstTokenIndex >= 0 && node.ScriptTokenStream is { } tokens)
            {
                RequiresConfirmation |= tokens[node.FirstTokenIndex].TokenType is TSqlTokenType.Drop or TSqlTokenType.Truncate;
            }
        }

        public override void Visit(UpdateSpecification node) => RequiresConfirmation |= node.WhereClause is null;

        public override void Visit(DeleteSpecification node) => RequiresConfirmation |= node.WhereClause is null;

        public override void Visit(ExecutableStringList node) => RequiresConfirmation = true;

        public override void Visit(ExecutableProcedureReference node) =>
            RequiresConfirmation |= node.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier.Value
                .Equals("sp_executesql", StringComparison.OrdinalIgnoreCase) == true ||
                node.ProcedureReference?.ProcedureVariable is not null;
    }

    private sealed class PlanModeVisitor : TSqlFragmentVisitor
    {
        internal bool ChangesMode { get; private set; }

        public override void Visit(PredicateSetStatement node) =>
            ChangesMode |= (node.Options & (SetOptions.FmtOnly | SetOptions.NoExec | SetOptions.ParseOnly |
                SetOptions.ShowPlanAll | SetOptions.ShowPlanText | SetOptions.ShowPlanXml)) != 0;

        public override void Visit(SetStatisticsStatement node) =>
            ChangesMode |= (node.Options & (SetStatisticsOptions.Xml | SetStatisticsOptions.Profile)) != 0;
    }
}
