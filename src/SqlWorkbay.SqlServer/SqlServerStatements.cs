using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public static class SqlServerStatements
{
    public static string? Rename(DatabaseObject table, string name, CatalogMember? member = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Contains('\0'))
        {
            throw new InvalidOperationException("Enter an object name of 1–128 characters.");
        }

        string tableName = $"{SqlServerLanguage.QuoteIdentifier(table.Schema)}.{SqlServerLanguage.QuoteIdentifier(table.Name)}";
        string? kind = member?.Kind switch
        {
            null => "OBJECT",
            CatalogMemberKind.Column => "COLUMN",
            CatalogMemberKind.Index => "INDEX",
            CatalogMemberKind.PrimaryKey or CatalogMemberKind.ForeignKey or CatalogMemberKind.CheckConstraint or
                CatalogMemberKind.DefaultConstraint or CatalogMemberKind.UniqueConstraint or CatalogMemberKind.Trigger => "OBJECT",
            _ => null
        };
        if (kind is null)
        {
            return null;
        }

        string objectName = member is null ? tableName : kind == "OBJECT"
            ? $"{SqlServerLanguage.QuoteIdentifier(member.Schema ?? table.Schema)}.{SqlServerLanguage.QuoteIdentifier(member.Name)}"
            : $"{tableName}.{SqlServerLanguage.QuoteIdentifier(member.Name)}";
        string procedure = table.Database is null ? "sys.sp_rename" : $"{SqlServerLanguage.QuoteIdentifier(table.Database)}.sys.sp_rename";
        return $"EXEC {procedure} @objname = {SqlServerLanguage.UnicodeLiteral(objectName)}, " +
            $"@newname = {SqlServerLanguage.UnicodeLiteral(name)}, @objtype = N'{kind}';";
    }

    public static string CreateDatabase(string database) => $"CREATE DATABASE {SqlServerLanguage.QuoteIdentifier(database)};";

    public static string DropDatabase(string database) => $"DROP DATABASE {SqlServerLanguage.QuoteIdentifier(database)};";

    public static string? Drop(DatabaseObject item, CatalogMember? member = null)
    {
        string qualified = SqlServerLanguage.QualifiedName(item);
        if (member is null)
        {
            return item.Kind switch
            {
                DatabaseObjectKind.Table => $"DROP TABLE {qualified};",
                DatabaseObjectKind.View => $"DROP VIEW {qualified};",
                _ => null
            };
        }
        string name = SqlServerLanguage.QuoteIdentifier(member.Name);
        return member.Kind switch
        {
            CatalogMemberKind.Column => $"ALTER TABLE {qualified} DROP COLUMN {name};",
            CatalogMemberKind.PrimaryKey or CatalogMemberKind.ForeignKey or CatalogMemberKind.CheckConstraint or
                CatalogMemberKind.DefaultConstraint or CatalogMemberKind.UniqueConstraint =>
                $"ALTER TABLE {qualified} DROP CONSTRAINT {name};",
            CatalogMemberKind.Trigger => $"DROP TRIGGER {SqlServerLanguage.QualifiedName(item with { Schema = member.Schema ?? item.Schema, Name = member.Name })};",
            CatalogMemberKind.Index => $"DROP INDEX {name} ON {qualified};",
            CatalogMemberKind.FullTextIndex => $"DROP FULLTEXT INDEX ON {qualified};",
            _ => null
        };
    }
}
