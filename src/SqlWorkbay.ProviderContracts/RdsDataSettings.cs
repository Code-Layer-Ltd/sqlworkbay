namespace SqlWorkbay.Providers;

internal sealed record RdsDataSettings(string ClusterArn, string SecretArn, string? AwsProfile)
{
    internal string Region => ClusterArn.Split(':', 6)[3];

    internal static bool ValidClusterArn(string? Value) => ParseArn(Value, "rds", "cluster") is not null;

    internal static bool ValidSecretArn(string ClusterArn, string? Value) =>
        ParseArn(ClusterArn, "rds", "cluster") is { } Cluster &&
        ParseArn(Value, "secretsmanager", "secret") is { } Secret &&
        Cluster[1] == Secret[1] && Cluster[3] == Secret[3];

    internal static bool ValidDatabase(string? Value) => !string.IsNullOrWhiteSpace(Value) &&
        Value.Length <= 64 && !Value.Any(char.IsControl);

    internal static bool ValidProfile(string? Value) => Value is null || !Value.Any(char.IsControl);

    internal bool IsValid(string? Database) =>
        ValidSecretArn(ClusterArn, SecretArn) && ValidDatabase(Database) && ValidProfile(AwsProfile);

    private static string[]? ParseArn(string? Value, string Service, string ResourceType)
    {
        if (Value is null || Value.Length > 2048 || Value.Any(Character => char.IsWhiteSpace(Character) || char.IsControl(Character)))
        {
            return null;
        }
        string[] Parts = Value.Split(':', 7);
        return Parts is ["arn", { Length: > 0 } Partition, var ActualService, { Length: > 0 } Region,
            { Length: 12 } Account, var Kind, { Length: > 0 } Resource] &&
            ActualService == Service && Kind == ResourceType &&
            Partition.All(IsEndpointCharacter) && Region.All(IsEndpointCharacter) &&
            Account.All(char.IsAsciiDigit) &&
            Resource.All(Character => char.IsAsciiLetterOrDigit(Character) || "-/_+=.@".Contains(Character))
            ? Parts : null;
    }

    private static bool IsEndpointCharacter(char Character) =>
        char.IsAsciiLetterLower(Character) || char.IsAsciiDigit(Character) || Character == '-';
}
