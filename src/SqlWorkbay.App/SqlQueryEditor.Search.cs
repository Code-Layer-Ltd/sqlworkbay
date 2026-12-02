using System.Windows;
using System.Windows.Controls;

namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor
{
    internal (int Start, int Length)? SearchMatch { get; private set; }

    internal void SetSearchMatch(int Start, int Length, bool Reveal)
    {
        SearchMatch = (Start, Length);
        if (Reveal)
        {
            ResetCompletion();
            int Line = GetLineIndexFromCharacterIndex(Start);
            if (Line >= 0)
            {
                ScrollToLine(Line);
            }
            if (TextWrapping == TextWrapping.NoWrap && Template.FindName("PART_ContentHost", this) is ScrollViewer Scroll)
            {
                Rect MatchStart = GetRectFromCharacterIndex(Start);
                Rect MatchEnd = GetRectFromCharacterIndex(Start + Length - 1, trailingEdge: true);
                if (!MatchStart.IsEmpty && !MatchEnd.IsEmpty &&
                    (MatchStart.Left < Padding.Left || MatchEnd.Right > Padding.Left + Scroll.ViewportWidth))
                {
                    ScrollToHorizontalOffset(Math.Max(0, HorizontalOffset + MatchStart.Left - Padding.Left));
                }
            }
        }
        InvalidateSyntax();
    }

    internal void ClearSearchMatch()
    {
        if (SearchMatch is not null)
        {
            SearchMatch = null;
            InvalidateSyntax();
        }
    }
}
