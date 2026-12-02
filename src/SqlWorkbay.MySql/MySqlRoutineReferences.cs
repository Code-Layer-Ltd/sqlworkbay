using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

internal sealed record MySqlRoutineReference(string? Schema, string Name, DatabaseObjectKind? RoutineKind);

internal sealed class MySqlRoutineReferences(string Sql, MySqlToken[] Tokens)
{
    internal static IReadOnlyCollection<MySqlRoutineReference> Find(string Sql, string SqlMode, CancellationToken Token,
        bool IncludesDeclaration = false)
    {
        var Modes = SqlMode.Split(',');
        var Tokens = MySqlEditorLanguage.Tokenize(Sql, Modes.Contains("ANSI_QUOTES"), Modes.Contains("NO_BACKSLASH_ESCAPES"), Token)
            .Where(Item => Item.Kind != MySqlTokenKind.Comment).ToArray();
        var Scanner = new MySqlRoutineReferences(Sql, Tokens);
        int Start = IncludesDeclaration ? Scanner.AfterParameters() : 0;
        return Scanner.Scan(Start, Token);
    }

    private int AfterParameters()
    {
        for (int Index = 0; Index < Tokens.Length; Index++)
        {
            if (SymbolAt(Index, '('))
            {
                return AfterParentheses(Index, Tokens.Length);
            }
        }
        return Tokens.Length;
    }

    private HashSet<MySqlRoutineReference> Scan(int Start, CancellationToken Token)
    {
        var References = new HashSet<MySqlRoutineReference>();
        while (Start < Tokens.Length)
        {
            Token.ThrowIfCancellationRequested();
            int End = Start;
            while (End < Tokens.Length && !SymbolAt(End, ';'))
            {
                End++;
            }
            ScanStatement(Start, End, References);
            Start = End + 1;
        }
        return References;
    }

    private void ScanStatement(int Start, int End, HashSet<MySqlRoutineReference> References)
    {
        var Ctes = ReadCteNames(Start, End);
        var Clauses = new Stack<(bool CanReadFrom, bool InFrom)>();
        bool CanReadFrom = false;
        bool InFrom = false;
        for (int Index = Start; Index < End; Index++)
        {
            if (SymbolAt(Index, '('))
            {
                Clauses.Push((CanReadFrom, InFrom));
                CanReadFrom = InFrom = false;
            }
            else if (SymbolAt(Index, ')') && Clauses.TryPop(out var Outer))
            {
                (CanReadFrom, InFrom) = Outer;
            }
            else if (WordAt(Index, "SELECT") || WordAt(Index, "DELETE"))
            {
                CanReadFrom = true;
                InFrom = false;
            }
            else if ((CanReadFrom && WordAt(Index, "FROM")) || WordAt(Index, "JOIN") ||
                     WordAt(Index, "STRAIGHT_JOIN") || (InFrom && SymbolAt(Index, ',')))
            {
                InFrom = true;
                AddReference(Index + 1, null, TableSource: true, ref Index);
            }
            else if (WordAt(Index, "WHERE") || WordAt(Index, "GROUP") || WordAt(Index, "ORDER") ||
                     WordAt(Index, "HAVING") || WordAt(Index, "LIMIT") || WordAt(Index, "UNION") ||
                     WordAt(Index, "SET") || WordAt(Index, "ON") || WordAt(Index, "WINDOW"))
            {
                InFrom = false;
            }
            else if (WordAt(Index, "CALL"))
            {
                AddReference(Index + 1, DatabaseObjectKind.Procedure, TableSource: false, ref Index);
            }
            else if ((WordAt(Index, "UPDATE") && !WordAt(Index - 1, "FOR") && !WordAt(Index - 1, "KEY")) ||
                     WordAt(Index, "INSERT") || WordAt(Index, "REPLACE"))
            {
                int Target = Index + 1;
                while (WordAt(Target, "LOW_PRIORITY") || WordAt(Target, "HIGH_PRIORITY") ||
                       WordAt(Target, "DELAYED") || WordAt(Target, "IGNORE") || WordAt(Target, "INTO"))
                {
                    Target++;
                }
                AddReference(Target, null, TableSource: false, ref Index);
            }
            else if (!SymbolAt(Index - 1, '.') && ReadName(Index, End, out var Schema, out var Name, out int Next) &&
                     SymbolAt(Next, '(') && (Schema is not null ||
                     (Tokens[Index].Kind is MySqlTokenKind.Identifier or MySqlTokenKind.QuotedIdentifier && !Ctes.Contains(Name))))
            {
                References.Add(new MySqlRoutineReference(Schema, Name, DatabaseObjectKind.Function));
                Index = Next - 1;
            }
        }

        void AddReference(int Target, DatabaseObjectKind? Kind, bool TableSource, ref int Index)
        {
            if (!ReadName(Target, End, out var Schema, out var Name, out int Next))
            {
                return;
            }
            if ((!TableSource || !SymbolAt(Next, '(')) && (Kind is not null || Schema is not null || !Ctes.Contains(Name)))
            {
                References.Add(new MySqlRoutineReference(Schema, Name, Kind));
                Index = Next - 1;
            }
        }
    }

