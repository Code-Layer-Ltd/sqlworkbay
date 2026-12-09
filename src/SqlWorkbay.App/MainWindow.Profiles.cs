using System.ComponentModel;
using System.IO;
using System.Text.Json;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private ConnectionPreferences[] ReadSavedProfiles() => SavedProfiles(ProfilesFile.Load() ?? []);

    private static ConnectionPreferences[] SavedProfiles(IEnumerable<ConnectionPreferences> Values) => Values
        .Where(Profile => Profile is { ProfileId: { } Id, Name.Length: > 0 } && Id != Guid.Empty && ConnectionPreferencesFile.IsValid(Profile))
        .DistinctBy(Profile => Profile.ProfileId).ToArray();

    private ConnectionPreferences RefreshProfileDetails(ConnectionPreferences Preferences) =>
        Preferences.ProfileId is not null && Profiles.FirstOrDefault(Preferences.MatchesProfileTarget) is { } Saved
            ? Preferences.WithProfileDetails(Saved) : Preferences with { EnvironmentId = null };

    internal async Task ManageSavedProfilesAsync(ConnectionDialog Owner)
    {
        ConnectionPreferences[] Original;
        ProfileEnvironment[] Environments;
        try
        {
            (Original, Environments) = await Task.Run(() => (ReadSavedProfiles(), EnvironmentsFile.Load()));
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
        {
            Owner.DisplayStatus($"Could not load saved profiles and environments. {Error.Message}");
            return;
        }
        if (!Owner.IsVisible)
        {
            return;
        }

        ProfileEnvironments = Environments;
        UpdateActiveServer();
        var Manager = new ManageProfilesDialog(Original, Owner.SelectedSavedProfileId, Environments, ApplySavedProfileChangesAsync,
            SaveProfileEnvironmentsAsync) { Owner = Owner };
        if (Manager.ShowDialog() == true)
        {
            Owner.RefreshProfiles(Profiles);
            if (Manager.SaveWarning is { } Warning)
            {
                Owner.DisplayStatus(Warning);
            }
        }
    }

    private async Task SaveProfileEnvironmentsAsync(ProfileEnvironment[] Original, ProfileEnvironment[] Updated)
    {
        await Task.Run(() => EnvironmentsFile.SaveAsync(Original, Updated));
        ProfileEnvironments = Updated;
        UpdateActiveServer();
    }

    private async Task<string?> ApplySavedProfileChangesAsync(IReadOnlyList<SavedProfileChange> Changes)
    {
        var Replaced = Changes.Where(Change => Change.Replacement is null || Change.Replacement.ProfileId == Change.Original.ProfileId)
            .ToDictionary(Change => Change.Original.ProfileId!.Value);
        var (Saved, Warning) = await Task.Run(async () =>
        {
            using var Lease = await ProfilesFile.AcquireWriteLeaseAsync(CancellationToken.None);
            var Current = ProfilesFile.Load() ?? [];
            if (Changes.Any(Change => !Current.Contains(Change.Original)))
            {
                throw new IOException("A profile changed in another window. Reopen Manage Profiles to refresh the list.");
            }

            var CopiesWithCredentials = new List<ConnectionPreferences>();
            ConnectionPreferences[] Updated;
            try
            {
                var Remaining = Current.Where(Profile => Profile is not null &&
                    (Profile.ProfileId is not { } Id || !Replaced.ContainsKey(Id))).ToList();
                foreach (var Change in Changes)
                {
                    if (Change.Replacement is not { } Profile)
                    {
                        continue;
                    }
                    if (Profile.ProfileId != Change.Original.ProfileId && WindowsCredentials.Read(Change.Original) is { } Secret)
                    {
                        Profile = Profile with { RememberPassword = true, ScopedCredential = true };
                        WindowsCredentials.SaveScoped(Profile, Secret);
                        CopiesWithCredentials.Add(Profile);
                    }
                    Remaining.Add(Profile);
                }
                Updated = Remaining.OrderBy(Profile => Profile.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
                await ProfilesFile.SaveAsync(Updated, CancellationToken.None);
            }
            catch
            {
                foreach (var Copy in CopiesWithCredentials)
                {
                    try
                    {
                        WindowsCredentials.RemoveScoped(Copy);
                    }
                    catch (Win32Exception)
                    {
                        // Keep the original save error if credential cleanup also fails.
                    }
                }
                throw;
            }

            var Warnings = new List<string>();
            if (Replaced.Count > 0)
            {
                try
                {
                    await PreferencesFile.UpdateAsync(Preferences => ApplyDetails(Preferences, ClearRemovedId: true), CancellationToken.None);
                }
                catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
                {
                    Warnings.Add($"Could not update the previous connection. {Error.Message}");
                }
            }
            foreach (var Change in Replaced.Values.Where(Change => Change.Replacement is null))
            {
                var Removed = Change.Original;
                try
                {
                    WindowsCredentials.RemoveScoped(Removed);
                    WindowsCredentials.Save(Removed.ProfileId!.Value, Removed.User, null);
                }
                catch (Win32Exception Error)
                {
                    Warnings.Add($"Could not remove the Windows credential for {Removed.Name}. {Error.Message}");
                }
            }
            return (SavedProfiles(Updated), Warnings.Count == 0 ? null : "Profile changes saved. " + string.Join(" ", Warnings));
        });

        Profiles = Saved;
        if (LastConnection is { } Last)
        {
            LastConnection = ApplyDetails(Last, ClearRemovedId: true);
        }
        foreach (var Server in Servers)
        {
            Server.ApplyProfileDetails(ApplyDetails(Server.Preferences, ClearRemovedId: false));
        }
        foreach (var Query in Queries)
        {
            if (Query.DisconnectedConnection is { } Disconnected)
            {
                Query.UpdateDisconnectedProfile(ApplyDetails(Disconnected, ClearRemovedId: true));
            }
        }
        if (Servers.Count > 0 && Replaced.Count > 0)
        {
            QueueDraftCheckpoint();
        }
        UpdateWorkspace();
        return Warning;

        ConnectionPreferences ApplyDetails(ConnectionPreferences Preferences, bool ClearRemovedId)
        {
            if (Preferences.ProfileId is not { } Id || !Replaced.TryGetValue(Id, out var Change))
            {
                return Preferences;
            }
            if (Change.Replacement is null)
            {
                return Preferences.WithoutProfileDetails(ClearRemovedId);
            }
            return Preferences.MatchesProfileTarget(Change.Original) ? Preferences.WithProfileDetails(Change.Replacement) : Preferences;
        }
    }
}
