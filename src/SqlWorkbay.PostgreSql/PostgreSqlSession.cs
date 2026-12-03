using System.Data;
using System.Data.Common;
using Npgsql;
using SqlWorkbay.Core;

namespace SqlWorkbay.PostgreSql;

public static class PostgreSqlSession
{
    public static async Task<IDatabaseSession> ConnectAsync(PostgreSqlConnectionOptions Options, string? Database, CancellationToken Token)
    {
        var Connection = Options.CreateConnection(Database);
        try
        {
            await Connection.OpenAsync(Token).ConfigureAwait(false);
            var Observer = Options.CreateConnection(Connection.Database);
            return new DbQuerySession(Connection, Connection.Database,
                Token => ReadTransactionStateAsync(Connection, Observer, Token),
                Connection.ServerVersion, UseAsync: true, TransactionObserver: Observer, LocateSyntaxError: LocateSyntaxError);
        }
        catch
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static SqlTextSpan? LocateSyntaxError(DbException Error, string Sql)
    {
        if (Error is not PostgresException { SqlState: PostgresErrorCodes.SyntaxError, Position: > 0, InternalPosition: 0 } Syntax)
        {
            return null;
        }

        var Tokens = PostgreSqlEditorLanguage.Tokenize(Sql);
        var Statements = new List<SqlTextSpan>();
        int Start = 0;
        int Depth = 0;
        for (int Index = 0; Index < Tokens.Length; Index++)
        {
            switch (SqlStatementLocator.SymbolAt(Sql, Tokens, Index))
            {
                case '(':
                    Depth++;
                    break;
                case ')':
                    Depth--;
                    break;
                case ';' when Depth == 0:
                    Statements.Add(new SqlTextSpan(Start, Tokens[Index].Start - Start));
                    Start = Tokens[Index].End;
                    while (Start < Sql.Length && char.IsWhiteSpace(Sql[Start]))
                    {
                        Start++;
                    }
                    break;
            }
        }
        if (Start < Sql.Length)
        {
            Statements.Add(new SqlTextSpan(Start, Sql.Length - Start));
        }

        // Npgsql submits legacy batches one statement at a time, with positions local to each statement.
        const string Near = "syntax error at or near \"";
        string Message = Syntax.MessageText;
        SqlTextSpan? Match = null;
        foreach (var Statement in Statements)
        {
            int Position = Syntax.Position - 1;
            int Offset = Statement.Start;
            foreach (var Character in Sql.AsSpan(Statement.Start, Statement.Length).EnumerateRunes())
            {
                if (Position == 0)
                {
                    break;
                }
                Offset += Character.Utf16SequenceLength;
                Position--;
            }
            if (Position != 0 || (Statements.Count > 1 && !MatchesMessage(Statement, Offset)))
            {
                continue;
            }
            if (Match is not null)
            {
                return null;
            }
            Match = SqlErrorLocation.AtOffset(Sql, Tokens, Offset);
        }
        return Match;

        bool MatchesMessage(SqlTextSpan Statement, int Offset) => Offset == Statement.End
            ? Message == "syntax error at end of input"
            : Message.StartsWith(Near, StringComparison.Ordinal) && Message.EndsWith('"') && Message.Length > Near.Length + 1 &&
                Sql.AsSpan(Offset, Statement.End - Offset).StartsWith(Message.AsSpan(Near.Length, Message.Length - Near.Length - 1), StringComparison.Ordinal);
    }

    private static async Task<TransactionState> ReadTransactionStateAsync(NpgsqlConnection Connection,
        NpgsqlConnection Observer, CancellationToken Token)
    {
        // A SELECT on the query connection can establish the user's transaction snapshot.
        if (Observer.State != ConnectionState.Open)
        {
            await Observer.CloseAsync().ConfigureAwait(false);
            await Observer.OpenAsync(Token).ConfigureAwait(false);
        }

        await using var Command = new NpgsqlCommand("SELECT state FROM pg_catalog.pg_stat_activity WHERE pid = $1;", Observer)
        {
            CommandTimeout = 3
        };
        Command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = Connection.ProcessID });
        return await Command.ExecuteScalarAsync(Token).ConfigureAwait(false) switch
        {
            "idle" => TransactionState.None,
            "idle in transaction" => TransactionState.Open,
            "idle in transaction (aborted)" => TransactionState.RollbackOnly,
            _ => TransactionState.Unknown
        };
    }
}
