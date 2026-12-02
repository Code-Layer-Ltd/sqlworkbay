namespace SqlWorkbay.Core;

public sealed record DiagnosticResult<T>(IReadOnlyList<T> Rows, string Source, string? Note = null);

public sealed record HealthMetric(string Name, double Value, string Unit);

public sealed record ServerHealth(DateTimeOffset CapturedAt, double? UptimeSeconds, long? ActivityCount, string ActivityLabel,
    IReadOnlyList<HealthMetric> Metrics, string Source, string? Note = null);

public sealed record ServerWait(string Name, ulong Count, double TotalMs, double? SignalMs = null)
{
    public double AverageMs => Count == 0 ? 0 : TotalMs / Count;
    public double? RecentMs { get; init; }
}

public sealed record BlockingWait(string Type, long? WaitingSession, long? BlockingSession, string? Database, string Resource,
    double? WaitMs, string? WaitingStatement, string? BlockingStatement);

public sealed record DeadlockReport(DateTimeOffset? Timestamp, string Summary, string Detail, string Source);

public enum WorkloadRanking { TotalTime, Regressions }

public sealed record WorkloadQuery(string Key, string? Database, string Statement, ulong Executions, double TotalMs,
    double AverageMs, ulong Errors, double? CpuMs = null, double? LogicalReads = null, double? P95Ms = null,
    double? PreviousAverageMs = null, DateTimeOffset? FirstSeen = null, DateTimeOffset? LastSeen = null,
    double? MaximumMs = null, ulong? RowsExamined = null)
{
    public double? ChangePercent => PreviousAverageMs is > 0 ? ((AverageMs / PreviousAverageMs.Value) - 1) * 100 : null;
}

public sealed record QueryInterval(DateTimeOffset Start, DateTimeOffset End, ulong Executions, double AverageMs,
    double TotalMs, ulong Errors);

public sealed record QueryWaitCategory(string Name, double TotalMs);

public sealed record QueryWorkloadDetail(IReadOnlyList<QueryInterval> Intervals, IReadOnlyList<QueryWaitCategory> Waits, string? Note = null);

public sealed record DiagnosticEventSession(string Name, string Targets);

public sealed record DiagnosticEvent(DateTimeOffset? Timestamp, string Name, long? Session, string? Database, string? Message,
    string Detail);
