using SqlWorkbay.Core;
using SqlWorkbay.Drivers;
using SqlWorkbay.Providers;

namespace SqlWorkbay.OleDb;

internal static class OleDbProvider
{
    private static readonly DriverSqlLanguage Language = new(
        SchemaChangeRoutines: ["sp_rename"], DynamicSqlRoutines: ["sp_executesql"], DateLiteralDelimiter: '#');

    internal static DatabaseProvider Definition { get; } = new(DatabaseEngine.OleDb, "OLE DB", 0,
        Language.CreateDialect(), "", DatabaseFeatures.Schemas | DatabaseFeatures.Views,
        Request => new DriverDatabaseConnection(new OleDbDriver(Request.Secret), Language),
        ConnectionStringHint: "Enter an installed 64-bit OLE DB provider and its connection settings.",
        Icon: DatabaseIcon.Connection, IsMetadataError: Error => Error is DriverConnectionException);
}
