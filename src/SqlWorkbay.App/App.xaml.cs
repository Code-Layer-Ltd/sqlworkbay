using System.Windows;

namespace SqlWorkbay.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        ScrollWheel.Register();
        base.OnStartup(e);
        var window = e.Args is ["--migrate-from", var legacyDirectory]
            ? new MainWindow(UserDataDirectory.Open(legacyDirectory))
            : new MainWindow();
        window.Show();
    }
}
