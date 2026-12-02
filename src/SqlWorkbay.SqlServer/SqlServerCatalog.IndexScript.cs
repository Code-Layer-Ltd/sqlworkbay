using System.Data;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    internal async Task<string> ScriptIndexCreateAsync(DatabaseObject Table, CatalogMember Index, CancellationToken Token)
    {
        await using var Connection = SqlServerSession.CreateConnection(OptionsArgument, Table.DatabaseName);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        bool FullText = Index.Kind == CatalogMemberKind.FullTextIndex;
        var Target = await ReadIndexTargetAsync(Connection, Table, Index.Name, FullText, Token).ConfigureAwait(false);
        if (Target is null)
        {
            throw new InvalidOperationException($"The definition of index {Index.Name} is unavailable.");
        }
        if (Target.Unsupported)
        {
            throw new InvalidOperationException($"Index {Index.Name} requires a hand-written script.");
        }

        string TableName = QualifiedName(Table with { Database = null });
        string Sql;
        if (Target.IsConstraint)
        {
            var Keys = await ReadKeyScriptsAsync(Connection, Target.ObjectId, Token).ConfigureAwait(false);
            string Definition = Keys.FirstOrDefault(Key => Key.Name == Index.Name).Definition ??
                throw new InvalidOperationException($"The key constraint for index {Index.Name} is unavailable.");
            string Filegroup = Target.Filegroup is { } Space ? " ON " + QuoteIdentifier(Space) : "";
            Sql = $"ALTER TABLE {TableName} ADD {Definition}{Filegroup};";
        }
        else
        {
            var (Indexes, Unsupported) = await ReadIndexesAsync(Connection, Target.ObjectId, Token).ConfigureAwait(false);
            var Definition = Indexes.FirstOrDefault(Candidate => FullText ? Candidate.Kind == "FULLTEXT" :
                Candidate.Kind != "FULLTEXT" && Candidate.Name == Index.Name);
            if (Definition is null || Unsupported.Contains(Definition.Name))
            {
                throw new InvalidOperationException($"The definition of index {Index.Name} is unavailable or requires a hand-written script.");
            }
            Sql = SqlServerTableDesign.CreateIndex(TableName, Definition);
        }
        return TableSettings + BatchSeparator + Sql + "\n";
    }

    private static async Task<IndexScriptTarget?> ReadIndexTargetAsync(SqlConnection Connection, DatabaseObject Table, string Name,
        bool FullText, CancellationToken Token)
    {
        string IndexQuery = FullText ? """
            SELECT o.object_id, CONVERT(bit, 0), CAST(NULL AS sysname), CONVERT(bit, 1 - CONVERT(int, f.is_enabled))
            FROM sys.objects AS o JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            JOIN sys.fulltext_indexes AS f ON f.object_id = o.object_id
            JOIN sys.fulltext_catalogs AS cat ON cat.fulltext_catalog_id = f.fulltext_catalog_id
            WHERE s.name = @schema AND o.name = @name AND cat.name = @index AND o.type IN ('U','V');
            """ : """
            SELECT o.object_id, CONVERT(bit, CASE WHEN i.is_primary_key = 1 OR i.is_unique_constraint = 1 THEN 1 ELSE 0 END),
                ds.name,
                CONVERT(bit, CASE WHEN i.type NOT IN (1, 2, 4) OR i.is_disabled = 1 OR ds.type = 'PS' OR
                    EXISTS (SELECT 1 FROM sys.partitions AS p
                        WHERE p.object_id = i.object_id AND p.index_id = i.index_id AND p.data_compression <> 0)
                    THEN 1 ELSE 0 END)
            FROM sys.objects AS o JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            JOIN sys.indexes AS i ON i.object_id = o.object_id
            LEFT JOIN sys.data_spaces AS ds ON ds.data_space_id = i.data_space_id
            WHERE s.name = @schema AND o.name = @name AND i.name = @index AND o.type IN ('U','V') AND i.is_hypothetical = 0;
            """;
        await using var Command = new SqlCommand(IndexQuery, Connection) { CommandTimeout = 10 };
        AddObjectParameters(Command, Table);
        Command.Parameters.Add("@index", SqlDbType.NVarChar, 128).Value = Name;
        var Rows = await ReadCommandAsync(Command, Row =>
            new IndexScriptTarget(Row.GetInt32(0), Row.GetBoolean(1), OptionalString(Row, 2), Row.GetBoolean(3)), Token).ConfigureAwait(false);
        return Rows.SingleOrDefault();
    }

    private sealed record IndexScriptTarget(int ObjectId, bool IsConstraint, string? Filegroup, bool Unsupported);
}
