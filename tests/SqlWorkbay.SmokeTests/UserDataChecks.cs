using System.IO;
using SqlWorkbay.App;
using SqlWorkbay.MySql;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckUserDataMigrationAsync(string directory)
    {
        string previous = Directory.CreateDirectory(Path.Combine(directory, "previous-install")).FullName;
        string current = Path.Combine(directory, "local-app-data");
        var profile = new ConnectionPreferences("migration.example", 3306, "fixture", "", MySqlTlsMode.VerifyIdentity, "",
            Name: "Migration fixture", ProfileId: Guid.NewGuid(), RememberPassword: true);
        string oldSettings = Path.Combine(previous, "settings.json");
        string oldProfiles = Path.Combine(previous, "connection-profiles.json");
        string oldHistory = Path.Combine(previous, "query-history.json");
        await new ConnectionPreferencesFile(Path.Combine(previous, "connection.json")).SaveAsync(profile, CancellationToken.None);
        await new LocalJsonFile<ConnectionPreferences[]>(oldProfiles, ConnectionPreferencesFile.JsonOptions)
            .SaveAsync([profile], CancellationToken.None);
        await new LocalJsonFile<WorkbaySettings>(oldSettings)
            .SaveAsync(new WorkbaySettings { DefaultSelectLimit = 137 }, CancellationToken.None);
        var previousHistory = new QueryHistory(oldHistory);
        previousHistory.Record(profile.Host, "fixture", "SELECT 137", profileId: profile.ProfileId);
        await previousHistory.PendingWrites;

        using (File.Open(oldProfiles, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var data = UserDataDirectory.Open(current, previous);
            Program.Check(data.MigrationError?.Contains("connection-profiles.json", StringComparison.Ordinal) == true &&
                !File.Exists(Path.Combine(current, "connection-profiles.json")),
                "A locked legacy profile file must be reported and remain eligible for retry.");
        }

        var currentSettings = new LocalJsonFile<WorkbaySettings>(Path.Combine(current, "settings.json"));
        Program.Check(currentSettings.Load()?.DefaultSelectLimit == 137, "Legacy settings must be copied on first launch.");
        await currentSettings.SaveAsync(new WorkbaySettings { DefaultSelectLimit = 241 }, CancellationToken.None);
        var retried = UserDataDirectory.Open(current, previous);
        Program.Check(retried.MigrationError is null && currentSettings.Load()?.DefaultSelectLimit == 241 &&
            new LocalJsonFile<WorkbaySettings>(oldSettings).Load()?.DefaultSelectLimit == 137,
            "Retrying migration must preserve newer user settings and leave the legacy files intact.");
        var restoredProfiles = new LocalJsonFile<ConnectionPreferences[]>(Path.Combine(current, "connection-profiles.json"),
            ConnectionPreferencesFile.JsonOptions).Load();
        Program.Check(restoredProfiles?.Single() == profile &&
            new ConnectionPreferencesFile(Path.Combine(current, "connection.json")).Load() == profile &&
            new QueryHistory(Path.Combine(current, "query-history.json")).Entries.Single().Sql == "SELECT 137" &&
            !Directory.EnumerateFiles(current, "*.tmp").Any(),
            "Migration must keep saved connection and credential identifiers, copy query history, and leave complete files only.");
        Console.WriteLine("PASS LocalAppData migration, retry, and preservation of newer settings");

        string previousDrafts = Directory.CreateDirectory(Path.Combine(previous, UserDataDirectory.QueryDraftsFolder)).FullName;
        var draft = new QueryDraft(Guid.NewGuid(), 1, "SELECT 137");
        using (var draftStore = new QueryDraftStore(previousDrafts))
        {
            await draftStore.SaveAsync(new QueryWorkspace(draft.Id, [draft]));
        }
        string previousDraft = Directory.EnumerateFiles(previousDrafts, QueryDraftStore.SnapshotPattern).Single();
        File.SetLastWriteTimeUtc(previousDraft, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        string previousLog = CrashReporter.WriteLog(Path.Combine(directory, "diagnostic-source"), new IOException("fixture"), "migration");
        string previousLogs = Directory.CreateDirectory(Path.Combine(previous, UserDataDirectory.CrashLogsFolder)).FullName;
        File.Move(previousLog, Path.Combine(previousLogs, Path.GetFileName(previousLog)));

        string appFolder = Directory.CreateDirectory(Path.Combine(directory, "renamed-install")).FullName;
        var renamed = UserDataDirectory.Open(current, appFolder, previous);
        string drafts = Path.Combine(current, UserDataDirectory.QueryDraftsFolder);
        string copiedDraft = Path.Combine(drafts, Path.GetFileName(previousDraft));
        Program.Check(renamed.MigrationError is null && currentSettings.Load()?.DefaultSelectLimit == 241 &&
            File.GetLastWriteTimeUtc(copiedDraft) == File.GetLastWriteTimeUtc(previousDraft) &&
            File.Exists(Path.Combine(current, UserDataDirectory.CrashLogsFolder, Path.GetFileName(previousLog))),
            "The rename must import prior drafts and crash logs, preserve draft timestamps, and keep newer settings.");
        using (var draftStore = new QueryDraftStore(drafts))
        {
            Program.Check(draftStore.Load()?.Documents.Single() == draft, "The renamed app must recover the previous draft.");
        }

        File.Delete(copiedDraft);
        string currentHistory = Path.Combine(current, UserDataDirectory.HistoryFile);
        File.Delete(currentHistory);
        Program.Check(UserDataDirectory.Open(current, appFolder, previous).MigrationError is null &&
            !File.Exists(copiedDraft) && !File.Exists(currentHistory) && File.Exists(previousDraft) && File.Exists(oldHistory),
            "Starting the renamed app again must not restore cleared data or remove the original files.");
        Console.WriteLine("PASS SQL Workbay migration preserves prior data without restoring cleared drafts and history");
    }
}
