using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed class SqlServerTableDesign : ITableDesign
{
    private readonly Dictionary<string, SqlServerColumn> Original;
    private readonly HashSet<string> ReadOnlyIndexes;
    private readonly bool ReadOnly;

    internal SqlServerTableDesign(DatabaseObject TableArgument, IReadOnlyList<SqlServerColumn> ColumnsArgument, IReadOnlyList<DesignIndex> IndexesArgument,
        bool ReadOnlyArgument, HashSet<string>? ReadOnlyIndexesArgument = null)
    {
        Table = TableArgument;
        Original = ColumnsArgument.ToDictionary(Column => Column.Name, StringComparer.Ordinal);
        ReadOnly = ReadOnlyArgument;
        ReadOnlyIndexes = ReadOnlyIndexesArgument ?? [];
        Columns = ColumnsArgument.Select(Column => new DesignColumn(Column.Name, Definition(Parts(Column)))).ToArray();
        Indexes = IndexesArgument;
        var Keys = ColumnsArgument.Where(Column => Column.KeyOrdinal > 0).OrderBy(Column => Column.KeyOrdinal).Select(Column => QuoteIdentifier(Column.Name));
        string PrimaryKeyValue = string.Join(", ", Keys);
        PrimaryKey = PrimaryKeyValue.Length > 0 ? $"PRIMARY KEY ({PrimaryKeyValue})" : null;
    }

    public DatabaseObject Table { get; }
    public IReadOnlyList<DesignColumn> Columns { get; }
    public IReadOnlyList<DesignIndex> Indexes { get; }
    public string? PrimaryKey { get; }

    public IReadOnlyList<string> ColumnTypes => Table.Database is null ? StandardTypes : AvailableColumnTypes ?? StandardTypes;
    private IReadOnlyList<string>? AvailableColumnTypes;
    private static readonly IReadOnlyList<string> StandardTypes = Array.AsReadOnly(
    [
        "BIGINT", "BINARY", "BIT", "CHAR", "COMPUTED", "DATE", "DATETIME", "DATETIME2", "DATETIMEOFFSET",
        "DECIMAL", "FLOAT", "GEOGRAPHY", "GEOMETRY", "HIERARCHYID", "INT", "MONEY", "NCHAR", "NUMERIC", "NVARCHAR",
        "REAL", "ROWVERSION", "SMALLDATETIME", "SMALLINT", "SMALLMONEY", "SQL_VARIANT", "TIME", "TINYINT",
        "UNIQUEIDENTIFIER", "VARBINARY", "VARCHAR", "XML"
    ]);

    internal void Enable2025Types() => AvailableColumnTypes = StandardTypes.Concat(["JSON", "VECTOR"]).Order(StringComparer.Ordinal).ToArray();

    public DesignColumnParts ReadColumnParts(DesignColumn Column) => Parts(Original[Column.Name]);

    public DesignColumn BuildColumn(string Name, DesignColumnParts Parts)
    {
        string DefinitionValue = Definition(Parts);
        _ = ParseColumn(Name, DefinitionValue);
        return new DesignColumn(Name, DefinitionValue);
    }

    public string BuildCreate(string TableName, IEnumerable<DesignColumn> Columns, IEnumerable<string> PrimaryKey, IEnumerable<DesignIndex> Indexes)
    {
        ValidateName(TableName);
        string TableValue = QualifiedName(Table with { Name = TableName });
        var Definitions = new List<string>();
        var Names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var Column in Columns)
        {
            _ = ParseColumn(Column.Name, Column.Definition);
            if (!Names.Add(Column.Name))
            {
                throw new InvalidOperationException($"Column {Column.Name} is listed twice.");
            }
            Definitions.Add($"{QuoteIdentifier(Column.Name)} {Column.Definition}");
        }
        if (Names.Count == 0)
        {
            throw new InvalidOperationException("A table needs at least one column.");
        }

        var Keys = PrimaryKey.ToArray();
        if (Keys.Length > 0)
        {
            if (Keys.Any(Key => !Names.Contains(Key)) || Keys.Distinct(StringComparer.Ordinal).Count() != Keys.Length)
            {
                throw new InvalidOperationException("The primary key must name distinct columns from the new table.");
            }
            Definitions.Add($"PRIMARY KEY ({string.Join(", ", Keys.Select(QuoteIdentifier))})");
        }

        var DefinitionsSql = $"CREATE TABLE {TableValue} (\r\n    {string.Join(",\r\n    ", Definitions)}\r\n);";
        var IndexList = Indexes.ToArray();
        CheckIndexNames(IndexList);
        return BuildScript([DefinitionsSql, .. IndexList.Select(Index => CreateIndex(TableValue, Index))]);
    }

    public string BuildAlter(IEnumerable<(DesignColumn? Original, DesignColumn? Current)> Columns,
        IEnumerable<(DesignIndex? Original, DesignIndex? Current)> Indexes)
    {
        var ColumnList = Columns.ToArray();
        var IndexList = Indexes.ToArray();
        var ChangedColumns = ColumnList.Where(Change => Change.Original != Change.Current).ToArray();
        var ChangedIndexes = IndexList.Where(Change => Change.Original != Change.Current).ToArray();
        if (ChangedColumns.Length == 0 && ChangedIndexes.Length == 0)
        {
            return "";
        }
        if (ReadOnly)
        {
            throw new InvalidOperationException("This table uses features that require a hand-written migration.");
        }

        var Names = ColumnList.Where(Change => Change.Current is not null).Select(Change => Change.Current!.Name).ToArray();
        if (Names.Length == 0 || Names.Distinct(StringComparer.Ordinal).Count() != Names.Length)
        {
            throw new InvalidOperationException("A table needs one or more distinct column names.");
        }
        CheckIndexNames(IndexList.Select(Change => Change.Current).OfType<DesignIndex>());
        string TableValue = QualifiedName(Table);
        var Drops = new List<string>();
        var Alterations = new List<string>();
        var Additions = new List<string>();
        foreach (var Change in ChangedIndexes)
        {
            if (Change.Original is { } OriginalValue)
            {
                if (ReadOnlyIndexes.Contains(OriginalValue.Name))
                {
                    throw new InvalidOperationException($"Index {OriginalValue.Name} requires a hand-written migration.");
                }
                Drops.Add(SqlServerStatements.Drop(Table, new CatalogMember(OriginalValue.Name, IsFullText(OriginalValue) ?
                    CatalogMemberKind.FullTextIndex : CatalogMemberKind.Index, OriginalValue.Kind))!);
            }
            if (Change.Current is { } Current)
            {
                Additions.Add(CreateIndex(TableValue, Current));
            }
        }

        foreach (var Change in ChangedColumns)
        {
            if (Change.Original is null && Change.Current is { } Added)
            {
                _ = ParseColumn(Added.Name, Added.Definition);
                Alterations.Add($"ALTER TABLE {TableValue} ADD {QuoteIdentifier(Added.Name)} {Added.Definition};");
                continue;
            }
            if (Change.Original is not { } OriginalValue)
            {
                continue;
            }

            var Stored = Original[OriginalValue.Name];
            if (Stored.Generated != 0 || Stored.Hidden || Stored.Encrypted || Stored.Sparse || Stored.XmlCollection != 0)
            {
                throw new InvalidOperationException($"Column {Stored.Name} requires a hand-written migration.");
            }
            if (Change.Current is null)
            {
                DropDefault();
                Alterations.Add($"ALTER TABLE {TableValue} DROP COLUMN {QuoteIdentifier(Stored.Name)};");
                continue;
            }

            var Current = Change.Current;
            if (OriginalValue.Name != Current.Name)
            {
                Alterations.Add(SqlServerStatements.Rename(Table, Current.Name,
                    new CatalogMember(OriginalValue.Name, CatalogMemberKind.Column, ""))!);
            }
            if (OriginalValue.Definition == Current.Definition)
            {
                continue;
            }
            if (Stored.Identity || Stored.Computed || Stored.Type is "timestamp" or "rowversion" || Stored.KeyOrdinal != 0)
            {
                throw new InvalidOperationException($"Alter {Stored.Name} in a hand-written migration to preserve its identity, computed definition, row version, or primary key.");
            }

            const string Prefix = "CREATE TABLE [__column] (";
            string DefinitionSql = Prefix + QuoteIdentifier(Current.Name) + " " + Current.Definition + ");";
            var Definition = ParseColumn(Current.Name, Current.Definition);
            if (Definition is { DataType: null } || Definition.IdentityOptions is not null ||
                Definition.Constraints.Any(Constraint => Constraint is not NullableConstraintDefinition) ||
                Definition.StorageOptions is not null || Definition.IsRowGuidCol || Definition.Index is not null ||
                Definition.Encryption is not null || Definition.IsMasked || Definition.GeneratedAlways is not null)
            {
                throw new InvalidOperationException($"Alter {Current.Name} in a hand-written migration to preserve its attributes.");
            }

            DropDefault();
            string Name = QuoteIdentifier(Current.Name);
            string Type = FragmentText(DefinitionSql, Definition.DataType);
            string Collation = Definition.Collation is { } CollationId ? $" COLLATE {QuoteIdentifier(CollationId.Value)}" : "";
            string Nullable = Definition.Constraints.OfType<NullableConstraintDefinition>().SingleOrDefault()?.Nullable == false ? "NOT NULL" : "NULL";
            Alterations.Add($"ALTER TABLE {TableValue} ALTER COLUMN {Name} {Type}{Collation} {Nullable};");
            if (Definition.DefaultConstraint is { Expression: { } Expression } DefaultConstraint)
            {
                string? ConstraintName = DefaultConstraint.ConstraintIdentifier?.Value ?? Stored.DefaultName;
                string Constraint = ConstraintName is null ? "" : $"CONSTRAINT {QuoteIdentifier(ConstraintName)} ";
                Alterations.Add($"ALTER TABLE {TableValue} ADD {Constraint}DEFAULT {FragmentText(DefinitionSql, Expression)} FOR {Name};");
            }

            void DropDefault()
            {
                if (Stored.DefaultName is { } DefaultName)
                {
                    Alterations.Add($"ALTER TABLE {TableValue} DROP CONSTRAINT {QuoteIdentifier(DefaultName)};");
                }
            }
        }

        return BuildScript([.. Drops, .. Alterations, .. Additions]);
    }

    private static DesignColumnParts Parts(SqlServerColumn Column)
    {
        if (Column.Computed)
        {
            return new DesignColumnParts("COMPUTED", "", false, $"{Column.ComputedExpression}{(Column.Persisted ? " PERSISTED" : "")}");
        }

        string Declaration = Column.TypeDeclaration;
        int Separator = Column.UserDefined ? -1 : Declaration.IndexOf('(');
        string Type = Separator < 0 ? Declaration : Declaration[..Separator];
        string Size = Separator < 0 ? "" : Declaration[(Separator + 1)..^1];
        var Modifiers = new StringBuilder();
        if (Column.Collation is { } Collation)
        {
            Modifiers.Append("COLLATE ").Append(QuoteIdentifier(Collation)).Append(' ');
        }
        if (Column.Identity)
        {
            Modifiers.Append("IDENTITY(").Append(Column.Seed).Append(',').Append(Column.Increment).Append(") ");
        }
        if (Column.DefaultExpression is { } Expression)
        {
            Modifiers.Append("DEFAULT ").Append(Expression);
        }
        return new DesignColumnParts(Column.UserDefined ? Type : Type.ToUpperInvariant(), Size, !Column.Nullable, Modifiers.ToString().Trim());
    }

    private static string Definition(DesignColumnParts Parts)
    {
        string Type = Parts.Type.Trim();
        string Attributes = Parts.Attributes.Trim();
        if (Type.Equals("COMPUTED", StringComparison.OrdinalIgnoreCase))
        {
            return "AS " + Attributes;
        }
        string Size = Parts.Size.Trim();
        // SQL Server requires COLLATE and IDENTITY to precede nullability, and accepts it after DEFAULT.
        return Type + (Size.Length == 0 ? "" : $"({Size})") + (Attributes.Length == 0 ? "" : $" {Attributes}") +
            (Type.Equals("ROWVERSION", StringComparison.OrdinalIgnoreCase) || Type.Equals("TIMESTAMP", StringComparison.OrdinalIgnoreCase)
                ? "" : Parts.IsNotNull ? " NOT NULL" : " NULL");
    }

    private static ColumnDefinition ParseColumn(string Name, string Definition)
    {
        ValidateName(Name);
        return SingleStatement($"CREATE TABLE [__column] ({QuoteIdentifier(Name)} {Definition});") is
            CreateTableStatement { Definition: { ColumnDefinitions: [var Column], TableConstraints.Count: 0 } }
            ? Column : throw new InvalidOperationException($"Enter one valid SQL Server definition for column {Name}.");
    }

    internal static string CreateIndex(string Table, DesignIndex Index)
    {
        ValidateName(Index.Name);
        string Name = QuoteIdentifier(Index.Name);
        string Sql = Index.Kind.Trim().ToUpperInvariant() switch
        {
            "INDEX" or "NONCLUSTERED" => $"CREATE NONCLUSTERED INDEX {Name} ON {Table} {Index.Definition};",
            "UNIQUE" or "UNIQUE NONCLUSTERED" => $"CREATE UNIQUE NONCLUSTERED INDEX {Name} ON {Table} {Index.Definition};",
            "CLUSTERED" => $"CREATE CLUSTERED INDEX {Name} ON {Table} {Index.Definition};",
            "UNIQUE CLUSTERED" => $"CREATE UNIQUE CLUSTERED INDEX {Name} ON {Table} {Index.Definition};",
            "SPATIAL" => $"CREATE SPATIAL INDEX {Name} ON {Table} {Index.Definition};",
            "FULLTEXT" => $"CREATE FULLTEXT INDEX ON {Table} {Index.Definition};",
            _ => throw new InvalidOperationException($"Choose INDEX, UNIQUE, CLUSTERED, UNIQUE CLUSTERED, SPATIAL, or FULLTEXT for {Index.Name}.")
        };
        return SingleStatement(Sql) is CreateIndexStatement or CreateSpatialIndexStatement or CreateFullTextIndexStatement
            ? Sql : throw new InvalidOperationException($"Enter one valid SQL Server definition for index {Index.Name}.");
    }

    private static bool IsFullText(DesignIndex Index) => Index.Kind.Equals("FULLTEXT", StringComparison.OrdinalIgnoreCase);

    private static string BuildScript(IReadOnlyList<string> Statements)
    {
        if (Statements.Count <= 1 || Statements.Any(Statement => Statement.StartsWith("CREATE FULLTEXT ", StringComparison.Ordinal) ||
            Statement.StartsWith("DROP FULLTEXT ", StringComparison.Ordinal)))
        {
            return string.Join("\r\n", Statements);
        }
        return """
            DECLARE @SqlWorkbayOwnTransaction bit = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;
            IF @SqlWorkbayOwnTransaction = 1 BEGIN TRANSACTION;
            ELSE SAVE TRANSACTION SqlWorkbayTableDesign;
            BEGIN TRY
            """ + "\r\n    " + string.Join("\r\n    ", Statements) + "\r\n" + """
                IF @SqlWorkbayOwnTransaction = 1 COMMIT TRANSACTION;
            END TRY
            BEGIN CATCH
                IF @SqlWorkbayOwnTransaction = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                IF @SqlWorkbayOwnTransaction = 0 AND XACT_STATE() = 1 ROLLBACK TRANSACTION SqlWorkbayTableDesign;
                THROW;
            END CATCH;
            """;
    }

    private static void CheckIndexNames(IEnumerable<DesignIndex> Indexes)
    {
        var Names = new HashSet<string>(StringComparer.Ordinal);
        bool FullText = false;
        foreach (var Index in Indexes)
        {
            ValidateName(Index.Name);
            if (!Names.Add(Index.Name) || (FullText && IsFullText(Index)))
            {
                throw new InvalidOperationException("Index names must be distinct and a table can have one full-text index.");
            }
            FullText |= IsFullText(Index);
        }
    }

    private static void ValidateName(string Name)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 128 || Name.Contains('\0'))
        {
            throw new InvalidOperationException("Enter a name of 1–128 characters.");
        }
    }

    private static string FragmentText(string Sql, TSqlFragment Fragment) => Sql.Substring(Fragment.StartOffset, Fragment.FragmentLength);
}
