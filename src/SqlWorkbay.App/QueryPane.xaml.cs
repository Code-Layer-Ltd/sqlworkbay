using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.App;

public partial class QueryPane : UserControl
{
    private const double MinInitialResultColumnWidth = 36;
    private const double MaxInitialResultColumnWidth = 200;
    private const double ResultColumnHorizontalPadding = 16;
    private const string NullResultLabel = "NULL";
    private readonly List<TabItem> _resultTabs = [];
    private bool _queryEnded;
    private string _emptyCaption = "Run a query to see its results.";
    private GridLength _editorHeight;
    private GridLength _outputHeight;
    private int _pageRequest;
    private bool _loadingPage;
    private long _pageFirstRow;
    private int _pageRowCount;
    private string? _database;

    internal QueryPane(QueryDraft document, string? database)
    {
        InitializeComponent();
        Editor.Text = document.Sql;
        DocumentId = document.Id;
        DocumentNumber = document.Number;
        DocumentFile = document.File;
        DocumentTitle = document.Title;
        IsPinned = document.IsPinned;
        _savedSql = document.IsDirty ? null : Editor.Text;
        DocumentChangedSinceSave = document.IsDirty;
        Editor.TextChanged += (_, _) =>
        {
            DocumentChangedSinceSave = true;
            DocumentChanged?.Invoke();
        };
        Database = database;
        OutputTabs.SelectedItem = ResultsTab;
        SetOutputVisible(false);
    }

    internal IDatabaseSession? Session
    {
        get;
        set
        {
            field = value;
            Transaction = TransactionState.None;
        }
    }
    internal TransactionState Transaction { get; set; }
    internal string? Database
    {
        get => _database;
        set
        {
            if (_database != value)
            {
                _database = value;
                Editor.ResetCompletion();
            }
        }
    }
    internal bool SessionLost { get; set; }
    internal RunningOperation? Operation { get; set; }
    internal string Activity { get; set; } = "Ready";
    internal string SelectedSql => Editor.SelectionLength > 0 ? Editor.SelectedText : Editor.Text;
    internal int SelectedSqlFirstLine => Editor.SelectionLength == 0 ? 1 : GetSourceLine(Editor.Text.AsSpan(0, Editor.SelectionStart));
    internal bool HasResults => _resultTabs.Count > 0;
    internal bool IsOutputVisible => OutputArea.Visibility == Visibility.Visible;
    internal event Action? OutputVisibilityChanged;
    internal event Action<QueryPane, ResultView>? ExportRequested;
    private ResultView? SelectedResult => (OutputTabs.SelectedItem as TabItem)?.Tag as ResultView;

    internal static int GetSourceLine(ReadOnlySpan<char> prefix)
    {
        int line = 1;
        for (int index = 0; index < prefix.Length; index++)
        {
            if (prefix[index] == '\r' || prefix[index] == '\n' && (index == 0 || prefix[index - 1] != '\r'))
            {
                line++;
            }
        }
        return line;
    }

    internal void InsertSql(string sql)
    {
        string separator = Editor.Text.Length == 0 ? "" : Environment.NewLine + Environment.NewLine;
        Editor.Select(Editor.Text.Length, 0);
        Editor.SelectedText = separator + sql;
        Editor.Select(Editor.Text.Length - sql.Length, sql.Length);
        Editor.Focus();
    }

    internal void ToggleOutput() => SetOutputVisible(!IsOutputVisible);

    internal void RevealOutput() => SetOutputVisible(true);

    private void SetOutputVisible(bool visible)
    {
        if (IsOutputVisible == visible)
        {
            return;
        }

        if (!visible)
        {
            if (OutputArea.IsKeyboardFocusWithin)
            {
                Editor.Focus();
            }

            _editorHeight = EditorRow.Height;
            _outputHeight = OutputRow.Height;
            OutputArea.Visibility = Visibility.Collapsed;
            OutputSplitter.Visibility = Visibility.Collapsed;
            OutputRow.MinHeight = 0;
            OutputRow.Height = new GridLength(0);
            SplitterRow.Height = new GridLength(0);
            EditorRow.Height = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            EditorRow.Height = _editorHeight;
            OutputRow.Height = _outputHeight;
            OutputRow.MinHeight = ResultEditPanel.Visibility == Visibility.Visible ? 132 : 92;
            SplitterRow.Height = new GridLength(5);
            OutputSplitter.Visibility = Visibility.Visible;
            OutputArea.Visibility = Visibility.Visible;
        }
        OutputVisibilityChanged?.Invoke();
    }

