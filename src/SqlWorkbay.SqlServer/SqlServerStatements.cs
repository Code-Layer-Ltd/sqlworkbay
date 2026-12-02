using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public static class SqlServerStatements
{
    public static string? Rename(DatabaseObject Table, string Name, CatalogMember? Member = null)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 128 || Name.Contains('\0'))
        {
            throw new InvalidOperationException("Enter an object name of 1–128 characters.");
        }

        string TableName = $"{SqlServerLanguage.QuoteIdentifier(Table.Schema)}.{SqlServerLanguage.QuoteIdentifier(Table.Name)}";
        string? Kind = Member?.Kind switch
        {
            null => "OBJECT",
            CatalogMemberKind.Column => "COLUMN",
            CatalogMemberKind.Index => "INDEX",
            CatalogMemberKind.PrimaryKey or CatalogMemberKind.ForeignKey or CatalogMemberKind.CheckConstraint or
                CatalogMemberKind.DefaultConstraint or CatalogMemberKind.UniqueConstraint or CatalogMemberKind.Trigger => "OBJECT",
            _ => null
        };
        if (Kind is null)
        {
            return null;
        }

        string ObjectName = Member is null ? TableName : Kind == "OBJECT"
            ? $"{SqlServerLanguage.QuoteIdentifier(Member.Schema ?? Table.Schema)}.{SqlServerLanguage.QuoteIdentifier(Member.Name)}"
            : $"{TableName}.{SqlServerLanguage.QuoteIdentifier(Member.Name)}";
        string Procedure = Table.Database is null ? "sys.sp_rename" : $"{SqlServerLanguage.QuoteIdentifier(Table.Database)}.sys.sp_rename";
        return $"EXEC {Procedure} @objname = {SqlServerLanguage.UnicodeLiteral(ObjectName)}, " +
            $"@newname = {SqlServerLanguage.UnicodeLiteral(Name)}, @objtype = N'{Kind}';";
    }

    public static string CreateDatabase(string Database) => $"CREATE DATABASE {SqlServerLanguage.QuoteIdentifier(Database)};";

    public static string DropDatabase(string Database) => $"DROP DATABASE {SqlServerLanguage.QuoteIdentifier(Database)};";

    public static string? Drop(DatabaseObject Item, CatalogMember? Member = null)
    {
        string Qualified = SqlServerLanguage.QualifiedName(Item);
        if (Member is null)
        {
            return Item.Kind switch
            {
                DatabaseObjectKind.Table => $"DROP TABLE {Qualified};",
                DatabaseObjectKind.View => $"DROP VIEW {Qualified};",
                _ => null
            };
        }
        string NameValue = SqlServerLanguage.QuoteIdentifier(Member.Name);
        return Member.Kind switch
        {
            CatalogMemberKind.Column => $"ALTER TABLE {Qualified} DROP COLUMN {NameValue};",
            CatalogMemberKind.PrimaryKey or CatalogMemberKind.ForeignKey or CatalogMemberKind.CheckConstraint or
                CatalogMemberKind.DefaultConstraint or CatalogMemberKind.UniqueConstraint =>
                $"ALTER TABLE {Qualified} DROP CONSTRAINT {NameValue};",
            CatalogMemberKind.Trigger => $"DROP TRIGGER {SqlServerLanguage.QualifiedName(Item with { Schema = Member.Schema ?? Item.Schema, Name = Member.Name })};",
            CatalogMemberKind.Index => $"DROP INDEX {NameValue} ON {Qualified};",
            CatalogMemberKind.FullTextIndex => $"DROP FULLTEXT INDEX ON {Qualified};",
            _ => null
        };
    }
}
