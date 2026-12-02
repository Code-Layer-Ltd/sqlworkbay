using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand FormatSqlCommand { get; } = new("Format SQL", nameof(FormatSqlCommand), typeof(MainWindow));

    private void CanFormatSql(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = !IsClosing && ActiveQuery is { Provider.SupportsSqlFormatting: true, Editor: { IsReadOnly: false, Text.Length: > 0 } };

    private async void FormatSqlAsync(object Sender, ExecutedRoutedEventArgs E)
    {
        if (ActiveQuery is { Provider.SupportsSqlFormatting: true } Query)
        {
            Query.Editor.Focus();
            await Query.Editor.FormatSqlAsync();
        }
    }
}
