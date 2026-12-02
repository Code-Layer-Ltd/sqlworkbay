using System.Data;
using System.Data.Common;

namespace SqlWorkbay.Drivers;

internal abstract class DriverAdapter
{
    internal abstract DbConnection CreateConnection();
    internal abstract string QuoteIdentifier(DbConnection Connection, string Identifier);
    internal abstract IEnumerable<(string? State, int Code)> GetErrorCodes(DbException Error);

    internal virtual DataTable? ReadTables(DbConnection Connection) => Connection.GetSchema("Tables");
    internal virtual DataTable? ReadViews(DbConnection Connection) => Connection.GetSchema("Views");
    internal virtual DataTable? ReadColumns(DbConnection Connection, string? Schema, string Table) =>
        Connection.GetSchema("Columns", [null, Schema, Table]);

    internal virtual string? GetColumnTypeName(int Code) => null;
}
