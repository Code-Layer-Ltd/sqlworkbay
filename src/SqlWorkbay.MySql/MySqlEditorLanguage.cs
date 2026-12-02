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

    public static MySqlToken[] Tokenize(string Sql, CancellationToken Token = default) =>
        Tokenize(Sql, AnsiQuotes: false, NoBackslashEscapes: false, Token);

    internal static MySqlToken[] Tokenize(string Sql, bool AnsiQuotes, bool NoBackslashEscapes,
        CancellationToken Token)
    {
        var Tokens = new List<MySqlToken>();
        var KeywordsValue = Keywords.GetAlternateLookup<ReadOnlySpan<char>>();
        var FunctionsValue = Functions.GetAlternateLookup<ReadOnlySpan<char>>();
        int NextCancellationCheck = 0;
        int Index = 0;
        while (Index < Sql.Length)
        {
            if (Index >= NextCancellationCheck)
            {
                Token.ThrowIfCancellationRequested();
                NextCancellationCheck = Index + 4096;
            }
            int Start = Index++;
            char Character = Sql[Start];
            if (char.IsWhiteSpace(Character))
            {
                continue;
            }

            MySqlTokenKind Kind;
            bool Complete = true;
            if (MySqlLexicalRules.IsLineComment(Sql, Start, Sql.Length))
            {
                while (Index < Sql.Length && Sql[Index] is not ('\r' or '\n'))
                {
                    Index++;
                }
                Kind = MySqlTokenKind.Comment;
                Complete = false;
            }
            else if (Character == '/' && Index < Sql.Length && Sql[Index] == '*')
            {
                int Close = Sql.IndexOf("*/", Index + 1, StringComparison.Ordinal);
                Complete = Close >= 0;
                Index = Complete ? Close + 2 : Sql.Length;
                Kind = MySqlTokenKind.Comment;
            }
            else if (Character is '\'' or '"' or '\u0060')
            {
                bool Identifier = Character == '\u0060' || (Character == '"' && AnsiQuotes);
                Complete = MySqlLexicalRules.SkipQuoted(Sql, ref Index, Sql.Length, Character,
                    BackslashEscapes: !Identifier && !NoBackslashEscapes);
                Kind = Identifier ? MySqlTokenKind.QuotedIdentifier : MySqlTokenKind.String;
            }
            else if (Character == '@')
            {
                while (Index < Sql.Length && (MySqlLexicalRules.IsIdentifierCharacter(Sql[Index]) || Sql[Index] == '@'))
                {
                    Index++;
                }
                Kind = MySqlTokenKind.Variable;
            }
            else if (char.IsAsciiDigit(Character) ||
                (Character == '.' && Index < Sql.Length && char.IsAsciiDigit(Sql[Index]) &&
                 (Start == 0 || !MySqlLexicalRules.IsIdentifierCharacter(Sql[Start - 1]))))
            {
                Index = ReadNumber(Sql, Start);
                if (Character != '.' && Index < Sql.Length && MySqlLexicalRules.IsIdentifierCharacter(Sql[Index]))
                {
                    Index = ReadWord(Sql, Index);
                    Kind = MySqlTokenKind.Identifier;
                }
                else
                {
                    Kind = MySqlTokenKind.Number;
                }
            }
            else if (MySqlLexicalRules.IsIdentifierCharacter(Character))
            {
                Index = ReadWord(Sql, Index);
                var Name = Sql.AsSpan(Start, Index - Start);
                int Next = Index;
                while (Next < Sql.Length && char.IsWhiteSpace(Sql[Next]))
                {
                    Next++;
                }
                Kind = Next < Sql.Length && Sql[Next] == '(' && FunctionsValue.Contains(Name) ? MySqlTokenKind.Function :
                    KeywordsValue.Contains(Name) ? MySqlTokenKind.Keyword : MySqlTokenKind.Identifier;
            }
            else
            {
                Kind = MySqlTokenKind.Symbol;
            }

            Tokens.Add(new MySqlToken(Start, Index - Start, Kind, Complete));
        }
        return Tokens.ToArray();
    }

    private static int ReadWord(string Sql, int Index)
    {
        while (Index < Sql.Length && MySqlLexicalRules.IsIdentifierCharacter(Sql[Index]))
        {
            Index++;
        }
        return Index;
    }

    private static int ReadNumber(string Sql, int Start)
    {
        if (Sql[Start] == '0' && Start + 2 < Sql.Length && Sql[Start + 1] is 'x' or 'X' or 'b' or 'B')
        {
            bool Hex = Sql[Start + 1] is 'x' or 'X';
            int End = Start + 2;
            while (End < Sql.Length && (Hex ? char.IsAsciiHexDigit(Sql[End]) : Sql[End] is '0' or '1'))
            {
                End++;
            }
            if (End > Start + 2)
            {
                return End;
            }
        }
        int Index = ReadDigits(Sql, Start);
        if (Index < Sql.Length && Sql[Index] == '.')
        {
            Index = ReadDigits(Sql, Index + 1);
        }
        if (Index < Sql.Length && Sql[Index] is 'e' or 'E')
        {
            int Exponent = Index + 1;
            if (Exponent < Sql.Length && Sql[Exponent] is '+' or '-')
            {
                Exponent++;
            }
            int End = ReadDigits(Sql, Exponent);
            if (End > Exponent)
            {
                Index = End;
            }
        }
        return Index;
    }

    private static int ReadDigits(string Sql, int Index)
    {
        while (Index < Sql.Length && char.IsAsciiDigit(Sql[Index]))
        {
            Index++;
        }
        return Index;
    }

    private static string[] Words(string Text) => Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
