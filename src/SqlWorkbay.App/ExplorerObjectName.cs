using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public sealed class ExplorerObjectName : TextBlock
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(ExplorerObjectName), new PropertyMetadata("", UpdateText));

    public static readonly DependencyProperty HighlightsProperty = DependencyProperty.Register(
        nameof(Highlights), typeof(IReadOnlyList<SqlTextSpan>), typeof(ExplorerObjectName),
        new PropertyMetadata(Array.Empty<SqlTextSpan>(), UpdateText));

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public IReadOnlyList<SqlTextSpan> Highlights
    {
        get => (IReadOnlyList<SqlTextSpan>)GetValue(HighlightsProperty);
        set => SetValue(HighlightsProperty, value);
    }

    private static void UpdateText(DependencyObject Sender, DependencyPropertyChangedEventArgs E) =>
        ((ExplorerObjectName)Sender).UpdateText();

    private void UpdateText()
    {
        string TextValue = Label ?? "";
        Inlines.Clear();
        int End = 0;
        foreach (var Match in Highlights)
        {
            if (Match.Start >= TextValue.Length)
            {
                break;
            }
            int MatchEnd = Math.Min(Match.End, TextValue.Length);
            Inlines.Add(TextValue[End..Match.Start]);
            var Highlight = new Run(TextValue[Match.Start..MatchEnd]);
            Highlight.SetResourceReference(TextElement.BackgroundProperty, SystemColors.HighlightBrushKey);
            Highlight.SetResourceReference(TextElement.ForegroundProperty, SystemColors.HighlightTextBrushKey);
            Inlines.Add(Highlight);
            End = MatchEnd;
        }
        Inlines.Add(TextValue[End..]);
    }
}
