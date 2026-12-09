using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class QueryPane
{
    private CancellationTokenSource? ResultSearchRequest;
    private (ResultView Result, string Text, int EditRevision, ResultSearch Search)? CachedResultSearch;

    private ContextMenu CreateResultExportMenu(Func<ResultView?> GetResult)
    {
        var Export = new MenuItem { Header = "Export to _CSV…" };
        var SpreadsheetExport = new MenuItem { Header = "Export _Spreadsheet-Safe CSV…" };
        var Menu = new ContextMenu { Items = { Export, SpreadsheetExport } };
        Menu.Opened += (_, _) => Export.IsEnabled = SpreadsheetExport.IsEnabled = Operation is null &&
            GetResult() is { EditsRequireRefresh: false };
        Export.Click += (_, _) => RequestExport(SpreadsheetSafe: false);
        SpreadsheetExport.Click += (_, _) => RequestExport(SpreadsheetSafe: true);
        return Menu;

        void RequestExport(bool SpreadsheetSafe)
        {
            if (Operation is null && GetResult() is { EditsRequireRefresh: false } Result)
            {
                ExportRequested?.Invoke(this, Result, SpreadsheetSafe);
            }
        }
    }

    private void ShowResultExportMenu(object Sender, RoutedEventArgs E)
    {
        var Menu = ResultExportButton.ContextMenu;
        Menu.PlacementTarget = ResultExportButton;
        Menu.Placement = PlacementMode.Bottom;
        Menu.IsOpen = true;
    }

    private void UpdateResultContextMenu()
    {
        bool RowsEditable = SelectedResult is { } Result && CanEditRows(Result);
        bool HasRow = ResultsGrid.CurrentCell.Item is ResultGridRow;
        InsertResultRowMenu.IsEnabled = RowsEditable;
        DuplicateResultRowMenu.IsEnabled = DeleteResultRowMenu.IsEnabled = RowsEditable && HasRow;
        CopyResultsWithHeadersMenu.IsEnabled = ResultsGrid.SelectedCells.Count > 0;
        var Cell = ResultsGrid.CurrentCell;
        int Column = Cell.Column is null ? -1 : ResultsGrid.Columns.IndexOf(Cell.Column);
        ViewResultValueMenu.IsEnabled = !LoadingPage && SelectedResult is not null && Column >= 0 &&
            Cell.Item is ResultGridRow Row && Row[Column] is not null;
    }

    private void CopyResultsWithHeaders(object Sender, RoutedEventArgs E)
    {
        var Previous = ResultsGrid.ClipboardCopyMode;
        try
        {
            ResultsGrid.ClipboardCopyMode = DataGridClipboardCopyMode.IncludeHeader;
            if (ApplicationCommands.Copy.CanExecute(null, ResultsGrid))
            {
                ApplicationCommands.Copy.Execute(null, ResultsGrid);
            }
        }
        finally
        {
            ResultsGrid.ClipboardCopyMode = Previous;
        }
    }

    private async void ViewResultValueAsync(object Sender, RoutedEventArgs E)
    {
        if (LoadingPage || SelectedResult is not { } Result || Window.GetWindow(this) is not { } Owner ||
            ResultsGrid.CurrentCell is not { Item: ResultGridRow Row, Column: { } CurrentColumn })
        {
            return;
        }
        int Column = ResultsGrid.Columns.IndexOf(CurrentColumn);
        if (Column < 0 || Row[Column] is not { } Preview)
        {
            return;
        }

        bool Changed = Result.TryGetChangedCell(Row.RowIndex, Column, out var Cell);
        bool Truncated = Row.IsTruncated(Column);
        try
        {
            var Value = await Task.Run(() =>
            {
                string? Full = Changed ? Cell.FullValue : Truncated ? Result.Pages.ReadFullValue(Row.RowIndex, Column) : null;
                string Text = Full ?? Preview;
                bool Incomplete = Truncated && Full is null && (!Changed || Cell.IsTruncated);
                return (Text, Incomplete);
            });
            if (ReferenceEquals(Result, SelectedResult) && IsVisible)
            {
                new ResultValueViewer(Result.Columns[Column], Value.Text, Value.Incomplete) { Owner = Owner }.ShowDialog();
            }
        }
        catch (Exception Error) when (Error is IOException or ObjectDisposedException)
        {
            ShowResultHint(Result, "Could not read the full value. " + Error.Message);
        }
    }

    private void ShowResultSearch(object Sender, RoutedEventArgs E)
    {
        if (SelectedResult is not null)
        {
            ResultSearchPanel.Visibility = Visibility.Visible;
            ResultSearchInput.Focus();
            ResultSearchInput.SelectAll();
            UpdateEditPanel();
        }
    }

    private void HideResultSearch(object Sender, RoutedEventArgs E)
    {
        CancelResultSearch();
        ResultSearchPanel.Visibility = Visibility.Collapsed;
        ResultsGrid.Focus();
        UpdateEditPanel();
    }

    private void OnResultSearchTextChanged(object Sender, TextChangedEventArgs E) => CancelResultSearch();

    private void CancelResultSearch()
    {
        CachedResultSearch = null;
        CancelResultSearchRequest();
    }

    private void CancelResultSearchRequest()
    {
        ResultSearchRequest?.Cancel();
        ResultSearchRequest = null;
        if (ResultSearchStatus is not null)
        {
            ResultSearchStatus.Text = "";
        }
    }

    private async void OnResultSearchKeyDownAsync(object Sender, KeyEventArgs E)
    {
        if (E.Key == Key.Enter)
        {
            E.Handled = true;
            await FindResultAsync(Backward: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        }
        else if (E.Key == Key.Escape)
        {
            E.Handled = true;
            HideResultSearch(Sender, E);
        }
    }

    private async void FindNextResultAsync(object Sender, RoutedEventArgs E) => await FindResultAsync(Backward: false);
    private async void FindPreviousResultAsync(object Sender, RoutedEventArgs E) => await FindResultAsync(Backward: true);

    private async Task FindResultAsync(bool Backward)
    {
        string Text = ResultSearchInput.Text;
        if (Text.Length == 0 || LoadingPage || SelectedResult is not { } Result)
        {
            return;
        }
        if (Result.Completion is null && !QueryEnded)
        {
            ResultSearchStatus.Text = "Wait for results to finish.";
            return;
        }
        CommitActiveEdit();
        CancelResultSearchRequest();
        using var Request = new CancellationTokenSource();
        ResultSearchRequest = Request;
        ResultSearchStatus.Text = "Searching…";
        int StartPage = Result.SelectedPage;
        var Current = ResultsGrid.CurrentCell;
        int Column = Current.Column is null ? -1 : ResultsGrid.Columns.IndexOf(Current.Column);
        ResultSearchMatch? Position = Column >= 0 && Current.Item is ResultGridRow CurrentRow && ResultsGrid.Items.Contains(CurrentRow)
            ? new ResultSearchMatch(StartPage, CurrentRow.RowIndex, Column) : null;
        if (CachedResultSearch is not { } Cached || !ReferenceEquals(Cached.Result, Result) ||
            Cached.Text != Text || Cached.EditRevision != Result.EditRevision)
        {
            Cached = (Result, Text, Result.EditRevision, new ResultSearch(Result));
            CachedResultSearch = Cached;
        }
        var Search = Cached.Search;
        try
        {
            var Match = await Task.Run(() => Search.Find(Text, StartPage, Position, Backward, Request.Token), Request.Token);
            if (!ReferenceEquals(ResultSearchRequest, Request) || !ReferenceEquals(Result, SelectedResult))
            {
                return;
            }
            if (Cached.EditRevision != Result.EditRevision)
            {
                ResultSearchStatus.Text = "Results changed. Search again.";
                return;
            }
            if (Match is not { } Found)
            {
                ResultSearchStatus.Text = "No matches";
                return;
            }
            if (Found.Page != Result.SelectedPage)
            {
                await ShowPageAsync(Result, Found.Page);
            }
            if (ReferenceEquals(ResultSearchRequest, Request) && ReferenceEquals(Result, SelectedResult) &&
                Cached.EditRevision == Result.EditRevision &&
                ResultsGrid.Items.OfType<ResultGridRow>().FirstOrDefault(Row => Row.RowIndex == Found.Row) is { } Row)
            {
                var TargetColumn = ResultsGrid.Columns[Found.Column];
                ResultsGrid.ScrollIntoView(Row, TargetColumn);
                var Selection = new DataGridCellInfo(Row, TargetColumn);
                ResultsGrid.SelectedCells.Clear();
                ResultsGrid.CurrentCell = Selection;
                ResultsGrid.SelectedCells.Add(Selection);
                ResultSearchStatus.Text = $"Row {Found.Row + 1:N0} · {Result.Columns[Found.Column]}";
            }
        }
        catch (OperationCanceledException) when (Request.IsCancellationRequested)
        {
        }
        catch (Exception Error) when (Error is IOException or ObjectDisposedException)
        {
            if (ReferenceEquals(ResultSearchRequest, Request))
            {
                ResultSearchStatus.Text = "Could not search these results.";
            }
        }
        finally
        {
            if (ReferenceEquals(ResultSearchRequest, Request))
            {
                ResultSearchRequest = null;
            }
        }
    }
}
