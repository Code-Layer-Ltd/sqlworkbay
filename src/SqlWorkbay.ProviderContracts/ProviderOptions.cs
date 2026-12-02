using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal sealed record IdentifierRules(int MaxLength, string ErrorMessage, bool RestrictTrailingSpaceAndSurrogates = false)
{
    internal bool IsValid(string Name) => !string.IsNullOrWhiteSpace(Name) && !Name.Contains('\0') &&
        Name.Length <= MaxLength && (!RestrictTrailingSpaceAndSurrogates || (!Name.EndsWith(' ') && !Name.Any(char.IsSurrogate)));
}

internal sealed record ConnectionHostOptions(string Label, string InvalidHostMessage, Func<string, ushort, string?> ValidateHostAndPort);

internal sealed record DiagnosticsPresentation(
    string EventSource = "Events", string EventSession = "Event session",
    string HistoryTitle = "Query History", string LoadingHistory = "Reading query history…",
    Func<WorkloadQuery, string>? HistoryQueryLabel = null)
{
    internal static DiagnosticsPresentation Default { get; } = new();
}

internal sealed record TableDesignerOptions(int NameMaxLength, string TypeColumnLabel, string ColumnHint, string IndexHint);

internal enum TableMaintenanceAction { AnalyzeTable, OptimizeTable, UpdateStatistics, ReorganizeIndex, RebuildIndex }

internal sealed record MaintenanceOption(TableMaintenanceAction Action, string Name, string Note, Func<ObjectIndex, bool>? CanUseIndex = null)
{
    internal const string StatisticsNote = "Refreshes the optimizer statistics for this table. The server may take locks while it runs.";
    internal bool UsesIndex => CanUseIndex is not null;
}