    private HashSet<string> ReadCteNames(int Start, int End)
    {
        var Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int Index = Start; Index < End; Index++)
        {
            if (!WordAt(Index, "WITH"))
            {
                continue;
            }
            int Next = WordAt(Index + 1, "RECURSIVE") ? Index + 2 : Index + 1;
            while (Next < End && IsIdentifier(Tokens[Next]))
            {
                string Name = Identifier(Tokens[Next++]);
                Next = AfterParentheses(Next, End);
                if (!WordAt(Next, "AS") || !SymbolAt(Next + 1, '('))
                {
                    break;
                }
                Names.Add(Name);
                Next = AfterParentheses(Next + 1, End);
                if (!SymbolAt(Next++, ','))
                {
                    break;
                }
            }
        }
        return Names;
    }

    private int AfterParentheses(int Start, int End)
    {
        if (!SymbolAt(Start, '('))
        {
            return Start;
        }
        int Depth = 1;
        for (int Index = Start + 1; Index < End; Index++)
        {
            if (SymbolAt(Index, '('))
            {
                Depth++;
            }
            else if (SymbolAt(Index, ')') && --Depth == 0)
            {
                return Index + 1;
            }
        }
        return End;
    }

    private bool ReadName(int Index, int End, out string? Schema, out string Name, out int Next)
    {
        Schema = null;
        Name = "";
        Next = Index;
        if (Index >= End || !IsIdentifier(Tokens[Index]))
        {
            return false;
        }
        Name = Identifier(Tokens[Index]);
        Next = Index + 1;
        if (Next + 1 < End && SymbolAt(Next, '.') && IsIdentifier(Tokens[Next + 1]))
        {
            Schema = Name;
            Name = Identifier(Tokens[Next + 1]);
            Next += 2;
        }
        return true;
    }

    private static bool IsIdentifier(MySqlToken Token) => Token.Complete && Token.Kind is
        MySqlTokenKind.Identifier or MySqlTokenKind.QuotedIdentifier or MySqlTokenKind.Keyword or MySqlTokenKind.Function;

    private string Identifier(MySqlToken Token)
    {
        if (Token.Kind != MySqlTokenKind.QuotedIdentifier)
        {
            return Sql[Token.Start..Token.End];
        }
        string Quote = Sql[Token.Start].ToString();
        return Sql[(Token.Start + 1)..(Token.End - 1)].Replace(Quote + Quote, Quote, StringComparison.Ordinal);
    }

    private bool SymbolAt(int Index, char Symbol) => (uint)Index < (uint)Tokens.Length &&
        Tokens[Index].Kind == MySqlTokenKind.Symbol && Sql[Tokens[Index].Start] == Symbol;

    private bool WordAt(int Index, string Word) => (uint)Index < (uint)Tokens.Length &&
        Tokens[Index].Kind is MySqlTokenKind.Identifier or MySqlTokenKind.Keyword &&
        Sql.AsSpan(Tokens[Index].Start, Tokens[Index].Length).Equals(Word, StringComparison.OrdinalIgnoreCase);
}
