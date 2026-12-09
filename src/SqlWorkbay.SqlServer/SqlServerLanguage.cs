using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed record SqlServerBatch(string Text, int FirstLine, int Repeat)
{
    internal int SourceStart { get; init; }
}

public static partial class SqlServerLanguage
{
    public static string QuoteIdentifier(string Value) => "[" + Value.Replace("]", "]]", StringComparison.Ordinal) + "]";

    public static string QualifiedName(DatabaseObject Item) => Item.Database is null
        ? $"{QuoteIdentifier(Item.Schema)}.{QuoteIdentifier(Item.Name)}"
        : $"{QuoteIdentifier(Item.Database)}.{QuoteIdentifier(Item.Schema)}.{QuoteIdentifier(Item.Name)}";

    public static string Preview(DatabaseObject Item) => $"SELECT TOP (100) * FROM {QualifiedName(Item)};";

    internal static string UnicodeLiteral(string Value) => "N'" + Value.Replace("'", "''", StringComparison.Ordinal) + "'";

    public static IReadOnlyList<SqlServerBatch> SplitBatches(string Sql, int FirstLine = 1) =>
        FindBatches(Sql, FirstLine).Select(Batch =>
            new SqlServerBatch(Sql[Batch.Span.Start..Batch.Span.End], Batch.FirstLine, Batch.Repeat) { SourceStart = Batch.Span.Start }).ToArray();

    internal static bool IsSingleReadQuery(string Sql, CancellationToken Token)
    {
        var Script = new TSql170Parser(initialQuotedIdentifiers: true).Parse(new StringReader(Sql), out var Errors);
        Token.ThrowIfCancellationRequested();
        return Errors.Count == 0 && Script is TSqlScript { Batches: [{ Statements: [SelectStatement { Into: null }] }] };
    }

    internal static SqlDiagnostic? FindSyntaxError(string Sql, CancellationToken Token)
    {
        var Parser = new TSql170Parser(initialQuotedIdentifiers: true);
        try
        {
            foreach (var (Batch, _, _) in FindBatches(Sql, FirstLine: 1, Token))
            {
                string Text = Sql[Batch.Start..Batch.End];
                Parser.Parse(new StringReader(Text), out var Errors);
                Token.ThrowIfCancellationRequested();
                if (Errors.Count == 0)
                {
                    continue;
                }

                var Error = Errors.MinBy(Item => Item.Offset)!;
                int Offset = Error.Offset;
                if (Text.Contains('"'))
                {
                    new TSql170Parser(initialQuotedIdentifiers: false).Parse(new StringReader(Text), out var AlternateErrors);
                    Token.ThrowIfCancellationRequested();
                    if (!AlternateErrors.Any(Error => Error.Offset == Offset))
                    {
                        continue;
                    }
                }
                if (SqlErrorLocation.AtOffset(Text, SqlServerEditorLanguage.Tokenize(Text, Token), Offset) is { } Range)
                {
                    return new SqlDiagnostic(new SqlTextSpan(Batch.Start + Range.Start, Range.Length), Error.Message);
                }
            }
        }
        catch (BatchSyntaxException Error)
        {
            return new SqlDiagnostic(Error.Range, Error.Message);
        }
        return null;
    }

    internal static SqlTextSpan? LocateSyntaxError(SqlServerBatch Batch, int Line)
    {
        string Sql = Batch.Text;
        var Parser = new TSql170Parser(initialQuotedIdentifiers: true);
        Parser.Parse(new StringReader(Sql), out var Errors);
        if (Errors.FirstOrDefault(Error => Error.Line == Line) is { } Error &&
            SqlErrorLocation.AtOffset(Sql, SqlServerEditorLanguage.Tokenize(Sql), Error.Offset) is { } Token)
        {
            return new SqlTextSpan(Batch.SourceStart + Token.Start, Token.Length);
        }

        // When the parser has no matching token, use the batch line supplied by SQL Server.
        int Start = 0;
        var Rest = Sql.AsSpan();
        while (Line-- > 1)
        {
            int Break = Rest.IndexOfAny('\r', '\n');
            if (Break < 0)
            {
                return null;
            }
            int Next = Break + (Rest[Break..].StartsWith("\r\n", StringComparison.Ordinal) ? 2 : 1);
            Start += Next;
            Rest = Rest[Next..];
        }
        int End = Rest.IndexOfAny('\r', '\n');
        var SourceLine = End < 0 ? Rest : Rest[..End];
        var Code = SourceLine.Trim();
        return Code.IsEmpty ? null : new SqlTextSpan(Batch.SourceStart + Start + SourceLine.Length - SourceLine.TrimStart().Length, Code.Length);
    }

