using System.IO;
using System.Windows;

namespace SqlWorkbay.App;

public partial class App : Application
{
    internal static void ConfigureTextSelection()
    {
        // Draw the themed selection background behind the text instead of over it.
        AppContext.SetSwitch("Switch.System.Windows.Controls.Text.UseAdornerForTextboxSelectionRendering", false);
    }

    protected override async void OnStartup(StartupEventArgs E)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        ScrollWheel.Register();
        base.OnStartup(E);

        try
        {
            var (License, Accepted) = await Task.Run(() =>
            {
                var CurrentLicense = SniLicense.Load(AppContext.BaseDirectory, UserDataDirectory.GetPath());
                return (CurrentLicense, CurrentLicense.IsAccepted);
            });
            if (!Accepted)
            {
                if (new SniLicenseDialog(License.Terms).ShowDialog() != true)
                {
                    Shutdown();
                    return;
                }

                await Task.Run(License.Accept);
            }
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("Could not load or save acceptance of the Microsoft SQL Client SNI license terms." +
                Environment.NewLine + Error.Message,
                "SQL Workbay", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        var Window = E.Args is ["--migrate-from", var LegacyDirectory]
            ? new MainWindow(UserDataDirectory.Open(LegacyDirectory))
            : new MainWindow();
        MainWindow = Window;
        ShutdownMode = ShutdownMode.OnLastWindowClose;
        Window.Show();
    }
}
