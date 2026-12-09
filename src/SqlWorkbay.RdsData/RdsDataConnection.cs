using Amazon;
using Amazon.RDSDataService;
using Amazon.RDSDataService.Model;
using Amazon.Runtime.CredentialManagement;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.RdsData;

internal sealed class RdsDataConnection : DatabaseConnection, IDisposable
{
    private readonly RdsDataSettings Settings;
    private readonly string Database;
    private readonly bool PostgreSql;
    private readonly SqlDialect Dialect;
    private readonly Func<string, string, bool> Confirm;
    private readonly Func<string, int, string?>? Preview;
    private readonly Lazy<IAmazonRDSDataService> Client;

    internal RdsDataConnection(ConnectionPreferences Preferences, SqlDialect Dialect, Func<string, string, bool> Confirm,
        Func<string, int, string?>? Preview = null, Func<IAmazonRDSDataService>? CreateClient = null)
    {
        if (Preferences.RdsData is not { } RdsData || !RdsData.IsValid(Preferences.Database))
        {
            throw new ArgumentException("Enter the Aurora cluster ARN, Secrets Manager secret ARN, and database name.", nameof(Preferences));
        }
        Settings = RdsData;
        Database = Preferences.Database;
        PostgreSql = Preferences.Engine == DatabaseEngine.RdsDataPostgreSql;
        this.Dialect = Dialect;
        this.Confirm = Confirm;
        this.Preview = Preview;
        Client = new(CreateClient ?? OpenClient);
    }

    private AmazonRDSDataServiceClient OpenClient()
    {
        var Config = new AmazonRDSDataServiceConfig
        {
            RegionEndpoint = RegionEndpoint.GetBySystemName(Settings.Region),
            // ExecuteStatement can commit a write before a transport failure is reported.
            MaxErrorRetry = 0
        };
        if (string.IsNullOrEmpty(Settings.AwsProfile))
        {
            return new AmazonRDSDataServiceClient(Config);
        }
        if (!new CredentialProfileStoreChain().TryGetAWSCredentials(Settings.AwsProfile, out var Credentials))
        {
            throw new InvalidOperationException($"Could not load AWS profile '{Settings.AwsProfile}'. Check your AWS configuration.");
        }
        return new AmazonRDSDataServiceClient(Credentials, Config);
    }

