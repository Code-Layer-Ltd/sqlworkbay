using System.Windows;

namespace SqlWorkbay.App;

public partial class SniLicenseDialog : Window
{
    internal SniLicenseDialog(string Terms)
    {
        InitializeComponent();
        LicenseTerms.Text = Terms;
        Loaded += (_, _) => LicenseTerms.Focus();
    }

    private void AcceptTerms(object Sender, RoutedEventArgs E) => DialogResult = true;
}
