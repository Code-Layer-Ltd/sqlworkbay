using System.IO;
using System.Windows.Controls;
using MongoDB.Bson;
using MongoDB.Driver;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MongoDb;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckMongoDbAsync()
    {
        string Uri = Environment.GetEnvironmentVariable("SQLWORKBAY_MONGODB_TEST_URI") ??
            throw new InvalidOperationException("Set SQLWORKBAY_MONGODB_TEST_URI to a disposable MongoDB server URI.");
        using var Timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var Token = Timeout.Token;
        var Url = new MongoUrlBuilder(Uri);
        string Database = "sqlworkbay_" + Guid.NewGuid().ToString("N");
        string OtherDatabase = Database + "_other";
        const string Collection = "Orders \"2026\"";
        if (Url.Username is not null)
        {
            Url.AuthenticationSource ??= Url.DatabaseName ?? "admin";
        }
        Url.DatabaseName = Database;
        string ConnectionUri = Url.ToString();
        using var Client = new MongoClient(Uri);
        var Target = Client.GetDatabase(Database);
        var Orders = Target.GetCollection<BsonDocument>(Collection);
        var Id = ObjectId.GenerateNewId();
        try
        {
            await Orders.InsertManyAsync(Enumerable.Range(0, 105).Select(Index => new BsonDocument
            {
                { "_id", Index == 0 ? Id : ObjectId.GenerateNewId() },
                { "number", Index },
                { "nested", new BsonDocument("in stock", true) }
            }), cancellationToken: Token);
            await Target.GetCollection<BsonDocument>("large").InsertOneAsync(new BsonDocument("text", new string('x', 70_000)),
                cancellationToken: Token);
            await Client.GetDatabase(OtherDatabase).GetCollection<BsonDocument>(Collection)
                .InsertOneAsync(new BsonDocument("other", true), cancellationToken: Token);

            using var Catalog = new MongoDbCatalog(ConnectionUri);
            await using var Session = await Catalog.ConnectAsync(null, Token);
            Check(Session.CurrentDatabase == Database && Session.ServerVersion.Length > 0 &&
                (await Catalog.ListDatabasesAsync(Token)).Contains(OtherDatabase, StringComparer.Ordinal),
                "MongoDB must connect to the URI database and list accessible databases.");
            Check((await Catalog.ListObjectsAsync(Database, Token)).Contains(new(Database, Collection, DatabaseObjectKind.Collection)),
                "MongoDB must list collection names as collection objects.");

            string Quoted = MongoDbQuery.Quote(Collection);
            string Find = $$$"""{"find": {{{Quoted}}}, "filter": {"number": {"$gte": 0}}, "sort": {"number": 1}}""";
            var (Capped, CappedUpdates) = await ExecuteAsync(Session, Find, Token, DefaultSelectLimit: 2);
            Check(Capped.RowsRead == 2 && CappedUpdates.OfType<QueryWarning>().Any() &&
                CappedUpdates.OfType<ResultStarted>().Single().Columns.SequenceEqual(["Document"]),
                "Find must apply the default document limit and publish one document column.");
            var (Preview, Batches) = await ExecuteAsync(Session, MongoDbQuery.Preview(Collection), Token, DefaultSelectLimit: 2);
            Check(Preview.RowsRead == 100 && Batches.OfType<RowsReceived>().Count() > 1,
                "Collection previews must override the default limit and stream multiple cursor batches.");

            string Filter = $$$"""{"find": {{{Quoted}}}, "filter": {"_id": {"$oid": "{{{Id}}}"}}, "projection": {"number": 0}}""";
            var (_, Filtered) = await ExecuteAsync(Session, Filter, Token);
            var Document = BsonDocument.Parse(Filtered.OfType<RowsReceived>().Single().Rows.Single()[0]);
            Check(Document["_id"].AsObjectId == Id && Document["nested"]["in stock"].AsBoolean && !Document.Contains("number"),
                "Extended JSON filters and results must preserve ObjectId and nested document types.");

            string Aggregate = $$$$"""
                {"aggregate": {{{{Quoted}}}}, "pipeline": [{"$match": {"number": {"$gte": 100}}}, {"$sort": {"number": 1}}, {"$limit": 4}]}
                """;
            var (Aggregated, _) = await ExecuteAsync(Session, Aggregate, Token, DefaultSelectLimit: 2);
            Check(Aggregated.RowsRead == 4, "A final aggregation limit must override the default preview limit.");

            var (Large, LargeUpdates) = await ExecuteAsync(Session, MongoDbQuery.Preview("large"), Token);
            Check(Large.PreviewLimited && LargeUpdates.OfType<RowsReceived>().Single().Rows.Single().IsTruncated(0),
                "Large documents must report shortened results.");
            await ExpectAsync<FormatException>(() => ExecuteAsync(Session, """{"insert": "orders", "documents": [{}]}""", Token));
            await ExpectAsync<FormatException>(() => ExecuteAsync(Session,
                $$"""{"aggregate": {{Quoted}}, "pipeline": [{"$out": "must_not_write"}]}""", Token));
            await ExpectAsync<FormatException>(() => ExecuteAsync(Session,
                $$"""{"aggregate": {{Quoted}}, "pipeline": [{"$merge": "must_not_write"}]}""", Token));
            await ExpectAsync<FormatException>(() => ExecuteAsync(Session, Find + " {}", Token));
            using var Cancelled = new CancellationTokenSource();
            await Cancelled.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => ExecuteAsync(Session, Find, Cancelled.Token));

            await Session.ChangeDatabaseAsync(OtherDatabase, Token);
            await using (var Independent = await Catalog.ConnectAsync(Database, Token))
            {
                var (Switched, _) = await ExecuteAsync(Session, Find, Token);
                Check(Session.CurrentDatabase == OtherDatabase && Independent.CurrentDatabase == Database && Switched.RowsRead == 0,
                    "Changing the database must affect only its own query tab.");
            }
            Console.WriteLine($"PASS MongoDB {Session.ServerVersion} metadata, BSON queries, streaming, preview limits, read-only validation, and database switching");
            await WindowChecks.CheckMongoDbWindowAsync(ConnectionUri, Database, OtherDatabase, Collection);
        }
        finally
        {
            await Client.DropDatabaseAsync(Database);
            await Client.DropDatabaseAsync(OtherDatabase);
        }
    }
}

