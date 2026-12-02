using System.Windows;

namespace SqlWorkbay.App;

public partial class App : Application
{
    internal static void ConfigureTextSelection()
    {
        // Draw the themed selection background behind the text instead of over it.
        AppContext.SetSwitch("Switch.System.Windows.Controls.Text.UseAdornerForTextboxSelectionRendering", false);
    }

    protected override void OnStartup(StartupEventArgs E)
    {
        ScrollWheel.Register();
        base.OnStartup(E);
        var Window = E.Args is ["--migrate-from", var LegacyDirectory]
            ? new MainWindow(UserDataDirectory.Open(LegacyDirectory))
            : new MainWindow();
        Window.Show();
    }
}
