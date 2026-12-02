using System.Data.Common;
using System.Data.Odbc;
using System.Data.OleDb;
using System.Globalization;
using System.Runtime.InteropServices;

namespace SqlWorkbay.Drivers;

public static class DriverConnections
{
    public static DbConnection CreateOdbc(string ConnectionString) => new OdbcConnection(ConnectionString);

    public static DbConnection CreateOleDb(string ConnectionString) => new OleDbConnection(ConnectionString);

    internal static DbConnection Open(Func<DbConnection> Create, CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        DbConnection? Connection = null;
        try
        {
            Connection = Create();
            Connection.Open();
            Token.ThrowIfCancellationRequested();
            return Connection;
        }
        catch (Exception Error)
        {
            Connection?.Dispose();
            Token.ThrowIfCancellationRequested();
            if (Error is not (ArgumentException or ExternalException or InvalidOperationException or NotSupportedException))
            {
                throw;
            }

            // Providers may include connection-string data in diagnostics. Report codes without the original message.
            string Codes = Error switch
            {
                OdbcException Odbc => FormatCodes(Odbc.Errors.Cast<OdbcError>().Select(Error => ((string?)Error.SQLState, Error.NativeError))),
                OleDbException OleDb => FormatCodes(OleDb.Errors.Cast<OleDbError>().Select(Error => ((string?)Error.SQLState, Error.NativeError))),
                _ => ""
            };
            string Detail = Codes.Length == 0 ? $"0x{Error.HResult:X8}" : Codes;
            throw new DriverConnectionException(
                $"Could not open the data source ({Detail}). Check the connection string and confirm the matching 64-bit driver or provider is installed.");
        }
    }

    private static string FormatCodes(IEnumerable<(string? State, int Code)> Errors) =>
        string.Join(", ", Errors.Select(Error =>
        {
            string Code = Error.Code.ToString(CultureInfo.InvariantCulture);
            return Error.State is { Length: 5 } State && State.All(char.IsAsciiLetterOrDigit) ? $"{State}/{Code}" : Code;
        }).Distinct(StringComparer.Ordinal));
}

public sealed class DriverConnectionException(string Message) : InvalidOperationException(Message);
