using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed class SqlServerTableDesign : ITableDesign
{
    private readonly Dictionary<string, SqlServerColumn> _original;
    private readonly HashSet<string> _readOnlyIndexes;
    private readonly bool _readOnly;

    internal SqlServerTableDesign(DatabaseObject table, IReadOnlyList<SqlServerColumn> columns, IReadOnlyList<DesignIndex> indexes,
        bool readOnly, HashSet<string>? readOnlyIndexes = null)
    {
        Table = table;
        _original = columns.ToDictionary(column => column.Name, StringComparer.Ordinal);
        _readOnly = readOnly;
        _readOnlyIndexes = readOnlyIndexes ?? [];
        Columns = columns.Select(column => new DesignColumn(column.Name, Definition(Parts(column)))).ToArray();
        Indexes = indexes;
        var keys = columns.Where(column => column.KeyOrdinal > 0).OrderBy(column => column.KeyOrdinal).Select(column => QuoteIdentifier(column.Name));
        string primaryKey = string.Join(", ", keys);
        PrimaryKey = primaryKey.Length > 0 ? $"PRIMARY KEY ({primaryKey})" : null;
    }

    public DatabaseObject Table { get; }
    public IReadOnlyList<DesignColumn> Columns { get; }
    public IReadOnlyList<DesignIndex> Indexes { get; }
    public string? PrimaryKey { get; }

    public IReadOnlyList<string> ColumnTypes => Table.Database is null ? StandardTypes : _columnTypes ?? StandardTypes;
    private IReadOnlyList<string>? _columnTypes;
    private static readonly IReadOnlyList<string> StandardTypes = Array.AsReadOnly(new[]
    {
        "BIGINT", "BINARY", "BIT", "CHAR", "COMPUTED", "DATE", "DATETIME", "DATETIME2", "DATETIMEOFFSET",
        "DECIMAL", "FLOAT", "GEOGRAPHY", "GEOMETRY", "HIERARCHYID", "INT", "MONEY", "NCHAR", "NUMERIC", "NVARCHAR",
        "REAL", "ROWVERSION", "SMALLDATETIME", "SMALLINT", "SMALLMONEY", "SQL_VARIANT", "TIME", "TINYINT",
        "UNIQUEIDENTIFIER", "VARBINARY", "VARCHAR", "XML"
    });

    internal void Enable2025Types() => _columnTypes = StandardTypes.Concat(["JSON", "VECTOR"]).Order(StringComparer.Ordinal).ToArray();

    public DesignColumnParts ReadColumnParts(DesignColumn column) => Parts(_original[column.Name]);

    public DesignColumn BuildColumn(string name, DesignColumnParts parts)
    {
        string definition = Definition(parts);
        _ = ParseColumn(name, definition);
        return new DesignColumn(name, definition);
    }

    public string BuildCreate(string tableName, IEnumerable<DesignColumn> columns, IEnumerable<string> primaryKey, IEnumerable<DesignIndex> indexes)
    {
        ValidateName(tableName);
        string table = QualifiedName(Table with { Name = tableName });
        var definitions = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in columns)
        {
            _ = ParseColumn(column.Name, column.Definition);
            if (!names.Add(column.Name))
            {
                throw new InvalidOperationException($"Column {column.Name} is listed twice.");
            }
            definitions.Add($"{QuoteIdentifier(column.Name)} {column.Definition}");
        }
        if (names.Count == 0)
        {
            throw new InvalidOperationException("A table needs at least one column.");
        }

        var keys = primaryKey.ToArray();
        if (keys.Length > 0)
        {
            if (keys.Any(key => !names.Contains(key)) || keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
            {
                throw new InvalidOperationException("The primary key must name distinct columns from the new table.");
            }
            definitions.Add($"PRIMARY KEY ({string.Join(", ", keys.Select(QuoteIdentifier))})");
        }

        var definitionsSql = $"CREATE TABLE {table} (\r\n    {string.Join(",\r\n    ", definitions)}\r\n);";
        var indexList = indexes.ToArray();
        CheckIndexNames(indexList);
        return BuildScript([definitionsSql, .. indexList.Select(index => CreateIndex(table, index))]);
    }

    public string BuildAlter(IEnumerable<(DesignColumn? Original, DesignColumn? Current)> columns,
        IEnumerable<(DesignIndex? Original, DesignIndex? Current)> indexes)
    {
        var columnList = columns.ToArray();
        var indexList = indexes.ToArray();
        var changedColumns = columnList.Where(change => change.Original != change.Current).ToArray();
        var changedIndexes = indexList.Where(change => change.Original != change.Current).ToArray();
        if (changedColumns.Length == 0 && changedIndexes.Length == 0)
        {
            return "";
        }
        if (_readOnly)
        {
            throw new InvalidOperationException("This table uses features that require a hand-written migration.");
        }

        var names = columnList.Where(change => change.Current is not null).Select(change => change.Current!.Name).ToArray();
        if (names.Length == 0 || names.Distinct(StringComparer.Ordinal).Count() != names.Length)
        {
            throw new InvalidOperationException("A table needs one or more distinct column names.");
        }
        CheckIndexNames(indexList.Select(change => change.Current).OfType<DesignIndex>());
        string table = QualifiedName(Table);
        var drops = new List<string>();
        var alterations = new List<string>();
        var additions = new List<string>();
        foreach (var change in changedIndexes)
        {
            if (change.Original is { } original)
            {
                if (_readOnlyIndexes.Contains(original.Name))
                {
                    throw new InvalidOperationException($"Index {original.Name} requires a hand-written migration.");
                }
                drops.Add(SqlServerStatements.Drop(Table, new CatalogMember(original.Name, IsFullText(original) ?
                    CatalogMemberKind.FullTextIndex : CatalogMemberKind.Index, original.Kind))!);
            }
            if (change.Current is { } current)
            {
                additions.Add(CreateIndex(table, current));
            }
        }

        foreach (var change in changedColumns)
        {
            if (change.Original is null && change.Current is { } added)
            {
                _ = ParseColumn(added.Name, added.Definition);
                alterations.Add($"ALTER TABLE {table} ADD {QuoteIdentifier(added.Name)} {added.Definition};");
                continue;
            }
            if (change.Original is not { } original)
            {
                continue;
            }

            var stored = _original[original.Name];
            if (stored.Generated != 0 || stored.Hidden || stored.Encrypted || stored.Sparse || stored.XmlCollection != 0)
            {
                throw new InvalidOperationException($"Column {stored.Name} requires a hand-written migration.");
            }
            if (change.Current is null)
            {
                DropDefault();
                alterations.Add($"ALTER TABLE {table} DROP COLUMN {QuoteIdentifier(stored.Name)};");
                continue;
            }

            var current = change.Current;
            if (original.Name != current.Name)
            {
                alterations.Add(SqlServerStatements.Rename(Table, current.Name,
                    new CatalogMember(original.Name, CatalogMemberKind.Column, ""))!);
            }
            if (original.Definition == current.Definition)
            {
                continue;
            }
            if (stored.Identity || stored.Computed || stored.Type is "timestamp" or "rowversion" || stored.KeyOrdinal != 0)
            {
                throw new InvalidOperationException($"Alter {stored.Name} in a hand-written migration to preserve its identity, computed definition, row version, or primary key.");
            }

            const string prefix = "CREATE TABLE [__column] (";
            string definitionSql = prefix + QuoteIdentifier(current.Name) + " " + current.Definition + ");";
            var definition = ParseColumn(current.Name, current.Definition);
            if (definition is { DataType: null } || definition.IdentityOptions is not null ||
                definition.Constraints.Any(constraint => constraint is not NullableConstraintDefinition) ||
                definition.StorageOptions is not null || definition.IsRowGuidCol || definition.Index is not null ||
                definition.Encryption is not null || definition.IsMasked || definition.GeneratedAlways is not null)
            {
                throw new InvalidOperationException($"Alter {current.Name} in a hand-written migration to preserve its attributes.");
            }

            DropDefault();
            string name = QuoteIdentifier(current.Name);
            string type = FragmentText(definitionSql, definition.DataType);
            string collation = definition.Collation is { } collationId ? $" COLLATE {QuoteIdentifier(collationId.Value)}" : "";
            string nullable = definition.Constraints.OfType<NullableConstraintDefinition>().SingleOrDefault()?.Nullable == false ? "NOT NULL" : "NULL";
            alterations.Add($"ALTER TABLE {table} ALTER COLUMN {name} {type}{collation} {nullable};");
            if (definition.DefaultConstraint is { Expression: { } expression } defaultConstraint)
            {
                string? constraintName = defaultConstraint.ConstraintIdentifier?.Value ?? stored.DefaultName;
                string constraint = constraintName is null ? "" : $"CONSTRAINT {QuoteIdentifier(constraintName)} ";
                alterations.Add($"ALTER TABLE {table} ADD {constraint}DEFAULT {FragmentText(definitionSql, expression)} FOR {name};");
            }

            void DropDefault()
            {
                if (stored.DefaultName is { } defaultName)
                {
                    alterations.Add($"ALTER TABLE {table} DROP CONSTRAINT {QuoteIdentifier(defaultName)};");
                }
            }
        }

        return BuildScript([.. drops, .. alterations, .. additions]);
    }

    private static DesignColumnParts Parts(SqlServerColumn column)
    {
        if (column.Computed)
        {
            return new DesignColumnParts("COMPUTED", "", false, $"{column.ComputedExpression}{(column.Persisted ? " PERSISTED" : "")}");
        }

        string declaration = column.TypeDeclaration;
        int separator = column.UserDefined ? -1 : declaration.IndexOf('(');
        string type = separator < 0 ? declaration : declaration[..separator];
        string size = separator < 0 ? "" : declaration[(separator + 1)..^1];
        var modifiers = new StringBuilder();
        if (column.Collation is { } collation)
        {
            modifiers.Append("COLLATE ").Append(QuoteIdentifier(collation)).Append(' ');
        }
        if (column.Identity)
        {
            modifiers.Append("IDENTITY(").Append(column.Seed).Append(',').Append(column.Increment).Append(") ");
        }
        if (column.DefaultExpression is { } expression)
        {
            modifiers.Append("DEFAULT ").Append(expression);
        }
        return new DesignColumnParts(column.UserDefined ? type : type.ToUpperInvariant(), size, !column.Nullable, modifiers.ToString().Trim());
    }

    private static string Definition(DesignColumnParts parts)
    {
        string type = parts.Type.Trim();
        string attributes = parts.Attributes.Trim();
        if (type.Equals("COMPUTED", StringComparison.OrdinalIgnoreCase))
        {
            return "AS " + attributes;
        }
        string size = parts.Size.Trim();
        // SQL Server requires COLLATE and IDENTITY to precede nullability, and accepts it after DEFAULT.
        return type + (size.Length == 0 ? "" : $"({size})") + (attributes.Length == 0 ? "" : $" {attributes}") +
            (type.Equals("ROWVERSION", StringComparison.OrdinalIgnoreCase) || type.Equals("TIMESTAMP", StringComparison.OrdinalIgnoreCase)
                ? "" : parts.IsNotNull ? " NOT NULL" : " NULL");
    }

    private static ColumnDefinition ParseColumn(string name, string definition)
    {
        ValidateName(name);
        return SingleStatement($"CREATE TABLE [__column] ({QuoteIdentifier(name)} {definition});") is
            CreateTableStatement { Definition: { ColumnDefinitions: [var column], TableConstraints.Count: 0 } }
            ? column : throw new InvalidOperationException($"Enter one valid SQL Server definition for column {name}.");
    }

    private static string CreateIndex(string table, DesignIndex index)
    {
        ValidateName(index.Name);
        string name = QuoteIdentifier(index.Name);
        string sql = index.Kind.Trim().ToUpperInvariant() switch
        {
            "INDEX" or "NONCLUSTERED" => $"CREATE NONCLUSTERED INDEX {name} ON {table} {index.Definition};",
            "UNIQUE" or "UNIQUE NONCLUSTERED" => $"CREATE UNIQUE NONCLUSTERED INDEX {name} ON {table} {index.Definition};",
            "CLUSTERED" => $"CREATE CLUSTERED INDEX {name} ON {table} {index.Definition};",
            "UNIQUE CLUSTERED" => $"CREATE UNIQUE CLUSTERED INDEX {name} ON {table} {index.Definition};",
            "SPATIAL" => $"CREATE SPATIAL INDEX {name} ON {table} {index.Definition};",
            "FULLTEXT" => $"CREATE FULLTEXT INDEX ON {table} {index.Definition};",
            _ => throw new InvalidOperationException($"Choose INDEX, UNIQUE, CLUSTERED, UNIQUE CLUSTERED, SPATIAL, or FULLTEXT for {index.Name}.")
        };
        return SingleStatement(sql) is CreateIndexStatement or CreateSpatialIndexStatement or CreateFullTextIndexStatement
            ? sql : throw new InvalidOperationException($"Enter one valid SQL Server definition for index {index.Name}.");
    }

    private static bool IsFullText(DesignIndex index) => index.Kind.Equals("FULLTEXT", StringComparison.OrdinalIgnoreCase);

    private static string BuildScript(IReadOnlyList<string> statements)
    {
        if (statements.Count <= 1 || statements.Any(statement => statement.StartsWith("CREATE FULLTEXT ", StringComparison.Ordinal) ||
            statement.StartsWith("DROP FULLTEXT ", StringComparison.Ordinal)))
        {
            return string.Join("\r\n", statements);
        }
        return """
            DECLARE @SqlWorkbayOwnTransaction bit = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;
            IF @SqlWorkbayOwnTransaction = 1 BEGIN TRANSACTION;
            ELSE SAVE TRANSACTION SqlWorkbayTableDesign;
            BEGIN TRY
            """ + "\r\n    " + string.Join("\r\n    ", statements) + "\r\n" + """
                IF @SqlWorkbayOwnTransaction = 1 COMMIT TRANSACTION;
            END TRY
            BEGIN CATCH
                IF @SqlWorkbayOwnTransaction = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                IF @SqlWorkbayOwnTransaction = 0 AND XACT_STATE() = 1 ROLLBACK TRANSACTION SqlWorkbayTableDesign;
                THROW;
            END CATCH;
            """;
    }

    private static void CheckIndexNames(IEnumerable<DesignIndex> indexes)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        bool fullText = false;
        foreach (var index in indexes)
        {
            ValidateName(index.Name);
            if (!names.Add(index.Name) || fullText && IsFullText(index))
            {
                throw new InvalidOperationException("Index names must be distinct and a table can have one full-text index.");
            }
            fullText |= IsFullText(index);
        }
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Contains('\0'))
        {
            throw new InvalidOperationException("Enter a name of 1–128 characters.");
        }
    }

    private static string FragmentText(string sql, TSqlFragment fragment) => sql.Substring(fragment.StartOffset, fragment.FragmentLength);
}
