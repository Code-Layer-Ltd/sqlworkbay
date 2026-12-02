using System.Windows;
using System.Windows.Controls;

namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor
{
    internal (int Start, int Length)? SearchMatch { get; private set; }

    internal void SetSearchMatch(int start, int length, bool reveal)
    {
        SearchMatch = (start, length);
        if (reveal)
        {
            ResetCompletion();
            int line = GetLineIndexFromCharacterIndex(start);
            if (line >= 0)
            {
                ScrollToLine(line);
            }
            if (TextWrapping == TextWrapping.NoWrap && Template.FindName("PART_ContentHost", this) is ScrollViewer scroll)
            {
                Rect matchStart = GetRectFromCharacterIndex(start);
                Rect matchEnd = GetRectFromCharacterIndex(start + length - 1, trailingEdge: true);
                if (!matchStart.IsEmpty && !matchEnd.IsEmpty &&
                    (matchStart.Left < Padding.Left || matchEnd.Right > Padding.Left + scroll.ViewportWidth))
                {
                    ScrollToHorizontalOffset(Math.Max(0, HorizontalOffset + matchStart.Left - Padding.Left));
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
