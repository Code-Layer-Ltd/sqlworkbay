using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Mdb;

public static class MdbStatements
{
    public static string QuoteIdentifier(string Value) => "[" + Value.Replace("]", "]]", StringComparison.Ordinal) + "]";

    public static string SelectRows(DatabaseObject Table, int RowLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RowLimit);
        return $"SELECT TOP {RowLimit.ToString(CultureInfo.InvariantCulture)} * FROM {QuoteIdentifier(Table.Name)};";
    }
}
