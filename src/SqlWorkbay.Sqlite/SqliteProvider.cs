using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.Sqlite;

internal static class SqliteProvider
{
    internal static DatabaseProvider Create(SqlDialect EditorLanguage) => new(DatabaseEngine.Sqlite, "SQLite", 0,
        new(EditorLanguage.Tokenize, [.. SqlDialect.CommonKeywords, "LIMIT", "OFFSET", "PRAGMA", "RETURNING"],
            ["AVG", "COALESCE", "COUNT", "DATE", "IFNULL", "LENGTH", "LOWER", "MAX", "MIN", "ROUND", "SQLITE_VERSION", "SUM", "UPPER"],
            SqliteStatements.QuoteIdentifier, SqliteStatements.QualifiedName,
            Item => $"SELECT * FROM {SqliteStatements.QualifiedName(Item)} LIMIT 100;",
            EditorLanguage.MayChangeSchema, SqliteStatements.FindCurrentStatement,
            SqlQueryFormatter.Create(SqliteStatements.TokenizeForFormatting, new(TreatIdentifiersAsKeywords: true))),
        "SELECT sqlite_version() AS sqlite_version;", DatabaseFeatures.Views | DatabaseFeatures.Indexes,
        Request => new SqliteDatabaseConnection(Request), FixedSchema: "main",
        FileFilter: "SQLite files (*.sqlite;*.sqlite3;*.db;*.db3)|*.sqlite;*.sqlite3;*.db;*.db3|All files (*.*)|*.*", Icon: DatabaseIcon.File);
}
