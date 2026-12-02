using System.ComponentModel;
using System.Diagnostics;
using System.Windows;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private const string ProjectUrl = "https://github.com/Code-Layer-Ltd/sqlworkbay";

    private void OpenNewIssue(object sender, RoutedEventArgs e) => OpenHelpPage(ProjectUrl + "/issues/new");

    private void OpenProjectHome(object sender, RoutedEventArgs e) => OpenHelpPage(ProjectUrl);

    private void OpenHelpPage(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"The help page could not open. {exception.Message}", "SQL Workbay Help",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleWindowState(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
