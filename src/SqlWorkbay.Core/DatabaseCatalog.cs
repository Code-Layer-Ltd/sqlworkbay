namespace SqlWorkbay.Core;

public enum CatalogPart { Columns, Keys, Constraints, Triggers, Indexes }

public enum CatalogMemberKind { Unknown, Column, PrimaryKey, ForeignKey, CheckConstraint, Trigger, Index, DefaultConstraint, UniqueConstraint, FullTextIndex }

public sealed record CatalogMember(string Name, CatalogMemberKind Kind, string Definition, string? Schema = null)
{
    public string DisplayName => $"{Name} ({Definition})";
}

public sealed record CatalogColumn(string Name, string Definition);
public sealed record CatalogMemberPath(DatabaseObject Item, CatalogPart Part, string Name);

public sealed record RoutineDefinition(string? Sql, string? Note = null);

public sealed record RoutineDependency(string Name, string? Schema, string? Database, string? Server,
    string Type, bool ReferencedBy = false);

public sealed record RoutineDependencies(IReadOnlyList<RoutineDependency> Entries, string Note);

public sealed record ServerProcess(ulong Id, string User, string Host, string? Database, string Command, long? Seconds,
    string? State, string? Statement, int? RequestId = null, int? Blocker = null)
{
    public bool IsIdle { get; init; }
}

public sealed record ProcessSnapshot(IReadOnlyList<ServerProcess> Processes, string? Visibility = null);

public enum ProfileMode { RecentStatements, TopStatements }

public sealed record ProfileRow(string Key, string? Database, string Statement, ulong? ThreadId, ulong? Executions,
    double? TotalMilliseconds, double? AverageMilliseconds, ulong? RowsExamined, ulong? RowsSent, ulong? RowsAffected,
    ulong? Errors, string? ErrorMessage = null, double? CpuMilliseconds = null, ulong? LogicalReads = null);

public sealed record ProfileSnapshot(IReadOnlyList<ProfileRow> Rows, string Source, string? UnavailableReason = null);
