using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Configuration;
using SqlWorkbay.Core;

namespace SqlWorkbay.MongoDb;

public sealed class MongoDbCatalog : IDisposable
{
    private readonly MongoClient Client;
    private readonly string? InitialDatabase;
    private string? Version;
    private bool Disposed;

    public MongoDbCatalog(string ConnectionString)
    {
        try
        {
            var Url = new MongoUrl(ConnectionString);
            InitialDatabase = Url.DatabaseName;
            var Settings = MongoClientSettings.FromUrl(Url);
            Settings.ApplicationName ??= "SQL Workbay";
            // Each workspace connection owns its pool, even when two profiles have the same URI.
            Settings.ClusterConfigurator = ConfigureCluster;
            Client = new MongoClient(Settings);
        }
        catch (Exception Error) when (Error is ArgumentException or FormatException or MongoConfigurationException)
        {
            throw new ArgumentException("Enter a valid MongoDB connection URI (mongodb:// or mongodb+srv://).");
        }
    }

    public async Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token)
    {
        var Target = Client.GetDatabase(Database ?? InitialDatabase ?? "test");
        await Target.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: Token).ConfigureAwait(false);
        Version ??= await ReadVersionAsync(Target, Token).ConfigureAwait(false);
        return new MongoDbSession(Client, Target, Version);
    }

    public async Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token)
    {
        using var Cursor = await Client.ListDatabaseNamesAsync(new ListDatabaseNamesOptions { AuthorizedDatabases = true }, Token)
            .ConfigureAwait(false);
        var Names = await Cursor.ToListAsync(Token).ConfigureAwait(false);
        if (InitialDatabase is { } Database && !Names.Contains(Database, StringComparer.Ordinal))
        {
            Names.Add(Database);
        }
        Names.Sort(StringComparer.Ordinal);
        return Names;
    }

    public async Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token)
    {
        using var Cursor = await Client.GetDatabase(Database)
            .ListCollectionNamesAsync(new ListCollectionNamesOptions { AuthorizedCollections = true }, Token).ConfigureAwait(false);
        var Names = await Cursor.ToListAsync(Token).ConfigureAwait(false);
        return Names.Order(StringComparer.Ordinal).Select(Name => new DatabaseObject(Database, Name, DatabaseObjectKind.Collection)).ToArray();
    }

    public void Dispose()
    {
        if (!Disposed)
        {
            Disposed = true;
            var Cluster = Client.Cluster;
            Client.Dispose();
            ClusterRegistry.Instance.UnregisterAndDisposeCluster(Cluster);
        }
    }

    private static async Task<string> ReadVersionAsync(IMongoDatabase Database, CancellationToken Token)
    {
        try
        {
            var Info = await Database.RunCommandAsync<BsonDocument>(new BsonDocument("buildInfo", 1), cancellationToken: Token)
                .ConfigureAwait(false);
            return Info.GetValue("version", BsonNull.Value) is BsonString VersionValue ? VersionValue.Value : "";
        }
        catch (MongoCommandException Error) when (Error.Code is 13 or 59)
        {
            return "";
        }
    }

    private void ConfigureCluster(ClusterBuilder Builder)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
    }
}