internal static partial class WindowChecks
{
    internal static async Task CheckMongoDbWindowAsync(string Uri, string Database, string OtherDatabase, string Collection)
    {
        var DirectoryPath = Directory.CreateTempSubdirectory("sqlworkbay-mongodb-window-");
        var Window = CreateWindow(Path.Combine(DirectoryPath.FullName, "connection.json"));
        try
        {
            Window.Show();
            await OpenConnectDialogAsync(Window, Dialog =>
            {
                Dialog.EngineInput.SelectedItem = DatabaseProviders.Get(DatabaseEngine.MongoDb);
                Dialog.ConnectionStringInput.Password = Uri;
                Click(Dialog.SubmitButton);
            });
            var Query = GetActiveQuery(Window);
            await WaitUntilAsync(() => Query.Server?.Engine == DatabaseEngine.MongoDb &&
                MainWindow.ExecuteQueryCommand.CanExecute(null, Window), "MongoDB did not connect through the workspace.");
            Program.Check(Query.Database == Database && !MainWindow.FormatSqlCommand.CanExecute(null, Window) &&
                !MainWindow.RunCurrentStatementCommand.CanExecute(null, Window),
                "MongoDB should select the URI database and disable SQL-only editor commands.");

            var Tree = Find<TreeView>(Window, "ObjectTree");
            var Root = GetChildContainer(Window, Tree, 0);
            var Databases = GetChildContainer(Window, Root, 0);
            var DatabaseNode = FindDatabase(Window, Databases, OtherDatabase);
            DatabaseNode.IsExpanded = true;
            await WaitUntilAsync(() => DatabaseNode.DataContext is ExplorerNode { NeedsLoad: false },
                "MongoDB collections did not load in Object Explorer.");
            var Collections = GetChildContainer(Window, DatabaseNode, 0);
            Program.Check(Collections.DataContext is ExplorerNode { Name: "Collections" }, "MongoDB should label its collections.");
            Collections.IsExpanded = true;
            var CollectionNode = GetChildContainer(Window, Collections, 0);
            var Row = GetNodeRow(Window, CollectionNode);
            var Menu = Row.ContextMenu!;
            var Action = Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Tag, "TablePreview"));
            await ClickContextActionAsync(Window, Row, Menu, Menu.Items.IndexOf(Action));
            var Preview = GetActiveQuery(Window);
            await WaitUntilAsync(() => Preview.Operation is null && Preview.HasResults, "The collection preview did not reach the grid.");
            var Result = (ResultView)GetResultTabs(Preview).Single().Tag;
            Program.Check(Equals(Action.Header, "Preview _100 Documents") && Preview.Database == OtherDatabase &&
                Query.Database == Database && Preview.Editor.Text == MongoDbQuery.Preview(Collection) &&
                Result.FirstPage.Count == 1 && BsonDocument.Parse(Result.FirstPage[0][0])["other"].AsBoolean,
                "Collection preview must run in a new tab against the collection's database.");

            string PathValue = Path.Combine(DirectoryPath.FullName, "preview.mongo.json");
            await Window.SaveQueryFileAsync(Preview, PathValue);
            string Copy = Path.Combine(DirectoryPath.FullName, "copied.mongo.json");
            File.Copy(PathValue, Copy);
            await Window.OpenQueryFilesAsync([Copy]);
            var Reopened = GetActiveQuery(Window);
            Program.Check(Reopened != Preview && Reopened.Server == Preview.Server && Reopened.Editor.Text == Preview.Editor.Text &&
                Reopened.Database == OtherDatabase, "MongoDB query files must reopen with the active MongoDB context.");
        }
        finally
        {
            if (Window.IsVisible)
            {
                await CloseAsync(Window);
            }
            DirectoryPath.Delete(recursive: true);
        }
        Console.WriteLine("PASS MongoDB connection picker, collection preview in a second database, query files, and result grid");
    }
}
