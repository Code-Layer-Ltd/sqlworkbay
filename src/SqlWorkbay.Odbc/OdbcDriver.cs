using System.Data.Common;
using System.Data.Odbc;
using SqlWorkbay.Drivers;

namespace SqlWorkbay.Odbc;

internal sealed class OdbcDriver(string ConnectionString) : DriverAdapter
{
    internal override DbConnection CreateConnection() => new OdbcConnection(ConnectionString);

    internal override string QuoteIdentifier(DbConnection Connection, string Identifier)
    {
        using var Builder = new OdbcCommandBuilder();
        return Builder.QuoteIdentifier(Identifier, (OdbcConnection)Connection);
    }

    internal override IEnumerable<(string? State, int Code)> GetErrorCodes(DbException Error) =>
        Error is OdbcException Odbc
            ? Odbc.Errors.Cast<OdbcError>().Select(Item => ((string?)Item.SQLState, Item.NativeError))
            : [];
}
