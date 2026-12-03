using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class QueryPane : UserControl
{
    private const double MinInitialResultColumnWidth = 36;
    private const double MaxInitialResultColumnWidth = 200;
    private const double ResultColumnHorizontalPadding = 16;
    private const string NullResultLabel = "NULL";
    private const int EagerResultTabs = 8;
    private readonly List<TabItem> ResultTabs = [];
    private readonly ConcurrentQueue<ResultView> ResultViews = new();
    private TabItem? AdditionalResultTab;
    private bool QueryEnded;
    private string EmptyCaption = "Run a query to see its results.";
    private GridLength EditorHeight;
    private GridLength OutputHeight;
    private int PageRequest;
    private bool LoadingPage;
    private long PageFirstRow;
    private int PageRowCount;
    private string? SelectedDatabase;
    private string? PendingSql;
    private bool WrapEditor;
    private bool ReadOnlyEditor;

    internal QueryPane(QueryDraft Document, string? TargetDatabase)
    {
        PendingSql = Document.Sql;
        DocumentId = Document.Id;
        DocumentNumber = Document.Number;
        DocumentFile = Document.File;
        DocumentTitle = Document.Title;
        IsPinned = Document.IsPinned;
        SavedSql = Document.IsDirty ? null : Document.Sql;
        DocumentChangedSinceSave = Document.IsDirty;
        Database = TargetDatabase;
        Engine = Document.Engine;
        ProfileId = Document.ProfileId;
        Target = Document.Target;
        RequireConnectionSelection = Document.RequireConnectionSelection;
        ConnectionIdentity = Document.ConnectionIdentity;
    }

    internal void InitializeView()
    {
        if (PendingSql is not { } Sql)
        {
            return;
        }

        InitializeComponent();
        PendingSql = null;
        EditorControl.Engine = Engine;
        if (Server is { } ConnectedServer)
        {
            EditorControl.QuoteIdentifier = ConnectedServer.Quote;
        }
        EditorControl.Text = Sql;
        if (SavedSql == Sql)
        {
            SavedSql = EditorControl.Text;
        }
        EditorControl.SetWordWrap(WrapEditor);
        EditorControl.IsReadOnly = ReadOnlyEditor;
        EditorControl.CompleteMetadataAsync = (Context, Token) => Server?.Completion is { } Catalog
            ? Catalog.FindAsync(Context, Database, Token)
            : Task.FromResult<IReadOnlyList<SqlCompletionOption>>([]);
        EditorControl.FindMissingTableAsync = (Table, Token) => !SessionLost && Server?.Completion is { } Catalog
            ? Catalog.FindMissingTableAsync(Table, Database, Token) : Task.FromResult<string?>(null);
        EditorControl.TextChanged += (_, _) =>
        {
            DocumentChangedSinceSave = true;
            DocumentChanged?.Invoke();
        };
        OutputTabs.SelectedItem = ResultsTab;
        UpdateResultCaption();
        SetOutputVisible(false);
    }

    internal SqlQueryEditor Editor
    {
        get
        {
            InitializeView();
            return EditorControl;
        }
    }

    internal string SqlText => PendingSql ?? EditorControl.Text;

    internal void SetWordWrap(bool Enabled)
    {
        WrapEditor = Enabled;
        EditorControl?.SetWordWrap(Enabled);
    }

    internal void SetEditorReadOnly(bool ReadOnly)
    {
        ReadOnlyEditor = ReadOnly;
        if (EditorControl is { } EditorValue)
        {
            EditorValue.IsReadOnly = ReadOnly;
        }
    }

    internal void ResetEditorCompletion()
    {
        EditorControl?.ResetCompletion();
        EditorControl?.RefreshTableDiagnostics();
    }

    internal IDatabaseSession? Session
    {
        get;
        set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                ExecutionContextRevision++;
                EditorControl?.RefreshTableDiagnostics();
            }
            Transaction = TransactionState.None;
        }
    }
    internal TransactionState Transaction { get; set; }
    internal bool HasExecutedOnSession { get; set; }
    internal long ExecutionContextRevision { get; private set; }
    internal string? Database
    {
        get => SelectedDatabase;
        set
        {
            if (SelectedDatabase != value)
            {
                SelectedDatabase = value;
                ExecutionContextRevision++;
                ResetEditorCompletion();
            }
        }
    }
    internal bool SessionLost { get; set; }
    internal RunningOperation? Operation { get; set; }
    internal string Activity { get; set; } = "Ready";
    internal string SelectedSql => Editor.SelectionLength > 0 ? Editor.SelectedText : Editor.Text;
    internal bool HasResults => ResultTabs.Count > 0;
    internal bool ResultStorageLimitReached => ResultViews.Any(Result => Result.RetentionCapped);
    internal bool IsOutputVisible => OutputArea?.Visibility == Visibility.Visible;
    internal event Action? OutputVisibilityChanged;
    internal event Action<QueryPane, ResultView, bool>? ExportRequested;
    private ResultView? SelectedResult => (OutputTabs.SelectedItem as TabItem)?.Tag as ResultView;

    internal static int GetSourceLine(ReadOnlySpan<char> Prefix)
    {
        int Line = 1;
        for (int Index = 0; Index < Prefix.Length; Index++)
        {
            if (Prefix[Index] == '\r' || (Prefix[Index] == '\n' && (Index == 0 || Prefix[Index - 1] != '\r')))
            {
                Line++;
            }
        }
        return Line;
    }

    internal void InsertSql(string Sql)
    {
        string Separator = Editor.Text.Length == 0 ? "" : Environment.NewLine + Environment.NewLine;
        Editor.Select(Editor.Text.Length, 0);
        Editor.SelectedText = Separator + Sql;
        Editor.Select(Editor.Text.Length - Sql.Length, Sql.Length);
        Editor.Focus();
    }

    internal void ToggleOutput() => SetOutputVisible(!IsOutputVisible);

    internal void RevealOutput() => SetOutputVisible(true);

    private void SetOutputVisible(bool Visible)
    {
        if (IsOutputVisible == Visible)
        {
            return;
        }

        if (!Visible)
        {
            if (OutputArea.IsKeyboardFocusWithin)
            {
                Editor.Focus();
            }

            EditorHeight = EditorRow.Height;
            OutputHeight = OutputRow.Height;
            OutputArea.Visibility = Visibility.Collapsed;
            OutputSplitter.Visibility = Visibility.Collapsed;
            OutputRow.MinHeight = 0;
            OutputRow.Height = new GridLength(0);
            SplitterRow.Height = new GridLength(0);
            EditorRow.Height = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            EditorRow.Height = EditorHeight;
            OutputRow.Height = OutputHeight;
            OutputRow.MinHeight = ResultEditPanel.Visibility == Visibility.Visible ? 132 : 92;
            SplitterRow.Height = new GridLength(5);
            OutputSplitter.Visibility = Visibility.Visible;
            OutputArea.Visibility = Visibility.Visible;
        }
        OutputVisibilityChanged?.Invoke();
    }

    internal void ClearOutput(string Caption = "Run a query to see its results.")
    {
        EmptyCaption = Caption;
        if (PendingSql is not null)
        {
            return;
        }

        QueryEnded = false;
        EditorControl.ClearSyntaxError();
        ResultSearchPanel.Visibility = Visibility.Collapsed;
        ResultsTab.Visibility = Visibility.Visible;
        OutputTabs.SelectedItem = ResultsTab;
        ExecutionPlanTab.Visibility = Visibility.Collapsed;
        PlanHost.Content = null;
        ReleaseResultStorage();
        MoreResultsPicker.ItemsSource = null;
        MoreResultsPanel.Visibility = Visibility.Collapsed;
        foreach (var Tab in ResultTabs)
        {
            OutputTabs.Items.Remove(Tab);
        }

        ResultTabs.Clear();
        ResultViews.Clear();
        AdditionalResultTab = null;
        Messages.Clear();
        QueryWarnings.Text = "";
        QueryWarnings.Visibility = Visibility.Collapsed;
        UpdateResultCaption();
    }

    internal void ReleaseResultStorage()
    {
        CommitActiveEdit();
        CancelResultSearch();
        PageRequest++;
        LoadingPage = false;
        foreach (var Result in ResultViews)
        {
            try
            {
                Result.Pages.Dispose();
            }
            catch (IOException)
            {
                // Closing the file still releases the temporary result.
            }
        }
        try
        {
            ValueStore?.Dispose();
        }
        catch (IOException)
        {
            // Closing the handle releases the temporary values.
        }
        ValueStore = null;
    }

    internal StructuredValueStore? ValueStore { get; private set; }

    internal void FinishQuery()
    {
        QueryEnded = true;
        EmptyCaption = "No result sets to display.";
        foreach (var Result in ResultViews)
        {
            UpdateResultProgress(Result, Result.Pages.Progress);
        }
        if (ResultViews.Count > EagerResultTabs && MoreResultsPicker.ItemsSource is null)
        {
            MoreResultsPicker.ItemsSource = ResultViews.Skip(EagerResultTabs).ToArray();
            MoreResultsPanel.Visibility = Visibility.Visible;
        }
        UpdateResultCaption();
    }

    internal void ShowMessage(string Text, bool SelectMessages)
    {
        InitializeView();
        Messages.Text = Text;
        if (SelectMessages)
        {
            OutputTabs.SelectedItem = MessagesTab;
        }
    }

    internal void ShowPlan(ExecutionPlan Plan)
    {
        PlanHost.Content = new ExecutionPlanPane(Plan);
        ExecutionPlanTab.Header = Plan.IsActual ? "Actual Plan" : "Execution Plan";
        ExecutionPlanTab.Visibility = Visibility.Visible;
        OutputTabs.SelectedItem = ExecutionPlanTab;
        ResultsTab.Visibility = Visibility.Collapsed;
    }

    internal Func<QueryUpdate, ValueTask> CreateResultPublisher(SqlTextSpan Source = default, long TextRevision = 0)
    {
        ResultView? Current = null;
        var ProducingSession = Session;
        var Values = ValueStore ??= new StructuredValueStore(ResultPageStore.ValueBudget);
        long LastProgress = 0;
        bool Eager = false;
        return async Update =>
        {
            switch (Update)
            {
                case QueryMessage Message:
                    await Dispatcher.InvokeAsync(() => Messages.AppendText(Message.Text + Environment.NewLine), DispatcherPriority.Background);
                    break;
                case QuerySyntaxError Error when Error.Range.Start >= 0 && Error.Range.Length > 0 &&
                    Error.Range.Start <= Source.Length - Error.Range.Length:
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (EditorControl.TextRevision == TextRevision)
                        {
                            EditorControl.ShowSyntaxError(new SqlDiagnostic(
                                new SqlTextSpan(Source.Start + Error.Range.Start, Error.Range.Length), Error.Message));
                        }
                    }, DispatcherPriority.Background);
                    break;
                case QueryWarning Warning:
                    await Dispatcher.InvokeAsync(() =>
                    {
                        string Text = $"Warning: {Warning.Text}";
                        QueryWarnings.Text = QueryWarnings.Text.Length == 0 ? Text : QueryWarnings.Text + Environment.NewLine + Text;
                        QueryWarnings.Visibility = Visibility.Visible;
                        Messages.AppendText(Text + Environment.NewLine);
                    }, DispatcherPriority.Background);
                    break;
                case ResultsRolledBack Rollback:
                    await Dispatcher.InvokeAsync(() => InvalidateTransactionResults("The script rolled back these results.", Rollback.FirstResultSet),
                        DispatcherPriority.Background);
                    break;
                case ResultStarted Started:
                    Values.CaptureEnabled = true;
                    int Number = ResultViews.Count + 1;
                    var Result = new ResultView(Started.Columns, Values)
                    {
                        Title = $"Result {Number:N0}", Origins = Started.Origins, Session = ProducingSession
                    };
                    ResultViews.Enqueue(Result);
                    Current = Result;
                    LastProgress = 0;
                    Eager = Number <= EagerResultTabs;
                    if (Eager)
                    {
                        await Dispatcher.InvokeAsync(() => AddResultTab(Result), DispatcherPriority.Background);
                    }
                    break;
                case RowsReceived Received:
                    var Destination = Current!;
                    var Write = Destination.Pages.Append(Received.Rows);
                    Values.CaptureEnabled = !Write.RetentionCapped;
                    if (!Eager)
                    {
                        AddFirstRows(Destination, Received.Rows, Write.FirstPageRows);
                        UpdateResultProgress(Destination, Write);
                        break;
                    }
                    if (Write.FirstPageRows == 0 && Stopwatch.GetElapsedTime(LastProgress).TotalMilliseconds < 50)
                    {
                        break;
                    }
                    var Samples = Write.FirstPageRows == 0 ? null : SampleResultColumns(Received.Rows, Write.FirstPageRows, Destination.Columns.Count);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        AddFirstRows(Destination, Received.Rows, Write.FirstPageRows);
                        if (Samples is not null)
                        {
                            GrowResultColumns(Destination, Samples);
                        }
                        UpdateResultProgress(Destination, Write);
                        if (ReferenceEquals(Destination, SelectedResult))
                        {
                            UpdateResultCaption();
                        }
                    }, DispatcherPriority.Background);
                    LastProgress = Stopwatch.GetTimestamp();
                    break;
                case ResultFinished Finished:
                    var Completed = Current!;
                    Completed.Pages.Flush();
                    var Progress = Completed.Pages.Progress;
                    if (!Eager)
                    {
                        CompleteResult(Completed, Progress, Finished);
                        break;
                    }
                    await Dispatcher.InvokeAsync(() =>
                    {
                        CompleteResult(Completed, Progress, Finished);
                        if (ReferenceEquals(Completed, SelectedResult))
                        {
                            UpdateResultCaption();
                        }
                    }, DispatcherPriority.Background);
                    break;
            }
        };
    }

    private static void AddFirstRows(ResultView Result, IReadOnlyList<ResultRow> Rows, int Count)
    {
        for (int Index = 0; Index < Count; Index++)
        {
            Result.FirstPage.Add(new ResultGridRow(Result, Rows[Index].PreviewOnly(), Result.FirstPage.Count));
        }
    }

    private static void CompleteResult(ResultView Result, PageWrite Write, ResultFinished Finished)
    {
        UpdateResultProgress(Result, Write);
        Result.Completion = Write.RetentionCapped ? Finished with { RowsRetained = Write.TotalRows } : Finished;
    }

    private static void UpdateResultProgress(ResultView Result, PageWrite Write)
    {
        Result.PageCount = Write.PageCount;
        Result.TotalRows = Write.TotalRows;
        Result.RetentionCapped = Write.RetentionCapped;
    }

    private TabItem AddResultTab(ResultView Result)
    {
        var Measurer = CreateResultColumnMeasurer();
        for (int Ordinal = 0; Ordinal < Result.Columns.Count; Ordinal++)
        {
            Result.InitialColumnWidths[Ordinal] = MeasureResultColumnWidth(Measurer, Result.Columns[Ordinal]);
        }

        if (Result.FirstPage.Count > 0)
        {
            var Rows = Result.FirstPage.Select(Row => Row.Original).ToArray();
            GrowResultColumns(Result, SampleResultColumns(Rows, Rows.Length, Result.Columns.Count));
        }
        var Tab = new TabItem { Header = Result.Title, Tag = Result, Padding = new Thickness(10, 3, 10, 3) };
        var Export = new MenuItem { Header = "Export to _CSV…" };
        var SpreadsheetExport = new MenuItem { Header = "Export _Spreadsheet-Safe CSV…" };
        Tab.ContextMenu = new ContextMenu { Items = { Export, SpreadsheetExport } };
        Tab.ContextMenu.Opened += (_, _) => Export.IsEnabled = SpreadsheetExport.IsEnabled =
            Operation is null && !Result.EditsRequireRefresh;
        Export.Click += (_, _) => ExportRequested?.Invoke(this, Result, false);
        SpreadsheetExport.Click += (_, _) => ExportRequested?.Invoke(this, Result, true);
        ResultTabs.Add(Tab);
        OutputTabs.Items.Insert(OutputTabs.Items.Count - 1, Tab);
        if (ResultTabs.Count == 1 && ReferenceEquals(OutputTabs.SelectedItem, ResultsTab))
        {
            OutputTabs.SelectedItem = Tab;
        }
        ResultsTab.Visibility = Visibility.Collapsed;
        return Tab;
    }

    private void ChooseAdditionalResult(object Sender, SelectionChangedEventArgs E)
    {
        if (MoreResultsPicker.SelectedItem is not ResultView Result)
        {
            return;
        }
        MoreResultsPicker.SelectedIndex = -1;
        if (AdditionalResultTab is { } Previous)
        {
            if (ReferenceEquals(Previous.Tag, Result))
            {
                OutputTabs.SelectedItem = Previous;
                return;
            }
            CommitActiveEdit();
            ResultTabs.Remove(Previous);
            OutputTabs.Items.Remove(Previous);
        }
        AdditionalResultTab = AddResultTab(Result);
        OutputTabs.SelectedItem = AdditionalResultTab;
    }

    private void SelectContextCell(object Sender, MouseButtonEventArgs E)
    {
        for (DependencyObject? Element = E.OriginalSource as DependencyObject;
             Element is Visual && Element != ResultsGrid;
             Element = VisualTreeHelper.GetParent(Element))
        {
            if (Element is DataGridCell { DataContext: ResultGridRow Row } Cell)
            {
                var Selection = new DataGridCellInfo(Row, Cell.Column);
                bool Selected = ResultsGrid.SelectedCells.Contains(Selection);
                ResultsGrid.CurrentCell = Selection;
                if (!Selected)
                {
                    ResultsGrid.SelectedCells.Clear();
                    ResultsGrid.SelectedCells.Add(Selection);
                }
                break;
            }
        }
    }

    internal void MarkResultChanged(ResultView Result)
    {
        Result.HasEdits = true;
        UpdateResultCaption();
    }

    internal void InvalidateTransactionResults(string Notice, int FirstResultSet = 0)
    {
        if (PendingSql is not null)
        {
            return;
        }

        foreach (var Result in ResultViews.Skip(FirstResultSet))
        {
            Result.StaleNotice = Notice;
            Result.EditsRequireRefresh = true;
        }
        UpdateResultCaption();
        UpdateEditPanel();
    }

    internal void ShowResultHint(ResultView Result, string Message)
    {
        if (ReferenceEquals(Result, SelectedResult))
        {
            ResultCaption.Text = Message;
        }
    }

    private async void ShowSelectedOutputAsync(object Sender, SelectionChangedEventArgs E)
    {
        if (PendingSql is not null || !IsInitialized || !ReferenceEquals(E.Source, OutputTabs))
        {
            return;
        }

        CancelResultSearch();
        PageRequest++;
        LoadingPage = false;
        CommitActiveEdit();
        bool ShowMessages = ReferenceEquals(OutputTabs.SelectedItem, MessagesTab);
        bool ShowPlan = ReferenceEquals(OutputTabs.SelectedItem, ExecutionPlanTab);
        Messages.Visibility = ShowMessages ? Visibility.Visible : Visibility.Collapsed;
        PlanHost.Visibility = ShowPlan ? Visibility.Visible : Visibility.Collapsed;
        ResultPanel.Visibility = ShowMessages || ShowPlan ? Visibility.Collapsed : Visibility.Visible;
        ResultsGrid.ItemsSource = null;
        ResultsGrid.Columns.Clear();
        if (SelectedResult is { } Result)
        {
            AddResultColumns(Result);
            await ShowPageAsync(Result, Result.SelectedPage);
        }
        else
        {
            UpdateResultCaption();
            UpdateEditPanel();
        }
    }

    private void AddResultColumns(ResultView Result)
    {
        var Columns = Result.Columns;
        for (int Index = 0; Index < Columns.Count; Index++)
        {
            string Path = $"[{Index.ToString(CultureInfo.InvariantCulture)}]";
            var CellStyle = new Style(typeof(TextBlock));
            CellStyle.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(5, 0, 5, 0)));
            CellStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            var NullStyle = new DataTrigger { Binding = new Binding(Path), Value = null };
            NullStyle.Setters.Add(new Setter(TextBlock.FontStyleProperty, FontStyles.Italic));
            CellStyle.Triggers.Add(NullStyle);

            ResultsGrid.Columns.Add(new ResultValueColumn(Path)
            {
                Header = Columns[Index],
                IsReadOnly = Result.Origins?[Index] is null,
                // A one-way column binding makes WPF's BeginEdit command unavailable.
                Binding = new Binding(Path) { Mode = BindingMode.TwoWay, TargetNullValue = NullResultLabel },
                ElementStyle = CellStyle,
                EditingElementStyle = (Style)FindResource("ResultCellEditor"),
                Width = new DataGridLength(Result.InitialColumnWidths[Index])
            });
        }
    }

    private static string?[][] SampleResultColumns(IReadOnlyList<ResultRow> Rows, int Count, int Columns)
    {
        var Samples = new string?[Columns][];
        for (int Column = 0; Column < Columns; Column++)
        {
            string? Longest = Rows[0][Column];
            for (int Index = 1; Index < Count && (Longest?.Length ?? 0) < 128; Index++)
            {
                string? Candidate = Rows[Index][Column];
                if ((Candidate?.Length ?? 0) > (Longest?.Length ?? 0))
                {
                    Longest = Candidate;
                }
            }
            Samples[Column] = [Rows[0][Column], Rows[Count / 2][Column], Rows[Count - 1][Column], Longest];
        }
        return Samples;
    }

    private void GrowResultColumns(ResultView Result, string?[][] Samples)
    {
        var Measurer = CreateResultColumnMeasurer();
        bool Selected = ReferenceEquals(Result, SelectedResult);
        double[] Widths = Result.InitialColumnWidths;
        for (int Ordinal = 0; Ordinal < Widths.Length; Ordinal++)
        {
            double PreviousWidth = Widths[Ordinal];
            double Width = PreviousWidth;
            foreach (string? Sample in Samples[Ordinal].Distinct())
            {
                if (Width >= MaxInitialResultColumnWidth)
                {
                    break;
                }
                string? Value = Sample;
                if (Value is { Length: > 128 })
                {
                    Value = Value[..(char.IsHighSurrogate(Value[127]) ? 127 : 128)];
                }
                Measurer.FontStyle = Value is null ? FontStyles.Italic : ResultsGrid.FontStyle;
                Width = Math.Max(Width, MeasureResultColumnWidth(Measurer, Value ?? NullResultLabel));
            }

            Widths[Ordinal] = Width;
            // A resize during streaming takes precedence over further autofitting.
            if (Selected && Width > PreviousWidth && ResultsGrid.Columns[Ordinal].Width.IsAbsolute &&
                ResultsGrid.Columns[Ordinal].Width.Value == PreviousWidth)
            {
                ResultsGrid.Columns[Ordinal].Width = new DataGridLength(Width);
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

    private static double MeasureResultColumnWidth(TextBlock Measurer, string Text)
    {
        Measurer.Text = Text;
        Measurer.Measure(new Size(MaxInitialResultColumnWidth - ResultColumnHorizontalPadding, double.PositiveInfinity));
        return Math.Clamp(Math.Ceiling(Measurer.DesiredSize.Width) + ResultColumnHorizontalPadding,
            MinInitialResultColumnWidth, MaxInitialResultColumnWidth);
    }

    private async void PreviousPageAsync(object Sender, RoutedEventArgs E)
    {
        if (SelectedResult is { SelectedPage: > 0 } Result)
        {
            await ShowPageAsync(Result, Result.SelectedPage - 1);
        }
    }

    private async void NextPageAsync(object Sender, RoutedEventArgs E)
    {
        if (SelectedResult is { } Result && Result.SelectedPage + 1 < Result.PageCount)
        {
            await ShowPageAsync(Result, Result.SelectedPage + 1);
        }
    }

    private async void JumpToPageAsync(object Sender, KeyEventArgs E)
    {
        if (E.Key != Key.Enter || SelectedResult is not { } Result)
        {
            return;
        }

        E.Handled = true;
        if (int.TryParse(PageNumberInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int Page) &&
            Page > 0 && Page <= Result.PageCount)
        {
            await ShowPageAsync(Result, Page - 1);
        }
        else
        {
            PageNumberInput.Text = (Result.SelectedPage + 1).ToString(CultureInfo.InvariantCulture);
        }
    }

    private async Task ShowPageAsync(ResultView Result, int PageIndex)
    {
        CommitActiveEdit();
        UpdateEditPanel();
        int Request = ++PageRequest;
        if (PageIndex == 0)
        {
            ResultsGrid.ItemsSource = Result.FirstPage;
            Result.SelectedPage = 0;
            LoadingPage = false;
            UpdateResultCaption();
            return;
        }

        LoadingPage = true;
        UpdateResultCaption();
        string? Error = null;
        try
        {
            var Page = await Task.Run(() => Result.Pages.ReadPage(PageIndex));
            if (Request == PageRequest)
            {
                PageFirstRow = Page.FirstRow;
                PageRowCount = Page.Rows.Count;
                ResultsGrid.ItemsSource = Page.Rows.Select((Row, Index) => new ResultGridRow(Result, Row, Page.FirstRow + Index)).ToArray();
                Result.SelectedPage = PageIndex;
            }
        }
        catch (Exception ExceptionValue) when (ExceptionValue is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Error = $"Could not load this result page. {ExceptionValue.Message}";
        }
        finally
        {
            if (Request == PageRequest)
            {
                LoadingPage = false;
                UpdateResultCaption();
                if (Error is not null)
                {
                    ResultCaption.Text = Error;
                }
            }
        }
    }

    private void UpdateResultCaption()
    {
        FindResultsButton.IsEnabled = SelectedResult is not null;
        if (SelectedResult is not { } Result)
        {
            PageNavigation.Visibility = Visibility.Collapsed;
            ResultCaption.Text = EmptyCaption;
            return;
        }

        bool MultiplePages = Result.PageCount > 1;
        PageNavigation.Visibility = MultiplePages ? Visibility.Visible : Visibility.Collapsed;
        PageNavigation.IsEnabled = !LoadingPage && (Result.Completion is not null || QueryEnded);
        PreviousPageButton.IsEnabled = Result.SelectedPage > 0;
        NextPageButton.IsEnabled = Result.SelectedPage + 1 < Result.PageCount;
        PageNumberInput.Text = (Result.SelectedPage + 1).ToString(CultureInfo.InvariantCulture);
        PageTotal.Text = $"of {Result.PageCount:N0}";
        if (LoadingPage)
        {
            ResultCaption.Text = "Loading result page…";
            return;
        }

        long First = Result.SelectedPage == 0 ? 0 : PageFirstRow;
        int Count = Result.SelectedPage == 0 ? Result.FirstPage.Count : PageRowCount;
        string RowCount = MultiplePages ? $"Rows {First + 1:N0}–{First + Count:N0} of {Result.TotalRows:N0}" : $"{Result.TotalRows:N0} rows";
        string Progress = Result.Completion is not null ? "" : QueryEnded ? "Partial results · " : "Reading results · ";
        string Preview = Result.Completion?.PreviewLimited == true ? " · Some columns or cell values are truncated" : "";
        if (Result.Completion is { RowsRetained: { } Retained } Completion)
        {
            Preview += $" · Preview retained {Retained:N0} of {Completion.RowsRead:N0} rows";
        }
        if (Result.RetentionCapped)
        {
            Preview += " · Local result storage limit reached";
        }
        string Edited = Result.StaleNotice is { } Notice ? $" · {Notice} Rerun to refresh." :
            Result.EditsRequireRefresh ? " · Rerun query to refresh" : Result.HasEdits ? " · Data updated" : "";
        ResultCaption.Text = Progress + RowCount + Preview + Edited;
    }

}
