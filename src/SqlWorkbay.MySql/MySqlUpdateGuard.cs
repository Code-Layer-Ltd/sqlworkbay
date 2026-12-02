namespace SqlWorkbay.MySql;

internal sealed record MySqlGuardRules(string ExecutableComment, Func<int, bool> IgnoreStandardCommentVersion, string ExecutingPlanKeyword);

public static class MySqlUpdateGuard
{
    public static bool RequiresConfirmation(string Sql, string ServerVersion) => RequiresConfirmation(Sql, ServerVersion, Rules: null);

    internal static bool RequiresConfirmation(string Sql, string ServerVersion, MySqlGuardRules? Rules)
    {
        int VersionLength = 0;
        while (VersionLength < ServerVersion.Length &&
            (char.IsAsciiDigit(ServerVersion[VersionLength]) || ServerVersion[VersionLength] == '.'))
        {
            VersionLength++;
        }

        int? VersionNumber = Version.TryParse(ServerVersion.AsSpan(0, VersionLength), out var VersionValue)
            ? (VersionValue.Major * 10_000) + (VersionValue.Minor * 100) + Math.Max(0, VersionValue.Build)
            : null;

        // MySQL supports both ordinary string quoting and modes where backslashes are literal.
        foreach (var Mode in Enum.GetValues<QuoteMode>())
        {
            var ScanValue = new StatementScan();
            bool Complete = Scan(Sql, 0, Sql.Length, VersionNumber, Mode, ref ScanValue, Rules);
            if (ScanValue.HasCompletedUnsafeStatement || (Complete && ScanValue.IsUnsafeStatement))
            {
                return true;
            }

            if (VersionNumber is null)
            {
                ScanValue = new StatementScan();
                Complete = Scan(Sql, 0, Sql.Length, 0, Mode, ref ScanValue, Rules);
                if (ScanValue.HasCompletedUnsafeStatement || (Complete && ScanValue.IsUnsafeStatement))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool IsSingleSelect(string Sql)
    {
        foreach (var Mode in Enum.GetValues<QuoteMode>())
        {
            var ScanValue = new StatementScan();
            if (!Scan(Sql, 0, Sql.Length, Version: null, Mode, ref ScanValue) || !ScanValue.IsSingleSelect)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsExplainableStatement(string Sql, MySqlGuardRules? Rules = null)
    {
        foreach (var Mode in Enum.GetValues<QuoteMode>())
        {
            var ScanValue = new StatementScan();
            if (!Scan(Sql, 0, Sql.Length, Version: null, Mode, ref ScanValue, Rules) || !ScanValue.IsExplainable)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsAnalyzableSelect(string Sql, MySqlGuardRules? Rules = null)
    {
        foreach (var Mode in Enum.GetValues<QuoteMode>())
        {
            var ScanValue = new StatementScan();
            if (!Scan(Sql, 0, Sql.Length, Version: null, Mode, ref ScanValue, Rules) || !ScanValue.IsAnalyzableSelect)
            {
                return false;
            }
        }

        return true;
    }

    private static bool Scan(string Sql, int Index, int End, int? Version, QuoteMode Mode, ref StatementScan ScanArgument,
        MySqlGuardRules? Rules = null)
    {
        while (Index < End)
        {
            char Current = Sql[Index++];
            if (char.IsWhiteSpace(Current))
            {
                continue;
            }

            if (MySqlLexicalRules.IsLineComment(Sql, Index - 1, End))
            {
                while (Index < End && Sql[Index] is not ('\r' or '\n'))
                {
                    Index++;
                }
                continue;
            }

            if (Current == '/' && Index < End && Sql[Index] == '*')
            {
                int Close = Sql.IndexOf("*/", Index + 1, End - Index - 1, StringComparison.Ordinal);
                if (Close < 0)
                {
                    return false;
                }

                int CommentStart = Index - 1;
                bool StandardComment = Index + 1 < Close && Sql[Index + 1] == '!';
                int PrefixLength = StandardComment ? 3 :
                    Rules is not null && Sql.AsSpan(CommentStart, Close - CommentStart)
                        .StartsWith(Rules.ExecutableComment, StringComparison.OrdinalIgnoreCase) ? Rules.ExecutableComment.Length : 0;
                if (PrefixLength > 0)
                {
                    ScanArgument.SelectIsAmbiguous = true;
                    ScanArgument.ExplainIsAmbiguous = true;
                    int Body = CommentStart + PrefixLength;
                    int Digits = Body;
                    while (Digits < Close && Digits - Body < 6 && char.IsAsciiDigit(Sql[Digits]))
                    {
                        Digits++;
                    }

                    bool Versioned = Digits - Body >= 5 && (Digits == Close || !char.IsAsciiDigit(Sql[Digits]));
                    int CommentVersion = Versioned ? int.Parse(Sql.AsSpan(Body, Digits - Body)) : 0;
                    bool Ignored = StandardComment && Versioned && Rules?.IgnoreStandardCommentVersion(CommentVersion) == true;
                    if (!Ignored && (!Versioned || Version is null || CommentVersion <= Version) &&
                        !Scan(Sql, Versioned ? Digits : Body, Close, Version, Mode, ref ScanArgument, Rules))
                    {
                        return false;
                    }
                }

                Index = Close + 2;
                continue;
            }

            if (Current is '\'' or '"' or '`')
            {
                ScanArgument.ReadSymbol();
                bool BackslashEscapes = (Current == '\'' && Mode != QuoteMode.NoBackslashEscapes) ||
                    (Current == '"' && Mode == QuoteMode.Default);
                if (!MySqlLexicalRules.SkipQuoted(Sql, ref Index, End, Current, BackslashEscapes))
                {
                    return false;
                }

                ScanArgument.QualifiedName = false;
                continue;
            }

            if (IsWordCharacter(Current))
            {
                int Start = Index - 1;
                while (Index < End && IsWordCharacter(Sql[Index]))
                {
                    Index++;
                }

                if (!ScanArgument.QualifiedName)
                {
                    ScanArgument.ReadWord(Sql.AsSpan(Start, Index - Start), Rules?.ExecutingPlanKeyword);
                }
                ScanArgument.QualifiedName = false;
                continue;
            }

            if (Current != ';')
            {
                ScanArgument.ReadSymbol();
            }
            switch (Current)
            {
                case '(':
                    ScanArgument.Depth++;
                    break;
                case ')':
                    ScanArgument.Depth = Math.Max(0, ScanArgument.Depth - 1);
                    break;
                case ';':
                    if (ScanArgument.Depth == 0)
                    {
                        ScanArgument.EndStatement();
                    }
                    else
                    {
                        ScanArgument.ExplainIsAmbiguous = true;
                    }
                    break;
            }
            ScanArgument.QualifiedName = Current == '.';
        }

        return true;
    }

    private static bool IsWordCharacter(char Character) =>
        Character == '@' || MySqlLexicalRules.IsIdentifierCharacter(Character);

    private enum QuoteMode { Default, AnsiQuotes, NoBackslashEscapes }
    private enum StatementKind { Start, With, Explain, ExplainAnalyze, RowChange, TruncateOrDrop, Other }

    private struct StatementScan
    {
        private StatementKind Kind;
        private bool HasWhere;
        private bool SawSelect;
        private bool ExplainableKeyword;
        private bool AnalyzableSelect;
        private bool HasInto;
        private bool HasDelimiter;
        internal int Depth;
        internal bool QualifiedName;
        internal bool SelectIsAmbiguous;
        internal bool ExplainIsAmbiguous;
        internal bool HasCompletedUnsafeStatement { get; private set; }
        internal readonly bool IsUnsafeStatement =>
            Kind == StatementKind.TruncateOrDrop || (Kind == StatementKind.RowChange && !HasWhere);
        internal readonly bool IsSingleSelect => SawSelect && !SelectIsAmbiguous && Depth == 0;
        internal readonly bool IsExplainable => ExplainableKeyword && !ExplainIsAmbiguous && Depth == 0;
        internal readonly bool IsAnalyzableSelect => IsExplainable && AnalyzableSelect && !HasInto;

        internal void ReadSymbol()
        {
            if (Kind == StatementKind.Start && Depth == 0)
            {
                SelectIsAmbiguous = true;
                ExplainIsAmbiguous = true;
            }
        }

        internal void EndStatement()
        {
            ExplainIsAmbiguous |= !ExplainableKeyword || HasDelimiter;
            HasDelimiter = true;
            HasCompletedUnsafeStatement |= IsUnsafeStatement;
            Kind = StatementKind.Start;
            HasWhere = false;
        }

        internal void ReadWord(ReadOnlySpan<char> Word, string? ExecutingPlanKeyword)
        {
            SelectIsAmbiguous |= EqualsWord(Word, "UNION") || EqualsWord(Word, "INTERSECT") || EqualsWord(Word, "EXCEPT");
            HasInto |= EqualsWord(Word, "INTO");
            if (Depth != 0)
            {
                return;
            }

            switch (Kind)
            {
                case StatementKind.Start:
                    ExplainIsAmbiguous |= HasDelimiter;
                    AnalyzableSelect = EqualsWord(Word, "SELECT");
                    ExplainableKeyword = EqualsWord(Word, "SELECT") || EqualsWord(Word, "WITH") ||
                        EqualsWord(Word, "INSERT") || EqualsWord(Word, "UPDATE") || EqualsWord(Word, "DELETE") ||
                        EqualsWord(Word, "REPLACE") || EqualsWord(Word, "TABLE");
                    SelectIsAmbiguous |= SawSelect || !EqualsWord(Word, "SELECT");
                    SawSelect |= EqualsWord(Word, "SELECT");
                    Kind = IsRowChange(Word) ? StatementKind.RowChange :
                        EqualsWord(Word, "TRUNCATE") || EqualsWord(Word, "DROP") ? StatementKind.TruncateOrDrop :
                        EqualsWord(Word, "WITH") ? StatementKind.With :
                        EqualsWord(Word, "EXPLAIN") ? StatementKind.Explain :
                        ExecutingPlanKeyword is not null && EqualsWord(Word, ExecutingPlanKeyword)
                            ? StatementKind.ExplainAnalyze : StatementKind.Other;
                    break;
                case StatementKind.Explain:
                    Kind = EqualsWord(Word, "ANALYZE") ? StatementKind.ExplainAnalyze : StatementKind.Other;
                    break;
                case StatementKind.With or StatementKind.ExplainAnalyze:
                    if (IsRowChange(Word))
                    {
                        Kind = StatementKind.RowChange;
                    }
                    else if (EqualsWord(Word, "SELECT") || EqualsWord(Word, "INSERT") ||
                        EqualsWord(Word, "REPLACE") || EqualsWord(Word, "TABLE") || EqualsWord(Word, "VALUES"))
                    {
                        AnalyzableSelect = Kind == StatementKind.With && EqualsWord(Word, "SELECT");
                        Kind = StatementKind.Other;
                    }
                    break;
                case StatementKind.RowChange:
                    HasWhere |= EqualsWord(Word, "WHERE");
                    break;
            }
        }

        private static bool IsRowChange(ReadOnlySpan<char> Word) => EqualsWord(Word, "UPDATE") || EqualsWord(Word, "DELETE");

        private static bool EqualsWord(ReadOnlySpan<char> Word, string Expected) =>
            Word.Equals(Expected, StringComparison.OrdinalIgnoreCase);
    }
}
