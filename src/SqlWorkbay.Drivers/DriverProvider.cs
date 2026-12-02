using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.Drivers;

internal static class DriverProvider
{
    internal static IReadOnlyList<DatabaseProvider> Create(SqlDialect EditorLanguage, Func<string, int, bool> RequiresConfirmation)
    {
        var Dialect = new SqlDialect(EditorLanguage.Tokenize, SqlDialect.CommonKeywords, [],
            DriverIdentifierQuoting.Ansi.Quote, DriverIdentifierQuoting.Ansi.QualifiedName, null,
            EditorLanguage.MayChangeSchema, Format: SqlQueryFormatter.Create(EditorLanguage.Tokenize, new(Top: true)));
        const DatabaseFeatures Features = DatabaseFeatures.Schemas | DatabaseFeatures.Views;
        return
        [
            new(DatabaseEngine.Odbc, "ODBC", 0, Dialect, "", Features,
                Request => new DriverDatabaseConnection(() => DriverConnections.CreateOdbc(Request.Secret), RequiresConfirmation),
                ConnectionStringHint: "Enter a DSN or an installed 64-bit ODBC driver and its connection settings.",
                Icon: DatabaseIcon.Connection, IsMetadataError: Error => Error is DriverConnectionException),
            new(DatabaseEngine.OleDb, "OLE DB", 0, Dialect, "", Features,
                Request => new DriverDatabaseConnection(() => DriverConnections.CreateOleDb(Request.Secret), RequiresConfirmation),
                ConnectionStringHint: "Enter an installed 64-bit OLE DB provider and its connection settings.",
                Icon: DatabaseIcon.Connection, IsMetadataError: Error => Error is DriverConnectionException)
        ];
    }
}
