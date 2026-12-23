using System.IO;

namespace SqlWorkbay.App;

internal sealed record UserDataDirectory(string DirectoryPath, string? MigrationError)
{
    internal const string FolderName = "SqlWorkbay";
    internal const string PreviousFolderName = "OpenSQLManagementStudio";
    internal const string ConnectionFile = "connection.json";
    internal const string ProfilesFile = "connection-profiles.json";
    internal const string EnvironmentsFile = "connection-environments.json";
    internal const string SettingsFile = "settings.json";
    internal const string HistoryFile = "query-history.json";
    internal const string QueryDraftsFolder = "QueryDrafts";
    internal const string CrashLogsFolder = "CrashLogs";

    internal static string GetPath()
    {
        string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(LocalAppData))
        {
            throw new IOException("Windows did not provide a LocalAppData folder for this user.");
        }

        return Path.Combine(LocalAppData, FolderName);
    }

    internal static UserDataDirectory Open(string? LegacyDirectory = null)
    {
        string Destination = GetPath();
        return Open(Destination, LegacyDirectory ?? AppContext.BaseDirectory,
            Path.Combine(Path.GetDirectoryName(Destination)!, PreviousFolderName));
    }

    internal static UserDataDirectory Open(string Destination, string LegacyDirectory, string? PreviousUserData = null)
    {
        Directory.CreateDirectory(Destination);
        var Errors = new List<string>();
        if (PreviousUserData is not null)
        {
            MigratePreviousUserData(PreviousUserData, Destination, Errors);
        }
        if (!Directory.Exists(LegacyDirectory))
        {
            Errors.Add($"Could not open the previous data folder: {LegacyDirectory}");
        }
        else
        {
            CopyDataFiles(LegacyDirectory, Destination, Errors);
        }
        return new UserDataDirectory(Destination, Errors.Count == 0 ? null : string.Join(Environment.NewLine, Errors));
    }

    private static void MigratePreviousUserData(string Source, string Destination, List<string> Errors)
    {
        string Marker = Path.Combine(Destination, ".legacy-data-imported");
        if (File.Exists(Marker) || !Directory.Exists(Source))
        {
            return;
        }

        CopyDataFiles(Source, Destination, Errors);
        try
        {
            CopyFolder(Source, Destination, QueryDraftsFolder, QueryDraftStore.SnapshotPattern);
            CopyFolder(Source, Destination, CrashLogsFolder, "crash-*.log");
            if (Errors.Count == 0)
            {
                // Remember a successful import so that clearing history or drafts does not bring them back.
                using var Completed = File.Open(Marker, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
            }
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException)
        {
            Errors.Add($"Could not finish importing data from {PreviousFolderName}. {Error.Message}");
        }
    }

    private static void CopyDataFiles(string Source, string Destination, List<string> Errors)
    {
        foreach (string Name in new[] { ConnectionFile, ProfilesFile, EnvironmentsFile, SettingsFile, HistoryFile })
        {
            try
            {
                CopyIfMissing(Path.Combine(Source, Name), Path.Combine(Destination, Name));
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException)
            {
                Errors.Add($"Could not import {Name}. {Error.Message}");
            }
        }
    }

    private static void CopyFolder(string Source, string Destination, string Name, string Pattern)
    {
        string SourceFolder = Path.Combine(Source, Name);
        if (!Directory.Exists(SourceFolder))
        {
            return;
        }

        string DestinationFolder = Directory.CreateDirectory(Path.Combine(Destination, Name)).FullName;
        foreach (string FilePath in Directory.EnumerateFiles(SourceFolder, Pattern))
        {
            CopyIfMissing(FilePath, Path.Combine(DestinationFolder, Path.GetFileName(FilePath)));
        }
    }

    private static void CopyIfMissing(string Source, string Destination)
    {
        if (File.Exists(Destination))
        {
            return;
        }

        FileStream Input;
        try
        {
            Input = File.Open(Source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return;
        }

        string TemporaryPath = $"{Destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (Input)
            {
                using (var Output = File.Open(TemporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    Input.CopyTo(Output);
                }
                File.SetLastWriteTimeUtc(TemporaryPath, File.GetLastWriteTimeUtc(Input.SafeFileHandle));
            }

            try
            {
                File.Move(TemporaryPath, Destination);
            }
            catch (IOException) when (File.Exists(Destination))
            {
                // A second instance can finish migrating or save newer data while this instance copies.
            }
        }
        finally
        {
            try
            {
                File.Delete(TemporaryPath);
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException)
            {
                // Preserve the original migration error.
            }
        }
    }
}
