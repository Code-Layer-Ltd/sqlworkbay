using System.IO;
using System.Windows;

namespace SqlWorkbay.App;

internal static class CrashReporter
{
    private static int _reported;

    internal static void Report(object error, string context)
    {
        // A dispatcher exception can also reach the entry point when it unwinds.
        if (Interlocked.Exchange(ref _reported, 1) != 0)
        {
            return;
        }

        string? path = null;
        try
        {
            path = WriteLog(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), error, context);
        }
        catch (Exception)
        {
            try
            {
                path = WriteLog(Path.GetTempPath(), error, context);
            }
            catch (Exception)
            {
                // Still report the failure if neither log directory is writable.
            }
        }

        string message = $"SQL Workbay encountered an unexpected error and will close.{Environment.NewLine}{Environment.NewLine}" +
            (path is not null ? $"Crash details were saved to:{Environment.NewLine}{path}" :
                $"A crash log could not be saved.{Environment.NewLine}{error.GetType().Name}");
        try
        {
            Console.Error.WriteLine(error);
        }
        catch (Exception)
        {
            // A Windows app can run without a console or a redirected error stream.
        }

        try
        {
            MessageBox.Show(message, "SQL Workbay Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception)
        {
            // The original failure must still end the process if the desktop is unavailable.
        }
    }

    internal static string WriteLog(string localFolder, object error, string context)
    {
        string directory = Path.Combine(localFolder, UserDataDirectory.FolderName, UserDataDirectory.CrashLogsFolder);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string name = FormattableString.Invariant($"crash-{now:yyyyMMdd-HHmmss-fffffff}-{Environment.ProcessId}.log");
        string path = Path.Combine(directory, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(path, $"SQL Workbay {typeof(App).Assembly.GetName().Version}{Environment.NewLine}" +
            $"UTC {now:O}{Environment.NewLine}{context}{Environment.NewLine}{Environment.Version} on {Environment.OSVersion}{Environment.NewLine}" +
            $"{Environment.NewLine}{error}");
        return path;
    }
}
