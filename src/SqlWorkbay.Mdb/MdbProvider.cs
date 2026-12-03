using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.Mdb;

internal static class MdbProvider
{
    internal static DatabaseProvider Definition { get; } = new(DatabaseEngine.Mdb, "Access MDB", 0,
        new(MdbEditorLanguage.Tokenize, MdbEditorLanguage.Keywords, MdbEditorLanguage.Functions,
            MdbStatements.QuoteIdentifier, Item => MdbStatements.QuoteIdentifier(Item.Name),
            Item => MdbStatements.SelectRows(Item, 100), _ => false, MdbEditorLanguage.FindCurrentStatement,
            SqlQueryFormatter.Create(MdbEditorLanguage.Tokenize, new(Top: true)),
            FindSyntaxError: (Sql, Token) => SqlSyntaxChecks.FindError(Sql, MdbEditorLanguage.Tokenize(Sql, Token), Token)),
        "", DatabaseFeatures.None, Request => new MdbDatabaseConnection(Request),
        FileFilter: "Access database (*.mdb)|*.mdb", Icon: DatabaseIcon.File);
}
