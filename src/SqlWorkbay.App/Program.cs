using System.Windows;

namespace SqlWorkbay.App;

internal static class Program
{
    [STAThread]
    public static int Main()
    {
        AppDomain.CurrentDomain.UnhandledException += static (_, args) =>
            CrashReporter.Report(args.ExceptionObject, "Unhandled thread exception");

        try
        {
            var app = new App();
            app.DispatcherUnhandledException += static (_, args) =>
                CrashReporter.Report(args.Exception, "Unhandled UI exception");
            app.InitializeComponent();
            return app.Run();
        }
        catch (Exception exception)
        {
            CrashReporter.Report(exception, "Application initialization or main loop");
            return 1;
        }
    }
}