    public static SqlTextSpan? FindCurrentStatement(string Sql, int Caret, CancellationToken Token)
    {
        var Batch = FindBatches(Sql, FirstLine: 1, Token).FirstOrDefault(Candidate =>
            Caret >= Candidate.Span.Start && Caret <= Candidate.Span.End);
        if (Batch.Span.Length == 0)
        {
            return null;
        }

        var Parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var Fragment = Parser.Parse(new StringReader(Sql[Batch.Span.Start..Batch.Span.End]), out var Errors);
        Token.ThrowIfCancellationRequested();
        if (Errors.Count != 0 || Fragment is not TSqlScript Script)
        {
            return null;
        }

        // Inspect only top-level statements. The body of a routine, IF, or BEGIN block must stay attached to it.
        SqlTextSpan? Match = null;
        foreach (var Statement in Script.Batches.SelectMany(Section => Section.Statements))
        {
            int Start = Batch.Span.Start + Statement.StartOffset;
            if (Start > Caret)
            {
                break;
            }
            if (Statement.FragmentLength > 0 && Caret <= Start + Statement.FragmentLength)
            {
                Match = new SqlTextSpan(Start, Statement.FragmentLength);
            }
        }
        return Match;
    }

    private static List<(SqlTextSpan Span, int FirstLine, int Repeat)> FindBatches(string Sql, int FirstLine,
        CancellationToken Token = default)
    {
        var Batches = new List<(SqlTextSpan Span, int FirstLine, int Repeat)>();
        int BatchStart = 0;
        int BatchLine = FirstLine;
        int Line = FirstLine;
        int Depth = 0;
        char Quote = '\0';
        for (int Start = 0; Start < Sql.Length; Line++)
        {
            Token.ThrowIfCancellationRequested();
            int BreakAt = Sql.IndexOfAny(['\n', '\r'], Start);
            int End = BreakAt < 0 ? Sql.Length : BreakAt;
            int Next = End < Sql.Length ? End + 1 : End;
            if (Next < Sql.Length && Sql[End] == '\r' && Sql[Next] == '\n')
            {
                Next++;
            }

            var Raw = Sql.AsSpan(Start, End - Start);
            if (Depth == 0 && Quote == '\0')
            {
                var Trimmed = Raw.TrimStart();
                if (Trimmed.StartsWith(":", StringComparison.Ordinal) || Trimmed.StartsWith("!!", StringComparison.Ordinal))
                {
                    throw new BatchSyntaxException($"SQLCMD directives are unavailable (line {Line}).",
                        new SqlTextSpan(End - Trimmed.Length, Trimmed.TrimEnd().Length));
                }

                if (Trimmed.StartsWith("GO", StringComparison.OrdinalIgnoreCase) &&
                    (Trimmed.Length == 2 || char.IsWhiteSpace(Trimmed[2]) || Trimmed[2..].StartsWith("--") || Trimmed[2..].StartsWith("/*")))
                {
                    var Match = GoLine().Match(RemoveBatchComments(Trimmed));
                    int Repeat = 1;
                    if (!Match.Success || (Match.Groups[1].Success &&
                        (!int.TryParse(Match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out Repeat) ||
                         Repeat is < 1 or > 1000)))
                    {
                        throw new BatchSyntaxException($"Enter GO or GO with a repeat count between 1 and 1000 (line {Line}).",
                            new SqlTextSpan(End - Trimmed.Length, Trimmed.TrimEnd().Length));
                    }

                    AddBatch(Start, Repeat);
                    BatchStart = Next;
                    BatchLine = Line + 1;
                    Start = Next;
                    continue;
                }
            }

            ScanLine(Raw, ref Depth, ref Quote);
            Start = Next;
        }

        AddBatch(Sql.Length, 1);
        return Batches;

        void AddBatch(int End, int Repeat)
        {
            var Text = Sql.AsSpan(BatchStart, End - BatchStart);
            if (!Text.IsWhiteSpace())
            {
                Batches.Add((new SqlTextSpan(BatchStart, End - BatchStart), BatchLine, Repeat));
            }
        }
    }

