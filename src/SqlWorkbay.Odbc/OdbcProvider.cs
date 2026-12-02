using SqlWorkbay.Core;
using SqlWorkbay.Drivers;
using SqlWorkbay.Providers;

namespace SqlWorkbay.Odbc;

internal static class OdbcProvider
{
    private static readonly DriverSqlLanguage Language = new(
        BraceEscapeKeywords: ["D", "T", "TS", "FN", "OJ", "GUID", "INTERVAL"],
        SchemaChangeRoutines: ["sp_rename"], DynamicSqlRoutines: ["sp_executesql"], DateLiteralDelimiter: '#');

    internal static DatabaseProvider Definition { get; } = new(DatabaseEngine.Odbc, "ODBC", 0,
        Language.CreateDialect(), "", DatabaseFeatures.Schemas | DatabaseFeatures.Views,
        Request => new DriverDatabaseConnection(new OdbcDriver(Request.Secret), Language),
        ConnectionStringHint: "Enter a DSN or an installed 64-bit ODBC driver and its connection settings.",
        Icon: DatabaseIcon.Connection, IsMetadataError: Error => Error is DriverConnectionException);
}
