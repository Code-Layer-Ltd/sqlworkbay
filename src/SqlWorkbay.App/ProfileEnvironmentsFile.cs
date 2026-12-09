using System.IO;
using System.Text.Json;

namespace SqlWorkbay.App;

internal sealed record ProfileEnvironment(string Id, string Name)
{
    internal static readonly ProfileEnvironment Unassigned = new("", "None");

    // Keep the IDs used by existing profile files when they stored environment names as enum values.
    internal static readonly ProfileEnvironment[] Defaults = [new("Local", "Local"), new("Staging", "Staging"), new("Production", "Production")];

    internal bool HasId(string? Value) => string.Equals(Id, Value, StringComparison.OrdinalIgnoreCase);
}

internal sealed class ProfileEnvironmentsFile(string Path)
{
    private readonly LocalJsonFile<ProfileEnvironment[]> File = new(Path);

    internal ProfileEnvironment[] Load()
    {
        var Environments = File.Load() ?? ProfileEnvironment.Defaults;
        if (Environments.Any(Item => Item is null || string.IsNullOrWhiteSpace(Item.Id) || string.IsNullOrWhiteSpace(Item.Name) ||
                string.Equals(Item.Name.Trim(), ProfileEnvironment.Unassigned.Name, StringComparison.OrdinalIgnoreCase)) ||
            Environments.DistinctBy(Item => Item.Id, StringComparer.OrdinalIgnoreCase).Count() != Environments.Length ||
            Environments.DistinctBy(Item => Item.Name.Trim(), StringComparer.OrdinalIgnoreCase).Count() != Environments.Length)
        {
            throw new JsonException("The saved environment list contains invalid or duplicate entries.");
        }
        return Environments;
    }

    internal async Task SaveAsync(ProfileEnvironment[] Original, ProfileEnvironment[] Updated)
    {
        using var Lease = await File.AcquireWriteLeaseAsync(CancellationToken.None);
        if (!Load().SequenceEqual(Original))
        {
            throw new IOException("The environment list changed in another window. Reopen Manage Profiles to refresh it.");
        }
        await File.SaveAsync(Updated, CancellationToken.None);
    }
}
