using System.Data.Common;
using System.Data.Odbc;
using System.Data.OleDb;
using System.Globalization;
using System.Runtime.InteropServices;

namespace SqlWorkbay.Drivers;

public static class DriverConnections
{
    public static DbConnection CreateOdbc(string connectionString) => new OdbcConnection(connectionString);

    public static DbConnection CreateOleDb(string connectionString) => new OleDbConnection(connectionString);

    internal static DbConnection Open(Func<DbConnection> create, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DbConnection? connection = null;
        try
        {
            connection = create();
            connection.Open();
            token.ThrowIfCancellationRequested();
            return connection;
        }
        catch (Exception exception)
        {
            connection?.Dispose();
            token.ThrowIfCancellationRequested();
            if (exception is not (ArgumentException or ExternalException or InvalidOperationException or NotSupportedException))
            {
                throw;
            }

            // Providers may include connection-string data in diagnostics. Report codes without the original message.
            string codes = exception switch
            {
                OdbcException odbc => FormatCodes(odbc.Errors.Cast<OdbcError>().Select(error => ((string?)error.SQLState, error.NativeError))),
                OleDbException oleDb => FormatCodes(oleDb.Errors.Cast<OleDbError>().Select(error => ((string?)error.SQLState, error.NativeError))),
                _ => ""
            };
            string detail = codes.Length == 0 ? $"0x{exception.HResult:X8}" : codes;
            throw new DriverConnectionException(
                $"Could not open the data source ({detail}). Check the connection string and confirm the matching 64-bit driver or provider is installed.");
        }
    }

    private static string FormatCodes(IEnumerable<(string? State, int Code)> errors) =>
        string.Join(", ", errors.Select(error =>
        {
            string code = error.Code.ToString(CultureInfo.InvariantCulture);
            return error.State is { Length: 5 } state && state.All(char.IsAsciiLetterOrDigit) ? $"{state}/{code}" : code;
        }).Distinct(StringComparer.Ordinal));
}

public sealed class DriverConnectionException(string message) : InvalidOperationException(message);
