using System.IO;
using System.Windows;

namespace SqlWorkbay.App;

internal static class CrashReporter
{
    private static int Reported;

    internal static void Report(object Error, string Context)
    {
        // A dispatcher exception can also reach the entry point when it unwinds.
        if (Interlocked.Exchange(ref Reported, 1) != 0)
        {
            return;
        }

        string? FilePath = null;
        try
        {
            FilePath = WriteLog(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Error, Context);
        }
        catch (Exception)
        {
            try
            {
                FilePath = WriteLog(Path.GetTempPath(), Error, Context);
            }
            catch (Exception)
            {
                // Still report the failure if neither log directory is writable.
            }
        }

        string Message = $"SQL Workbay encountered an unexpected error and will close.{Environment.NewLine}{Environment.NewLine}" +
            (FilePath is not null ? $"Crash details were saved to:{Environment.NewLine}{FilePath}" :
                $"A crash log could not be saved.{Environment.NewLine}{Error.GetType().Name}");
        try
        {
            Console.Error.WriteLine(Error);
        }
        catch (Exception)
        {
            // A Windows app can run without a console or a redirected error stream.
        }

        try
        {
            MessageBox.Show(Message, "SQL Workbay Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception)
        {
            // The original failure must still end the process if the desktop is unavailable.
        }
    }

    internal static string WriteLog(string LocalFolder, object Error, string Context)
    {
        string DirectoryPath = Path.Combine(LocalFolder, UserDataDirectory.FolderName, UserDataDirectory.CrashLogsFolder);
        DateTimeOffset Now = DateTimeOffset.UtcNow;
        string Name = FormattableString.Invariant($"crash-{Now:yyyyMMdd-HHmmss-fffffff}-{Environment.ProcessId}.log");
        string FilePath = Path.Combine(DirectoryPath, Name);
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(FilePath, $"SQL Workbay {typeof(App).Assembly.GetName().Version}{Environment.NewLine}" +
            $"UTC {Now:O}{Environment.NewLine}{Context}{Environment.NewLine}{Environment.Version} on {Environment.OSVersion}{Environment.NewLine}" +
            $"{Environment.NewLine}{Error}");
        return FilePath;
    }
}