    internal void ClearOutput(string caption = "Run a query to see its results.")
    {
        _queryEnded = false;
        _emptyCaption = caption;
        ResultsTab.Visibility = Visibility.Visible;
        OutputTabs.SelectedItem = ResultsTab;
        ExecutionPlanTab.Visibility = Visibility.Collapsed;
        PlanHost.Content = null;
        ReleaseResultStorage();
        foreach (var tab in _resultTabs)
        {
            OutputTabs.Items.Remove(tab);
        }

        _resultTabs.Clear();
        Messages.Clear();
        QueryWarnings.Text = "";
        QueryWarnings.Visibility = Visibility.Collapsed;
        UpdateResultCaption();
    }

    internal void ReleaseResultStorage()
    {
        CommitActiveEdit();
        _pageRequest++;
        _loadingPage = false;
        foreach (var tab in _resultTabs)
        {
            try
            {
                ((ResultView)tab.Tag).Pages.Dispose();
            }
            catch (IOException)
            {
                // Closing the file still releases the temporary result.
            }
        }
    }

    internal void FinishQuery()
    {
        _queryEnded = true;
        _emptyCaption = "No result sets to display.";
        UpdateResultCaption();
    }

    internal void ShowMessage(string text, bool selectMessages)
    {
        Messages.Text = text;
        if (selectMessages)
        {
            OutputTabs.SelectedItem = MessagesTab;
        }
    }

    internal void ShowPlan(ExecutionPlan plan)
    {
        PlanHost.Content = new ExecutionPlanPane(plan);
        ExecutionPlanTab.Header = plan.IsActual ? "Actual Plan" : "Execution Plan";
        ExecutionPlanTab.Visibility = Visibility.Visible;
        OutputTabs.SelectedItem = ExecutionPlanTab;
        ResultsTab.Visibility = Visibility.Collapsed;
    }

