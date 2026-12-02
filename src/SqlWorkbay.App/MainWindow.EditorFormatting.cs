using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand FormatSqlCommand { get; } = new("Format SQL", nameof(FormatSqlCommand), typeof(MainWindow));

    private void CanFormatSql(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = !_closing && ActiveQuery is { Editor: { IsReadOnly: false, Text.Length: > 0 } };

    private async void FormatSql(object sender, ExecutedRoutedEventArgs e)
    {
        if (ActiveQuery is { } query)
        {
            query.Editor.Focus();
            await query.Editor.FormatSqlAsync();
        }
    }
}
