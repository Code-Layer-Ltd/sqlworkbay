using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using Amazon;
using Amazon.RDSDataService;
using Amazon.Runtime;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.RdsData;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private const string ClusterArn = "arn:aws:rds:eu-west-1:123456789012:cluster:example";
    private const string SecretArn = "arn:aws:secretsmanager:eu-west-1:123456789012:secret:example-abc123";

    private static async Task CheckRdsDataAsync()
    {
        var Dialog = new ConnectionDialog(null, SelectedEngine: DatabaseEngine.RdsDataPostgreSql);
        Dialog.ProfileNameInput.Text = "Example Aurora";
        Dialog.RdsClusterInput.Text = ClusterArn;
        Dialog.RdsProfileInput.Text = "engineering";
        Dialog.DatabaseInput.Text = "exampledb";
        Dialog.RdsSecretInput.Text = SecretArn.Replace("eu-west-1", "eu-west-2", StringComparison.Ordinal);
        Check(Dialog.ReadRequest() is null, "The Data API dialog must validate the secret region.");
        Dialog.RdsSecretInput.Text = SecretArn;
        Check(Dialog.HostInput.Visibility == Visibility.Collapsed && Dialog.PasswordInput.Visibility == Visibility.Collapsed &&
            Dialog.RdsClusterInput.Visibility == Visibility.Visible, "Show Data API fields and hide direct database credential fields.");
        var Request = Dialog.ReadRequest() ?? throw new InvalidOperationException("The Data API dialog must accept valid settings.");
        string Json = JsonSerializer.Serialize(Request.Preferences, ConnectionPreferencesFile.JsonOptions);
        var Preferences = JsonSerializer.Deserialize<ConnectionPreferences>(Json, ConnectionPreferencesFile.JsonOptions)!;
        Check(Preferences == Request.Preferences && ConnectionPreferencesFile.IsValid(Preferences) && Request.Secret.Length == 0,
            "Data API profiles must round-trip with the AWS settings and no password.");
        Check(!WindowsCredentials.SameTarget(Preferences, Preferences with { Database = "anotherdb" }) &&
            !WindowsCredentials.SameTarget(Preferences, Preferences with { RdsData = Preferences.RdsData! with { AwsProfile = "other" } }) &&
            !WindowsCredentials.SameTarget(Preferences, Preferences with { RdsData = Preferences.RdsData! with { SecretArn = SecretArn + "-other" } }),
            "Data API connection identities must distinguish the database, secret, and AWS profile.");
        var Reopened = new ConnectionDialog(Preferences);
        Check(Reopened.RdsClusterInput.Text == ClusterArn && Reopened.RdsSecretInput.Text == SecretArn &&
            Reopened.RdsProfileInput.Text == "engineering" && Reopened.DatabaseInput.Text == "exampledb",
            "Opening a Data API profile restores its fields.");
        Reopened.Close();
        Dialog.Close();

        foreach (var Engine in new[] { DatabaseEngine.RdsDataPostgreSql, DatabaseEngine.RdsDataMySql })
        {
            bool PostgreSql = Engine == DatabaseEngine.RdsDataPostgreSql;
            var Provider = DatabaseProviders.Get(Engine);
            Check(Provider.UsesRdsData && Provider.Supports(DatabaseFeatures.Schemas) == PostgreSql,
                "The Data API connection must have the chosen engine's catalog layout.");
            using var Http = new RdsDataTestTransport();
            using var Connection = new RdsDataConnection(Preferences with { Engine = Engine }, Provider.Dialect, (_, _) => false,
                CreateClient: () => new AmazonRDSDataServiceClient("test-key", "test-token", new AmazonRDSDataServiceConfig
                {
                    RegionEndpoint = RegionEndpoint.EUWest1,
                    HttpClientFactory = new RdsDataTestClientFactory(Http),
                    MaxErrorRetry = 0
                }));
            Http.Replies.Enqueue("""{"records":[[{"stringValue":"1.0"},{"stringValue":"exampledb"}]]}""");
            await using var Session = await Connection.ConnectAsync(null, default);
            Check(Session.IsConnected && Session.CurrentDatabase == "exampledb" && Session.ServerVersion == "1.0" &&
                (await Connection.ListDatabasesAsync(default)).SequenceEqual(["exampledb"]),
                "Connecting must probe the configured database and make it available in the catalog.");
            var Connect = Http.Requests[0];
            Check(Connect.GetProperty("resourceArn").GetString() == ClusterArn &&
                Connect.GetProperty("secretArn").GetString() == SecretArn &&
                Connect.GetProperty("database").GetString() == "exampledb" &&
                Connect.GetProperty("includeResultMetadata").GetBoolean() && !Connect.TryGetProperty("schema", out _) &&
                Connect.GetProperty("sql").GetString()!.Contains(PostgreSql ? "current_database()" : "DATABASE()", StringComparison.Ordinal),
                "The connection probe must send the chosen engine's SQL and target using the Data API request.");

            if (PostgreSql)
            {
                Http.Replies.Enqueue("""{"records":[[{"stringValue":"public"}]]}""");
                Check((await Connection.ListSchemasAsync("exampledb", default)).SequenceEqual(["public"]),
                    "Aurora PostgreSQL must expose schemas.");
            }
            Http.Replies.Enqueue(PostgreSql
                ? """{"records":[[{"stringValue":"public"},{"stringValue":"v_example"},{"booleanValue":true}]]}"""
                : """{"records":[[{"stringValue":"exampledb"},{"stringValue":"v_example"},{"stringValue":"VIEW"}]]}""");
            var View = (await Connection.ListObjectsAsync("exampledb", default)).Single();
            Check(View is { Name: "v_example", Kind: DatabaseObjectKind.View, DatabaseName: "exampledb" },
                "The Data API catalog must identify views.");
            Http.Replies.Enqueue("""{"records":[[{"stringValue":"item"},{"stringValue":"integer"}]]}""");
            var Columns = await Connection.ListColumnsAsync("exampledb", View.Schema, "v_'quoted", default);
            var Catalog = Http.Requests[^1];
            Check(Columns.Single() == new CatalogColumn("item", "integer") &&
                Catalog.GetProperty("parameters")[0].GetProperty("value").GetProperty("stringValue").GetString() == "v_'quoted" &&
                !Catalog.GetProperty("sql").GetString()!.Contains("v_'quoted", StringComparison.Ordinal),
                "Catalog lookup must bind table names as parameters.");

            Http.Replies.Enqueue("""
                {"columnMetadata":[{"name":"n","label":"value"},{"name":"f","label":"value"},{"name":"z"},{"name":"b"},{"name":"a"}],
                 "records":[[{"longValue":0},{"booleanValue":false},{"isNull":true},{"blobValue":"AQI="},{"arrayValue":{"longValues":[1,2]}}]]}
                """);
            var Updates = new List<QueryUpdate>();
            var Query = await Session.ExecuteAsync("SELECT 0, FALSE, NULL, 0, 0;", Publish, default);
            var Row = Updates.OfType<RowsReceived>().Single().Rows.Single();
            Check(Query is { RowsRead: 1, ResultSetCount: 1 } &&
                Updates.OfType<ResultStarted>().Single().Columns.SequenceEqual(["value", "value", "z", "b", "a"]) &&
                Row[0] == "0" && Row[1] == "False" && Row[2] is null && Row[3] == "0x0102" && Row[4] == "[1,2]",
                "Data API results must retain aliases, duplicate headers, zero, false, null, binary values, and arrays.");
            Http.Replies.Enqueue("""{"columnMetadata":[{"name":"empty"}],"records":[]}""");
            Updates.Clear();
            Query = await Session.ExecuteAsync("SELECT 1 WHERE FALSE;", Publish, default);
            Check(Query is { RowsRead: 0, ResultSetCount: 1 } && Updates.OfType<ResultFinished>().Single().RowsRead == 0,
                "An empty Data API SELECT must still display its result grid.");
            Http.Replies.Enqueue("""{"numberOfRecordsUpdated":2}""");
            Query = await Session.ExecuteAsync("UPDATE example SET x = 1 WHERE x = 0;", Publish, default);
            Check(Query is { RowsAffected: 2, ResultSetCount: 0 }, "A Data API write must report the affected rows.");

            int Calls = Http.Requests.Count;
            try
            {
                await Session.ExecuteAsync("-- txn\nSTART TRANSACTION;", Publish, default);
                throw new InvalidOperationException("The Data API provider should reject transaction control SQL.");
            }
            catch (NotSupportedException)
            {
                Check(Http.Requests.Count == Calls, "Transaction control SQL must not reach the Data API.");
            }

            ValueTask Publish(QueryUpdate Update)
            {
                Updates.Add(Update);
                return ValueTask.CompletedTask;
            }
        }
        Console.WriteLine("PASS AWS RDS Data API connection dialog, profiles, requests, catalog, and query results");
    }

    private sealed class RdsDataTestClientFactory(RdsDataTestTransport Transport) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig ClientConfig) => new(Transport, disposeHandler: false);
        public override bool UseSDKHttpClientCaching(IClientConfig ClientConfig) => false;
        public override bool DisposeHttpClientsAfterUse(IClientConfig ClientConfig) => true;
    }

    private sealed class RdsDataTestTransport : HttpMessageHandler
    {
        internal List<JsonElement> Requests { get; } = [];
        internal Queue<string> Replies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Token)
        {
            Check(Request.Method == HttpMethod.Post && Request.RequestUri?.AbsolutePath == "/Execute",
                $"Queries must use POST /Execute. Received {Request.Method} {Request.RequestUri?.AbsolutePath}.");
            Check(Request.Headers.TryGetValues("Authorization", out var Auth) &&
                Auth.Any(Value => Value.StartsWith("AWS4-HMAC-SHA256 ", StringComparison.Ordinal)),
                "The AWS SDK must sign ExecuteStatement requests.");
            using var Json = JsonDocument.Parse(await Request.Content!.ReadAsStringAsync(Token));
            Requests.Add(Json.RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Replies.Dequeue(), Encoding.UTF8, "application/json")
            };
        }
    }
}
