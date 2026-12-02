using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class QueryPane
{
    private bool ChangingSearchText;

    internal bool HasEditorSearchText => EditorFindInput.Text.Length > 0;

    private bool EditorSearchOpen => EditorSearchPanel.Visibility == Visibility.Visible;

    private StringComparison EditorSearchComparison => EditorSearchMatchCase.IsChecked == true
        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    internal void OpenEditorSearch(bool Replace)
    {
        bool Opening = !EditorSearchOpen;
        EditorSearchPanel.Visibility = Visibility.Visible;
        EditorReplaceRow.Visibility = Replace ? Visibility.Visible : Visibility.Collapsed;
        if (Opening && Editor.SelectedText is { Length: > 0 } Selected && !Selected.AsSpan().ContainsAny('\r', '\n'))
        {
            EditorFindInput.Text = Selected;
        }
        if (Opening || Editor.SearchMatch is null)
        {
            FindEditorMatch(Editor.SelectionStart, Previous: false);
        }
        Editor.ResetCompletion();
        EditorFindInput.Focus();
        EditorFindInput.SelectAll();
    }

    internal void NavigateEditorSearch(bool Previous)
    {
        if (!HasEditorSearchText)
        {
            return;
        }
        int Start = Editor.SearchMatch is { } Match
            ? Previous ? Match.Start : Match.Start + Match.Length
            : Editor.SelectionStart;
        if (!EditorSearchOpen && !Previous && Editor.Text.AsSpan(Start).StartsWith(EditorFindInput.Text, EditorSearchComparison))
        {
            Start += EditorFindInput.Text.Length;
        }
        EditorSearchPanel.Visibility = Visibility.Visible;
        FindEditorMatch(Start, Previous);
        if (Editor.IsKeyboardFocusWithin && Editor.SelectionLength == 0 && Editor.SearchMatch is { } Found)
        {
            Editor.CaretIndex = Found.Start;
        }
    }

    private void OnEditorFindTextChanged(object Sender, TextChangedEventArgs E) => RefreshEditorSearch();

    private void OnEditorSearchMatchCaseChanged(object Sender, RoutedEventArgs E) => RefreshEditorSearch();

    private void RefreshEditorSearch()
    {
        if (EditorSearchOpen)
        {
            FindEditorMatch(Editor.SelectionStart, Previous: false);
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnEditorSearchDocumentChanged(object Sender, TextChangedEventArgs E)
    {
        if (EditorSearchOpen && !ChangingSearchText)
        {
            FindEditorMatch(Editor.SelectionStart, Previous: false, Reveal: false);
        }
    }

    private void FindNextInEditor(object Sender, RoutedEventArgs E) => NavigateEditorSearch(Previous: false);
    private void FindPreviousInEditor(object Sender, RoutedEventArgs E) => NavigateEditorSearch(Previous: true);

    private void FindEditorMatch(int Start, bool Previous, bool Reveal = true)
    {
        string Text = Editor.Text;
        string Term = EditorFindInput.Text;
        int Index = -1;
        bool Wrapped = false;
        if (Term.Length > 0)
        {
            Start = Math.Clamp(Start, 0, Text.Length);
            var Comparison = EditorSearchComparison;
            Index = Previous ? Text.AsSpan(0, Start).LastIndexOf(Term, Comparison) : Text.IndexOf(Term, Start, Comparison);
            if (Index < 0)
            {
                Index = Previous ? Text.LastIndexOf(Term, Comparison) : Text.IndexOf(Term, Comparison);
                Wrapped = Index >= 0;
            }
        }

        bool Found = Index >= 0;
        if (Found)
        {
            Editor.SetSearchMatch(Index, Term.Length, Reveal);
        }
        else
        {
            Editor.ClearSearchMatch();
        }
        EditorFindNextButton.IsEnabled = EditorFindPreviousButton.IsEnabled = Found;
        EditorReplaceButton.IsEnabled = EditorReplaceAllButton.IsEnabled = Found;
        EditorSearchStatus.Text = Wrapped ? "Wrapped" : !Found && Term.Length > 0 ? "No matches" : "";
    }

    private void OnEditorSearchKeyDown(object Sender, KeyEventArgs E)
    {
        if (E.Key == Key.Escape)
        {
            CloseEditorSearch(Sender, E);
            E.Handled = true;
        }
        else if (E.Key == Key.Enter && EditorFindInput.IsKeyboardFocusWithin && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            NavigateEditorSearch(Previous: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            E.Handled = true;
        }
        else if (E.Key == Key.Enter && EditorReplaceInput.IsKeyboardFocusWithin && Keyboard.Modifiers == ModifierKeys.None)
        {
            ReplaceInEditor(Sender, E);
            E.Handled = true;
        }
    }

    private void OnEditorKeyDownDuringSearch(object Sender, KeyEventArgs E)
    {
        if (E.Key == Key.Escape && EditorSearchOpen)
        {
            CloseEditorSearch(Sender, E);
            E.Handled = true;
        }
    }

    private void CloseEditorSearch(object Sender, RoutedEventArgs E)
    {
        if (!Editor.IsKeyboardFocusWithin && Editor.SelectionLength == 0 && Editor.SearchMatch is { } Match)
        {
            Editor.CaretIndex = Match.Start;
        }
        Editor.ClearSearchMatch();
        EditorReplaceRow.Visibility = Visibility.Collapsed;
        EditorSearchPanel.Visibility = Visibility.Collapsed;
        Editor.Focus();
    }

    private void ReplaceInEditor(object Sender, RoutedEventArgs E)
    {
        if (Editor.IsReadOnly || Editor.SearchMatch is not { } Match)
        {
            return;
        }

        string Replacement = EditorReplaceInput.Text;
        int SelectionStart = ShiftPosition(Editor.SelectionStart, Match.Start, Match.Length, Replacement.Length);
        int SelectionEnd = ShiftPosition(Editor.SelectionStart + Editor.SelectionLength, Match.Start, Match.Length, Replacement.Length);
        ApplySearchReplacement(Match.Start, Match.Length, Replacement, SelectionStart, SelectionEnd);
        FindEditorMatch(Match.Start + Replacement.Length, Previous: false);
        EditorSearchStatus.Text = "Replaced 1 match";
    }

    private void ReplaceAllInEditor(object Sender, RoutedEventArgs E)
    {
        if (Editor.IsReadOnly || Editor.SearchMatch is null)
        {
            return;
        }

        string Text = Editor.Text;
        string Term = EditorFindInput.Text;
        string Replacement = EditorReplaceInput.Text;
        var Comparison = EditorSearchComparison;
        var Rewritten = new StringBuilder();
        int SelectionStart = Editor.SelectionStart;
        int SelectionEnd = SelectionStart + Editor.SelectionLength;
        int Count = 0;
        int Consumed = 0;
        for (int Match = Text.IndexOf(Term, Comparison); Match >= 0; Match = Text.IndexOf(Term, Consumed, Comparison))
        {
            Rewritten.Append(Text.AsSpan(Consumed, Match - Consumed));
            SelectionStart = ShiftPosition(SelectionStart, Rewritten.Length, Term.Length, Replacement.Length);
            SelectionEnd = ShiftPosition(SelectionEnd, Rewritten.Length, Term.Length, Replacement.Length);
            Rewritten.Append(Replacement);
            Consumed = Match + Term.Length;
            Count++;
        }
        Rewritten.Append(Text.AsSpan(Consumed));
        ApplySearchReplacement(0, Text.Length, Rewritten.ToString(), SelectionStart, SelectionEnd);
        FindEditorMatch(SelectionStart, Previous: false, Reveal: false);
        EditorSearchStatus.Text = Count == 1 ? "Replaced 1 match" : $"Replaced {Count:N0} matches";
    }

    private void ApplySearchReplacement(int Start, int Length, string Replacement, int SelectionStart, int SelectionEnd)
    {
        if (Editor.Text.AsSpan(Start, Length).SequenceEqual(Replacement))
        {
            return;
        }

        ChangingSearchText = true;
        Editor.BeginChange();
        try
        {
            Editor.Select(Start, Length);
            Editor.SelectedText = Replacement;
            Editor.Select(SelectionStart, SelectionEnd - SelectionStart);
        }
        finally
        {
            Editor.EndChange();
            ChangingSearchText = false;
        }
    }

    private static int ShiftPosition(int Position, int Start, int OriginalLength, int ReplacementLength)
    {
        int Offset = Position - Start;
        if (Offset <= 0)
        {
            return Position;
        }
        return Offset >= OriginalLength ? Position + ReplacementLength - OriginalLength : Start + Math.Min(Offset, ReplacementLength);
    }
}
