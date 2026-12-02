namespace SqlWorkbay.MySql;

public enum MySqlTokenKind
{
    Identifier, Keyword, Function, QuotedIdentifier, String, Number, Comment, Variable, Symbol
}

public readonly record struct MySqlToken(int Start, int Length, MySqlTokenKind Kind, bool Complete = true)
{
    public int End => Start + Length;
}

public static partial class MySqlEditorLanguage
{
    private static readonly string[] KeywordNames = Words("""
        ADD ALL ALTER ANALYZE AND AS ASC AUTO_INCREMENT BEGIN BETWEEN BIGINT BINARY BIT BLOB BOOLEAN
        BOTH BY CALL CASCADE CASE CAST CHANGE CHAR CHARACTER CHECK COLLATE COLUMN COMMENT COMMIT CONDITION
        CONSTRAINT CONTINUE CONVERT CREATE CROSS CTE CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER
        DATABASE DATABASES DATE DATETIME DAY DEC DECIMAL DEFAULT DEFINER DELETE DESC DESCRIBE DISTINCT DIV
        DOUBLE DROP DUPLICATE EACH ELSE ELSEIF END ENGINE ENUM ESCAPE EXCEPT EXISTS EXPLAIN FALSE FETCH
        FLOAT FOR FORCE FOREIGN FROM FULL FULLTEXT FUNCTION GENERATED GRANT GROUP GROUPING HAVING HOUR
        IF IGNORE IN INDEX INNER INSERT INT INTEGER INTERSECT INTERVAL INTO IS JOIN JSON KEY KEYS
        KILL LEFT LIKE LIMIT LOAD LOCAL LOCK LONG LONGBLOB LONGTEXT LOOP MATCH MEDIUMINT MINUTE MOD
        MODIFY NATURAL NO NOT NULL NUMERIC OFFSET ON OPTIMIZE OR ORDER OUT OUTER OVER PARAMETERS PARTITION
        PRECISION PRIMARY PROCEDURE PURGE RANGE READ REAL RECURSIVE REFERENCES REGEXP RELEASE RENAME
        REPEAT REPLACE RESTRICT RETURN REVOKE RIGHT RLIKE ROLLBACK ROLLUP ROW ROWS SAVEPOINT SCHEMA SCHEMAS
        SECOND SELECT SET SHOW SIGNED SMALLINT SPATIAL SQL START STORED STRAIGHT_JOIN TABLE TABLES TEMPORARY
        TEXT THEN TIME TIMESTAMP TINYINT TO TRANSACTION TRIGGER TRIM TRUE TRUNCATE UNION UNIQUE UNLOCK
        UNSIGNED UPDATE USE USING VALUE VALUES VARBINARY VARCHAR VIEW VIRTUAL WHEN WHERE WHILE WINDOW WITH XOR YEAR
        """);

    private static readonly string[] FunctionNames = Words("""
        ABS ACOS ADDDATE AES_DECRYPT AES_ENCRYPT ANY_VALUE ASCII ATAN AVG BIN BIT_COUNT CAST CEIL CEILING CHAR_LENGTH
        COALESCE CONCAT CONCAT_WS CONNECTION_ID CONVERT COUNT CRC32 CURDATE CURRENT_USER CURTIME DATABASE DATE_ADD
        DATE_FORMAT DATE_SUB DATEDIFF DAYNAME DAYOFMONTH ELT EXP EXTRACT FIELD FIND_IN_SET FLOOR FORMAT FROM_BASE64
        FROM_UNIXTIME GREATEST GROUP_CONCAT HEX IF IFNULL INET_ATON JSON_ARRAY JSON_ARRAYAGG JSON_CONTAINS JSON_EXTRACT
        JSON_LENGTH JSON_OBJECT JSON_OBJECTAGG JSON_QUOTE JSON_SET JSON_TABLE JSON_UNQUOTE LAG LAST_INSERT_ID LEAD LEAST
        LEFT LENGTH LN LOCATE LOG LOWER LPAD LTRIM MAX MD5 MIN MOD MONTHNAME NOW NULLIF OCT ORD PERCENT_RANK PI
        POSITION POW POWER RAND RANK REGEXP_LIKE REGEXP_REPLACE REPEAT REPLACE REVERSE RIGHT ROUND ROW_NUMBER RPAD
        RTRIM SHA2 SIGN SLEEP SQRT STDDEV STR_TO_DATE SUBSTR SUBSTRING SUBSTRING_INDEX SUM SYSDATE TIME_FORMAT
        TIMEDIFF TIMESTAMPADD TIMESTAMPDIFF TO_BASE64 TRIM TRUNCATE UNHEX UNIX_TIMESTAMP UPPER USER UTC_TIMESTAMP UUID VERSION
        """);

