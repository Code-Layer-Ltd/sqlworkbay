using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using SqlWorkbay.MySql;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor
{
    private const int HighlightDocumentLimit = 1_000_000;
    private const int ImmediateHighlightLimit = 8_192;
    private readonly DispatcherTimer _highlightTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(90) };
    private CancellationTokenSource? _highlightRequest;
    private HighlightSnapshot? _highlight;
    private AdornerLayer? _syntaxLayer;
    private SyntaxAdorner? _syntax;
    private bool _overlayActive;
    private int _unchangedPrefixLength;
    private int _unchangedSuffixLength;

    internal IReadOnlyList<MySqlToken> HighlightTokens => _overlayActive && _highlight?.Text == Text
        ? _highlight.Tokens.Select(token => new MySqlToken(token.Start, token.Length, (MySqlTokenKind)token.Kind, token.Complete)).ToArray()
        : [];

    private static SqlToken[] Tokenize(string text, DatabaseEngine engine, CancellationToken token = default) =>
        DatabaseProviders.Get(engine).Dialect.Tokenize(text, token);

    private void AttachSyntax()
    {
        _syntaxLayer = AdornerLayer.GetAdornerLayer(this);
        if (_syntaxLayer is null)
        {
            return;
        }
        _syntax = new SyntaxAdorner(this);
        _syntaxLayer.Add(_syntax);
        _highlightTimer.Tick += HighlightAsync;
        WorkbayThemes.Changed += InvalidateSyntax;
        ScheduleHighlight();
    }

    private void DetachSyntax()
    {
        ClearExecutedStatement();
        _highlightTimer.Stop();
        _highlightTimer.Tick -= HighlightAsync;
        _highlightRequest?.Cancel();
        _highlightRequest = null;
        WorkbayThemes.Changed -= InvalidateSyntax;
        if (_syntax is not null)
        {
            _syntaxLayer?.Remove(_syntax);
            _syntax = null;
        }
        _syntaxLayer = null;
        SetOverlayActive(false);
    }

    private void ScheduleHighlight(ICollection<TextChange>? changes = null)
    {
        _highlightTimer.Stop();
        var oldRequest = _highlightRequest;
        _highlightRequest = null;
        oldRequest?.Cancel();
        string text = Text;
        bool active = _syntax is not null && text.Length <= HighlightDocumentLimit;
        SetOverlayActive(active);
        if (!active)
        {
            _highlight = null;
        }
        else if (ReferenceEquals(_highlight?.Text, text))
        {
            _unchangedPrefixLength = _unchangedSuffixLength = text.Length;
        }
        else if (text.Length <= ImmediateHighlightLimit)
        {
            SetHighlight(text, Tokenize(text, Engine));
        }
        else
        {
            RetainUnchangedHighlight(text.Length, changes);
            _highlightTimer.Start();
        }
        InvalidateSyntax();
    }

    private void RetainUnchangedHighlight(int length, ICollection<TextChange>? changes)
    {
        if (_highlight is null || changes is null || changes.Count == 0)
        {
            _unchangedPrefixLength = _unchangedSuffixLength = 0;
            return;
        }

        // Keep the regions that have not changed since the last full tokenization.
        // On each edit the prefix stays at the same offset and the suffix moves with the end of the document.
        int first = length;
        int last = 0;
        foreach (var change in changes)
        {
            first = Math.Min(first, change.Offset);
            last = Math.Max(last, change.Offset + change.AddedLength);
        }
        _unchangedPrefixLength = Math.Min(_unchangedPrefixLength, first);
        _unchangedSuffixLength = Math.Min(_unchangedSuffixLength, Math.Max(0, length - last));
    }

    private void SetHighlight(string text, SqlToken[] tokens)
    {
        _highlight = new HighlightSnapshot(text, tokens);
        _unchangedPrefixLength = _unchangedSuffixLength = text.Length;
    }

    private void SetOverlayActive(bool active)
    {
        if (_overlayActive == active)
        {
            return;
        }
        _overlayActive = active;
        if (!active)
        {
            _syntax?.ClearDrawing();
            SetResourceReference(ForegroundProperty, "Ink");
            ClearValue(SelectionTextBrushProperty);
            ClearValue(SelectionBrushProperty);
            ClearValue(SelectionOpacityProperty);
        }
    }

    private void UseOverlayInk()
    {
        if (!ReferenceEquals(Foreground, Brushes.Transparent))
        {
            Foreground = Brushes.Transparent;
            SelectionTextBrush = Brushes.Transparent;
            SetResourceReference(SelectionBrushProperty, "SelectionSurface");
            SelectionOpacity = 1;
        }
    }

    private async void HighlightAsync(object? sender, EventArgs e)
    {
        _highlightTimer.Stop();
        var request = new CancellationTokenSource();
        _highlightRequest = request;
        string text = Text;
        var token = request.Token;
        try
        {
            var engine = Engine;
            var tokens = await Task.Run(() => Tokenize(text, engine, token), token);
            if (ReferenceEquals(_highlightRequest, request) && _overlayActive && Text == text)
            {
                SetHighlight(text, tokens);
                InvalidateSyntax();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_highlightRequest, request))
            {
                _highlightRequest = null;
            }
            request.Dispose();
        }
    }

    private void InvalidateSyntax() => _syntax?.RequestRedraw();

    private sealed record HighlightSnapshot(string Text, SqlToken[] Tokens);

    private sealed class SyntaxAdorner : Adorner
    {
        private readonly SqlQueryEditor _editor;
        private readonly DrawingVisual _drawing = new();
        private bool _redrawQueued;

        static SyntaxAdorner()
        {
            IsHitTestVisibleProperty.OverrideMetadata(typeof(SyntaxAdorner), new FrameworkPropertyMetadata(false));
        }

        internal SyntaxAdorner(SqlQueryEditor editor) : base(editor)
        {
            _editor = editor;
            AddVisualChild(_drawing);
        }

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) => index == 0 ? _drawing :
            throw new ArgumentOutOfRangeException(nameof(index));

        internal void ClearDrawing() => _drawing.RenderOpen().Close();

        internal void RequestRedraw()
        {
            if (_redrawQueued)
            {
                return;
            }

            _redrawQueued = true;
            // TextBox line metrics can be temporarily unavailable during layout. Paint after layout
            // and keep the last drawing until the current viewport is ready.
            _editor.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)Redraw);
        }

        private void Redraw()
        {
            _redrawQueued = false;
            var editor = _editor;
            if (!ReferenceEquals(editor._syntax, this) ||
                editor.Template.FindName("PART_ContentHost", editor) is not ScrollViewer scroll)
            {
                return;
            }
            if (scroll.Template.FindName("PART_ScrollContentPresenter", scroll) is not FrameworkElement presenter ||
                presenter.ActualWidth <= 0 || presenter.ActualHeight <= 0)
            {
                return;
            }
            var text = editor.Text;
            bool overlay = editor._overlayActive;
            var searchMatch = editor.SearchMatch;
            var statement = editor._executedStatement is { } executed && executed.Document == text ? executed.Range : (SqlTextSpan?)null;
            if (text.Length == 0 || !overlay && searchMatch is null && statement is null)
            {
                ClearDrawing();
                return;
            }
            var viewport = new Rect(presenter.TranslatePoint(new Point(), editor), presenter.RenderSize);
            int first = editor.GetFirstVisibleLineIndex();
            int last = Math.Min(editor.GetLastVisibleLineIndex(), editor.LineCount - 1);
            if (first < 0 || last < first)
            {
                return;
            }

            var highlight = editor._highlight;
            var ink = BrushFor("Ink");
            var rangeOutline = new Pen(BrushFor("Accent"), 1);
            var searchFill = overlay && searchMatch is not null ? BrushFor("SelectionSurface") : null;
            var palette = new Brush?[]
            {
                null, BrushFor("SqlKeyword"), BrushFor("SqlFunction"), BrushFor("SqlIdentifier"), BrushFor("SqlString"),
                BrushFor("SqlNumber"), BrushFor("SqlComment"), BrushFor("SqlVariable"), null, BrushFor("SqlKeyword")
            };
            double dpi = VisualTreeHelper.GetDpi(editor).PixelsPerDip;
            var typeface = new Typeface(editor.FontFamily, editor.FontStyle, editor.FontWeight, editor.FontStretch);
            var mode = TextOptions.GetTextFormattingMode(editor);
            using var drawing = _drawing.RenderOpen();
            drawing.PushClip(new RectangleGeometry(viewport));
            for (int line = first; line <= last; line++)
            {
                int start = editor.GetCharacterIndexFromLineIndex(line);
                int end = Math.Min(text.Length, start + editor.GetLineLength(line));
                if (start < 0 || end <= start || !overlay &&
                    (searchMatch is not { } search || search.Start >= end || search.Start + search.Length <= start) &&
                    (statement is not { } executedRange || executedRange.Start >= end || executedRange.End <= start))
                {
                    continue;
                }
                Rect position = editor.GetRectFromCharacterIndex(start);
                if (position.IsEmpty)
                {
                    continue;
                }
                if (end - start > 2400)
                {
                    // Bound layout work to text near the viewport, including for a very long SQL literal.
                    int visibleIndex = editor.GetCharacterIndexFromPoint(new Point(viewport.Left + 2, position.Y + position.Height / 2), true);
                    start = Math.Clamp(visibleIndex - 12, start, end - 1);
                    end = Math.Min(end, start + Math.Max(480, (int)(viewport.Width / editor.FontSize * 6)));
                    position = editor.GetRectFromCharacterIndex(start);
                }
                if (position.IsEmpty)
                {
                    continue;
                }

                string lineText = text[start..end].TrimEnd('\r', '\n');
                if (lineText.Length == 0)
                {
                    continue;
                }
                end = start + lineText.Length;
                var formatted = new FormattedText(lineText, CultureInfo.CurrentCulture, editor.FlowDirection,
                    typeface, editor.FontSize, ink, null, mode, dpi);
                if (highlight is not null)
                {
                    int prefixEnd = Math.Min(editor._unchangedPrefixLength, text.Length);
                    ApplyTokens(highlight.Tokens, 0, prefixEnd, offset: 0);
                    if (prefixEnd < end && editor._unchangedSuffixLength > 0)
                    {
                        int suffixStart = highlight.Text.Length - editor._unchangedSuffixLength;
                        ApplyTokens(highlight.Tokens, suffixStart, highlight.Text.Length, text.Length - highlight.Text.Length);
                    }
                }
                if (overlay && editor.SelectionLength > 0 && (editor.IsKeyboardFocusWithin || editor.IsInactiveSelectionHighlightEnabled))
                {
                    ApplyBrush(ink, editor.SelectionStart, editor.SelectionStart + editor.SelectionLength);
                }
                if (statement is { } range)
                {
                    DrawRange(range.Start, range.End, fill: null);
                }
                if (searchMatch is { } match)
                {
                    DrawRange(match.Start, match.Start + match.Length, searchFill);
                    if (overlay)
                    {
                        ApplyBrush(ink, match.Start, match.Start + match.Length);
                    }
                }
                if (overlay)
                {
                    drawing.DrawText(formatted, new Point(position.X, position.Y));
                }

                void ApplyTokens(SqlToken[] tokens, int unchangedStart, int unchangedEnd, int offset)
                {
                    int from = Math.Max(start - offset, unchangedStart);
                    int to = Math.Min(end - offset, unchangedEnd);
                    if (from >= to)
                    {
                        return;
                    }
                    for (int index = FirstOverlapping(tokens, from); index < tokens.Length && tokens[index].Start < to; index++)
                    {
                        var token = tokens[index];
                        if (token.Start >= unchangedStart && token.End <= unchangedEnd && palette[(int)token.Kind] is { } color)
                        {
                            ApplyBrush(color, token.Start + offset, token.End + offset);
                        }
                    }
                }

                void ApplyBrush(Brush brush, int rangeStart, int rangeEnd)
                {
                    int from = Math.Max(start, rangeStart);
                    int to = Math.Min(end, rangeEnd);
                    if (to > from)
                    {
                        formatted.SetForegroundBrush(brush, from - start, to - from);
                    }
                }

                void DrawRange(int rangeStart, int rangeEnd, Brush? fill)
                {
                    int from = Math.Max(start, rangeStart);
                    int to = Math.Min(end, rangeEnd);
                    if (to > from && formatted.BuildHighlightGeometry(new Point(position.X, position.Y), from - start, to - from)
                        is { } geometry)
                    {
                        drawing.DrawGeometry(fill, rangeOutline, geometry);
                    }
                }
            }
            drawing.Pop();
            if (overlay)
            {
                editor.UseOverlayInk();
            }
        }

        private Brush BrushFor(string key) => _editor.TryFindResource(key) as Brush ?? SystemColors.WindowTextBrush;

        private static int FirstOverlapping(SqlToken[] tokens, int start)
        {
            int low = 0;
            int high = tokens.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (tokens[middle].End <= start)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }
            return low;
        }
    }
}
