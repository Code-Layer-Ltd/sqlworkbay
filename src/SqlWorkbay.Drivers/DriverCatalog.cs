using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Data.OleDb;
using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Drivers;

public sealed class DriverCatalog(Func<DbConnection> Create)
{
    private const string DefaultDatabase = "Default database";

    public Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) =>
        ReadAsync<IReadOnlyList<string>>(Connection => [GetDatabase(Connection)], Token);

    public Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        ReadAsync<IReadOnlyList<DatabaseObject>>(Connection =>
        {
            string? NativeDatabase = ReadDatabaseName(Connection);
            ValidateDatabase(NativeDatabase, Database);
            return ReadObjects(Connection, Database, NativeDatabase, Token);
        }, Token);

    public async Task<IReadOnlyList<string>> ListSchemasAsync(string Database, CancellationToken Token) =>
        (await ListObjectsAsync(Database, Token).ConfigureAwait(false)).Select(Item => Item.Schema)
            .Where(Schema => Schema.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) =>
        ReadAsync<IReadOnlyList<CatalogColumn>>(Connection =>
        {
            string? NativeDatabase = ReadDatabaseName(Connection);
            ValidateDatabase(NativeDatabase, Database);
            return ReadColumns(Connection, NativeDatabase, Schema, Table, Token);
        }, Token);

    public static string GetDatabase(DbConnection Connection) => ReadDatabaseName(Connection) ?? DefaultDatabase;

    private static string? ReadDatabaseName(DbConnection Connection)
    {
        string? Database = TryRead(() => Connection.Database);
        return string.IsNullOrWhiteSpace(Database) ? null : Database;
    }

    private static void ValidateDatabase(string? NativeDatabase, string Database)
    {
        if (!string.Equals(NativeDatabase ?? DefaultDatabase, Database, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Change the connection string to browse a different database.");
        }
    }

    private static DatabaseObject[] ReadObjects(DbConnection Connection, string Database, string? NativeDatabase, CancellationToken Token)
    {
        using var Tables = TryRead(() => Connection is OleDbConnection OleDb
            ? OleDb.GetOleDbSchemaTable(OleDbSchemaGuid.Tables, null)
            : Connection.GetSchema("Tables"));
        Token.ThrowIfCancellationRequested();
        using var Views = Connection is OleDbConnection ? null : TryRead(() => Connection.GetSchema("Views"));
        if (Tables is null && Views is null)
        {
            throw new NotSupportedException("The selected driver does not provide table metadata.");
        }

        var Records = Rows(Tables).Concat(Rows(Views)).ToArray();
        string? Catalog = FindCatalog(Records, NativeDatabase);
        var Objects = new HashSet<DatabaseObject>();
        foreach (var Row in Records)
        {
            Token.ThrowIfCancellationRequested();
            if (Text(Row, "TABLE_NAME") is not { Length: > 0 } Name || !InCatalog(Row, Catalog))
            {
                continue;
            }

            var Kind = Text(Row, "TABLE_TYPE")?.Trim().ToUpperInvariant() switch
            {
                "TABLE" or "BASE TABLE" or "EXTERNAL TABLE" => DatabaseObjectKind.Table,
                "VIEW" => DatabaseObjectKind.View,
                _ => (DatabaseObjectKind?)null
            };
            if (Kind is { } ObjectKind)
            {
                Objects.Add(new DatabaseObject(Schema(Row), Name, ObjectKind, Database));
            }
        }

        return Objects.OrderBy(Item => Item.Schema, StringComparer.Ordinal).ThenBy(Item => Item.Name, StringComparer.Ordinal).ToArray();
    }

    private static CatalogColumn[] ReadColumns(DbConnection Connection, string? NativeDatabase, string? SchemaArgument, string Table,
        CancellationToken Token)
    {
        string? Restriction = string.IsNullOrEmpty(SchemaArgument) ? null : SchemaArgument;
        using var Columns = TryRead(() => Connection is OleDbConnection OleDb
            ? OleDb.GetOleDbSchemaTable(OleDbSchemaGuid.Columns, [null, Restriction, Table])
            : Connection.GetSchema("Columns", [null, Restriction, Table]));
        if (Columns is null)
        {
            throw new NotSupportedException("The selected driver does not provide column metadata.");
        }

        var Records = Rows(Columns).ToArray();
        string? Catalog = FindCatalog(Records, NativeDatabase);
        var Matches = Records.Where(Row => InCatalog(Row, Catalog) &&
            string.Equals(Text(Row, "TABLE_NAME"), Table, StringComparison.OrdinalIgnoreCase) &&
            (SchemaArgument is null || string.Equals(Schema(Row), SchemaArgument, StringComparison.OrdinalIgnoreCase))).ToArray();
        var Exact = Matches.Where(Row => string.Equals(Text(Row, "TABLE_NAME"), Table, StringComparison.Ordinal) &&
            (SchemaArgument is null || string.Equals(Schema(Row), SchemaArgument, StringComparison.Ordinal))).ToArray();
        if (Exact.Length > 0)
        {
            Matches = Exact;
        }
        if (Matches.Select(Row => (Schema(Row), Text(Row, "TABLE_NAME"))).Distinct().Skip(1).Any())
        {
            return [];
        }

        var Results = new List<(int Position, CatalogColumn Column)>();
        foreach (var Row in Matches)
        {
            Token.ThrowIfCancellationRequested();
            if (Text(Row, "COLUMN_NAME") is { Length: > 0 } Name)
            {
                string Definition = Text(Row, "TYPE_NAME") ?? (Connection is OleDbConnection &&
                    Number(Row, "DATA_TYPE") is { } Code && Enum.IsDefined((OleDbType)Code) ? ((OleDbType)Code).ToString() : "Column");
                Results.Add((Number(Row, "ORDINAL_POSITION") ?? int.MaxValue, new CatalogColumn(Name, Definition)));
            }
        }
        return Results.OrderBy(Item => Item.Position).Select(Item => Item.Column).Distinct().ToArray();
    }

    private Task<T> ReadAsync<T>(Func<DbConnection, T> Read, CancellationToken Token) => Task.Run(() =>
    {
        using var Connection = DriverConnections.Open(Create, Token);
        T Result = Read(Connection);
        Token.ThrowIfCancellationRequested();
        return Result;
    }, Token);

    private static IEnumerable<DataRow> Rows(DataTable? Table) => Table is null ? [] : Table.Rows.Cast<DataRow>();

    private static string Schema(DataRow Row) => Text(Row, "TABLE_SCHEMA") ?? Text(Row, "TABLE_SCHEM") ?? "";

    private static string? Catalog(DataRow Row) => Text(Row, "TABLE_CATALOG") ?? Text(Row, "TABLE_CAT");

    private static string? FindCatalog(IEnumerable<DataRow> Rows, string? NativeDatabase)
    {
        var Names = Rows.Select(Catalog).Where(Name => !string.IsNullOrEmpty(Name)).ToHashSet(StringComparer.Ordinal);
        if (NativeDatabase is not null && Names.Contains(NativeDatabase))
        {
            return NativeDatabase;
        }
        var Matches = Names.Where(Name => NativeDatabase is null ||
            string.Equals(Name, NativeDatabase, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return Matches.Length == 1 ? Matches[0] : NativeDatabase;
    }

    private static bool InCatalog(DataRow Row, string? CatalogArgument)
    {
        string? Name = Catalog(Row);
        return string.IsNullOrEmpty(Name) || string.Equals(CatalogArgument, Name, StringComparison.Ordinal);
    }

    private static string? Text(DataRow Row, string Field) =>
        Row.Table.Columns.Contains(Field) && Row[Field] is string Value ? Value : null;

    private static int? Number(DataRow Row, string Field) =>
        Row.Table.Columns.Contains(Field) && Row[Field] is IConvertible and not DBNull and var Value &&
        int.TryParse(Value.ToString(CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out int Number)
            ? Number : null;

    private static T? TryRead<T>(Func<T?> Read) where T : class
    {
        try
        {
            return Read();
        }
        catch (Exception Error) when (Error is DbException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public static DriverIdentifierQuoting GetIdentifierQuoting(DbConnection Connection)
    {
        const string Probe = "SqlWorkbayIdentifier";
        string? Quoted = TryRead(() =>
        {
            switch (Connection)
            {
                case OdbcConnection Odbc:
                    using (var Builder = new OdbcCommandBuilder())
                    {
                        return Builder.QuoteIdentifier(Probe, Odbc);
                    }
                case OleDbConnection OleDb:
                    using (var Builder = new OleDbCommandBuilder())
                    {
                        return Builder.QuoteIdentifier(Probe, OleDb);
                    }
                default:
                    return null;
            }
        });

        if (Quoted == Probe)
        {
            return new DriverIdentifierQuoting("", "");
        }

        int Start = Quoted?.IndexOf(Probe, StringComparison.Ordinal) ?? -1;
        return Start > 0 && Quoted!.Length > Start + Probe.Length
            ? new DriverIdentifierQuoting(Quoted[..Start], Quoted[(Start + Probe.Length)..])
            : DriverIdentifierQuoting.Ansi;
    }
}
