using System.Data.Common;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SqlWorkbay.Core;
using SqlWorkbay.Drivers;

namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor : TextBox
{
    private const int SuggestionLimit = 60;
    private const int SynchronousCompletionLimit = 8_192;
    private readonly DispatcherTimer _completionTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly ListBox _completionList = new() { Focusable = false, MaxHeight = 258, MinWidth = 240, MaxWidth = 420, BorderThickness = new Thickness(0) };
    private readonly Popup _completionPopup;
    private CompletionRequest? _completionRequest;
    private SqlCompletionContext? _completionContext;
    private DatabaseEngine _engine;
    private bool _typedInput;
    private bool _completionSelectionMoved;

    public SqlQueryEditor()
    {
        var border = new Border { Child = _completionList, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3) };
        border.SetResourceReference(Border.BackgroundProperty, "DocumentSurface");
        border.SetResourceReference(Border.BorderBrushProperty, "Line");
        _completionList.SetResourceReference(ItemsControl.ItemTemplateProperty, "SqlCompletionItemTemplate");
        _completionList.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "SqlCompletionItemStyle");
        _completionList.PreviewMouseLeftButtonDown += AcceptByMouse;
        _completionPopup = new Popup { PlacementTarget = this, Placement = PlacementMode.Relative, Child = border, AllowsTransparency = true };
        _completionTimer.Tick += async (_, _) =>
        {
            _completionTimer.Stop();
            await RequestCompletionAsync(explicitRequest: false);
        };
        Loaded += (_, _) => AttachSyntax();
        SizeChanged += (_, _) => InvalidateSyntax();
        Unloaded += (_, _) =>
        {
            ResetCompletion();
            DetachSyntax();
        };
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            InvalidateSyntax();
            if (e.HorizontalChange != 0 || e.VerticalChange != 0)
            {
                CancelCurrentCompletion();
            }
        }));
    }

    internal DatabaseEngine Engine
    {
        get => _engine;
        set
        {
            if (_engine != value)
            {
                _engine = value;
                _highlight = null;
                ResetCompletion();
                ScheduleHighlight();
            }
        }
    }

    internal Func<SqlCompletionContext, CancellationToken, Task<IReadOnlyList<SqlCompletionOption>>>? CompleteMetadataAsync { get; set; }
    internal Func<string, string>? QuoteIdentifier { get; set; }
    internal IReadOnlyList<SqlCompletionOption> Suggestions => _completionList.ItemsSource as IReadOnlyList<SqlCompletionOption> ?? [];

    internal void SetWordWrap(bool enabled)
    {
        var wrapping = enabled ? TextWrapping.Wrap : TextWrapping.NoWrap;
        if (TextWrapping != wrapping)
        {
            TextWrapping = wrapping;
            HorizontalScrollBarVisibility = enabled ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            ResetCompletion();
            InvalidateSyntax();
        }
    }

    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        _typedInput = true;
        base.OnPreviewTextInput(e);
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        ResetCompletion();
        ScheduleHighlight(e.Changes);
        if (_typedInput && IsLoaded)
        {
            _completionTimer.Start();
        }
        _typedInput = false;
    }

    protected override void OnSelectionChanged(RoutedEventArgs e)
    {
        base.OnSelectionChanged(e);
        CancelCurrentCompletion();
        InvalidateSyntax();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _typedInput = false;
        ResetCompletion();
        InvalidateSyntax();
    }

    protected override async void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            await RequestCompletionAsync();
            return;
        }
        if (e.Key == Key.Escape && (_completionPopup.IsOpen || _completionRequest is not null || _completionTimer.IsEnabled))
        {
            ResetCompletion();
            e.Handled = true;
            return;
        }
        if (_completionPopup.IsOpen && e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown)
        {
            _completionSelectionMoved = true;
            int step = e.Key switch { Key.Up => -1, Key.PageUp => -8, Key.PageDown => 8, _ => 1 };
            _completionList.SelectedIndex = Math.Clamp(_completionList.SelectedIndex + step, 0, _completionList.Items.Count - 1);
            _completionList.ScrollIntoView(_completionList.SelectedItem);
            e.Handled = true;
            return;
        }
        if (_completionPopup.IsOpen && e.Key is Key.Tab or Key.Enter && Keyboard.Modifiers == ModifierKeys.None &&
            AcceptCompletion())
        {
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.Up or Key.Down or Key.PageUp or Key.PageDown)
        {
            ResetCompletion();
        }
        base.OnPreviewKeyDown(e);
    }

    internal async Task RequestCompletionAsync(bool explicitRequest = true)
    {
        ResetCompletion();
        if (!IsLoaded || !IsVisible || IsReadOnly || SelectionLength != 0)
        {
            return;
        }
        string sql = Text;
        int caret = CaretIndex;
        bool afterWhitespace = caret > 0 && char.IsWhiteSpace(sql[caret - 1]);
        if (!explicitRequest && !afterWhitespace && (caret == 0 ||
            !(char.IsLetterOrDigit(sql[caret - 1]) || sql[caret - 1] is '_' or '$' or '.' or '[' or '@' or '#')))
        {
            return;
        }

        var request = new CompletionRequest();
        _completionRequest = request;
        var token = request.Cancellation.Token;
        var highlighted = _highlight?.Text == sql ? _highlight.Tokens : null;
        var engine = Engine;
        try
        {
            var context = sql.Length <= SynchronousCompletionLimit
                ? FindContext()
                : await Task.Run(FindContext, token);
            if (context is null || !IsCurrent() || (!explicitRequest &&
                (afterWhitespace ? !context.StartsPredicate : context.Qualifiers.Count == 0 && context.Prefix.Length < 2)))
            {
                return;
            }

            var local = FindLocalSuggestions(context).ToArray();
            ShowSuggestions(context, local);
            if (CompleteMetadataAsync is { } find &&
                (context.TablePosition || context.SchemaPosition || context.Qualifiers.Count > 0 || context.Sources.Count > 0))
            {
                var remote = await find(context, token);
                if (IsCurrent())
                {
                    ShowSuggestions(context, local.Concat(remote));
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is DriverConnectionException or DbException or IOException or InvalidDataException or
            UnauthorizedAccessException or NotSupportedException)
        {
            // Local completion stays available when catalog metadata cannot be read.
        }
        finally
        {
            if (ReferenceEquals(_completionRequest, request))
            {
                _completionRequest = null;
            }
            await request.FinishAsync();
        }

        bool IsCurrent() => ReferenceEquals(_completionRequest, request) && !token.IsCancellationRequested &&
            IsVisible && CaretIndex == caret && SelectionLength == 0 && Text == sql && Engine == engine;

        SqlCompletionContext? FindContext() => SqlCompletionAnalyzer.FindCompletionContext(sql, caret,
            highlighted ?? Tokenize(sql, engine, token), token,
            supportsDatabaseQualifier: DatabaseProviders.Get(engine).DatabaseQualifier);
    }

    private IEnumerable<SqlCompletionOption> FindLocalSuggestions(SqlCompletionContext context)
    {
        string prefix = context.Prefix;
        var dialect = DatabaseProviders.Get(Engine).Dialect;
        if (context.SchemaPosition)
        {
            return [];
        }
        if (context.TablePosition)
        {
            return context.Qualifiers.Count > 0 ? [] : context.LocalTables.Where(table => SqlCompletionCatalog.Matches(table.Table, prefix))
                .Select(table => Named(table.Table, "CTE", 0));
        }
        if (context.Qualifiers.Count > 0)
        {
            var source = context.Qualifiers.Count == 1
                ? context.Sources.FirstOrDefault(item => item.Alias.Equals(context.Qualifiers[0], StringComparison.OrdinalIgnoreCase)) : null;
            return source?.ProjectedColumns?.Where(column => SqlCompletionCatalog.Matches(column, prefix))
                .Select(column => Named(column, "Column", 0)) ?? [];
        }
        var aliases = context.Sources.Where(source => SqlCompletionCatalog.Matches(source.Alias, prefix))
            .Select(source => Named(source.Alias, "Alias", 2));
        var keywords = dialect.Keywords
            .Where(name => SqlCompletionCatalog.Matches(name, prefix))
            .Select(name => new SqlCompletionOption(name, name, "Keyword", 3));
        var functions = dialect.Functions
            .Where(name => SqlCompletionCatalog.Matches(name, prefix))
            .Select(name => new SqlCompletionOption(name, name + "()", "Function", 4));
        return aliases.Concat(keywords).Concat(functions);

        SqlCompletionOption Named(string name, string detail, int priority) =>
            new(name, QuoteIdentifier?.Invoke(name) ?? dialect.Quote(name), detail, priority);
    }

    private void ShowSuggestions(SqlCompletionContext context, IEnumerable<SqlCompletionOption> items)
    {
        var choices = items.OrderBy(item => item.Priority)
            .ThenBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(item => item.InsertText, StringComparer.Ordinal).Take(SuggestionLimit).ToArray();
        Rect anchor = GetRectFromCharacterIndex(CaretIndex);
        if (choices.Length == 0 || anchor.IsEmpty)
        {
            return;
        }
        string? selected = _completionSelectionMoved ? (_completionList.SelectedItem as SqlCompletionOption)?.InsertText : null;
        _completionContext = context;
        _completionList.ItemsSource = choices;
        _completionList.SelectedIndex = Math.Max(0, Array.FindIndex(choices, item => item.InsertText == selected));
        _completionPopup.HorizontalOffset = Math.Max(0, anchor.X);
        _completionPopup.VerticalOffset = anchor.Bottom + 2;
        _completionPopup.IsOpen = true;
    }

    private void AcceptByMouse(object sender, MouseButtonEventArgs e)
    {
        var container = ItemsControl.ContainerFromElement(_completionList, e.OriginalSource as DependencyObject);
        if (container is ListBoxItem { DataContext: SqlCompletionOption option })
        {
            _completionList.SelectedItem = option;
            e.Handled = AcceptCompletion();
        }
    }

    internal bool AcceptCompletion()
    {
        if (!_completionPopup.IsOpen || _completionContext is not { } context ||
            _completionList.SelectedItem is not SqlCompletionOption option)
        {
            return false;
        }

        ResetCompletion();
        string insert = option.InsertText;
        int end = context.Start + context.Length;
        bool hasParentheses = insert.EndsWith("()", StringComparison.Ordinal);
        var following = Text.AsSpan(end).TrimStart();
        if (hasParentheses && following.StartsWith("("))
        {
            insert = insert[..^2];
            hasParentheses = false;
        }
        if (insert.EndsWith('.') && following.StartsWith("."))
        {
            insert = insert[..^1];
        }

        BeginChange();
        try
        {
            Select(context.Start, context.Length);
            SelectedText = insert;
            Select(context.Start + insert.Length - (hasParentheses ? 1 : 0), 0);
        }
        finally
        {
            EndChange();
        }
        if (insert.EndsWith('.'))
        {
            _completionTimer.Start();
        }
        return true;
    }

    internal void ResetCompletion()
    {
        _completionTimer.Stop();
        CancelCurrentCompletion();
    }

    private void CancelCurrentCompletion()
    {
        var request = _completionRequest;
        _completionRequest = null;
        request?.Cancel();
        _completionContext = null;
        _completionSelectionMoved = false;
        _completionPopup.IsOpen = false;
        _completionList.ItemsSource = null;
    }

    private sealed class CompletionRequest
    {
        private Task _cancelling = Task.CompletedTask;
        internal CancellationTokenSource Cancellation { get; } = new();

        internal void Cancel() => _cancelling = Cancellation.CancelAsync();

        internal async Task FinishAsync()
        {
            try
            {
                await _cancelling;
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