    private sealed class BatchSyntaxException(string Message, SqlTextSpan SourceRange) : InvalidOperationException(Message)
    {
        internal SqlTextSpan Range { get; } = SourceRange;
    }

    public static bool RequiresConfirmation(string Sql, int FirstLine = 1)
    {
        var Visitor = new StatementVisitor();
        foreach (var Batch in SplitBatches(Sql, FirstLine))
        {
            foreach (bool QuotedIdentifiers in new[] { true, false })
            {
                var Parser = new TSql170Parser(QuotedIdentifiers);
                var Fragment = Parser.Parse(new StringReader(Batch.Text), out var Errors);
                if (Errors.Count > 0 && Parser.GetTokenStream(new StringReader(Batch.Text), out _)
                    .Any(Token => Token.TokenType is TSqlTokenType.Update or TSqlTokenType.Delete or TSqlTokenType.Truncate or
                        TSqlTokenType.Drop or TSqlTokenType.Exec or TSqlTokenType.Execute))
                {
                    return true;
                }

                Fragment.Accept(Visitor);
                if (Visitor.RequiresConfirmation)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsExplainable(string Sql) =>
        SingleStatement(Sql) is SelectStatement or InsertStatement or UpdateStatement or DeleteStatement or MergeStatement;

    internal static bool ChangesPlanMode(string Sql)
    {
        var Visitor = new PlanModeVisitor();
        foreach (bool QuotedIdentifiers in new[] { true, false })
        {
            new TSql170Parser(QuotedIdentifiers).Parse(new StringReader(Sql), out _).Accept(Visitor);
            if (Visitor.ChangesMode)
            {
                return true;
            }
        }
        return false;
    }

    public static bool MayChangeSchema(string Sql) => Tokenize(Sql).Any(Token =>
        Token.TokenType is TSqlTokenType.Create or TSqlTokenType.Alter or TSqlTokenType.Drop ||
        Token.Text?.Equals("sp_rename", StringComparison.OrdinalIgnoreCase) == true);

    internal static QuerySpecification? SimpleSelect(string Sql) =>
        SingleStatement(Sql) is SelectStatement { Into: null, QueryExpression: QuerySpecification Query } &&
        Query.ForClause is null && Query.SelectElements.All(Element => Element is not SelectSetVariable) ? Query : null;

    internal static string? BoundedPreviewSql(string Sql, int Limit, int FirstLine)
    {
        if (SplitBatches(Sql, FirstLine) is not [{ Repeat: 1 } Batch] ||
            SimpleSelect(Batch.Text) is not { TopRowFilter: null, SelectElements: [var First, ..] } Select ||
            Select.OffsetClause?.FetchExpression is not null)
        {
            return null;
        }
        return Select.OffsetClause is { } Offset
            ? Batch.Text.Insert(Offset.StartOffset + Offset.FragmentLength, FormattableString.Invariant($" FETCH NEXT {Limit} ROWS ONLY"))
            : Batch.Text.Insert(First.StartOffset, FormattableString.Invariant($"TOP ({Limit}) "));
    }

    internal static TSqlStatement? SingleStatement(string Sql)
    {
        var Parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var Parsed = Parser.Parse(new StringReader(Sql), out var Errors);
        return Errors.Count == 0 && Parsed is TSqlScript { Batches: [{ Statements: [var Statement] }] }
            ? Statement
            : null;
    }

    public static IReadOnlyList<TSqlParserToken> Tokenize(string Text)
    {
        var Parser = new TSql170Parser(initialQuotedIdentifiers: true);
        return Parser.GetTokenStream(new StringReader(Text), out _).ToArray();
    }

    private static void ScanLine(ReadOnlySpan<char> Text, ref int Depth, ref char Quote)
    {
        for (int Index = 0; Index < Text.Length; Index++)
        {
            char Current = Text[Index];
            char Next = Index + 1 < Text.Length ? Text[Index + 1] : '\0';
            if (Quote != '\0')
            {
                if (Current == Quote)
                {
                    if (Next == Quote)
                    {
                        Index++;
                    }
                    else
                    {
                        Quote = '\0';
                    }
                }
            }
            else if (Current == '/' && Next == '*')
            {
                Depth++;
                Index++;
            }
            else if (Depth > 0)
            {
                if (Current == '*' && Next == '/')
                {
                    Depth--;
                    Index++;
                }
            }
            else if (Current == '-' && Next == '-')
            {
                break;
            }
            else if (Current is '\'' or '"' or '[')
            {
                Quote = Current == '[' ? ']' : Current;
            }
        }
    }

    [GeneratedRegex(@"^GO(?:[ \t]+([0-9]+))?[ \t]*(?:--.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GoLine();

    private static string RemoveBatchComments(ReadOnlySpan<char> Line)
    {
        int Start = Line.IndexOf("/*");
        if (Start < 0 || (Line.IndexOf("--") is >= 0 and var Dash && Dash < Start))
        {
            return Line.ToString();
        }

        var Result = new System.Text.StringBuilder(Line.Length);
        Result.Append(Line[..Start]);
        int Depth = 1;
        for (int Index = Start + 2; Index < Line.Length; Index++)
        {
            var Rest = Line[Index..];
            if (Depth == 0 && Rest.StartsWith("--"))
            {
                break;
            }
            if (Rest.StartsWith("/*"))
            {
                Depth++;
                Index++;
            }
            else if (Depth > 0 && Rest.StartsWith("*/"))
            {
                Depth--;
                Index++;
                if (Depth == 0)
                {
                    Result.Append(' ');
                }
            }
            else if (Depth == 0)
            {
                Result.Append(Rest[0]);
            }
        }
        return Depth == 0 ? Result.ToString() : Line.ToString();
    }

    private sealed class StatementVisitor : TSqlFragmentVisitor
    {
        internal bool RequiresConfirmation { get; private set; }

        public override void Visit(TSqlStatement Node)
        {
            if (Node.FirstTokenIndex >= 0 && Node.ScriptTokenStream is { } Tokens)
            {
                RequiresConfirmation |= Tokens[Node.FirstTokenIndex].TokenType is TSqlTokenType.Drop or TSqlTokenType.Truncate;
            }
        }

        public override void Visit(UpdateSpecification Node) => RequiresConfirmation |= Node.WhereClause is null;

        public override void Visit(DeleteSpecification Node) => RequiresConfirmation |= Node.WhereClause is null;

        public override void Visit(ExecutableStringList Node) => RequiresConfirmation = true;

        public override void Visit(ExecutableProcedureReference Node) =>
            RequiresConfirmation |= Node.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier.Value
                .Equals("sp_executesql", StringComparison.OrdinalIgnoreCase) == true ||
                Node.ProcedureReference?.ProcedureVariable is not null;
    }

    private sealed class PlanModeVisitor : TSqlFragmentVisitor
    {
        internal bool ChangesMode { get; private set; }

        public override void Visit(PredicateSetStatement Node) =>
            ChangesMode |= (Node.Options & (SetOptions.FmtOnly | SetOptions.NoExec | SetOptions.ParseOnly |
                SetOptions.ShowPlanAll | SetOptions.ShowPlanText | SetOptions.ShowPlanXml)) != 0;

        public override void Visit(SetStatisticsStatement Node) =>
            ChangesMode |= (Node.Options & (SetStatisticsOptions.Xml | SetStatisticsOptions.Profile)) != 0;
    }
}
