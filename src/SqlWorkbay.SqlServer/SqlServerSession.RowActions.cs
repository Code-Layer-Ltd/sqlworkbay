using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerSession
{
    internal async Task<ResultRowDraft> PrepareRowActionAsync(IReadOnlyList<ResultColumnOrigin?> Origins,
        ResultRow? Row, ResultRowAction Action, CancellationToken Token)
    {
        if (ResultRowSource.Find(Origins) is not { Database: { } Database } Target)
        {
            throw new InvalidOperationException("Select results from a single table.");
        }

        var Table = new DatabaseObject(Target.Schema, Target.Table, DatabaseObjectKind.Table, Database);
        string TriggerEvent = Action == ResultRowAction.Delete ? "DELETE" : "INSERT";
        var Metadata = await ReadEditMetadataAsync(Table, Token, TriggerEvent).ConfigureAwait(false);
        if (Metadata.Count == 0)
        {
            throw new InvalidOperationException("Row actions require a visible base table without an applicable INSTEAD OF trigger.");
        }
        string Qualified = QualifiedName(Table);
        var Values = Row is null ? [] : ResultRowSource.ReadProjectedValues(Origins, Row);
        var Checks = Metadata.Where(Column => (SqlServerResultEdit.IsSupported(Column) ||
            (!Column.UserDefined && !Column.Encrypted && Column.Type is "json" or "xml")) &&
            Values.ContainsKey(Column.Name)).ToArray();
        if (Action != ResultRowAction.Insert)
        {
            var Keys = Metadata.Where(Column => Column.KeyOrdinal > 0).Select(Column => Column.Name).ToArray();
            ResultRowDraft.RequirePrimaryKey(Keys, Values, Key => Checks.Any(Column => Column.Name == Key));
            if (Action == ResultRowAction.Delete)
            {
                if (Checks.Any(Column => Column.Type is "timestamp" or "rowversion" && Values[Column.Name] is not null))
                {
                    Checks = Checks.Where(Column => Column.KeyOrdinal > 0 || Column.Type is "timestamp" or "rowversion").ToArray();
                }
                else
                {
                    ResultRowDraft.RequireDeleteSnapshot(Metadata.Where(Column => !Column.Computed).Select(Column => Column.Name),
                        Checks.Select(Column => Column.Name).ToArray(), Keys);
                }
            }
        }

        var Writable = Action == ResultRowAction.Delete ? [] : Metadata.Where(Column => Column is
            { Identity: false, Computed: false, Generated: 0, Hidden: false, Encrypted: false, Type: not ("timestamp" or "rowversion") }).ToArray();
        var Fields = Writable.Select(Column => new ResultRowColumn(Column.Name, Column.TypeDeclaration, Column.Nullable,
            Column.DefaultExpression is not null, SqlServerResultEdit.IsSupported(Column) || Column.Type is "json" or "xml",
            Column.KeyOrdinal > 0)).ToArray();
        return new ResultRowDraft(Fields, Action, Inputs =>
        {
            var Parameters = new List<EditParameter>();
            string Predicate = string.Join(" AND ", Checks.Select(Column =>
            {
                string Name = QuoteIdentifier(Column.Name);
                if (Values[Column.Name] is not { } Value)
                {
                    return $"{Name} IS NULL";
                }
                string Parameter = AddParameter(Column, Value);
                if (Column.Type is "json" or "xml")
                {
                    return $"CONVERT(varbinary(max), CONVERT(nvarchar(max), {Name})) = " +
                        $"CONVERT(varbinary(max), CONVERT(nvarchar(max), {Parameter}))";
                }
                return Column.Type is "char" or "varchar" or "nchar" or "nvarchar"
                    ? $"DATALENGTH(CONVERT(nvarchar(max), {Name})) = DATALENGTH({Parameter}) AND " +
                      $"CONVERT(varbinary(max), CONVERT(nvarchar(max), {Name})) = CONVERT(varbinary(max), {Parameter})"
                    : $"{Name} = {Parameter}";
            }));

            const string Affected = "OUTPUT CONVERT(bit, 1) INTO @SqlWorkbayAffected";
            string Write;
            if (Action == ResultRowAction.Delete)
            {
                Write = $"DELETE FROM {Qualified}\n{Affected}\nWHERE {Predicate};";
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
                    Expressions.Add(Input.Mode == ResultValueMode.Source ? Name : AddParameter(Column, Input.Value));
                }
                string Names = Columns.Count == 0 ? "" : $" ({string.Join(", ", Columns)})";
                string RowValues = string.Join(", ", Expressions);
                string Source = Columns.Count == 0 ? "DEFAULT VALUES" : Action == ResultRowAction.Duplicate
                    ? $"SELECT {RowValues} FROM {Qualified}\nWHERE {Predicate}" : $"VALUES ({RowValues})";
                string Guard = Action == ResultRowAction.Duplicate && Columns.Count == 0
                    ? $"IF EXISTS (SELECT 1 FROM {Qualified} WHERE {Predicate})\n" : "";
                Write = $"{Guard}INSERT INTO {Qualified}{Names}\n{Affected}\n{Source};";
            }

            string Batch = "DECLARE @SqlWorkbayAffected table (value bit NOT NULL);\n" + Write;
            string Preview = string.Join("\n", Parameters.Select(Parameter => Parameter.Declaration).Append(Batch)) +
                "\nIF (SELECT COUNT_BIG(*) FROM @SqlWorkbayAffected) <> 1 THROW 51000, 'The operation did not affect exactly one row.', 1;";
            return new ResultRowWrite(Preview, async ApplyToken =>
            {
                var Current = await ReadEditMetadataAsync(Table, ApplyToken, TriggerEvent).ConfigureAwait(false);
                if (!Metadata.SequenceEqual(Current))
                {
                    throw new InvalidOperationException("The source table changed. Rerun the query before editing.");
                }
                string Nonce = Guid.NewGuid().ToString("N");
                await using var Command = new SqlCommand(Batch +
                    $"\nSELECT N'{Nonce}' AS [__sqlworkbay_edit], COUNT_BIG(*) FROM @SqlWorkbayAffected;", Connection);
                foreach (var Parameter in Parameters)
                {
                    Command.Parameters.Add(Parameter.MakeParameter());
                }
                if (await ReadAffectedAsync(Command, Nonce, ApplyToken).ConfigureAwait(false) != 1)
                {
                    throw new InvalidOperationException("The operation could not verify one affected row. Rerun the query and verify the row.");
                }
            });

            string AddParameter(SqlServerColumn Column, string? Value)
            {
                var Parameter = EditParameter.Create($"@p{Parameters.Count}", Column, Value);
                Parameters.Add(Parameter);
                return Parameter.Name;
            }
        });
    }
}
