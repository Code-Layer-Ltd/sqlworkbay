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
    private static async Task CheckEditorSearchAsync(MainWindow Window, QueryPane Query)
    {
        var Editor = Query.Editor;
        string Original = Editor.Text;
        int OriginalStart = Editor.SelectionStart;
        int OriginalLength = Editor.SelectionLength;
        var Panel = Find<Border>(Query, "EditorSearchPanel");
        var FindValue = Find<TextBox>(Query, "EditorFindInput");
        var Replace = Find<TextBox>(Query, "EditorReplaceInput");
        var Status = Find<TextBlock>(Query, "EditorSearchStatus");
        var MatchCase = Find<CheckBox>(Query, "EditorSearchMatchCase");
        var Next = Find<Button>(Query, "EditorFindNextButton");

        try
        {
            const string Sample = "SELECT Alpha, ALPHA, alpha FROM alpha;";
            Editor.Text = Sample;
            Editor.Select(0, 6);
            Program.Check(Window.InputBindings.OfType<KeyBinding>().Any(Binding => Binding.Key == Key.F &&
                Binding.Modifiers == ModifierKeys.Control && Binding.Command == MainWindow.FindInEditorCommand) &&
                Window.InputBindings.OfType<KeyBinding>().Any(Binding => Binding.Key == Key.H &&
                    Binding.Modifiers == ModifierKeys.Control && Binding.Command == MainWindow.ReplaceInEditorCommand),
                "Find and Replace must have their editor shortcuts.");
            MainWindow.FindInEditorCommand.Execute(null, Window);
            Program.Check(Panel.Visibility == Visibility.Visible && FindValue.Text == "SELECT" && Editor.SearchMatch == (0, 6),
                "Find must open in the active query and seed a single-line selection.");

            FindValue.Text = "alpha";
            Program.Check(Editor.SearchMatch == (Sample.IndexOf("Alpha", StringComparison.Ordinal), 5),
                "Find must match case-insensitively by default.");
            Click(Next);
            Program.Check(Editor.SearchMatch == (Sample.IndexOf("ALPHA", StringComparison.Ordinal), 5) && Query.SelectedSql == "SELECT",
                "Find next must highlight the next match without changing the SQL selected for execution.");
            MainWindow.FindPreviousInEditorCommand.Execute(null, Window);
            MainWindow.FindPreviousInEditorCommand.Execute(null, Window);
            Program.Check(Editor.SearchMatch == (Sample.LastIndexOf("alpha", StringComparison.Ordinal), 5) && Status.Text == "Wrapped",
                "Find previous must wrap to the end of the document.");
            MatchCase.IsChecked = true;
            Program.Check(Editor.SearchMatch == (Sample.IndexOf("alpha", StringComparison.Ordinal), 5),
                "Match case must skip occurrences with a different case.");

            MainWindow.ReplaceInEditorCommand.Execute(null, Window);
            Program.Check(Find<DockPanel>(Query, "EditorReplaceRow").Visibility == Visibility.Visible,
                "Replace must show the replacement field without resetting the search.");
            Replace.Text = "row";
            Click(Find<Button>(Query, "EditorReplaceButton"));
            const string SingleReplacement = "SELECT Alpha, ALPHA, row FROM alpha;";
            Program.Check(Editor.Text == SingleReplacement && Editor.SearchMatch ==
                (SingleReplacement.LastIndexOf("alpha", StringComparison.Ordinal), 5),
                "Replace must change only the highlighted occurrence and advance to the next.");

            MatchCase.IsChecked = false;
            Replace.Text = "item";
            Click(Find<Button>(Query, "EditorReplaceAllButton"));
            Program.Check(Editor.Text == "SELECT item, item, row FROM item;" && Status.Text == "Replaced 3 matches" &&
                Query.SelectedSql == "SELECT", "Replace All must change every match without changing the selected SQL.");
            Program.Check(Editor.Undo() && Editor.Text == SingleReplacement && Editor.Undo() && Editor.Text == Sample,
                "Each replacement command must produce one undo step.");
            Editor.Select(0, 6);
            FindValue.Text = "missing text";
            Program.Check(Editor.SearchMatch is null && Status.Text == "No matches" && !Next.IsEnabled,
                "An unsuccessful search must clear the highlight and disable navigation.");

            FindValue.Text = "alpha";
            PressEscape();
            Program.Check(Panel.Visibility == Visibility.Collapsed && Editor.SearchMatch is null && Query.SelectedSql == "SELECT",
                "Escape must dismiss Find and Replace, clear the highlight, and preserve the original selection.");

            Editor.Text = "SELECT needle;\r\n" + string.Concat(Enumerable.Repeat("-- Long script padding\r\n", 45_000));
            Editor.CaretIndex = 0;
            Editor.ScrollToHome();
            MainWindow.FindInEditorCommand.Execute(null, Window);
            FindValue.Text = "needle";
            Window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Input);
            var Adorners = AdornerLayer.GetAdornerLayer(Editor).GetAdorners(Editor) ?? [];
            Program.Check(Editor.HighlightTokens.Count == 0 && Editor.SearchMatch == (7, 6) &&
                Adorners.Any(Adorner => VisualTreeHelper.GetChildrenCount(Adorner) == 1 &&
                    VisualTreeHelper.GetChild(Adorner, 0) is DrawingVisual { Drawing.Bounds.IsEmpty: false }),
                "A search match must still be drawn when a long script uses the editor's native text rendering.");
        }
        finally
        {
            if (Panel.Visibility == Visibility.Visible)
            {
                PressEscape();
            }
            Editor.Text = Original;
            Editor.Select(OriginalStart, OriginalLength);
        }
        Console.WriteLine("PASS query editor find, replace, match navigation, selection, and undo");

        void PressEscape() => FindValue.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(FindValue), 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });
    }
}
