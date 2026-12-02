namespace SqlWorkbay.MySql;

public static class MySqlUpdateGuard
{
    public static bool RequiresConfirmation(string sql, string serverVersion)
    {
        int versionLength = 0;
        while (versionLength < serverVersion.Length &&
            (char.IsAsciiDigit(serverVersion[versionLength]) || serverVersion[versionLength] == '.'))
        {
            versionLength++;
        }

        int? versionNumber = Version.TryParse(serverVersion.AsSpan(0, versionLength), out var version)
            ? version.Major * 10_000 + version.Minor * 100 + Math.Max(0, version.Build)
            : null;

        // MySQL supports both ordinary string quoting and modes where backslashes are literal.
        foreach (var mode in Enum.GetValues<QuoteMode>())
        {
            var scan = new StatementScan();
            bool complete = Scan(sql, 0, sql.Length, versionNumber, mode, ref scan);
            if (scan.HasCompletedUnsafeStatement || (complete && scan.IsUnsafeStatement))
            {
                return true;
            }

            if (versionNumber is null)
            {
                scan = new StatementScan();
                complete = Scan(sql, 0, sql.Length, 0, mode, ref scan);
                if (scan.HasCompletedUnsafeStatement || (complete && scan.IsUnsafeStatement))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool IsSingleSelect(string sql)
    {
        foreach (var mode in Enum.GetValues<QuoteMode>())
        {
            var scan = new StatementScan();
            if (!Scan(sql, 0, sql.Length, version: null, mode, ref scan) || !scan.IsSingleSelect)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsExplainableStatement(string sql)
    {
        foreach (var mode in Enum.GetValues<QuoteMode>())
        {
            var scan = new StatementScan();
            if (!Scan(sql, 0, sql.Length, version: null, mode, ref scan) || !scan.IsExplainable)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsAnalyzableSelect(string sql)
    {
        foreach (var mode in Enum.GetValues<QuoteMode>())
        {
            var scan = new StatementScan();
            if (!Scan(sql, 0, sql.Length, version: null, mode, ref scan) || !scan.IsAnalyzableSelect)
            {
                return false;
            }
        }

        return true;
    }

    private static bool Scan(string sql, int index, int end, int? version, QuoteMode mode, ref StatementScan scan)
    {
        while (index < end)
        {
            char current = sql[index++];
            if (char.IsWhiteSpace(current))
            {
                continue;
            }

            if (MySqlLexicalRules.IsLineComment(sql, index - 1, end))
            {
                while (index < end && sql[index] is not ('\r' or '\n'))
                {
                    index++;
                }
                continue;
            }

            if (current == '/' && index < end && sql[index] == '*')
            {
                int close = sql.IndexOf("*/", index + 1, end - index - 1, StringComparison.Ordinal);
                if (close < 0)
                {
                    return false;
                }

                if (index + 1 < close && sql[index + 1] == '!')
                {
                    scan.SelectIsAmbiguous = true;
                    scan.ExplainIsAmbiguous = true;
                    int body = index + 2;
                    int digits = body;
                    while (digits < close && digits - body < 6 && char.IsAsciiDigit(sql[digits]))
                    {
                        digits++;
                    }

                    bool versioned = digits - body >= 5 && (digits == close || !char.IsAsciiDigit(sql[digits]));
                    bool executeComment = !versioned || version is null || int.Parse(sql.AsSpan(body, digits - body)) <= version;
                    if (executeComment && !Scan(sql, versioned ? digits : body, close, version, mode, ref scan))
                    {
                        return false;
                    }
                }

                index = close + 2;
                continue;
            }

            if (current is '\'' or '"' or '`')
            {
                scan.ReadSymbol();
                bool backslashEscapes = (current == '\'' && mode != QuoteMode.NoBackslashEscapes) ||
                    (current == '"' && mode == QuoteMode.Default);
                if (!MySqlLexicalRules.SkipQuoted(sql, ref index, end, current, backslashEscapes))
                {
                    return false;
                }

                scan.QualifiedName = false;
                continue;
            }

            if (IsWordCharacter(current))
            {
                int start = index - 1;
                while (index < end && IsWordCharacter(sql[index]))
                {
                    index++;
                }

                if (!scan.QualifiedName)
                {
                    scan.ReadWord(sql.AsSpan(start, index - start));
                }
                scan.QualifiedName = false;
                continue;
            }

            if (current != ';')
            {
                scan.ReadSymbol();
            }
            switch (current)
            {
                case '(':
                    scan.Depth++;
                    break;
                case ')':
                    scan.Depth = Math.Max(0, scan.Depth - 1);
                    break;
                case ';':
                    if (scan.Depth == 0)
                    {
                        scan.EndStatement();
                    }
                    else
                    {
                        scan.ExplainIsAmbiguous = true;
                    }
                    break;
            }
            scan.QualifiedName = current == '.';
        }

        return true;
    }

    private static bool IsWordCharacter(char character) =>
        character == '@' || MySqlLexicalRules.IsIdentifierCharacter(character);

    private enum QuoteMode { Default, AnsiQuotes, NoBackslashEscapes }
    private enum StatementKind { Start, With, Explain, ExplainAnalyze, RowChange, TruncateOrDrop, Other }

    private struct StatementScan
    {
        private StatementKind _kind;
        private bool _hasWhere;
        private bool _sawSelect;
        private bool _explainableKeyword;
        private bool _analyzableSelect;
        private bool _hasInto;
        private bool _hasDelimiter;
        internal int Depth;
        internal bool QualifiedName;
        internal bool SelectIsAmbiguous;
        internal bool ExplainIsAmbiguous;
        internal bool HasCompletedUnsafeStatement { get; private set; }
        internal readonly bool IsUnsafeStatement =>
            _kind == StatementKind.TruncateOrDrop || (_kind == StatementKind.RowChange && !_hasWhere);
        internal readonly bool IsSingleSelect => _sawSelect && !SelectIsAmbiguous && Depth == 0;
        internal readonly bool IsExplainable => _explainableKeyword && !ExplainIsAmbiguous && Depth == 0;
        internal readonly bool IsAnalyzableSelect => IsExplainable && _analyzableSelect && !_hasInto;

        internal void ReadSymbol()
        {
            if (_kind == StatementKind.Start && Depth == 0)
            {
                SelectIsAmbiguous = true;
                ExplainIsAmbiguous = true;
            }
        }

        internal void EndStatement()
        {
            ExplainIsAmbiguous |= !_explainableKeyword || _hasDelimiter;
            _hasDelimiter = true;
            HasCompletedUnsafeStatement |= IsUnsafeStatement;
            _kind = StatementKind.Start;
            _hasWhere = false;
        }

        internal void ReadWord(ReadOnlySpan<char> word)
        {
            SelectIsAmbiguous |= EqualsWord(word, "UNION") || EqualsWord(word, "INTERSECT") || EqualsWord(word, "EXCEPT");
            _hasInto |= EqualsWord(word, "INTO");
            if (Depth != 0)
            {
                return;
            }

            switch (_kind)
            {
                case StatementKind.Start:
                    ExplainIsAmbiguous |= _hasDelimiter;
                    _analyzableSelect = EqualsWord(word, "SELECT");
                    _explainableKeyword = EqualsWord(word, "SELECT") || EqualsWord(word, "WITH") ||
                        EqualsWord(word, "INSERT") || EqualsWord(word, "UPDATE") || EqualsWord(word, "DELETE") ||
                        EqualsWord(word, "REPLACE") || EqualsWord(word, "TABLE");
                    SelectIsAmbiguous |= _sawSelect || !EqualsWord(word, "SELECT");
                    _sawSelect |= EqualsWord(word, "SELECT");
                    _kind = IsRowChange(word) ? StatementKind.RowChange :
                        EqualsWord(word, "TRUNCATE") || EqualsWord(word, "DROP") ? StatementKind.TruncateOrDrop :
                        EqualsWord(word, "WITH") ? StatementKind.With :
                        EqualsWord(word, "EXPLAIN") ? StatementKind.Explain : StatementKind.Other;
                    break;
                case StatementKind.Explain:
                    _kind = EqualsWord(word, "ANALYZE") ? StatementKind.ExplainAnalyze : StatementKind.Other;
                    break;
                case StatementKind.With or StatementKind.ExplainAnalyze:
                    if (IsRowChange(word))
                    {
                        _kind = StatementKind.RowChange;
                    }
                    else if (EqualsWord(word, "SELECT") || EqualsWord(word, "INSERT") ||
                        EqualsWord(word, "REPLACE") || EqualsWord(word, "TABLE") || EqualsWord(word, "VALUES"))
                    {
                        _analyzableSelect = _kind == StatementKind.With && EqualsWord(word, "SELECT");
                        _kind = StatementKind.Other;
                    }
                    break;
                case StatementKind.RowChange:
                    _hasWhere |= EqualsWord(word, "WHERE");
                    break;
            }
        }

        private static bool IsRowChange(ReadOnlySpan<char> word) => EqualsWord(word, "UPDATE") || EqualsWord(word, "DELETE");

        private static bool EqualsWord(ReadOnlySpan<char> word, string expected) =>
            word.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
}
