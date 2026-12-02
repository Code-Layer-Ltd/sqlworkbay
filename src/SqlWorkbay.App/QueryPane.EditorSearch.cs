using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class QueryPane
{
    private bool _changingSearchText;

    internal bool HasEditorSearchText => EditorFindInput.Text.Length > 0;

    private bool EditorSearchOpen => EditorSearchPanel.Visibility == Visibility.Visible;

    private StringComparison EditorSearchComparison => EditorSearchMatchCase.IsChecked == true
        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    internal void OpenEditorSearch(bool replace)
    {
        bool opening = !EditorSearchOpen;
        EditorSearchPanel.Visibility = Visibility.Visible;
        EditorReplaceRow.Visibility = replace ? Visibility.Visible : Visibility.Collapsed;
        if (opening && Editor.SelectedText is { Length: > 0 } selected && !selected.AsSpan().ContainsAny('\r', '\n'))
        {
            EditorFindInput.Text = selected;
        }
        if (opening || Editor.SearchMatch is null)
        {
            FindEditorMatch(Editor.SelectionStart, previous: false);
        }
        Editor.ResetCompletion();
        EditorFindInput.Focus();
        EditorFindInput.SelectAll();
    }

    internal void NavigateEditorSearch(bool previous)
    {
        if (!HasEditorSearchText)
        {
            return;
        }
        int start = Editor.SearchMatch is { } match
            ? previous ? match.Start : match.Start + match.Length
            : Editor.SelectionStart;
        if (!EditorSearchOpen && !previous && Editor.Text.AsSpan(start).StartsWith(EditorFindInput.Text, EditorSearchComparison))
        {
            start += EditorFindInput.Text.Length;
        }
        EditorSearchPanel.Visibility = Visibility.Visible;
        FindEditorMatch(start, previous);
        if (Editor.IsKeyboardFocusWithin && Editor.SelectionLength == 0 && Editor.SearchMatch is { } found)
        {
            Editor.CaretIndex = found.Start;
        }
    }

    private void OnEditorFindTextChanged(object sender, TextChangedEventArgs e) => RefreshEditorSearch();

    private void OnEditorSearchMatchCaseChanged(object sender, RoutedEventArgs e) => RefreshEditorSearch();

    private void RefreshEditorSearch()
    {
        if (EditorSearchOpen)
        {
            FindEditorMatch(Editor.SelectionStart, previous: false);
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnEditorSearchDocumentChanged(object sender, TextChangedEventArgs e)
    {
        if (EditorSearchOpen && !_changingSearchText)
        {
            FindEditorMatch(Editor.SelectionStart, previous: false, reveal: false);
        }
    }

    private void FindNextInEditor(object sender, RoutedEventArgs e) => NavigateEditorSearch(previous: false);
    private void FindPreviousInEditor(object sender, RoutedEventArgs e) => NavigateEditorSearch(previous: true);

    private void FindEditorMatch(int start, bool previous, bool reveal = true)
    {
        string text = Editor.Text;
        string term = EditorFindInput.Text;
        int index = -1;
        bool wrapped = false;
        if (term.Length > 0)
        {
            start = Math.Clamp(start, 0, text.Length);
            var comparison = EditorSearchComparison;
            index = previous ? text.AsSpan(0, start).LastIndexOf(term, comparison) : text.IndexOf(term, start, comparison);
            if (index < 0)
            {
                index = previous ? text.LastIndexOf(term, comparison) : text.IndexOf(term, comparison);
                wrapped = index >= 0;
            }
        }

        bool found = index >= 0;
        if (found)
        {
            Editor.SetSearchMatch(index, term.Length, reveal);
        }
        else
        {
            Editor.ClearSearchMatch();
        }
        EditorFindNextButton.IsEnabled = EditorFindPreviousButton.IsEnabled = found;
        EditorReplaceButton.IsEnabled = EditorReplaceAllButton.IsEnabled = found;
        EditorSearchStatus.Text = wrapped ? "Wrapped" : !found && term.Length > 0 ? "No matches" : "";
    }

    private void OnEditorSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseEditorSearch(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && EditorFindInput.IsKeyboardFocusWithin && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            NavigateEditorSearch(previous: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && EditorReplaceInput.IsKeyboardFocusWithin && Keyboard.Modifiers == ModifierKeys.None)
        {
            ReplaceInEditor(sender, e);
            e.Handled = true;
        }
    }

    private void OnEditorKeyDownDuringSearch(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && EditorSearchOpen)
        {
            CloseEditorSearch(sender, e);
            e.Handled = true;
        }
    }

    private void CloseEditorSearch(object sender, RoutedEventArgs e)
    {
        if (!Editor.IsKeyboardFocusWithin && Editor.SelectionLength == 0 && Editor.SearchMatch is { } match)
        {
            Editor.CaretIndex = match.Start;
        }
        Editor.ClearSearchMatch();
        EditorReplaceRow.Visibility = Visibility.Collapsed;
        EditorSearchPanel.Visibility = Visibility.Collapsed;
        Editor.Focus();
    }

    private void ReplaceInEditor(object sender, RoutedEventArgs e)
    {
        if (Editor.IsReadOnly || Editor.SearchMatch is not { } match)
        {
            return;
        }

        string replacement = EditorReplaceInput.Text;
        int selectionStart = ShiftPosition(Editor.SelectionStart, match.Start, match.Length, replacement.Length);
        int selectionEnd = ShiftPosition(Editor.SelectionStart + Editor.SelectionLength, match.Start, match.Length, replacement.Length);
        ApplySearchReplacement(match.Start, match.Length, replacement, selectionStart, selectionEnd);
        FindEditorMatch(match.Start + replacement.Length, previous: false);
        EditorSearchStatus.Text = "Replaced 1 match";
    }

    private void ReplaceAllInEditor(object sender, RoutedEventArgs e)
    {
        if (Editor.IsReadOnly || Editor.SearchMatch is null)
        {
            return;
        }

        string text = Editor.Text;
        string term = EditorFindInput.Text;
        string replacement = EditorReplaceInput.Text;
        var comparison = EditorSearchComparison;
        var rewritten = new StringBuilder();
        int selectionStart = Editor.SelectionStart;
        int selectionEnd = selectionStart + Editor.SelectionLength;
        int count = 0;
        int consumed = 0;
        for (int match = text.IndexOf(term, comparison); match >= 0; match = text.IndexOf(term, consumed, comparison))
        {
            rewritten.Append(text.AsSpan(consumed, match - consumed));
            selectionStart = ShiftPosition(selectionStart, rewritten.Length, term.Length, replacement.Length);
            selectionEnd = ShiftPosition(selectionEnd, rewritten.Length, term.Length, replacement.Length);
            rewritten.Append(replacement);
            consumed = match + term.Length;
            count++;
        }
        rewritten.Append(text.AsSpan(consumed));
        ApplySearchReplacement(0, text.Length, rewritten.ToString(), selectionStart, selectionEnd);
        FindEditorMatch(selectionStart, previous: false, reveal: false);
        EditorSearchStatus.Text = count == 1 ? "Replaced 1 match" : $"Replaced {count:N0} matches";
    }

    private void ApplySearchReplacement(int start, int length, string replacement, int selectionStart, int selectionEnd)
    {
        if (Editor.Text.AsSpan(start, length).SequenceEqual(replacement))
        {
            return;
        }

        _changingSearchText = true;
        Editor.BeginChange();
        try
        {
            Editor.Select(start, length);
            Editor.SelectedText = replacement;
            Editor.Select(selectionStart, selectionEnd - selectionStart);
        }
        finally
        {
            Editor.EndChange();
            _changingSearchText = false;
        }
    }

    private static int ShiftPosition(int position, int start, int originalLength, int replacementLength)
    {
        int offset = position - start;
        if (offset <= 0)
        {
            return position;
        }
        return offset >= originalLength ? position + replacementLength - originalLength : start + Math.Min(offset, replacementLength);
    }
}
