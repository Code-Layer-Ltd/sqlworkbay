using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public static class MySqlStatements
{
    public static string Preview(DatabaseObject item) =>
        $"SELECT * FROM {QualifiedName(item.Schema, item.Name)} LIMIT 100;";

    public static string Analyze(string sql, string serverVersion)
    {
        if (!MySqlUpdateGuard.IsAnalyzableSelect(sql))
        {
            throw new InvalidOperationException("Select one SELECT statement without INTO to capture a MySQL actual plan. A WITH clause is supported.");
        }

        if (Version.TryParse(serverVersion.Split('-', 2)[0], out var version))
        {
            if (version < new Version(8, 0, 18))
            {
                throw new InvalidOperationException("Actual plans require MySQL 8.0.18 or later.");
            }
            if (version < new Version(8, 0, 21))
            {
                return $"EXPLAIN ANALYZE\n{sql}";
            }
        }

        return $"EXPLAIN ANALYZE FORMAT=TREE\n{sql}";
    }

    public static string Explain(string sql)
    {
        if (!MySqlUpdateGuard.IsExplainableStatement(sql))
        {
            throw new InvalidOperationException("Select one SELECT, WITH, INSERT, UPDATE, DELETE, REPLACE, or TABLE statement to explain.");
        }

        return $"EXPLAIN FORMAT=JSON\n{sql}";
    }

    public static string Rename(DatabaseObject item, string name) =>
        $"RENAME TABLE {QualifiedName(item.Schema, item.Name)} TO {QualifiedName(item.Schema, name)};";

    public static string? RenameTableMember(DatabaseObject table, MySqlTableMember member, string name) => member.Kind switch
    {
        MySqlTableMemberKind.Column => $"ALTER TABLE {QualifiedName(table.Schema, table.Name)} RENAME COLUMN {QuoteIdentifier(member.Name)} TO {QuoteIdentifier(name)};",
        MySqlTableMemberKind.Index => $"ALTER TABLE {QualifiedName(table.Schema, table.Name)} RENAME INDEX {QuoteIdentifier(member.Name)} TO {QuoteIdentifier(name)};",
        _ => null
    };

    public static string CreateDatabase(string name) => $"CREATE DATABASE {QuoteIdentifier(name)};";

    public static string DropDatabase(string name) => $"DROP DATABASE {QuoteIdentifier(name)};";

    public static string Drop(DatabaseObject item) =>
        $"DROP {ObjectKeyword(item.Kind)} {QualifiedName(item.Schema, item.Name)};";

    internal static string ObjectKeyword(DatabaseObjectKind kind) => kind switch
    {
        DatabaseObjectKind.Table => "TABLE",
        DatabaseObjectKind.View => "VIEW",
        DatabaseObjectKind.Procedure => "PROCEDURE",
        DatabaseObjectKind.Function => "FUNCTION",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string? DropTableMember(DatabaseObject table, MySqlTableMember member)
    {
        if (member.Kind == MySqlTableMemberKind.Trigger)
        {
            return $"DROP TRIGGER {QualifiedName(table.Schema, member.Name)};";
        }

        string name = QuoteIdentifier(member.Name);
        string? clause = member.Kind switch
        {
            MySqlTableMemberKind.Column => $"DROP COLUMN {name}",
            MySqlTableMemberKind.PrimaryKey => "DROP PRIMARY KEY",
            MySqlTableMemberKind.ForeignKey => $"DROP FOREIGN KEY {name}",
            MySqlTableMemberKind.CheckConstraint => $"DROP CHECK {name}",
            MySqlTableMemberKind.Index => $"DROP INDEX {name}",
            _ => null
        };
        return clause is null ? null : $"ALTER TABLE {QualifiedName(table.Schema, table.Name)} {clause};";
    }

    public static string QualifiedName(string schema, string name) => $"{QuoteIdentifier(schema)}.{QuoteIdentifier(name)}";

    public static string QuoteIdentifier(string value) => "`" + value.Replace("`", "``", StringComparison.Ordinal) + "`";
}
