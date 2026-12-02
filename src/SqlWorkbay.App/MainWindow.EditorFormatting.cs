using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand FormatSqlCommand { get; } = new("Format SQL", nameof(FormatSqlCommand), typeof(MainWindow));

    private void CanFormatSql(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = !IsClosing && ActiveQuery is { Engine: not DatabaseEngine.MongoDb, Editor: { IsReadOnly: false, Text.Length: > 0 } };

    private async void FormatSqlAsync(object Sender, ExecutedRoutedEventArgs E)
    {
        if (ActiveQuery is { Engine: not DatabaseEngine.MongoDb } Query)
        {
            Query.Editor.Focus();
            await Query.Editor.FormatSqlAsync();
        }
    }
}
