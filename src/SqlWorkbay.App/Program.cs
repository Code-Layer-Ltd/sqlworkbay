using System.Windows;

namespace SqlWorkbay.App;

internal static class Program
{
    [STAThread]
    public static int Main()
    {
        AppDomain.CurrentDomain.UnhandledException += static (_, Args) =>
            CrashReporter.Report(Args.ExceptionObject, "Unhandled thread exception");

        try
        {
            App.ConfigureTextSelection();
            var AppValue = new App();
            AppValue.DispatcherUnhandledException += static (_, Args) =>
                CrashReporter.Report(Args.Exception, "Unhandled UI exception");
            AppValue.InitializeComponent();
            return AppValue.Run();
        }
        catch (Exception Error)
        {
            CrashReporter.Report(Error, "Application initialization or main loop");
            return 1;
        }
    }
}
