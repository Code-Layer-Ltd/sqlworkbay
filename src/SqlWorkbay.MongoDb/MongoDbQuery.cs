using MongoDB.Bson;
using MongoDB.Driver;

namespace SqlWorkbay.MongoDb;

public static class MongoDbQuery
{
    private const int BatchSize = 32;

    public static string Quote(string Name) => new BsonString(Name).ToJson();
    public static string Preview(string Collection) => $$"""{"find": {{Quote(Collection)}}, "filter": {}, "limit": 100}""";

    internal static async Task<(IAsyncCursor<BsonDocument> Cursor, int? PreviewLimit)> OpenCursorAsync(
        IMongoDatabase Database, string Text, int? DefaultLimit, CancellationToken Token)
    {
        var Query = Parse(Text);
        if (Query.ElementCount == 0 || Query.GetElement(0) is not
            { Name: "find" or "aggregate", Value: BsonString { Value.Length: > 0 } Collection })
        {
            throw new FormatException("Start the query with find or aggregate and a collection name.");
        }

        var Target = Database.GetCollection<BsonDocument>(Collection.Value);
        int? PreviewLimit = DefaultLimit is > 0 ? DefaultLimit : null;
        if (Query.GetElement(0).Name == "find")
        {
            ValidateFields(Query, "find", "filter", "projection", "sort", "skip", "limit");
            int? Limit = ReadInteger(Query, "limit", 1);
            var Options = new FindOptions<BsonDocument>
            {
                BatchSize = BatchSize,
                Limit = Limit ?? PreviewLimit,
                Skip = ReadInteger(Query, "skip", 0)
            };
            if (ReadDocument(Query, "projection") is { } Projection)
            {
                Options.Projection = Projection;
            }
            if (ReadDocument(Query, "sort") is { } Sort)
            {
                Options.Sort = Sort;
            }
            var Cursor = await Target.FindAsync(ReadDocument(Query, "filter") ?? new BsonDocument(), Options, Token)
                .ConfigureAwait(false);
            return (Cursor, Limit is null ? PreviewLimit : null);
        }

        ValidateFields(Query, "aggregate", "pipeline");
        if (Query.GetValue("pipeline", BsonNull.Value) is not BsonArray Pipeline)
        {
            throw new FormatException("Supply an array of stages in the aggregate query's pipeline field.");
        }

        var Stages = new List<BsonDocument>();
        foreach (var Stage in Pipeline)
        {
            if (Stage is not BsonDocument { ElementCount: 1 } Document)
            {
                throw new FormatException("Each aggregation stage must be an object with one field.");
            }
            if (Document.GetElement(0).Name is "$out" or "$merge")
            {
                throw new FormatException("MongoDB queries are read-only. Remove the $out or $merge stage.");
            }
            Stages.Add(Document);
        }

        if (Stages.LastOrDefault()?.Contains("$limit") == true)
        {
            PreviewLimit = null;
        }
        if (PreviewLimit is int Maximum)
        {
            Stages.Add(new BsonDocument("$limit", Maximum));
        }
        PipelineDefinition<BsonDocument, BsonDocument> Definition = Stages;
        var Results = await Target.AggregateAsync(Definition, new AggregateOptions { BatchSize = BatchSize }, Token).ConfigureAwait(false);
        return (Results, PreviewLimit);
    }

    private static BsonDocument Parse(string Text)
    {
        try
        {
            return BsonDocument.Parse(Text);
        }
        catch (Exception Error) when (Error is FormatException or ArgumentException or BsonSerializationException)
        {
            throw new FormatException("Enter one MongoDB Extended JSON object.", Error);
        }
    }

    private static void ValidateFields(BsonDocument Query, params string[] Allowed)
    {
        if (Query.Names.FirstOrDefault(Name => !Allowed.Contains(Name, StringComparer.Ordinal)) is { } Field)
        {
            throw new FormatException($"The {Query.GetElement(0).Name} query does not support the '{Field}' field.");
        }
    }

    private static BsonDocument? ReadDocument(BsonDocument Query, string Field) => !Query.TryGetValue(Field, out var Value) ? null :
        Value is BsonDocument Document ? Document : throw new FormatException($"The '{Field}' field must be an object.");

    private static int? ReadInteger(BsonDocument Query, string Field, int Minimum)
    {
        if (!Query.TryGetValue(Field, out var Value))
        {
            return null;
        }

        if (Value.IsInt32 || Value.IsInt64)
        {
            long Number = Value.ToInt64();
            if (Number >= Minimum && Number <= int.MaxValue)
            {
                return (int)Number;
            }
        }
        throw new FormatException($"The '{Field}' field must be an integer between {Minimum} and {int.MaxValue}.");
    }
}
