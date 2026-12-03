using MySqlConnector;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;
using static SqlWorkbay.MySql.MySqlStatements;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlSession
{
    internal async Task<ResultRowDraft> PrepareRowActionAsync(IReadOnlyList<ResultColumnOrigin?> Origins,
        ResultRow? Row, ResultRowAction Action, CancellationToken Token)
    {
        var Target = ResultRowSource.Find(Origins) ?? throw new InvalidOperationException("Select results from a single table.");
        var Metadata = await ReadRowActionMetadataAsync(Target, Token).ConfigureAwait(false);
        string Table = QualifiedName(Target.Schema, Target.Table);
        string Predicate = "";
        if (Action != ResultRowAction.Insert)
        {
            var Values = ResultRowSource.ReadProjectedValues(Origins, Row!);
            var CheckColumns = Metadata.Columns.Where(Column =>
                (Column.IsSupported || Column.TypeName == "json") && Values.ContainsKey(Column.Name)).ToArray();
            ResultRowDraft.RequirePrimaryKey(Metadata.KeyNames, Values, Key => CheckColumns.Any(Column => Column.Name == Key));
            if (Action == ResultRowAction.Delete)
            {
                ResultRowDraft.RequireDeleteSnapshot(Metadata.Columns.Where(Column =>
                    !Column.Extra.Contains(" GENERATED", StringComparison.OrdinalIgnoreCase)).Select(Column => Column.Name),
                    CheckColumns.Select(Column => Column.Name).ToArray(), Metadata.KeyNames);
            }
            Predicate = string.Join(" AND ", CheckColumns.Select(Column =>
            {
                string? Value = Values[Column.Name];
                if (Column.TypeName == "json" && Value is not null)
                {
                    return $"CAST(CONVERT({QuoteIdentifier(Column.Name)} USING utf8mb4) AS BINARY) = " +
                        $"CAST({MySqlResultEdit.Literal(Column, Value)} AS BINARY)";
                }
                return MySqlResultEdit.OriginalValuePredicate(Column, Value);
            }));
        }

        var Writable = Action == ResultRowAction.Delete ? [] : Metadata.Columns.Where(Column => !Column.IsGenerated).ToArray();
        var Fields = Writable.Select(Column => new ResultRowColumn(Column.Name, Column.Type, Column.IsNullable, Column.HasDefault,
            Column.IsSupported || Column.TypeName is "json" or "enum" or "set" or "time" or "timestamp" or "year",
            Metadata.KeyNames.Contains(Column.Name))).ToArray();
        return new ResultRowDraft(Fields, Action, Inputs =>
        {
            string Sql;
            if (Action == ResultRowAction.Delete)
            {
                Sql = $"DELETE FROM {Table}\nWHERE {Predicate}\nLIMIT 1;";
            }
            else
            {
                var Columns = new List<string>();
                var Expressions = new List<string>();
                for (int Index = 0; Index < Inputs.Count; Index++)
                {
                    var Input = Inputs[Index];
                    if (Input.Mode == ResultValueMode.Default)
                    {
                        continue;
                    }
                    var Column = Writable[Index];
                    string Name = QuoteIdentifier(Column.Name);
                    Columns.Add(Name);
                    Expressions.Add(Input.Mode == ResultValueMode.Source ? Name : MySqlResultEdit.Literal(Column, Input.Value));
                }
                if (Action == ResultRowAction.Duplicate && Columns.Count == 0)
                {
                    var Identity = Metadata.Columns.FirstOrDefault(Column => Column.Extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase));
                    if (Identity is null)
                    {
                        throw new InvalidOperationException("Choose at least one column to duplicate or enter a value for.");
                    }
                    Columns.Add(QuoteIdentifier(Identity.Name));
                    Expressions.Add("NULL");
                }
                string Values = string.Join(", ", Expressions);
                Sql = $"INSERT INTO {Table} ({string.Join(", ", Columns)})\n" + (Action == ResultRowAction.Duplicate
                    ? $"SELECT {Values} FROM {Table}\nWHERE {Predicate}\nLIMIT 1;"
                    : $"VALUES ({Values});");
            }

            return new ResultRowWrite(Sql, async ApplyToken =>
            {
                var Current = await ReadRowActionMetadataAsync(Target, ApplyToken).ConfigureAwait(false);
                if (!Metadata.Columns.SequenceEqual(Current.Columns) || !Metadata.KeyNames.SequenceEqual(Current.KeyNames))
                {
                    throw new InvalidOperationException("The source table changed. Rerun the query before editing.");
                }
                await using var Command = new MySqlCommand(Sql, Connection);
                if (await Command.ExecuteNonQueryAsync(ApplyToken).ConfigureAwait(false) != 1)
                {
                    throw new InvalidOperationException("The operation affected no rows. The original row or values may have changed.");
                }
            });
        });
    }

    private async Task<ResultEditMetadata> ReadRowActionMetadataAsync(ResultColumnOrigin Target, CancellationToken Token)
    {
        await using var Table = new MySqlCommand("""
            SELECT TABLE_TYPE FROM information_schema.TABLES
            WHERE CAST(TABLE_SCHEMA AS BINARY) = CAST(@schema AS BINARY)
              AND CAST(TABLE_NAME AS BINARY) = CAST(@table AS BINARY);
            """, Connection);
        Table.Parameters.AddWithValue("@schema", Target.Schema);
        Table.Parameters.AddWithValue("@table", Target.Table);
        if (await Table.ExecuteScalarAsync(Token).ConfigureAwait(false) is not "BASE TABLE")
        {
            throw new InvalidOperationException("Row actions require an ordinary base table.");
        }
        return await ReadEditMetadataAsync(Target, Token).ConfigureAwait(false);
    }
}
