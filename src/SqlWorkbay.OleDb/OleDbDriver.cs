using System.Data;
using System.Data.Common;
using System.Data.OleDb;
using SqlWorkbay.Drivers;

namespace SqlWorkbay.OleDb;

internal sealed class OleDbDriver(string ConnectionString) : DriverAdapter
{
    internal override DbConnection CreateConnection() => new OleDbConnection(ConnectionString);

    internal override string QuoteIdentifier(DbConnection Connection, string Identifier)
    {
        using var Builder = new OleDbCommandBuilder();
        return Builder.QuoteIdentifier(Identifier, (OleDbConnection)Connection);
    }

    internal override IEnumerable<(string? State, int Code)> GetErrorCodes(DbException Error) =>
        Error is OleDbException OleDb
            ? OleDb.Errors.Cast<OleDbError>().Select(Item => ((string?)Item.SQLState, Item.NativeError))
            : [];

    internal override DataTable? ReadTables(DbConnection Connection) =>
        ((OleDbConnection)Connection).GetOleDbSchemaTable(OleDbSchemaGuid.Tables, null);

    // The Tables schema rowset also includes views.
    internal override DataTable? ReadViews(DbConnection Connection) => null;

    internal override DataTable? ReadColumns(DbConnection Connection, string? Schema, string Table) =>
        ((OleDbConnection)Connection).GetOleDbSchemaTable(OleDbSchemaGuid.Columns, [null, Schema, Table]);

    internal override string? GetColumnTypeName(int Code) =>
        Enum.IsDefined((OleDbType)Code) ? ((OleDbType)Code).ToString() : null;
}
