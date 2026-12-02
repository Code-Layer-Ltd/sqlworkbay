using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Mdb;

public static class MdbStatements
{
    public static string QuoteIdentifier(string value) => "[" + value.Replace("]", "]]", StringComparison.Ordinal) + "]";

    public static string SelectRows(DatabaseObject table, int rowLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowLimit);
        return $"SELECT TOP {rowLimit.ToString(CultureInfo.InvariantCulture)} * FROM {QuoteIdentifier(table.Name)};";
    }
}