    internal Func<QueryUpdate, ValueTask> CreateResultPublisher()
    {
        ResultView? current = null;
        var producingSession = Session;
        return async update =>
        {
            switch (update)
            {
                case QueryMessage message:
                    await Dispatcher.InvokeAsync(() => Messages.AppendText(message.Text + Environment.NewLine), DispatcherPriority.Background);
                    break;
                case QueryWarning warning:
                    await Dispatcher.InvokeAsync(() =>
                    {
                        string text = $"Warning: {warning.Text}";
                        QueryWarnings.Text = QueryWarnings.Text.Length == 0 ? text : QueryWarnings.Text + Environment.NewLine + text;
                        QueryWarnings.Visibility = Visibility.Visible;
                        Messages.AppendText(text + Environment.NewLine);
                    }, DispatcherPriority.Background);
                    break;
                case ResultStarted started:
                    var result = new ResultView(started.Columns) { Origins = started.Origins, Session = producingSession };
                    current = result;
                    await Dispatcher.InvokeAsync(() => AddResult(result), DispatcherPriority.Background);
                    break;
                case RowsReceived received:
                    var destination = current!;
                    var write = destination.Pages.Append(received.Rows);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        for (int index = 0; index < write.FirstPageRows; index++)
                        {
                            destination.FirstPage.Add(new ResultGridRow(destination, received.Rows[index], destination.FirstPage.Count));
                        }
                        if (write.FirstPageRows > 0)
                        {
                            GrowResultColumns(destination, received.Rows, write.FirstPageRows);
                        }
                        destination.PageCount = write.PageCount;
                        destination.TotalRows = write.TotalRows;
                        if (ReferenceEquals(destination, SelectedResult))
                        {
                            UpdateResultCaption();
                        }
                    }, DispatcherPriority.Background);
                    break;
                case ResultFinished finished:
                    var completed = current!;
                    completed.Pages.Flush();
                    await Dispatcher.InvokeAsync(() =>
                    {
                        completed.Completion = finished;
                        if (ReferenceEquals(completed, SelectedResult))
                        {
                            UpdateResultCaption();
                        }
                    }, DispatcherPriority.Background);
                    break;
            }
        };
    }

    private void AddResult(ResultView result)
    {
        var measurer = CreateResultColumnMeasurer();
        for (int ordinal = 0; ordinal < result.Columns.Count; ordinal++)
        {
            result.InitialColumnWidths[ordinal] = MeasureResultColumnWidth(measurer, result.Columns[ordinal]);
        }

        var tab = new TabItem { Header = $"Result {_resultTabs.Count + 1:N0}", Tag = result, Padding = new Thickness(10, 3, 10, 3) };
        var export = new MenuItem { Header = "Export to _CSV…" };
        tab.ContextMenu = new ContextMenu { Items = { export } };
        tab.ContextMenu.Opened += (_, _) => export.IsEnabled = Operation is null;
        export.Click += (_, _) => ExportRequested?.Invoke(this, result);
        _resultTabs.Add(tab);
        OutputTabs.Items.Insert(OutputTabs.Items.Count - 1, tab);
        if (_resultTabs.Count == 1 && ReferenceEquals(OutputTabs.SelectedItem, ResultsTab))
        {
            OutputTabs.SelectedItem = tab;
        }
        ResultsTab.Visibility = Visibility.Collapsed;
    }

    private void SelectContextCell(object sender, MouseButtonEventArgs e)
    {
        for (DependencyObject? element = e.OriginalSource as DependencyObject;
             element is Visual && element != ResultsGrid;
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is DataGridCell { DataContext: ResultGridRow row } cell)
            {
                var selection = new DataGridCellInfo(row, cell.Column);
                bool selected = ResultsGrid.SelectedCells.Contains(selection);
                ResultsGrid.CurrentCell = selection;
                if (!selected)
                {
                    ResultsGrid.SelectedCells.Clear();
                    ResultsGrid.SelectedCells.Add(selection);
                }
                break;
            }
        }
    }

    internal void MarkResultChanged(ResultView result)
    {
        result.HasEdits = true;
        UpdateResultCaption();
    }

    internal void ShowResultHint(ResultView result, string message)
    {
        if (ReferenceEquals(result, SelectedResult))
        {
            ResultCaption.Text = message;
        }
    }

    private async void ShowSelectedOutput(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || !ReferenceEquals(e.Source, OutputTabs))
        {
            return;
        }

        _pageRequest++;
        _loadingPage = false;
        CommitActiveEdit();
        bool showMessages = ReferenceEquals(OutputTabs.SelectedItem, MessagesTab);
        bool showPlan = ReferenceEquals(OutputTabs.SelectedItem, ExecutionPlanTab);
        Messages.Visibility = showMessages ? Visibility.Visible : Visibility.Collapsed;
        PlanHost.Visibility = showPlan ? Visibility.Visible : Visibility.Collapsed;
        ResultPanel.Visibility = showMessages || showPlan ? Visibility.Collapsed : Visibility.Visible;
        ResultsGrid.ItemsSource = null;
        ResultsGrid.Columns.Clear();
        if (SelectedResult is { } result)
        {
            AddResultColumns(result);
            await ShowPageAsync(result, result.SelectedPage);
        }
        else
        {
            UpdateResultCaption();
            UpdateEditPanel();
        }
    }

    private void AddResultColumns(ResultView result)
    {
        var columns = result.Columns;
        for (int index = 0; index < columns.Count; index++)
        {
            string path = $"[{index.ToString(CultureInfo.InvariantCulture)}]";
            var cellStyle = new Style(typeof(TextBlock));
            cellStyle.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(5, 0, 5, 0)));
            cellStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            var nullStyle = new DataTrigger { Binding = new Binding(path), Value = null };
            nullStyle.Setters.Add(new Setter(TextBlock.FontStyleProperty, FontStyles.Italic));
            cellStyle.Triggers.Add(nullStyle);

            ResultsGrid.Columns.Add(new ResultValueColumn(path)
            {
                Header = columns[index],
                IsReadOnly = result.Origins?[index] is null,
                // A one-way column binding makes WPF's BeginEdit command unavailable.
                Binding = new Binding(path) { Mode = BindingMode.TwoWay, TargetNullValue = NullResultLabel },
                ElementStyle = cellStyle,
                EditingElementStyle = (Style)FindResource("ResultCellEditor"),
                Width = new DataGridLength(result.InitialColumnWidths[index])
            });
        }
    }

    private void GrowResultColumns(ResultView result, IReadOnlyList<ResultRow> rows, int firstPageRows)
    {
        var measurer = CreateResultColumnMeasurer();
        bool selected = ReferenceEquals(result, SelectedResult);
        double[] widths = result.InitialColumnWidths;
        for (int ordinal = 0; ordinal < widths.Length; ordinal++)
        {
            double previousWidth = widths[ordinal];
            double width = previousWidth;
            for (int index = 0; index < firstPageRows && width < MaxInitialResultColumnWidth; index++)
            {
                string? value = rows[index][ordinal];
                measurer.FontStyle = value is null ? FontStyles.Italic : ResultsGrid.FontStyle;
                width = Math.Max(width, MeasureResultColumnWidth(measurer, value ?? NullResultLabel));
            }

            widths[ordinal] = width;
            // A resize during streaming takes precedence over further autofitting.
            if (selected && width > previousWidth && ResultsGrid.Columns[ordinal].Width.IsAbsolute &&
                ResultsGrid.Columns[ordinal].Width.Value == previousWidth)
            {
                ResultsGrid.Columns[ordinal].Width = new DataGridLength(width);
            }
        }
    }

    private TextBlock CreateResultColumnMeasurer() => new()
    {
        FontFamily = ResultsGrid.FontFamily,
        FontSize = ResultsGrid.FontSize,
        FontStretch = ResultsGrid.FontStretch,
        FontStyle = ResultsGrid.FontStyle,
        FontWeight = ResultsGrid.FontWeight,
        FlowDirection = ResultsGrid.FlowDirection,
        Language = ResultsGrid.Language
    };

    private static double MeasureResultColumnWidth(TextBlock measurer, string text)
    {
        measurer.Text = text;
        measurer.Measure(new Size(MaxInitialResultColumnWidth - ResultColumnHorizontalPadding, double.PositiveInfinity));
        return Math.Clamp(Math.Ceiling(measurer.DesiredSize.Width) + ResultColumnHorizontalPadding,
            MinInitialResultColumnWidth, MaxInitialResultColumnWidth);
    }

    private async void PreviousPage(object sender, RoutedEventArgs e)
    {
        if (SelectedResult is { SelectedPage: > 0 } result)
        {
            await ShowPageAsync(result, result.SelectedPage - 1);
        }
    }

    private async void NextPage(object sender, RoutedEventArgs e)
    {
        if (SelectedResult is { } result && result.SelectedPage + 1 < result.PageCount)
        {
            await ShowPageAsync(result, result.SelectedPage + 1);
        }
    }

    private async void JumpToPage(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || SelectedResult is not { } result)
        {
            return;
        }

        e.Handled = true;
        if (int.TryParse(PageNumberInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int page) &&
            page > 0 && page <= result.PageCount)
        {
            await ShowPageAsync(result, page - 1);
        }
        else
        {
            PageNumberInput.Text = (result.SelectedPage + 1).ToString(CultureInfo.InvariantCulture);
        }
    }

    private async Task ShowPageAsync(ResultView result, int pageIndex)
    {
        CommitActiveEdit();
        UpdateEditPanel();
        int request = ++_pageRequest;
        if (pageIndex == 0)
        {
            ResultsGrid.ItemsSource = result.FirstPage;
            result.SelectedPage = 0;
            _loadingPage = false;
            UpdateResultCaption();
            return;
        }

        _loadingPage = true;
        UpdateResultCaption();
        string? error = null;
        try
        {
            var page = await Task.Run(() => result.Pages.ReadPage(pageIndex));
            if (request == _pageRequest)
            {
                _pageFirstRow = page.FirstRow;
                _pageRowCount = page.Rows.Count;
                ResultsGrid.ItemsSource = page.Rows.Select((row, index) => new ResultGridRow(result, row, page.FirstRow + index)).ToArray();
                result.SelectedPage = pageIndex;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            error = $"Could not load this result page. {exception.Message}";
        }
        finally
        {
            if (request == _pageRequest)
            {
                _loadingPage = false;
                UpdateResultCaption();
                if (error is not null)
                {
                    ResultCaption.Text = error;
                }
            }
        }
    }

    private void UpdateResultCaption()
    {
        if (SelectedResult is not { } result)
        {
            PageNavigation.Visibility = Visibility.Collapsed;
            ResultCaption.Text = _emptyCaption;
            return;
        }

        bool multiplePages = result.PageCount > 1;
        PageNavigation.Visibility = multiplePages ? Visibility.Visible : Visibility.Collapsed;
        PageNavigation.IsEnabled = !_loadingPage && (result.Completion is not null || _queryEnded);
        PreviousPageButton.IsEnabled = result.SelectedPage > 0;
        NextPageButton.IsEnabled = result.SelectedPage + 1 < result.PageCount;
        PageNumberInput.Text = (result.SelectedPage + 1).ToString(CultureInfo.InvariantCulture);
        PageTotal.Text = $"of {result.PageCount:N0}";
        if (_loadingPage)
        {
            ResultCaption.Text = "Loading result page…";
            return;
        }

        long first = result.SelectedPage == 0 ? 0 : _pageFirstRow;
        int count = result.SelectedPage == 0 ? result.FirstPage.Count : _pageRowCount;
        string rowCount = multiplePages ? $"Rows {first + 1:N0}–{first + count:N0} of {result.TotalRows:N0}" : $"{result.TotalRows:N0} rows";
        string progress = result.Completion is not null ? "" : _queryEnded ? "Partial results · " : "Reading results · ";
        string preview = result.Completion?.PreviewLimited == true ? " · Some columns or cell values are truncated" : "";
        if (result.Completion is { RowsRetained: { } retained } completion)
        {
            preview += $" · Preview retained {retained:N0} of {completion.RowsRead:N0} rows";
        }
        string edited = result.HasEdits ? " · Data updated" : "";
        ResultCaption.Text = progress + rowCount + preview + edited;
    }

}
