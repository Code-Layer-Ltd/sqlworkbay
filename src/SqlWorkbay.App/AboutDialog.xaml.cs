using System.Reflection;
using System.Windows;
using System.Windows.Navigation;

namespace SqlWorkbay.App;

public partial class AboutDialog : Window
{
    internal AboutDialog(string RepositoryUrl)
    {
        InitializeComponent();
        var Assembly = typeof(AboutDialog).Assembly;
        string? Version = Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        VersionText.Text = $"Version {Version?.Split('+', 2)[0] ?? Assembly.GetName().Version?.ToString()}";
        RepositoryLink.NavigateUri = new Uri(RepositoryUrl);
    }

    private void OpenRepository(object Sender, RequestNavigateEventArgs E)
    {
        E.Handled = true;
        MainWindow.OpenHelpPage(this, E.Uri.AbsoluteUri);
    }
}
