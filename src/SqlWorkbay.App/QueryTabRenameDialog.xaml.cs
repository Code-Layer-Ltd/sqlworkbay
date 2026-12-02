using System.Windows;

namespace SqlWorkbay.App;

public partial class QueryTabRenameDialog : Window
{
    internal QueryTabRenameDialog(string name)
    {
        InitializeComponent();
        NameInput.Text = name;
        Loaded += (_, _) =>
        {
            NameInput.Focus();
            NameInput.SelectAll();
        };
    }

    internal string TabName => NameInput.Text.Trim();

    private void AcceptName(object sender, RoutedEventArgs e) => DialogResult = true;
}
