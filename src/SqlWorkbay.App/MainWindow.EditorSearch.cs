using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand FindInEditorCommand { get; } = new("Find", nameof(FindInEditorCommand), typeof(MainWindow));
    public static RoutedUICommand ReplaceInEditorCommand { get; } = new("Replace", nameof(ReplaceInEditorCommand), typeof(MainWindow));
    public static RoutedUICommand FindNextInEditorCommand { get; } = new("Find Next", nameof(FindNextInEditorCommand), typeof(MainWindow));
    public static RoutedUICommand FindPreviousInEditorCommand { get; } = new("Find Previous", nameof(FindPreviousInEditorCommand), typeof(MainWindow));

    private void CanSearchEditor(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = !_closing && ActiveQuery is { } query &&
            (e.Command != ReplaceInEditorCommand || !query.Editor.IsReadOnly);

    private void CanNavigateEditorSearch(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = !_closing && ActiveQuery is { HasEditorSearchText: true };

    private void OpenEditorSearch(object sender, ExecutedRoutedEventArgs e) =>
        ActiveQuery?.OpenEditorSearch(replace: e.Command == ReplaceInEditorCommand);

    private void NavigateEditorSearch(object sender, ExecutedRoutedEventArgs e) =>
        ActiveQuery?.NavigateEditorSearch(previous: e.Command == FindPreviousInEditorCommand);
}
