using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Data.OleDb;
using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Drivers;

public sealed class DriverCatalog(Func<DbConnection> create)
{
    private const string DefaultDatabase = "Default database";

    public Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token) =>
        ReadAsync<IReadOnlyList<string>>(connection => [GetDatabase(connection)], token);

    public Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token) =>
        ReadAsync<IReadOnlyList<DatabaseObject>>(connection =>
        {
            string? nativeDatabase = ReadDatabaseName(connection);
            ValidateDatabase(nativeDatabase, database);
            return ReadObjects(connection, database, nativeDatabase, token);
        }, token);

    public async Task<IReadOnlyList<string>> ListSchemasAsync(string database, CancellationToken token) =>
        (await ListObjectsAsync(database, token).ConfigureAwait(false)).Select(item => item.Schema)
            .Where(schema => schema.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table,
        CancellationToken token) =>
        ReadAsync<IReadOnlyList<CatalogColumn>>(connection =>
        {
            string? nativeDatabase = ReadDatabaseName(connection);
            ValidateDatabase(nativeDatabase, database);
            return ReadColumns(connection, nativeDatabase, schema, table, token);
        }, token);

    public static string GetDatabase(DbConnection connection) => ReadDatabaseName(connection) ?? DefaultDatabase;

    private static string? ReadDatabaseName(DbConnection connection)
    {
        string? database = TryRead(() => connection.Database);
        return string.IsNullOrWhiteSpace(database) ? null : database;
    }

    private static void ValidateDatabase(string? nativeDatabase, string database)
    {
        if (!string.Equals(nativeDatabase ?? DefaultDatabase, database, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Change the connection string to browse a different database.");
        }
    }

    private static DatabaseObject[] ReadObjects(DbConnection connection, string database, string? nativeDatabase, CancellationToken token)
    {
        using var tables = TryRead(() => connection is OleDbConnection oleDb
            ? oleDb.GetOleDbSchemaTable(OleDbSchemaGuid.Tables, null)
            : connection.GetSchema("Tables"));
        token.ThrowIfCancellationRequested();
        using var views = connection is OleDbConnection ? null : TryRead(() => connection.GetSchema("Views"));
        if (tables is null && views is null)
        {
            throw new NotSupportedException("The selected driver does not provide table metadata.");
        }

        var records = Rows(tables).Concat(Rows(views)).ToArray();
        string? catalog = FindCatalog(records, nativeDatabase);
        var objects = new HashSet<DatabaseObject>();
        foreach (var row in records)
        {
            token.ThrowIfCancellationRequested();
            if (Text(row, "TABLE_NAME") is not { Length: > 0 } name || !InCatalog(row, catalog))
            {
                continue;
            }

            var kind = Text(row, "TABLE_TYPE")?.Trim().ToUpperInvariant() switch
            {
                "TABLE" or "BASE TABLE" or "EXTERNAL TABLE" => DatabaseObjectKind.Table,
                "VIEW" => DatabaseObjectKind.View,
                _ => (DatabaseObjectKind?)null
            };
            if (kind is { } objectKind)
            {
                objects.Add(new DatabaseObject(Schema(row), name, objectKind, database));
            }
        }

        return objects.OrderBy(item => item.Schema, StringComparer.Ordinal).ThenBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    private static CatalogColumn[] ReadColumns(DbConnection connection, string? nativeDatabase, string? schema, string table,
        CancellationToken token)
    {
        string? restriction = string.IsNullOrEmpty(schema) ? null : schema;
        using var columns = TryRead(() => connection is OleDbConnection oleDb
            ? oleDb.GetOleDbSchemaTable(OleDbSchemaGuid.Columns, [null, restriction, table])
            : connection.GetSchema("Columns", [null, restriction, table]));
        if (columns is null)
        {
            throw new NotSupportedException("The selected driver does not provide column metadata.");
        }

        var records = Rows(columns).ToArray();
        string? catalog = FindCatalog(records, nativeDatabase);
        var matches = records.Where(row => InCatalog(row, catalog) &&
            string.Equals(Text(row, "TABLE_NAME"), table, StringComparison.OrdinalIgnoreCase) &&
            (schema is null || string.Equals(Schema(row), schema, StringComparison.OrdinalIgnoreCase))).ToArray();
        var exact = matches.Where(row => string.Equals(Text(row, "TABLE_NAME"), table, StringComparison.Ordinal) &&
            (schema is null || string.Equals(Schema(row), schema, StringComparison.Ordinal))).ToArray();
        if (exact.Length > 0)
        {
            matches = exact;
        }
        if (matches.Select(row => (Schema(row), Text(row, "TABLE_NAME"))).Distinct().Skip(1).Any())
        {
            return [];
        }

        var results = new List<(int Position, CatalogColumn Column)>();
        foreach (var row in matches)
        {
            token.ThrowIfCancellationRequested();
            if (Text(row, "COLUMN_NAME") is { Length: > 0 } name)
            {
                string definition = Text(row, "TYPE_NAME") ?? (connection is OleDbConnection &&
                    Number(row, "DATA_TYPE") is { } code && Enum.IsDefined((OleDbType)code) ? ((OleDbType)code).ToString() : "Column");
                results.Add((Number(row, "ORDINAL_POSITION") ?? int.MaxValue, new CatalogColumn(name, definition)));
            }
        }
        return results.OrderBy(item => item.Position).Select(item => item.Column).Distinct().ToArray();
    }

    private Task<T> ReadAsync<T>(Func<DbConnection, T> read, CancellationToken token) => Task.Run(() =>
    {
        using var connection = DriverConnections.Open(create, token);
        T result = read(connection);
        token.ThrowIfCancellationRequested();
        return result;
    }, token);

    private static IEnumerable<DataRow> Rows(DataTable? table) => table is null ? [] : table.Rows.Cast<DataRow>();

    private static string Schema(DataRow row) => Text(row, "TABLE_SCHEMA") ?? Text(row, "TABLE_SCHEM") ?? "";

    private static string? Catalog(DataRow row) => Text(row, "TABLE_CATALOG") ?? Text(row, "TABLE_CAT");

    private static string? FindCatalog(IEnumerable<DataRow> rows, string? nativeDatabase)
    {
        var names = rows.Select(Catalog).Where(name => !string.IsNullOrEmpty(name)).Distinct(StringComparer.Ordinal);
        if (nativeDatabase is not null && names.Contains(nativeDatabase, StringComparer.Ordinal))
        {
            return nativeDatabase;
        }
        var matches = names.Where(name => nativeDatabase is null ||
            string.Equals(name, nativeDatabase, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : nativeDatabase;
    }

    private static bool InCatalog(DataRow row, string? catalog)
    {
        string? name = Catalog(row);
        return string.IsNullOrEmpty(name) || string.Equals(catalog, name, StringComparison.Ordinal);
    }

    private static string? Text(DataRow row, string field) =>
        row.Table.Columns.Contains(field) && row[field] is string value ? value : null;

    private static int? Number(DataRow row, string field) =>
        row.Table.Columns.Contains(field) && row[field] is IConvertible and not DBNull and var value &&
        int.TryParse(value.ToString(CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)
            ? number : null;

    private static T? TryRead<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is DbException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public static DriverIdentifierQuoting GetIdentifierQuoting(DbConnection connection)
    {
        const string probe = "SqlWorkbayIdentifier";
        string? quoted = TryRead(() =>
        {
            switch (connection)
            {
                case OdbcConnection odbc:
                    using (var builder = new OdbcCommandBuilder())
                    {
                        return builder.QuoteIdentifier(probe, odbc);
                    }
                case OleDbConnection oleDb:
                    using (var builder = new OleDbCommandBuilder())
                    {
                        return builder.QuoteIdentifier(probe, oleDb);
                    }
                default:
                    return null;
            }
        });

        if (quoted == probe)
        {
            return new DriverIdentifierQuoting("", "");
        }

        int start = quoted?.IndexOf(probe, StringComparison.Ordinal) ?? -1;
        return start > 0 && quoted!.Length > start + probe.Length
            ? new DriverIdentifierQuoting(quoted[..start], quoted[(start + probe.Length)..])
            : DriverIdentifierQuoting.Ansi;
    }
}
