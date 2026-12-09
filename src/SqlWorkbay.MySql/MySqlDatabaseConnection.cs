using MySqlConnector;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MySql;

internal partial class MySqlDatabaseConnection(ConnectionRequest Request) : DatabaseConnection
{
    internal MySqlConnectionOptions Options { get; } = new(Request.Preferences.Host, Request.Preferences.Port,
        Request.Preferences.User, Request.Secret)
    {
        Database = Request.Preferences.Database,
        TlsMode = Request.Preferences.TlsMode == ConnectionTlsMode.VerifyIdentity ? MySqlTlsMode.VerifyIdentity : MySqlTlsMode.RequireEncryption,
        CaCertificateFile = Request.Preferences.CaCertificateFile,
        ReadOnly = Request.Preferences.ReadOnly
    };

    internal MySqlCatalog Catalog => field ??= new(Options);

    internal override async Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) =>
        await MySqlSession.ConnectAsync(Options, Database ?? Options.Database, Token).ConfigureAwait(false);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) => Catalog.ListSchemasAsync(Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Catalog.ListObjectsAsync(Database, Token);

    internal override async Task<IReadOnlyList<CatalogMemberPath>?> ListMemberPathsAsync(string Database, CancellationToken Token) =>
        await Catalog.ListMemberPathsAsync(Database, Token).ConfigureAwait(false);

    internal override async Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token)
    {
        var Columns = await Catalog.ListColumnsAsync(Database, Table, Token).ConfigureAwait(false);
        return Columns.Select(Column => new CatalogColumn(Column.Name, Column.Definition)).ToArray();
    }

    internal override async Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject Table, CatalogPart Part,
        CancellationToken Token)
    {
        var Members = await Catalog.ListTableMembersAsync(Table, (TablePartKind)Part, Token).ConfigureAwait(false);
        return Members.Select(Member => new CatalogMember(Member.Name, (CatalogMemberKind)Member.Kind, Member.Definition)).ToArray();
    }

    internal override Task<IReadOnlyList<CatalogColumn>> ListCompletionColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) => Catalog.ListCompletionColumnsAsync(Database, Table, Token);

    internal override Task<bool> RequiresConfirmationAsync(string Sql, string Version, int FirstLine) =>
        Task.FromResult(MySqlUpdateGuard.RequiresConfirmation(Sql, Version));

    internal override async Task<QuerySummary> ExecuteAsync(IDatabaseSession Session, string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int DefaultSelectLimit, int FirstLine, StructuredValueStore? ValueStore = null)
    {
        try
        {
            return await base.ExecuteAsync(Session, Sql, Publish, Token, DefaultSelectLimit, FirstLine, ValueStore).ConfigureAwait(false);
        }
        catch (MySqlException Error) when (Error.Number == 1064 && !Token.IsCancellationRequested)
        {
            if (LocateSyntaxError(Sql, Error.Message) is { } Range)
            {
                await Publish(new QuerySyntaxError(Range, Error.Message)).ConfigureAwait(false);
            }
            throw;
        }
    }

    private static SqlTextSpan? LocateSyntaxError(string Sql, string Message)
    {
        const string Near = " near '";
        int Start = Message.IndexOf(Near, StringComparison.Ordinal);
        int End = Message.LastIndexOf("' at line ", StringComparison.Ordinal);
        if (Start < 0 || End < Start + Near.Length)
        {
            return null;
        }

        var Snippet = Message.AsSpan(Start + Near.Length, End - Start - Near.Length);
        var Tokens = MySqlEditorLanguage.Tokenize(Sql);
        if (Snippet.IsEmpty)
        {
            return SqlErrorLocation.AtOffset(Sql, MySqlEditorLanguage.ToSharedTokens(Tokens), Sql.Length);
        }

        // The reported line can be relative to a later statement in a script.
        SqlTextSpan? Match = null;
        foreach (var Token in Tokens)
        {
            if (Token.Kind != MySqlTokenKind.Comment && Sql.AsSpan(Token.Start).StartsWith(Snippet, StringComparison.Ordinal))
            {
                if (Match is not null)
                {
                    return null;
                }
                Match = new SqlTextSpan(Token.Start, Token.Length);
            }
        }
        return Match;
    }
}
