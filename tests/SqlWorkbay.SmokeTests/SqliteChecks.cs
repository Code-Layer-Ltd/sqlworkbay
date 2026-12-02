using System.IO;
using Microsoft.Data.Sqlite;
using SqlWorkbay.Core;
using SqlWorkbay.Sqlite;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckSqliteAsync()
    {
        var fixture = Directory.CreateTempSubdirectory("sqlworkbay-sqlite-");
        try
        {
            string path = WriteSqliteFixture(fixture.FullName);
            var catalog = new SqliteCatalog(path);
            string database = (await catalog.ListDatabasesAsync(default)).Single();
            var objects = await catalog.ListObjectsAsync(database, default);
            var table = objects.Single(item => item.Kind == DatabaseObjectKind.Table);
            var view = objects.Single(item => item.Kind == DatabaseObjectKind.View);
            var columns = await catalog.ListColumnsAsync(database, table.Schema, table.Name, default);
            Check(database == Path.GetFileName(path) && table.DatabaseName == database && table.Schema == "main" &&
                SqliteStatements.QualifiedName(table) == "\"main\".\"Order \"\"Items\"" && view.Name == "Recent orders" &&
                columns.Select(column => column.Name).SequenceEqual(["Id", "Label", "Payload", "Label length"]) &&
                columns[2].Definition == "BLOB" &&
                (await catalog.ListColumnsAsync(database, view.Schema, view.Name, default)).Single().Name == "Label",
                "SQLite must expose qualified file tables, views, and typed columns, including generated columns.");

            await using var session = await catalog.ConnectAsync(database, default);
            Check(session.IsConnected && session.CurrentDatabase == database && session.ServerVersion.Length > 0,
                "SQLite must report the attached file and SQLite library version.");
            string qualified = SqliteStatements.QualifiedName(table);
            var updates = new List<QueryUpdate>();
            var result = await session.ExecuteAsync($"SELECT Label, Payload FROM {qualified} ORDER BY Id;", CollectAsync,
                default, defaultSelectLimit: 1);
            var row = updates.OfType<RowsReceived>().SelectMany(batch => batch.Rows).Single();
            Check(result.RowsRead == 2 && result.RowsRetained == 1 && !result.PreviewLimited &&
                row[0] == "first; item" && row[1] == "0xDEADBEEF",
                "SQLite must stream text and BLOB values and retain only the configured preview rows.");

            updates.Clear();
            var batchResult = await session.ExecuteAsync($$"""
                CREATE TRIGGER set_label AFTER INSERT ON {{SqliteStatements.QuoteIdentifier(table.Name)}}
                BEGIN
                    UPDATE {{SqliteStatements.QuoteIdentifier(table.Name)}} SET Label = 'new; item' WHERE Id = NEW.Id;
                END;
                INSERT INTO {{qualified}} (Label) VALUES ('third');
                SELECT Label FROM {{qualified}} WHERE Id = 3;
                SELECT 4, zeroblob(150)
                """, CollectAsync, default);
            var batchRows = updates.OfType<RowsReceived>().SelectMany(batch => batch.Rows).ToArray();
            Check(batchResult.ResultSetCount == 2 && batchResult.RowsAffected == 1 && batchResult.PreviewLimited &&
                batchRows.Select(value => value[0]).SequenceEqual(["new; item", "4"]) &&
                batchRows[1][1] == "0x" + new string('0', 256) + "…" && batchRows[1].IsTruncated(1),
                "SQLite must keep triggers and literal semicolons intact in batches and format computed BLOBs.");

            using var cancel = new CancellationTokenSource();
            await ExpectAsync<OperationCanceledException>(() => session.ExecuteAsync($"SELECT * FROM {qualified}; DELETE FROM {qualified};",
                _ =>
                {
                    cancel.Cancel();
                    return ValueTask.CompletedTask;
                }, cancel.Token));

            using var runningCancel = new CancellationTokenSource();
            await ExpectAsync<OperationCanceledException>(() => session.ExecuteAsync("""
                SELECT 1;
                WITH RECURSIVE ticks(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM ticks WHERE n < 100000000)
                SELECT sum(n) FROM ticks;
                """, update =>
                {
                    if (update is ResultFinished)
                    {
                        runningCancel.CancelAfter(TimeSpan.FromMilliseconds(100));
                    }
                    return ValueTask.CompletedTask;
                }, runningCancel.Token).WaitAsync(TimeSpan.FromSeconds(5)));

            updates.Clear();
            await session.ExecuteAsync($"SELECT count(*) FROM {qualified};", CollectAsync, default);
            Check(updates.OfType<RowsReceived>().SelectMany(batch => batch.Rows).Single()[0] == "3",
                "Cancelling a SQLite batch must skip pending writes and leave the session usable.");

            string missingPath = Path.Combine(fixture.FullName, "missing.sqlite");
            await ExpectAsync<SqliteException>(() => new SqliteCatalog(missingPath).ConnectAsync(null, default));
            Check(!File.Exists(missingPath), "Opening a missing SQLite file must leave the path absent.");
            string invalidPath = Path.Combine(fixture.FullName, "invalid.sqlite");
            File.WriteAllText(invalidPath, "This file does not contain a SQLite database.");
            await ExpectAsync<SqliteException>(() => new SqliteCatalog(invalidPath).ConnectAsync(null, default));
            Console.WriteLine("PASS SQLite file validation, catalog, quoted identifiers, query batches, results, and cancellation");

            ValueTask CollectAsync(QueryUpdate update)
            {
                updates.Add(update);
                return ValueTask.CompletedTask;
            }
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }

    internal static string WriteSqliteFixture(string directory)
    {
        string path = Path.Combine(directory, "orders; sample.sqlite");
        var options = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        using var connection = new SqliteConnection(options.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE "Order ""Items" (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Label TEXT,
                Payload BLOB,
                "Label length" INTEGER GENERATED ALWAYS AS (length(Label))
            );
            INSERT INTO "Order ""Items" (Label, Payload) VALUES ('first; item', X'DEADBEEF'), ('second item', NULL);
            CREATE INDEX "Lookup by label" ON "Order ""Items" (Label);
            CREATE VIEW "Recent orders" AS SELECT Label FROM "Order ""Items";
            """;
        command.ExecuteNonQuery();
        return path;
    }
}