    private static readonly HashSet<string> Keywords = new(KeywordNames, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Functions = new(FunctionNames, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> CompletionKeywords { get; } = Array.AsReadOnly(KeywordNames);
    public static IReadOnlyList<string> CompletionFunctions { get; } = Array.AsReadOnly(FunctionNames);

    public static MySqlToken[] Tokenize(string sql, CancellationToken cancellationToken = default) =>
        Tokenize(sql, ansiQuotes: false, noBackslashEscapes: false, cancellationToken);

    internal static MySqlToken[] Tokenize(string sql, bool ansiQuotes, bool noBackslashEscapes,
        CancellationToken cancellationToken)
    {
        var tokens = new List<MySqlToken>();
        var keywords = Keywords.GetAlternateLookup<ReadOnlySpan<char>>();
        var functions = Functions.GetAlternateLookup<ReadOnlySpan<char>>();
        int nextCancellationCheck = 0;
        int index = 0;
        while (index < sql.Length)
        {
            if (index >= nextCancellationCheck)
            {
                cancellationToken.ThrowIfCancellationRequested();
                nextCancellationCheck = index + 4096;
            }
            int start = index++;
            char character = sql[start];
            if (char.IsWhiteSpace(character))
            {
                continue;
            }

            MySqlTokenKind kind;
            bool complete = true;
            if (MySqlLexicalRules.IsLineComment(sql, start, sql.Length))
            {
                while (index < sql.Length && sql[index] is not ('\r' or '\n'))
                {
                    index++;
                }
                kind = MySqlTokenKind.Comment;
                complete = false;
            }
            else if (character == '/' && index < sql.Length && sql[index] == '*')
            {
                int close = sql.IndexOf("*/", index + 1, StringComparison.Ordinal);
                complete = close >= 0;
                index = complete ? close + 2 : sql.Length;
                kind = MySqlTokenKind.Comment;
            }
            else if (character is '\'' or '"' or '\u0060')
            {
                bool identifier = character == '\u0060' || character == '"' && ansiQuotes;
                complete = MySqlLexicalRules.SkipQuoted(sql, ref index, sql.Length, character,
                    backslashEscapes: !identifier && !noBackslashEscapes);
                kind = identifier ? MySqlTokenKind.QuotedIdentifier : MySqlTokenKind.String;
            }
            else if (character == '@')
            {
                while (index < sql.Length && (MySqlLexicalRules.IsIdentifierCharacter(sql[index]) || sql[index] == '@'))
                {
                    index++;
                }
                kind = MySqlTokenKind.Variable;
            }
            else if (char.IsAsciiDigit(character) ||
                (character == '.' && index < sql.Length && char.IsAsciiDigit(sql[index]) &&
                 (start == 0 || !MySqlLexicalRules.IsIdentifierCharacter(sql[start - 1]))))
            {
                index = ReadNumber(sql, start);
                if (character != '.' && index < sql.Length && MySqlLexicalRules.IsIdentifierCharacter(sql[index]))
                {
                    index = ReadWord(sql, index);
                    kind = MySqlTokenKind.Identifier;
                }
                else
                {
                    kind = MySqlTokenKind.Number;
                }
            }
            else if (MySqlLexicalRules.IsIdentifierCharacter(character))
            {
                index = ReadWord(sql, index);
                var name = sql.AsSpan(start, index - start);
                int next = index;
                while (next < sql.Length && char.IsWhiteSpace(sql[next]))
                {
                    next++;
                }
                kind = next < sql.Length && sql[next] == '(' && functions.Contains(name) ? MySqlTokenKind.Function :
                    keywords.Contains(name) ? MySqlTokenKind.Keyword : MySqlTokenKind.Identifier;
            }
            else
            {
                kind = MySqlTokenKind.Symbol;
            }

            tokens.Add(new MySqlToken(start, index - start, kind, complete));
        }
        return tokens.ToArray();
    }

    private static int ReadWord(string sql, int index)
    {
        while (index < sql.Length && MySqlLexicalRules.IsIdentifierCharacter(sql[index]))
        {
            index++;
        }
        return index;
    }

    private static int ReadNumber(string sql, int start)
    {
        if (sql[start] == '0' && start + 2 < sql.Length && sql[start + 1] is 'x' or 'X' or 'b' or 'B')
        {
            bool hex = sql[start + 1] is 'x' or 'X';
            int end = start + 2;
            while (end < sql.Length && (hex ? char.IsAsciiHexDigit(sql[end]) : sql[end] is '0' or '1'))
            {
                end++;
            }
            if (end > start + 2)
            {
                return end;
            }
        }
        int index = ReadDigits(sql, start);
        if (index < sql.Length && sql[index] == '.')
        {
            index = ReadDigits(sql, index + 1);
        }
        if (index < sql.Length && sql[index] is 'e' or 'E')
        {
            int exponent = index + 1;
            if (exponent < sql.Length && sql[exponent] is '+' or '-')
            {
                exponent++;
            }
            int end = ReadDigits(sql, exponent);
            if (end > exponent)
            {
                index = end;
            }
        }
        return index;
    }

    private static int ReadDigits(string sql, int index)
    {
        while (index < sql.Length && char.IsAsciiDigit(sql[index]))
        {
            index++;
        }
        return index;
    }

    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
