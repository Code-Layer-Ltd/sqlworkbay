using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SqlWorkbay.App;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static async Task CheckEditorSearchAsync(MainWindow window, QueryPane query)
    {
        var editor = query.Editor;
        string original = editor.Text;
        int originalStart = editor.SelectionStart;
        int originalLength = editor.SelectionLength;
        var panel = Find<Border>(query, "EditorSearchPanel");
        var find = Find<TextBox>(query, "EditorFindInput");
        var replace = Find<TextBox>(query, "EditorReplaceInput");
        var status = Find<TextBlock>(query, "EditorSearchStatus");
        var matchCase = Find<CheckBox>(query, "EditorSearchMatchCase");
        var next = Find<Button>(query, "EditorFindNextButton");

        try
        {
            const string sample = "SELECT Alpha, ALPHA, alpha FROM alpha;";
            editor.Text = sample;
            editor.Select(0, 6);
            Program.Check(window.InputBindings.OfType<KeyBinding>().Any(binding => binding.Key == Key.F &&
                binding.Modifiers == ModifierKeys.Control && binding.Command == MainWindow.FindInEditorCommand) &&
                window.InputBindings.OfType<KeyBinding>().Any(binding => binding.Key == Key.H &&
                    binding.Modifiers == ModifierKeys.Control && binding.Command == MainWindow.ReplaceInEditorCommand),
                "Find and Replace must have their editor shortcuts.");
            MainWindow.FindInEditorCommand.Execute(null, window);
            Program.Check(panel.Visibility == Visibility.Visible && find.Text == "SELECT" && editor.SearchMatch == (0, 6),
                "Find must open in the active query and seed a single-line selection.");

            find.Text = "alpha";
            Program.Check(editor.SearchMatch == (sample.IndexOf("Alpha", StringComparison.Ordinal), 5),
                "Find must match case-insensitively by default.");
            Click(next);
            Program.Check(editor.SearchMatch == (sample.IndexOf("ALPHA", StringComparison.Ordinal), 5) && query.SelectedSql == "SELECT",
                "Find next must highlight the next match without changing the SQL selected for execution.");
            MainWindow.FindPreviousInEditorCommand.Execute(null, window);
            MainWindow.FindPreviousInEditorCommand.Execute(null, window);
            Program.Check(editor.SearchMatch == (sample.LastIndexOf("alpha", StringComparison.Ordinal), 5) && status.Text == "Wrapped",
                "Find previous must wrap to the end of the document.");
            matchCase.IsChecked = true;
            Program.Check(editor.SearchMatch == (sample.IndexOf("alpha", StringComparison.Ordinal), 5),
                "Match case must skip occurrences with a different case.");

            MainWindow.ReplaceInEditorCommand.Execute(null, window);
            Program.Check(Find<DockPanel>(query, "EditorReplaceRow").Visibility == Visibility.Visible,
                "Replace must show the replacement field without resetting the search.");
            replace.Text = "row";
            Click(Find<Button>(query, "EditorReplaceButton"));
            const string singleReplacement = "SELECT Alpha, ALPHA, row FROM alpha;";
            Program.Check(editor.Text == singleReplacement && editor.SearchMatch ==
                (singleReplacement.LastIndexOf("alpha", StringComparison.Ordinal), 5),
                "Replace must change only the highlighted occurrence and advance to the next.");

            matchCase.IsChecked = false;
            replace.Text = "item";
            Click(Find<Button>(query, "EditorReplaceAllButton"));
            Program.Check(editor.Text == "SELECT item, item, row FROM item;" && status.Text == "Replaced 3 matches" &&
                query.SelectedSql == "SELECT", "Replace All must change every match without changing the selected SQL.");
            Program.Check(editor.Undo() && editor.Text == singleReplacement && editor.Undo() && editor.Text == sample,
                "Each replacement command must produce one undo step.");
            editor.Select(0, 6);
            find.Text = "missing text";
            Program.Check(editor.SearchMatch is null && status.Text == "No matches" && !next.IsEnabled,
                "An unsuccessful search must clear the highlight and disable navigation.");

            find.Text = "alpha";
            PressEscape();
            Program.Check(panel.Visibility == Visibility.Collapsed && editor.SearchMatch is null && query.SelectedSql == "SELECT",
                "Escape must dismiss Find and Replace, clear the highlight, and preserve the original selection.");

            editor.Text = "SELECT needle;\r\n" + string.Concat(Enumerable.Repeat("-- Long script padding\r\n", 45_000));
            editor.CaretIndex = 0;
            editor.ScrollToHome();
            MainWindow.FindInEditorCommand.Execute(null, window);
            find.Text = "needle";
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Input);
            var adorners = AdornerLayer.GetAdornerLayer(editor).GetAdorners(editor) ?? [];
            Program.Check(editor.HighlightTokens.Count == 0 && editor.SearchMatch == (7, 6) &&
                adorners.Any(adorner => VisualTreeHelper.GetChildrenCount(adorner) == 1 &&
                    VisualTreeHelper.GetChild(adorner, 0) is DrawingVisual { Drawing.Bounds.IsEmpty: false }),
                "A search match must still be drawn when a long script uses the editor's native text rendering.");
        }
        finally
        {
            if (panel.Visibility == Visibility.Visible)
            {
                PressEscape();
            }
            editor.Text = original;
            editor.Select(originalStart, originalLength);
        }
        Console.WriteLine("PASS query editor find, replace, match navigation, selection, and undo");

        void PressEscape() => find.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(find), 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });
    }
}
