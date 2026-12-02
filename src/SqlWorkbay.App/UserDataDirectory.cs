using System.IO;

namespace SqlWorkbay.App;

internal sealed record UserDataDirectory(string DirectoryPath, string? MigrationError)
{
    internal const string FolderName = "SqlWorkbay";
    internal const string PreviousFolderName = "OpenSQLManagementStudio";
    internal const string ConnectionFile = "connection.json";
    internal const string ProfilesFile = "connection-profiles.json";
    internal const string SettingsFile = "settings.json";
    internal const string HistoryFile = "query-history.json";
    internal const string QueryDraftsFolder = "QueryDrafts";
    internal const string CrashLogsFolder = "CrashLogs";

    internal static UserDataDirectory Open(string? legacyDirectory = null)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(localAppData))
        {
            throw new IOException("Windows did not provide a LocalAppData folder for this user.");
        }

        return Open(Path.Combine(localAppData, FolderName), legacyDirectory ?? AppContext.BaseDirectory,
            Path.Combine(localAppData, PreviousFolderName));
    }

    internal static UserDataDirectory Open(string destination, string legacyDirectory, string? previousUserData = null)
    {
        Directory.CreateDirectory(destination);
        var errors = new List<string>();
        if (previousUserData is not null)
        {
            MigratePreviousUserData(previousUserData, destination, errors);
        }
        if (!Directory.Exists(legacyDirectory))
        {
            errors.Add($"Could not open the previous data folder: {legacyDirectory}");
        }
        else
        {
            CopyDataFiles(legacyDirectory, destination, errors);
        }
        return new UserDataDirectory(destination, errors.Count == 0 ? null : string.Join(Environment.NewLine, errors));
    }

    private static void MigratePreviousUserData(string source, string destination, List<string> errors)
    {
        string marker = Path.Combine(destination, ".legacy-data-imported");
        if (File.Exists(marker) || !Directory.Exists(source))
        {
            return;
        }

        CopyDataFiles(source, destination, errors);
        try
        {
            CopyFolder(source, destination, QueryDraftsFolder, QueryDraftStore.SnapshotPattern);
            CopyFolder(source, destination, CrashLogsFolder, "crash-*.log");
            if (errors.Count == 0)
            {
                // Remember a successful import so that clearing history or drafts does not bring them back.
                using var completed = File.Open(marker, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            errors.Add($"Could not finish importing data from {PreviousFolderName}. {exception.Message}");
        }
    }

    private static void CopyDataFiles(string source, string destination, List<string> errors)
    {
        foreach (string name in new[] { ConnectionFile, ProfilesFile, SettingsFile, HistoryFile })
        {
            try
            {
                CopyIfMissing(Path.Combine(source, name), Path.Combine(destination, name));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add($"Could not import {name}. {exception.Message}");
            }
        }
    }

    private static void CopyFolder(string source, string destination, string name, string pattern)
    {
        string sourceFolder = Path.Combine(source, name);
        if (!Directory.Exists(sourceFolder))
        {
            return;
        }

        string destinationFolder = Directory.CreateDirectory(Path.Combine(destination, name)).FullName;
        foreach (string path in Directory.EnumerateFiles(sourceFolder, pattern))
        {
            CopyIfMissing(path, Path.Combine(destinationFolder, Path.GetFileName(path)));
        }
    }

    private static void CopyIfMissing(string source, string destination)
    {
        if (File.Exists(destination))
        {
            return;
        }

        FileStream input;
        try
        {
            input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return;
        }

        string temporaryPath = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (input)
            {
                using (var output = File.Open(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                }
                File.SetLastWriteTimeUtc(temporaryPath, File.GetLastWriteTimeUtc(input.SafeFileHandle));
            }

            try
            {
                File.Move(temporaryPath, destination);
            }
            catch (IOException) when (File.Exists(destination))
            {
                // A second instance can finish migrating or save newer data while this instance copies.
            }
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Preserve the original migration error.
            }
        }
    }
}
