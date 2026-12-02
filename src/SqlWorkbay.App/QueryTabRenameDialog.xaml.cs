using System.Windows;

namespace SqlWorkbay.App;

public partial class QueryTabRenameDialog : Window
{
    internal QueryTabRenameDialog(string Name)
    {
        InitializeComponent();
        NameInput.Text = Name;
        Loaded += (_, _) =>
        {
            NameInput.Focus();
            NameInput.SelectAll();
        };
    }

    internal string TabName => NameInput.Text.Trim();

    private void AcceptName(object Sender, RoutedEventArgs E) => DialogResult = true;
}
