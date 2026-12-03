using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.Sqlite;

internal static class SqliteProvider
{
    internal static DatabaseProvider Definition { get; } = new(DatabaseEngine.Sqlite, "SQLite", 0,
        new(SqliteStatements.TokenizeSql, SqliteStatements.Keywords, SqliteStatements.Functions,
            SqliteStatements.QuoteIdentifier, SqliteStatements.QualifiedName,
            Item => $"SELECT * FROM {SqliteStatements.QualifiedName(Item)} LIMIT 100;",
            SqliteStatements.MayChangeSchema, SqliteStatements.FindCurrentStatement,
            SqlQueryFormatter.Create(SqliteStatements.TokenizeSql, new(TreatIdentifiersAsKeywords: true)),
            FindSyntaxError: (Sql, Token) => SqlSyntaxChecks.FindError(Sql,
                SqliteStatements.TokenizeSql(Sql, Token), Token, AllowUnterminatedBlockComment: true)),
        "SELECT sqlite_version() AS sqlite_version;", DatabaseFeatures.Views | DatabaseFeatures.Indexes,
        Request => new SqliteDatabaseConnection(Request), FixedSchema: "main",
        FileFilter: "SQLite files (*.sqlite;*.sqlite3;*.db;*.db3)|*.sqlite;*.sqlite3;*.db;*.db3|All files (*.*)|*.*", Icon: DatabaseIcon.File);
}
