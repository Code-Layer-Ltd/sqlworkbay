using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor
{
    private const int HighlightDocumentLimit = 1_000_000;
    private const int ImmediateHighlightLimit = 8_192;
    private readonly DispatcherTimer HighlightTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(90) };
    private CancellationTokenSource? HighlightRequest;
    private HighlightSnapshot? Highlight;
    private AdornerLayer? SyntaxLayer;
    private SyntaxAdorner? Syntax;
    private bool OverlayActive;
    private int UnchangedPrefixLength;
    private int UnchangedSuffixLength;

    internal IReadOnlyList<SqlToken> HighlightTokens => OverlayActive && Highlight?.Text == Text ? Highlight.Tokens : [];

    private static SqlToken[] Tokenize(string Text, DatabaseEngine Engine, CancellationToken Token = default) =>
        DatabaseProviders.Get(Engine).Dialect.Tokenize(Text, Token);

    private void AttachSyntax()
    {
        SyntaxLayer = AdornerLayer.GetAdornerLayer(this);
        if (SyntaxLayer is null)
        {
            return;
        }
        Syntax = new SyntaxAdorner(this);
        SyntaxLayer.Add(Syntax);
        HighlightTimer.Tick += HighlightAsync;
        WorkbayThemes.Changed += InvalidateSyntax;
        ScheduleHighlight();
        ScheduleSyntaxCheck();
    }

    private void DetachSyntax()
    {
        ClearExecutedStatement();
        CancelSyntaxCheck();
        CloseSyntaxToolTip();
        HighlightTimer.Stop();
        HighlightTimer.Tick -= HighlightAsync;
        HighlightRequest?.Cancel();
        HighlightRequest = null;
        WorkbayThemes.Changed -= InvalidateSyntax;
        if (Syntax is not null)
        {
            SyntaxLayer?.Remove(Syntax);
            Syntax = null;
        }
        SyntaxLayer = null;
        SetOverlayActive(false);
    }

    private void ScheduleHighlight(ICollection<TextChange>? Changes = null)
    {
        HighlightTimer.Stop();
        var OldRequest = HighlightRequest;
        HighlightRequest = null;
        OldRequest?.Cancel();
        string TextValue = Text;
        bool Active = DatabaseProviders.Get(Engine).SupportsSyntaxHighlighting && Syntax is not null && TextValue.Length <= HighlightDocumentLimit;
        SetOverlayActive(Active);
        if (!Active)
        {
            Highlight = null;
        }
        else if (ReferenceEquals(Highlight?.Text, TextValue))
        {
            UnchangedPrefixLength = UnchangedSuffixLength = TextValue.Length;
        }
        else if (TextValue.Length <= ImmediateHighlightLimit)
        {
            SetHighlight(TextValue, Tokenize(TextValue, Engine));
        }
        else
        {
            RetainUnchangedHighlight(TextValue.Length, Changes);
            HighlightTimer.Start();
        }
        InvalidateSyntax();
    }

    private void RetainUnchangedHighlight(int Length, ICollection<TextChange>? Changes)
    {
        if (Highlight is null || Changes is null || Changes.Count == 0)
        {
            UnchangedPrefixLength = UnchangedSuffixLength = 0;
            return;
        }

        // Keep the regions that have not changed since the last full tokenization.
        // On each edit the prefix stays at the same offset and the suffix moves with the end of the document.
        int First = Length;
        int Last = 0;
        foreach (var Change in Changes)
        {
            First = Math.Min(First, Change.Offset);
            Last = Math.Max(Last, Change.Offset + Change.AddedLength);
        }
        UnchangedPrefixLength = Math.Min(UnchangedPrefixLength, First);
        UnchangedSuffixLength = Math.Min(UnchangedSuffixLength, Math.Max(0, Length - Last));
    }

    private void SetHighlight(string Text, SqlToken[] Tokens)
    {
        Highlight = new HighlightSnapshot(Text, Tokens);
        UnchangedPrefixLength = UnchangedSuffixLength = Text.Length;
    }

    private void SetOverlayActive(bool Active)
    {
        if (OverlayActive == Active)
        {
            return;
        }
        OverlayActive = Active;
        if (!Active)
        {
            Syntax?.ClearDrawing();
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

    private async void HighlightAsync(object? Sender, EventArgs E)
    {
        HighlightTimer.Stop();
        var Request = new CancellationTokenSource();
        HighlightRequest = Request;
        string TextValue = Text;
        var Token = Request.Token;
        try
        {
            var EngineValue = Engine;
            var Tokens = await Task.Run(() => Tokenize(TextValue, EngineValue, Token), Token);
            if (ReferenceEquals(HighlightRequest, Request) && OverlayActive && Text == TextValue)
            {
                SetHighlight(TextValue, Tokens);
                InvalidateSyntax();
            }
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(HighlightRequest, Request))
            {
                HighlightRequest = null;
            }
            Request.Dispose();
        }
    }

    private void InvalidateSyntax() => Syntax?.RequestRedraw();

    private sealed record HighlightSnapshot(string Text, SqlToken[] Tokens);

    private sealed class SyntaxAdorner : Adorner
    {
        private readonly SqlQueryEditor Editor;
        private readonly DrawingVisual Drawing = new();
        private readonly List<Rect> ErrorHitAreas = [];
        private SqlTextSpan? DrawnErrorRange;
        private bool RedrawQueued;

        static SyntaxAdorner()
        {
            IsHitTestVisibleProperty.OverrideMetadata(typeof(SyntaxAdorner), new FrameworkPropertyMetadata(false));
        }

        internal SyntaxAdorner(SqlQueryEditor EditorArgument) : base(EditorArgument)
        {
            Editor = EditorArgument;
            AddVisualChild(Drawing);
        }

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int Index) => Index == 0 ? Drawing :
            throw new ArgumentOutOfRangeException(nameof(Index));

        internal bool IsOverError(Point Position) => DrawnErrorRange is not null && DrawnErrorRange == Editor.SyntaxErrorRange &&
            ErrorHitAreas.Any(Area => Area.Contains(Position));

        internal void ClearDrawing()
        {
            DrawnErrorRange = null;
            ErrorHitAreas.Clear();
            Drawing.RenderOpen().Close();
        }

        internal void RequestRedraw()
        {
            if (RedrawQueued)
            {
                return;
            }

            RedrawQueued = true;
            // TextBox line metrics can be temporarily unavailable during layout. Paint after layout
            // and keep the last drawing until the current viewport is ready.
            Editor.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Redraw);
        }

        private void Redraw()
        {
            RedrawQueued = false;
            var EditorValue = Editor;
            if (!ReferenceEquals(EditorValue.Syntax, this) ||
                EditorValue.Template.FindName("PART_ContentHost", EditorValue) is not ScrollViewer Scroll)
            {
                return;
            }
            if (Scroll.Template.FindName("PART_ScrollContentPresenter", Scroll) is not FrameworkElement Presenter ||
                Presenter.ActualWidth <= 0 || Presenter.ActualHeight <= 0)
            {
                return;
            }
            var Text = EditorValue.Text;
            bool Overlay = EditorValue.OverlayActive;
            var SearchMatch = EditorValue.SearchMatch;
            var Statement = EditorValue.ExecutedStatement is { } Executed && Executed.Document == Text ? Executed.Range : (SqlTextSpan?)null;
            var SyntaxError = EditorValue.SyntaxErrorRange;
            if (Text.Length == 0 || (!Overlay && SearchMatch is null && Statement is null && SyntaxError is null))
            {
                ClearDrawing();
                return;
            }
            var Viewport = new Rect(Presenter.TranslatePoint(new Point(), EditorValue), Presenter.RenderSize);
            int First = EditorValue.GetFirstVisibleLineIndex();
            int Last = Math.Min(EditorValue.GetLastVisibleLineIndex(), EditorValue.LineCount - 1);
            if (First < 0 || Last < First)
            {
                return;
            }

            var Highlight = EditorValue.Highlight;
            var Ink = BrushFor("Ink");
            var RangeOutline = new Pen(BrushFor("Accent"), 1);
            var ErrorUnderline = SyntaxError is null ? null : new Pen(BrushFor("Danger"), 2);
            var SearchFill = Overlay && SearchMatch is not null ? BrushFor("SelectionSurface") : null;
            var Palette = new Brush?[]
            {
                null, BrushFor("SqlKeyword"), BrushFor("SqlFunction"), BrushFor("SqlIdentifier"), BrushFor("SqlString"),
                BrushFor("SqlNumber"), BrushFor("SqlComment"), BrushFor("SqlVariable"), null, BrushFor("SqlKeyword")
            };
            double Dpi = VisualTreeHelper.GetDpi(EditorValue).PixelsPerDip;
            var TypefaceValue = new Typeface(EditorValue.FontFamily, EditorValue.FontStyle, EditorValue.FontWeight, EditorValue.FontStretch);
            var Mode = TextOptions.GetTextFormattingMode(EditorValue);
            DrawnErrorRange = SyntaxError;
            ErrorHitAreas.Clear();
            using var DrawingValue = Drawing.RenderOpen();
            DrawingValue.PushClip(new RectangleGeometry(Viewport));
            for (int Line = First; Line <= Last; Line++)
            {
                int Start = EditorValue.GetCharacterIndexFromLineIndex(Line);
                int End = Math.Min(Text.Length, Start + EditorValue.GetLineLength(Line));
                if (Start < 0 || End <= Start || (!Overlay &&
                    (SearchMatch is not { } Search || Search.Start >= End || Search.Start + Search.Length <= Start) &&
                    (Statement is not { } ExecutedRange || ExecutedRange.Start >= End || ExecutedRange.End <= Start) &&
                    (SyntaxError is not { } ErrorRange || ErrorRange.Start >= End || ErrorRange.End <= Start)))
                {
                    continue;
                }
                Rect Position = EditorValue.GetRectFromCharacterIndex(Start);
                if (Position.IsEmpty)
                {
                    continue;
                }
                if (End - Start > 2400)
                {
                    // Bound layout work to text near the viewport, including for a very long SQL literal.
                    int VisibleIndex = EditorValue.GetCharacterIndexFromPoint(new Point(Viewport.Left + 2, Position.Y + (Position.Height / 2)), true);
                    Start = Math.Clamp(VisibleIndex - 12, Start, End - 1);
                    End = Math.Min(End, Start + Math.Max(480, (int)(Viewport.Width / EditorValue.FontSize * 6)));
                    Position = EditorValue.GetRectFromCharacterIndex(Start);
                }
                if (Position.IsEmpty)
                {
                    continue;
                }

                string LineText = Text[Start..End].TrimEnd('\r', '\n');
                if (LineText.Length == 0)
                {
                    continue;
                }
                End = Start + LineText.Length;
                var Formatted = new FormattedText(LineText, CultureInfo.CurrentCulture, EditorValue.FlowDirection,
                    TypefaceValue, EditorValue.FontSize, Ink, null, Mode, Dpi);
                if (Highlight is not null)
                {
                    int PrefixEnd = Math.Min(EditorValue.UnchangedPrefixLength, Text.Length);
                    ApplyTokens(Highlight.Tokens, 0, PrefixEnd, Offset: 0);
                    if (PrefixEnd < End && EditorValue.UnchangedSuffixLength > 0)
                    {
                        int SuffixStart = Highlight.Text.Length - EditorValue.UnchangedSuffixLength;
                        ApplyTokens(Highlight.Tokens, SuffixStart, Highlight.Text.Length, Text.Length - Highlight.Text.Length);
                    }
                }
                if (Overlay && EditorValue.SelectionLength > 0 && (EditorValue.IsKeyboardFocusWithin || EditorValue.IsInactiveSelectionHighlightEnabled))
                {
                    ApplyBrush(Ink, EditorValue.SelectionStart, EditorValue.SelectionStart + EditorValue.SelectionLength);
                }
                if (Statement is { } Range)
                {
                    DrawRange(Range.Start, Range.End, Fill: null);
                }
                if (SearchMatch is { } Match)
                {
                    DrawRange(Match.Start, Match.Start + Match.Length, SearchFill);
                    if (Overlay)
                    {
                        ApplyBrush(Ink, Match.Start, Match.Start + Match.Length);
                    }
                }
                if (Overlay)
                {
                    DrawingValue.DrawText(Formatted, new Point(Position.X, Position.Y));
                }
                if (SyntaxError is { } Error && RangeGeometry(Error.Start, Error.End) is { Bounds.IsEmpty: false } ErrorGeometry)
                {
                    var Bounds = ErrorGeometry.Bounds;
                    double Underline = Bounds.Bottom - 1;
                    DrawingValue.DrawLine(ErrorUnderline, new Point(Bounds.Left, Underline), new Point(Bounds.Right, Underline));
                    Bounds.Inflate(0, 3);
                    Bounds.Intersect(Viewport);
                    if (!Bounds.IsEmpty)
                    {
                        ErrorHitAreas.Add(Bounds);
                    }
                }

                void ApplyTokens(SqlToken[] Tokens, int UnchangedStart, int UnchangedEnd, int Offset)
                {
                    int From = Math.Max(Start - Offset, UnchangedStart);
                    int To = Math.Min(End - Offset, UnchangedEnd);
                    if (From >= To)
                    {
                        return;
                    }
                    for (int Index = FirstOverlapping(Tokens, From); Index < Tokens.Length && Tokens[Index].Start < To; Index++)
                    {
                        var Token = Tokens[Index];
                        if (Token.Start >= UnchangedStart && Token.End <= UnchangedEnd && Palette[(int)Token.Kind] is { } Color)
                        {
                            ApplyBrush(Color, Token.Start + Offset, Token.End + Offset);
                        }
                    }
                }

                void ApplyBrush(Brush BrushArgument, int RangeStart, int RangeEnd)
                {
                    int From = Math.Max(Start, RangeStart);
                    int To = Math.Min(End, RangeEnd);
                    if (To > From)
                    {
                        Formatted.SetForegroundBrush(BrushArgument, From - Start, To - From);
                    }
                }

                void DrawRange(int RangeStart, int RangeEnd, Brush? Fill)
                {
                    if (RangeGeometry(RangeStart, RangeEnd) is { } Geometry)
                    {
                        DrawingValue.DrawGeometry(Fill, RangeOutline, Geometry);
                    }
                }

                Geometry? RangeGeometry(int RangeStart, int RangeEnd)
                {
                    int From = Math.Max(Start, RangeStart);
                    int To = Math.Min(End, RangeEnd);
                    return To > From ? Formatted.BuildHighlightGeometry(new Point(Position.X, Position.Y), From - Start, To - From) : null;
                }
            }
            DrawingValue.Pop();
            if (Overlay)
            {
                EditorValue.UseOverlayInk();
            }
            EditorValue.UpdateSyntaxToolTip();
        }

        private Brush BrushFor(string Key) => Editor.TryFindResource(Key) as Brush ?? SystemColors.WindowTextBrush;

        private static int FirstOverlapping(SqlToken[] Tokens, int Start)
        {
            int Low = 0;
            int High = Tokens.Length;
            while (Low < High)
            {
                int Middle = Low + ((High - Low) / 2);
                if (Tokens[Middle].End <= Start)
                {
                    Low = Middle + 1;
                }
                else
                {
                    High = Middle;
                }
            }
            return Low;
        }
    }
}
