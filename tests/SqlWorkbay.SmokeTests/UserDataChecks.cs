using System.IO;
using SqlWorkbay.App;
using SqlWorkbay.MySql;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckUserDataMigrationAsync(string DirectoryPath)
    {
        string Previous = Directory.CreateDirectory(Path.Combine(DirectoryPath, "previous-install")).FullName;
        string Current = Path.Combine(DirectoryPath, "local-app-data");
        var Profile = new ConnectionPreferences("migration.example", 3306, "fixture", "", MySqlTlsMode.VerifyIdentity, "",
            Name: "Migration fixture", ProfileId: Guid.NewGuid(), RememberPassword: true);
        string OldSettings = Path.Combine(Previous, "settings.json");
        string OldProfiles = Path.Combine(Previous, "connection-profiles.json");
        string OldHistory = Path.Combine(Previous, "query-history.json");
        await new ConnectionPreferencesFile(Path.Combine(Previous, "connection.json")).SaveAsync(Profile, CancellationToken.None);
        await new LocalJsonFile<ConnectionPreferences[]>(OldProfiles, ConnectionPreferencesFile.JsonOptions)
            .SaveAsync([Profile], CancellationToken.None);
        await new LocalJsonFile<WorkbaySettings>(OldSettings)
            .SaveAsync(new WorkbaySettings { DefaultSelectLimit = 137 }, CancellationToken.None);
        var PreviousHistory = new QueryHistory(OldHistory);
        PreviousHistory.Record(Profile.Host, "fixture", "SELECT 137", ProfileId: Profile.ProfileId);
        await PreviousHistory.PendingWrites;

        using (File.Open(OldProfiles, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var Data = UserDataDirectory.Open(Current, Previous);
            Program.Check(Data.MigrationError?.Contains("connection-profiles.json", StringComparison.Ordinal) == true &&
                !File.Exists(Path.Combine(Current, "connection-profiles.json")),
                "A locked legacy profile file must be reported and remain eligible for retry.");
        }

        var CurrentSettings = new LocalJsonFile<WorkbaySettings>(Path.Combine(Current, "settings.json"));
        Program.Check(CurrentSettings.Load()?.DefaultSelectLimit == 137, "Legacy settings must be copied on first launch.");
        await CurrentSettings.SaveAsync(new WorkbaySettings { DefaultSelectLimit = 241 }, CancellationToken.None);
        var Retried = UserDataDirectory.Open(Current, Previous);
        Program.Check(Retried.MigrationError is null && CurrentSettings.Load()?.DefaultSelectLimit == 241 &&
            new LocalJsonFile<WorkbaySettings>(OldSettings).Load()?.DefaultSelectLimit == 137,
            "Retrying migration must preserve newer user settings and leave the legacy files intact.");
        var RestoredProfiles = new LocalJsonFile<ConnectionPreferences[]>(Path.Combine(Current, "connection-profiles.json"),
            ConnectionPreferencesFile.JsonOptions).Load();
        Program.Check(RestoredProfiles?.Single() == Profile &&
            new ConnectionPreferencesFile(Path.Combine(Current, "connection.json")).Load() == Profile &&
            new QueryHistory(Path.Combine(Current, "query-history.json")).Entries.Single().Sql == "SELECT 137" &&
            !Directory.EnumerateFiles(Current, "*.tmp").Any(),
            "Migration must keep saved connection and credential identifiers, copy query history, and leave complete files only.");
        Console.WriteLine("PASS LocalAppData migration, retry, and preservation of newer settings");

        string PreviousDrafts = Directory.CreateDirectory(Path.Combine(Previous, UserDataDirectory.QueryDraftsFolder)).FullName;
        var Draft = new QueryDraft(Guid.NewGuid(), 1, "SELECT 137");
        using (var DraftStore = new QueryDraftStore(PreviousDrafts))
        {
            await DraftStore.SaveAsync(new QueryWorkspace(Draft.Id, [Draft]));
        }
        string PreviousDraft = Directory.EnumerateFiles(PreviousDrafts, QueryDraftStore.SnapshotPattern).Single();
        File.SetLastWriteTimeUtc(PreviousDraft, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        string PreviousLog = CrashReporter.WriteLog(Path.Combine(DirectoryPath, "diagnostic-source"), new IOException("fixture"), "migration");
        string PreviousLogs = Directory.CreateDirectory(Path.Combine(Previous, UserDataDirectory.CrashLogsFolder)).FullName;
        File.Move(PreviousLog, Path.Combine(PreviousLogs, Path.GetFileName(PreviousLog)));

        string AppFolder = Directory.CreateDirectory(Path.Combine(DirectoryPath, "renamed-install")).FullName;
        var Renamed = UserDataDirectory.Open(Current, AppFolder, Previous);
        string Drafts = Path.Combine(Current, UserDataDirectory.QueryDraftsFolder);
        string CopiedDraft = Path.Combine(Drafts, Path.GetFileName(PreviousDraft));
        Program.Check(Renamed.MigrationError is null && CurrentSettings.Load()?.DefaultSelectLimit == 241 &&
            File.GetLastWriteTimeUtc(CopiedDraft) == File.GetLastWriteTimeUtc(PreviousDraft) &&
            File.Exists(Path.Combine(Current, UserDataDirectory.CrashLogsFolder, Path.GetFileName(PreviousLog))),
            "The rename must import prior drafts and crash logs, preserve draft timestamps, and keep newer settings.");
        using (var DraftStore = new QueryDraftStore(Drafts))
        {
            Program.Check(DraftStore.Load()?.Documents.Single() == Draft, "The renamed app must recover the previous draft.");
        }

        File.Delete(CopiedDraft);
        string CurrentHistory = Path.Combine(Current, UserDataDirectory.HistoryFile);
        File.Delete(CurrentHistory);
        Program.Check(UserDataDirectory.Open(Current, AppFolder, Previous).MigrationError is null &&
            !File.Exists(CopiedDraft) && !File.Exists(CurrentHistory) && File.Exists(PreviousDraft) && File.Exists(OldHistory),
            "Starting the renamed app again must not restore cleared data or remove the original files.");
        Console.WriteLine("PASS SQL Workbay migration preserves prior data without restoring cleared drafts and history");
    }
}
