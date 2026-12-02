using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand FindInEditorCommand { get; } = new("Find", nameof(FindInEditorCommand), typeof(MainWindow));
    public static RoutedUICommand ReplaceInEditorCommand { get; } = new("Replace", nameof(ReplaceInEditorCommand), typeof(MainWindow));
    public static RoutedUICommand FindNextInEditorCommand { get; } = new("Find Next", nameof(FindNextInEditorCommand), typeof(MainWindow));
    public static RoutedUICommand FindPreviousInEditorCommand { get; } = new("Find Previous", nameof(FindPreviousInEditorCommand), typeof(MainWindow));

    private void CanSearchEditor(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = !IsClosing && ActiveQuery is { } Query &&
            (E.Command != ReplaceInEditorCommand || !Query.Editor.IsReadOnly);

    private void CanNavigateEditorSearch(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = !IsClosing && ActiveQuery is { HasEditorSearchText: true };

    private void OpenEditorSearch(object Sender, ExecutedRoutedEventArgs E) =>
        ActiveQuery?.OpenEditorSearch(Replace: E.Command == ReplaceInEditorCommand);

    private void NavigateEditorSearch(object Sender, ExecutedRoutedEventArgs E) =>
        ActiveQuery?.NavigateEditorSearch(Previous: E.Command == FindPreviousInEditorCommand);
}
