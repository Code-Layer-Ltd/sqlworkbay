using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;
using SqlWorkbay.Core;

namespace SqlWorkbay.MongoDb;

internal sealed class MongoDbSession(MongoClient Client, IMongoDatabase Database, string Version) : IDatabaseSession
{
    private const int DocumentTextLimit = 64 * 1024;
    private static readonly JsonWriterSettings JsonSettings = new() { OutputMode = JsonOutputMode.CanonicalExtendedJson };
    private IMongoDatabase Target = Database;

    public string ServerVersion => Version;
    public string CurrentDatabase => Target.DatabaseNamespace.DatabaseName;
    public bool IsConnected { get; private set; } = true;

    public Task ChangeDatabaseAsync(string Database, CancellationToken Token)
    {
        ObjectDisposedException.ThrowIf(!IsConnected, this);
        Token.ThrowIfCancellationRequested();
        Target = Client.GetDatabase(Database);
        return Task.CompletedTask;
    }

    public async Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish, CancellationToken Token,
        int? DefaultSelectLimit = null)
    {
        ObjectDisposedException.ThrowIf(!IsConnected, this);
        Token.ThrowIfCancellationRequested();
        var (Results, PreviewLimit) = await MongoDbQuery.OpenCursorAsync(Target, Sql, DefaultSelectLimit, Token).ConfigureAwait(false);
        using var Cursor = Results;
        await Publish(new ResultStarted(["Document"])).ConfigureAwait(false);
        long Count = 0;
        bool Shortened = false;
        while (await Cursor.MoveNextAsync(Token).ConfigureAwait(false))
        {
            var Rows = new List<ResultRow>();
            foreach (var Document in Cursor.Current)
            {
                Token.ThrowIfCancellationRequested();
                string Text = Document.ToJson(JsonSettings);
                bool Truncated = Text.Length > DocumentTextLimit;
                if (Truncated)
                {
                    int Length = char.IsHighSurrogate(Text[DocumentTextLimit - 1]) ? DocumentTextLimit - 1 : DocumentTextLimit;
                    Text = Text[..Length] + "…";
                    Shortened = true;
                }
                Rows.Add(new ResultRow([Text], Truncated ? [true] : null));
            }
            if (Rows.Count > 0)
            {
                Count += Rows.Count;
                await Publish(new RowsReceived(Rows)).ConfigureAwait(false);
            }
        }
        if (Count == PreviewLimit)
        {
            await Publish(new QueryWarning($"Reached the {Count:N0}-document preview limit. Specify a find limit or end the pipeline with $limit to override it."))
                .ConfigureAwait(false);
        }
        await Publish(new ResultFinished(Count, Shortened)).ConfigureAwait(false);
        return new QuerySummary(Count, 1, null, Shortened);
    }

    public ValueTask DisposeAsync()
    {
        IsConnected = false;
        return ValueTask.CompletedTask;
    }
}
