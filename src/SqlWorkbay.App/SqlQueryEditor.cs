using System.Data.Common;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor : TextBox
{
    private const int SuggestionLimit = 60;
    private const int SynchronousCompletionLimit = 8_192;
    private readonly DispatcherTimer CompletionTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly ListBox CompletionList = new() { Focusable = false, MaxHeight = 258, MinWidth = 240, MaxWidth = 420, BorderThickness = new Thickness(0) };
    private readonly Popup CompletionPopup;
    private CompletionRequest? ActiveCompletionRequest;
    private SqlCompletionContext? CompletionContext;
    private DatabaseEngine EditorEngine;
    private bool TypedInput;
    private bool CompletionSelectionMoved;

    public SqlQueryEditor()
    {
        var BorderValue = new Border { Child = CompletionList, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3) };
        BorderValue.SetResourceReference(Border.BackgroundProperty, "DocumentSurface");
        BorderValue.SetResourceReference(Border.BorderBrushProperty, "Line");
        CompletionList.SetResourceReference(ItemsControl.ItemTemplateProperty, "SqlCompletionItemTemplate");
        CompletionList.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "SqlCompletionItemStyle");
        CompletionList.PreviewMouseLeftButtonDown += AcceptByMouse;
        CompletionPopup = new Popup { PlacementTarget = this, Placement = PlacementMode.Relative, Child = BorderValue, AllowsTransparency = true };
        CompletionTimer.Tick += async (_, _) =>
        {
            CompletionTimer.Stop();
            await RequestCompletionAsync(ExplicitRequest: false);
        };
        SyntaxCheckTimer.Tick += CheckSyntaxAsync;
        SyntaxToolTipTimer.Tick += OpenSyntaxToolTip;
        MouseMove += (_, _) => UpdateSyntaxToolTip();
        MouseLeave += (_, _) => CloseSyntaxToolTip();
        PreviewMouseDown += (_, _) => CloseSyntaxToolTip();
        Loaded += (_, _) => AttachSyntax();
        SizeChanged += (_, _) => InvalidateSyntax();
        Unloaded += (_, _) =>
        {
            ResetCompletion();
            DetachSyntax();
        };
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, E) =>
        {
            InvalidateSyntax();
            if (E.HorizontalChange != 0 || E.VerticalChange != 0)
            {
                CloseSyntaxToolTip();
                CancelCurrentCompletion();
            }
        }));
    }

    internal DatabaseEngine Engine
    {
        get => EditorEngine;
        set
        {
            if (EditorEngine != value)
            {
                EditorEngine = value;
                Highlight = null;
                ClearSyntaxError();
                ResetCompletion();
                ScheduleHighlight();
                ScheduleSyntaxCheck();
            }
        }
    }

    internal Func<SqlCompletionContext, CancellationToken, Task<IReadOnlyList<SqlCompletionOption>>>? CompleteMetadataAsync { get; set; }
    internal Func<string, string>? QuoteIdentifier { get; set; }
    internal IReadOnlyList<SqlCompletionOption> Suggestions => CompletionList.ItemsSource as IReadOnlyList<SqlCompletionOption> ?? [];
    internal long TextRevision { get; private set; }

    internal void SetWordWrap(bool Enabled)
    {
        var Wrapping = Enabled ? TextWrapping.Wrap : TextWrapping.NoWrap;
        if (TextWrapping != Wrapping)
        {
            TextWrapping = Wrapping;
            HorizontalScrollBarVisibility = Enabled ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            ResetCompletion();
            InvalidateSyntax();
        }
    }

    protected override void OnPreviewTextInput(TextCompositionEventArgs E)
    {
        TypedInput = true;
        base.OnPreviewTextInput(E);
    }

    protected override void OnTextChanged(TextChangedEventArgs E)
    {
        TextRevision++;
        ClearSyntaxError();
        base.OnTextChanged(E);
        ResetCompletion();
        ScheduleHighlight(E.Changes);
        ScheduleSyntaxCheck();
        if (TypedInput && IsLoaded)
        {
            CompletionTimer.Start();
        }
        TypedInput = false;
    }

    protected override void OnSelectionChanged(RoutedEventArgs E)
    {
        base.OnSelectionChanged(E);
        CancelCurrentCompletion();
        InvalidateSyntax();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs E)
    {
        base.OnLostKeyboardFocus(E);
        TypedInput = false;
        ResetCompletion();
        InvalidateSyntax();
    }

    protected override async void OnPreviewKeyDown(KeyEventArgs E)
    {
        if (E.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control)
        {
            E.Handled = true;
            await RequestCompletionAsync();
            return;
        }
        if (E.Key == Key.Escape && (CompletionPopup.IsOpen || ActiveCompletionRequest is not null || CompletionTimer.IsEnabled))
        {
            ResetCompletion();
            E.Handled = true;
            return;
        }
        if (CompletionPopup.IsOpen && E.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown)
        {
            CompletionSelectionMoved = true;
            int Step = E.Key switch { Key.Up => -1, Key.PageUp => -8, Key.PageDown => 8, _ => 1 };
            CompletionList.SelectedIndex = Math.Clamp(CompletionList.SelectedIndex + Step, 0, CompletionList.Items.Count - 1);
            CompletionList.ScrollIntoView(CompletionList.SelectedItem);
            E.Handled = true;
            return;
        }
        if (CompletionPopup.IsOpen && E.Key is Key.Tab or Key.Enter && Keyboard.Modifiers == ModifierKeys.None &&
            AcceptCompletion())
        {
            E.Handled = true;
            return;
        }
        if (E.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.Up or Key.Down or Key.PageUp or Key.PageDown)
        {
            ResetCompletion();
        }
        base.OnPreviewKeyDown(E);
    }

    internal async Task RequestCompletionAsync(bool ExplicitRequest = true)
    {
        ResetCompletion();
        var Provider = DatabaseProviders.Get(Engine);
        if (!Provider.SupportsSqlCompletion || !IsLoaded || !IsVisible || IsReadOnly || SelectionLength != 0)
        {
            return;
        }
        string Sql = Text;
        int Caret = CaretIndex;
        bool AfterWhitespace = Caret > 0 && char.IsWhiteSpace(Sql[Caret - 1]);
        if (!ExplicitRequest && !AfterWhitespace && (Caret == 0 ||
            !(char.IsLetterOrDigit(Sql[Caret - 1]) || Sql[Caret - 1] is '_' or '$' or '.' or '[' or '@' or '#')))
        {
            return;
        }

        var Request = new CompletionRequest();
        ActiveCompletionRequest = Request;
        var Token = Request.Cancellation.Token;
        var Highlighted = Highlight?.Text == Sql ? Highlight.Tokens : null;
        var EngineValue = Provider.Engine;
        try
        {
            var Context = Sql.Length <= SynchronousCompletionLimit
                ? FindContext()
                : await Task.Run(FindContext, Token);
            if (Context is null || !IsCurrent() || (!ExplicitRequest &&
                (AfterWhitespace ? !Context.StartsPredicate : Context.Qualifiers.Count == 0 && Context.Prefix.Length < 2)))
            {
                return;
            }

            var Local = FindLocalSuggestions(Context).ToArray();
            ShowSuggestions(Context, Local);
            if (CompleteMetadataAsync is { } Find &&
                (Context.TablePosition || Context.SchemaPosition || Context.Qualifiers.Count > 0 || Context.Sources.Count > 0))
            {
                var Remote = await Find(Context, Token);
                if (IsCurrent())
                {
                    ShowSuggestions(Context, Local.Concat(Remote));
                }
            }
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested)
        {
        }
        catch (Exception Error) when (Provider.IsMetadataError?.Invoke(Error) == true ||
            Error is DbException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            // Local completion stays available when catalog metadata cannot be read.
        }
        finally
        {
            if (ReferenceEquals(ActiveCompletionRequest, Request))
            {
                ActiveCompletionRequest = null;
            }
            await Request.FinishAsync();
        }

        bool IsCurrent() => ReferenceEquals(ActiveCompletionRequest, Request) && !Token.IsCancellationRequested &&
            IsVisible && CaretIndex == Caret && SelectionLength == 0 && Text == Sql && Engine == EngineValue;

        SqlCompletionContext? FindContext() => SqlCompletionAnalyzer.FindCompletionContext(Sql, Caret,
            Highlighted ?? Tokenize(Sql, EngineValue, Token), Token,
            SupportsDatabaseQualifier: Provider.DatabaseQualifier, AdditionalJoinKeyword: Provider.Dialect.AdditionalJoinKeyword);
    }

    private IEnumerable<SqlCompletionOption> FindLocalSuggestions(SqlCompletionContext Context)
    {
        string Prefix = Context.Prefix;
        var Dialect = DatabaseProviders.Get(Engine).Dialect;
        if (Context.SchemaPosition)
        {
            return [];
        }
        if (Context.TablePosition)
        {
            return Context.Qualifiers.Count > 0 ? [] : Context.LocalTables.Where(Table => SqlCompletionCatalog.Matches(Table.Table, Prefix))
                .Select(Table => Named(Table.Table, "CTE", 0));
        }
        if (Context.Qualifiers.Count > 0)
        {
            var Source = Context.Qualifiers.Count == 1
                ? Context.Sources.FirstOrDefault(Item => Item.Alias.Equals(Context.Qualifiers[0], StringComparison.OrdinalIgnoreCase)) : null;
            return Source?.ProjectedColumns?.Where(Column => SqlCompletionCatalog.Matches(Column, Prefix))
                .Select(Column => Named(Column, "Column", 0)) ?? [];
        }
        var Aliases = Context.Sources.Where(Source => SqlCompletionCatalog.Matches(Source.Alias, Prefix))
            .Select(Source => Named(Source.Alias, "Alias", 2));
        var Keywords = Dialect.Keywords
            .Where(Name => SqlCompletionCatalog.Matches(Name, Prefix))
            .Select(Name => new SqlCompletionOption(Name, Name, "Keyword", 3));
        var Functions = Dialect.Functions
            .Where(Name => SqlCompletionCatalog.Matches(Name, Prefix))
            .Select(Name => new SqlCompletionOption(Name, Name + "()", "Function", 4));
        return Aliases.Concat(Keywords).Concat(Functions);

        SqlCompletionOption Named(string Name, string Detail, int Priority) =>
            new(Name, QuoteIdentifier?.Invoke(Name) ?? Dialect.Quote(Name), Detail, Priority);
    }

    private void ShowSuggestions(SqlCompletionContext Context, IEnumerable<SqlCompletionOption> Items)
    {
        var Choices = Items.OrderBy(Item => Item.Priority)
            .ThenBy(Item => Item.Label, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(Item => Item.InsertText, StringComparer.Ordinal).Take(SuggestionLimit).ToArray();
        Rect Anchor = GetRectFromCharacterIndex(CaretIndex);
        if (Choices.Length == 0 || Anchor.IsEmpty)
        {
            return;
        }
        string? Selected = CompletionSelectionMoved ? (CompletionList.SelectedItem as SqlCompletionOption)?.InsertText : null;
        CompletionContext = Context;
        CompletionList.ItemsSource = Choices;
        CompletionList.SelectedIndex = Math.Max(0, Array.FindIndex(Choices, Item => Item.InsertText == Selected));
        CompletionPopup.HorizontalOffset = Math.Max(0, Anchor.X);
        CompletionPopup.VerticalOffset = Anchor.Bottom + 2;
        CompletionPopup.IsOpen = true;
    }

    private void AcceptByMouse(object Sender, MouseButtonEventArgs E)
    {
        var Container = ItemsControl.ContainerFromElement(CompletionList, E.OriginalSource as DependencyObject);
        if (Container is ListBoxItem { DataContext: SqlCompletionOption Option })
        {
            CompletionList.SelectedItem = Option;
            E.Handled = AcceptCompletion();
        }
    }

    internal bool AcceptCompletion()
    {
        if (!CompletionPopup.IsOpen || CompletionContext is not { } Context ||
            CompletionList.SelectedItem is not SqlCompletionOption Option)
        {
            return false;
        }

        ResetCompletion();
        string Insert = Option.InsertText;
        int End = Context.Start + Context.Length;
        bool HasParentheses = Insert.EndsWith("()", StringComparison.Ordinal);
        var Following = Text.AsSpan(End).TrimStart();
        if (HasParentheses && Following.StartsWith("("))
        {
            Insert = Insert[..^2];
            HasParentheses = false;
        }
        if (Insert.EndsWith('.') && Following.StartsWith("."))
        {
            Insert = Insert[..^1];
        }

        BeginChange();
        try
        {
            Select(Context.Start, Context.Length);
            SelectedText = Insert;
            Select(Context.Start + Insert.Length - (HasParentheses ? 1 : 0), 0);
        }
        finally
        {
            EndChange();
        }
        if (Insert.EndsWith('.'))
        {
            CompletionTimer.Start();
        }
        return true;
    }

    internal void ResetCompletion()
    {
        CompletionTimer.Stop();
        CancelCurrentCompletion();
    }

    private void CancelCurrentCompletion()
    {
        var Request = ActiveCompletionRequest;
        ActiveCompletionRequest = null;
        Request?.Cancel();
        CompletionContext = null;
        CompletionSelectionMoved = false;
        CompletionPopup.IsOpen = false;
        CompletionList.ItemsSource = null;
    }

    private sealed class CompletionRequest
    {
        private Task Cancelling = Task.CompletedTask;
        internal CancellationTokenSource Cancellation { get; } = new();

        internal void Cancel() => Cancelling = Cancellation.CancelAsync();

        internal async Task FinishAsync()
        {
            try
            {
                await Cancelling;
            }
            catch (AggregateException)
            {
                // A failed connector cancellation must not keep an old suggestion request alive.
            }
            finally
            {
                Cancellation.Dispose();
            }
        }
    }
}
