using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public static class MySqlStatements
{
    public static string Preview(DatabaseObject Item) =>
        $"SELECT * FROM {QualifiedName(Item.Schema, Item.Name)} LIMIT 100;";

    public static string Analyze(string Sql, string ServerVersion)
    {
        if (!MySqlUpdateGuard.IsAnalyzableSelect(Sql))
        {
            throw new InvalidOperationException("Select one SELECT statement without INTO to capture a MySQL actual plan. A WITH clause is supported.");
        }

        if (Version.TryParse(ServerVersion.Split('-', 2)[0], out var VersionValue))
        {
            if (VersionValue < new Version(8, 0, 18))
            {
                throw new InvalidOperationException("Actual plans require MySQL 8.0.18 or later.");
            }
            if (VersionValue < new Version(8, 0, 21))
            {
                return $"EXPLAIN ANALYZE\n{Sql}";
            }
        }

        return $"EXPLAIN ANALYZE FORMAT=TREE\n{Sql}";
    }

    public static string Explain(string Sql)
    {
        if (!MySqlUpdateGuard.IsExplainableStatement(Sql))
        {
            throw new InvalidOperationException("Select one SELECT, WITH, INSERT, UPDATE, DELETE, REPLACE, or TABLE statement to explain.");
        }

        return $"EXPLAIN FORMAT=JSON\n{Sql}";
    }

    public static string Rename(DatabaseObject Item, string Name) =>
        $"RENAME TABLE {QualifiedName(Item.Schema, Item.Name)} TO {QualifiedName(Item.Schema, Name)};";

    public static string? RenameTableMember(DatabaseObject Table, MySqlTableMember Member, string Name) => Member.Kind switch
    {
        MySqlTableMemberKind.Column => $"ALTER TABLE {QualifiedName(Table.Schema, Table.Name)} RENAME COLUMN {QuoteIdentifier(Member.Name)} TO {QuoteIdentifier(Name)};",
        MySqlTableMemberKind.Index => $"ALTER TABLE {QualifiedName(Table.Schema, Table.Name)} RENAME INDEX {QuoteIdentifier(Member.Name)} TO {QuoteIdentifier(Name)};",
        _ => null
    };

    public static string CreateDatabase(string Name) => $"CREATE DATABASE {QuoteIdentifier(Name)};";

    public static string DropDatabase(string Name) => $"DROP DATABASE {QuoteIdentifier(Name)};";

    public static string Drop(DatabaseObject Item) =>
        $"DROP {ObjectKeyword(Item.Kind)} {QualifiedName(Item.Schema, Item.Name)};";

    internal static string ObjectKeyword(DatabaseObjectKind Kind) => Kind switch
    {
        DatabaseObjectKind.Table => "TABLE",
        DatabaseObjectKind.View => "VIEW",
        DatabaseObjectKind.Procedure => "PROCEDURE",
        DatabaseObjectKind.Function => "FUNCTION",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind))
    };

    public static string? DropTableMember(DatabaseObject Table, MySqlTableMember Member)
    {
        if (Member.Kind == MySqlTableMemberKind.Trigger)
        {
            return $"DROP TRIGGER {QualifiedName(Table.Schema, Member.Name)};";
        }

        string Name = QuoteIdentifier(Member.Name);
        string? Clause = Member.Kind switch
        {
            MySqlTableMemberKind.Column => $"DROP COLUMN {Name}",
            MySqlTableMemberKind.PrimaryKey => "DROP PRIMARY KEY",
            MySqlTableMemberKind.ForeignKey => $"DROP FOREIGN KEY {Name}",
            MySqlTableMemberKind.CheckConstraint => $"DROP CHECK {Name}",
            MySqlTableMemberKind.Index => $"DROP INDEX {Name}",
            _ => null
        };
        return Clause is null ? null : $"ALTER TABLE {QualifiedName(Table.Schema, Table.Name)} {Clause};";
    }

    public static string QualifiedName(string Schema, string Name) => $"{QuoteIdentifier(Schema)}.{QuoteIdentifier(Name)}";

    public static string QuoteIdentifier(string Value) => "`" + Value.Replace("`", "``", StringComparison.Ordinal) + "`";
}
