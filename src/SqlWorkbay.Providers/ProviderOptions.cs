using SqlWorkbay.Core;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.Providers;

internal sealed record IdentifierRules(int MaxLength, string ErrorMessage, bool RestrictTrailingSpaceAndSurrogates = false)
{
    internal bool IsValid(string Name) => !string.IsNullOrWhiteSpace(Name) && !Name.Contains('\0') &&
        Name.Length <= MaxLength && (!RestrictTrailingSpaceAndSurrogates || (!Name.EndsWith(' ') && !Name.Any(char.IsSurrogate)));

    internal static IdentifierRules MySql { get; } = new(64, "Enter a MySQL name with 1 to 64 characters and no trailing space.", true);
    internal static IdentifierRules SqlServer { get; } = new(128, "Enter a SQL Server name with 1 to 128 characters.");
    internal static IdentifierRules Rename { get; } = new(64, "Enter a name with 1 to 64 characters and no trailing space.", true);
}

internal sealed record TableDesignerOptions(int NameMaxLength, string TypeColumnLabel, string ColumnHint, string IndexHint)
{
    internal static TableDesignerOptions MySql { get; } = new(64, "MySQL type",
        "Size accepts length, precision and scale, or ENUM and SET values.", "Example: (`last_name`, `first_name`)");
    internal static TableDesignerOptions SqlServer { get; } = new(128, "SQL Server type",
        "Size accepts length or precision and scale. Use Attributes for identity, defaults, and collation.",
        "Enter a key list such as ([LastName]) or a key list with INCLUDE and WHERE.");
}

internal enum TableMaintenanceAction { AnalyzeTable, OptimizeTable, UpdateStatistics, ReorganizeIndex, RebuildIndex }

internal sealed record MaintenanceOption(TableMaintenanceAction Action, string Name, string Note, Func<ObjectIndex, bool>? CanUseIndex = null)
{
    private const string StatisticsNote = "Refreshes the optimizer statistics for this table. The server may take locks while it runs.";
    internal bool UsesIndex => CanUseIndex is not null;

    internal static IReadOnlyList<MaintenanceOption> MySql { get; } =
    [
        new(TableMaintenanceAction.AnalyzeTable, "Analyze Table", StatisticsNote),
        new(TableMaintenanceAction.OptimizeTable, "Optimize Table",
            "MySQL may rebuild and lock the table to reclaim space. This command is logged for replication by default.")
    ];

    internal static IReadOnlyList<MaintenanceOption> SqlServer { get; } =
    [
        new(TableMaintenanceAction.UpdateStatistics, "Update Statistics", StatisticsNote),
        new(TableMaintenanceAction.ReorganizeIndex, "Reorganize Index", "Reorganizes the selected index online.",
            Index => SqlServerCatalog.CanMaintainIndex(Index, Rebuild: false)),
        new(TableMaintenanceAction.RebuildIndex, "Rebuild Index",
            "Rebuilds the selected index. It can block access to the table and require extra disk space.",
            Index => SqlServerCatalog.CanMaintainIndex(Index, Rebuild: true))
    ];
}
