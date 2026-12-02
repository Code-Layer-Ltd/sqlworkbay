namespace SqlWorkbay.Core;

public sealed record ObjectSpace(decimal? EstimatedRows, decimal? DataBytes, decimal? IndexBytes, decimal? ReservedBytes = null)
{
    public decimal? TotalBytes => DataBytes + IndexBytes;

    public static ObjectSpace Sum(IEnumerable<ObjectSpace> Spaces)
    {
        decimal? Rows = 0, Data = 0, Indexes = 0, Reserved = 0;
        foreach (var Space in Spaces)
        {
            Rows += Space.EstimatedRows;
            Data += Space.DataBytes;
            Indexes += Space.IndexBytes;
            Reserved += Space.ReservedBytes;
        }
        return new ObjectSpace(Rows, Data, Indexes, Reserved);
    }
}

public sealed record TableSpace(DatabaseObject Object, ObjectSpace Space);

public sealed record DatabaseStorageFile(string Name, string Type, decimal AllocatedBytes, decimal? UsedBytes)
{
    public string AllocationLabel { get; init; } = Type;
}

public sealed record DatabaseProperties(
    IReadOnlyList<TableSpace> Tables, IReadOnlyList<DatabaseStorageFile> Files,
    string? Collation, DateTimeOffset ReadAt, string? Note = null);

public sealed record ObjectProperties(
    ObjectSpace Space, string? StorageEngine, string? RowFormat, string? Collation,
    IReadOnlyList<ObjectPartition> Partitions, IReadOnlyList<ObjectIndex> Indexes,
    IReadOnlyList<CatalogColumn> Columns, string? Definition, DateTimeOffset ReadAt, string? Note = null);

public sealed record ObjectPartition(string Name, ObjectSpace Space, string? Compression = null);

public sealed record ObjectIndex(
    string Name, string Type, bool IsUnique, bool IsPrimary, IReadOnlyList<ObjectIndexColumn> Columns,
    decimal? SizeBytes, decimal? ReservedBytes = null, bool? IsVisible = null, bool IsDisabled = false,
    string? Filter = null, DateTime? StatisticsUpdated = null, bool? AllowsPageLocks = null)
{
    public bool IsFullText => Type == "FULLTEXT";
    public bool IsUniqueConstraint { get; init; }
}

public sealed record ObjectIndexColumn(
    string Name, int? KeyPosition, string Role, string? Order, int? PrefixLength = null, decimal? EstimatedDistinct = null);

public sealed record TableMaintenanceResult(bool Succeeded, IReadOnlyList<string> Messages);