    internal override async Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token)
    {
        CheckDatabase(Database);
        // Resolving a profile can read local AWS configuration files.
        await Task.Run(() => Client.Value, Token).ConfigureAwait(false);
        string Sql = PostgreSql ? "SELECT current_setting('server_version'), CAST(current_database() AS text)" :
            "SELECT VERSION(), DATABASE()";
        var Result = await RunAsync(Sql, Token).ConfigureAwait(false);
        if (Result.Records is not [[{ StringValue: { Length: > 0 } Version }, { StringValue: { Length: > 0 } }]])
        {
            throw new InvalidOperationException("The Data API returned no database version. Check the engine and database in this connection.");
        }
        return new RdsDataSession(this, this.Database, Version, Dialect);
    }

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>([Database]);
    }

    internal override Task<IReadOnlyList<string>> ListSchemasAsync(string Database, CancellationToken Token) =>
        ReadCatalogAsync(Database, """
            SELECT CAST(n.nspname AS text)
            FROM pg_catalog.pg_namespace AS n
            WHERE n.nspname <> 'information_schema' AND pg_catalog.left(n.nspname, 3) <> 'pg_'
              AND pg_catalog.has_schema_privilege(n.oid, 'USAGE')
            ORDER BY n.nspname
            """, Row => Row[0].StringValue, Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token)
    {
        const string PostgreSqlObjects = """
            SELECT CAST(n.nspname AS text), CAST(c.relname AS text), c.relkind IN ('v', 'm')
            FROM pg_catalog.pg_class AS c
            JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
            WHERE n.nspname <> 'information_schema' AND pg_catalog.left(n.nspname, 3) <> 'pg_'
              AND pg_catalog.has_schema_privilege(n.oid, 'USAGE') AND c.relkind IN ('r', 'p', 'f', 'v', 'm')
            ORDER BY n.nspname, c.relname
            """;
        const string MySqlObjects = """
            SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE
            FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE IN ('BASE TABLE', 'VIEW')
            ORDER BY TABLE_NAME
            """;
        return ReadCatalogAsync(Database, PostgreSql ? PostgreSqlObjects : MySqlObjects, Row => new DatabaseObject(
            Row[0].StringValue, Row[1].StringValue,
            Row[2].BooleanValue == true || Row[2].StringValue == "VIEW" ? DatabaseObjectKind.View : DatabaseObjectKind.Table,
            Database), Token);
    }

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token)
    {
        const string PostgreSqlColumns = """
            WITH target AS (
                SELECT c.oid
                FROM pg_catalog.pg_class AS c
                JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
                WHERE c.relkind IN ('r', 'p', 'f', 'v', 'm') AND c.relname IN (:table_name, pg_catalog.lower(:table_name))
                  AND CASE WHEN CAST(:schema_name AS text) IS NULL THEN pg_catalog.pg_table_is_visible(c.oid)
                      ELSE n.nspname IN (:schema_name, pg_catalog.lower(:schema_name))
                          AND pg_catalog.has_schema_privilege(n.oid, 'USAGE')
                      END
                ORDER BY c.relname = :table_name DESC, n.nspname = :schema_name DESC
                LIMIT 1
            )
            SELECT CAST(a.attname AS text), pg_catalog.format_type(a.atttypid, a.atttypmod)
            FROM pg_catalog.pg_attribute AS a
            JOIN target ON target.oid = a.attrelid
            WHERE a.attnum > 0 AND NOT a.attisdropped
            ORDER BY a.attnum
            """;
        const string MySqlColumns = """
            SELECT COLUMN_NAME, COLUMN_TYPE
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = :table_name
            ORDER BY ORDINAL_POSITION
            """;
        var TableParameter = new SqlParameter { Name = "table_name", Value = new Field { StringValue = Table } };
        return ReadCatalogAsync(Database, PostgreSql ? PostgreSqlColumns : MySqlColumns,
            Row => new CatalogColumn(Row[0].StringValue, Row[1].StringValue), Token, PostgreSql ?
            [TableParameter, new SqlParameter { Name = "schema_name", Value = Schema is null ?
                new Field { IsNull = true } : new Field { StringValue = Schema } }] : [TableParameter]);
    }

    private async Task<IReadOnlyList<T>> ReadCatalogAsync<T>(string Database, string Sql, Func<List<Field>, T> Map,
        CancellationToken Token, List<SqlParameter>? Parameters = null)
    {
        CheckDatabase(Database);
        const int PageSize = 500;
        var Items = new List<T>();
        while (true)
        {
            var Result = await RunAsync(Sql + FormattableString.Invariant($"\nLIMIT {PageSize} OFFSET {Items.Count}"),
                Token, Parameters, IncludeMetadata: false).ConfigureAwait(false);
            if (Result.Records is not { Count: > 0 } Records)
            {
                return Items;
            }
            Items.AddRange(Records.Select(Map));
            if (Records.Count < PageSize)
            {
                return Items;
            }
        }
    }

    internal override Task<bool> RequiresConfirmationAsync(string Sql, string Version, int FirstLine) =>
        Task.Run(() => Confirm(Sql, Version));

    internal override bool SupportsQueryPreview => Preview is not null;
    internal override string? BoundedPreviewSql(string Sql, int Limit, int FirstLine) => Preview?.Invoke(Sql, Limit);

    internal Task<ExecuteStatementResponse> RunAsync(string Sql, CancellationToken Token,
        List<SqlParameter>? Parameters = null, bool IncludeMetadata = true)
    {
        Token.ThrowIfCancellationRequested();
        return Client.Value.ExecuteStatementAsync(new ExecuteStatementRequest
        {
            ResourceArn = Settings.ClusterArn,
            SecretArn = Settings.SecretArn,
            Database = Database,
            Sql = Sql,
            Parameters = Parameters,
            IncludeResultMetadata = IncludeMetadata,
            ResultSetOptions = new ResultSetOptions { DecimalReturnType = DecimalReturnType.STRING, LongReturnType = LongReturnType.STRING }
        }, Token);
    }

    private void CheckDatabase(string? Target)
    {
        if (!string.IsNullOrEmpty(Target) && !string.Equals(Target, Database, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Choose the database when opening this AWS RDS Data API connection.");
        }
    }

    public void Dispose()
    {
        if (Client.IsValueCreated)
        {
            Client.Value.Dispose();
        }
    }
}
