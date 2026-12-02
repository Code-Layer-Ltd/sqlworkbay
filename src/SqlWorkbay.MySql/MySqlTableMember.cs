namespace SqlWorkbay.MySql;

public enum MySqlTableMemberKind { Unknown, Column, PrimaryKey, ForeignKey, CheckConstraint, Trigger, Index }

public sealed record MySqlTableMember(string Name, MySqlTableMemberKind Kind, string Definition)
{
    public string DisplayName => $"{Name} ({Definition})";
}
