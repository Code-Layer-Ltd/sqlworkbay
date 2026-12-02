using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MongoDb;

internal static class MongoDbProvider
{
    internal static DatabaseProvider Definition { get; } = new(DatabaseEngine.MongoDb, "MongoDB", 0,
        new((_, _) => [], [], [], MongoDbQuery.Quote, Item => MongoDbQuery.Quote(Item.Name),
            Item => MongoDbQuery.Preview(Item.Name), _ => false),
        MongoDbQuery.Preview("collection"), DatabaseFeatures.None, Request => new MongoDbDatabaseConnection(Request),
        ConnectionStringHint: "Enter a mongodb:// or mongodb+srv:// URI. Include the database name in the URI to select it.",
        SupportsSqlCompletion: false, QueryFile: new("MongoDB queries", ".mongo.json"),
        ConnectionStringLabel: "Connection _URI", ConnectionStringTargetName: "MongoDB connection",
        ObjectFolderName: "Collections", PrimaryObjectKind: DatabaseObjectKind.Collection, PreviewLabel: "Preview _100 Documents",
        PreviewRequiresActiveDatabase: true, SupportsSyntaxHighlighting: false,
        PreviewLimitHelp: "MongoDB applies the limit to queries without an explicit limit.");
}
