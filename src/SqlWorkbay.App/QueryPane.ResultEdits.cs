using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class QueryPane
{
    private CellDraft? ActiveCellDraft;
    private bool PreparingEdit;
    private bool ApplyingEdits;

    internal Func<QueryPane, ResultView, ResultRow, int, Task<IResultEdit?>>? PrepareEditAsync { get; set; }
    internal Func<QueryPane, ResultView, IReadOnlyList<IResultUpdate>, Task<IReadOnlyDictionary<IResultUpdate, ResultRow?>>>? ApplyEditsAsync { get; set; }
    internal bool HasPendingEdits => ResultTabs.Any(Tab => ((ResultView)Tab.Tag).PendingEdits.Count > 0);

    private void OnCellMenuOpened(object Sender, RoutedEventArgs E)
    {
        var Menu = (ContextMenu)Sender;
        bool Editable = GetEditableCell(ResultsGrid.CurrentCell) is not null;
        ((MenuItem)Menu.Items[1]).IsEnabled = Editable;
        ((MenuItem)Menu.Items[2]).IsEnabled = Editable;
        UpdateResultContextMenu();
    }

    private void OnResultsKeyDown(object Sender, KeyEventArgs E)
    {
        if (E.Key == Key.Escape && ActiveCellDraft is not null)
        {
            E.Handled = true;
            ResultsGrid.CancelEdit(DataGridEditingUnit.Cell);
            FinishCellDraft(Cancelled: true);
        }
        else if (E.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && SelectedResult is not null)
        {
            E.Handled = true;
            ShowResultSearch(Sender, E);
        }
    }

    private void EditCellFromMenu(object Sender, RoutedEventArgs E)
    {
        var Current = ResultsGrid.CurrentCell;
        if (GetEditableCell(Current) is not null)
        {
            ResultsGrid.ScrollIntoView(Current.Item, Current.Column);
            ResultsGrid.UpdateLayout();
            ResultsGrid.Focus();
            ResultsGrid.BeginEdit();
        }
    }

    private EditableCell? GetEditableCell(DataGridCellInfo Cell)
    {
        if (ApplyingEdits || LoadingPage || Operation is not null || Session is not { IsConnected: true } SessionValue ||
            SelectedResult is not { Completion: not null, EditsRequireRefresh: false, Origins: { } Origins } Result || !ReferenceEquals(Result.Session, SessionValue) ||
            Cell is not { Item: ResultGridRow Row, Column: { } Column })
        {
            return null;
        }

        int Ordinal = ResultsGrid.Columns.IndexOf(Column);
        return Ordinal >= 0 && Origins[Ordinal] is not null && !Row.IsTruncated(Ordinal) ? new(Result, Row, Ordinal) : null;
    }

    private async void BeginResultCellEditAsync(object Sender, DataGridBeginningEditEventArgs E)
    {
        if (GetEditableCell(new DataGridCellInfo(E.Row.Item, E.Column)) is not { } Cell)
        {
            E.Cancel = true;
            return;
        }
        if (ActiveCellDraft is { } Draft && Draft.Cell == Cell)
        {
            return;
        }

        E.Cancel = true;
        CommitActiveEdit();
        int Request = PageRequest;
        string? TypedText = (E.EditingEventArgs as TextCompositionEventArgs)?.Text;
        var Plan = await PrepareCellAsync(Cell);
        await Dispatcher.Yield(DispatcherPriority.Input);
        if (Plan is null || Request != PageRequest || !IsVisible || !IsOutputVisible ||
            !ReferenceEquals(ResultsGrid.CurrentCell.Item, Cell.Row) || !ReferenceEquals(ResultsGrid.CurrentCell.Column, E.Column) ||
            GetEditableCell(ResultsGrid.CurrentCell) != Cell)
        {
            return;
        }

        ActiveCellDraft = new CellDraft(Cell, Plan, Cell.Row[Cell.Ordinal]);
        Cell.Row.BeginDraft(Cell.Ordinal, Plan);
        Cell.Row.PropertyChanged += OnDraftValueChanged;
        if (!string.IsNullOrEmpty(TypedText))
        {
            Cell.Row[Cell.Ordinal] = TypedText;
        }
        UpdateEditPanel();
        if (!ResultsGrid.BeginEdit())
        {
            FinishCellDraft(Cancelled: true);
        }
    }

    private async void SetNullFromMenuAsync(object Sender, RoutedEventArgs E)
    {
        if (GetEditableCell(ResultsGrid.CurrentCell) is not { } Cell)
        {
            return;
        }
        CommitActiveEdit();
        int Request = PageRequest;
        var Plan = await PrepareCellAsync(Cell);
        if (Plan is null || Request != PageRequest)
        {
            return;
        }
        if (!Plan.AllowsNull)
        {
            ShowResultHint(Cell.Result, $"{Plan.Target.Column} requires a value.");
            return;
        }
        Cell.Row.SetDraftValue(Cell.Ordinal, Plan, null);
        UpdateEditPanel();
    }

    private async Task<IResultEdit?> PrepareCellAsync(EditableCell Cell)
    {
        if (Cell.Result.PendingEdits.TryGetValue((Cell.Row.RowIndex, Cell.Ordinal), out var Existing))
        {
            return Existing.Edit;
        }
        if (PreparingEdit || PrepareEditAsync is not { } Prepare)
        {
            return null;
        }

        PreparingEdit = true;
        try
        {
            return await Prepare(this, Cell.Result, Cell.Row.Source, Cell.Ordinal);
        }
        finally
        {
            PreparingEdit = false;
        }
    }

    private void OnDraftValueChanged(object? Sender, PropertyChangedEventArgs E) => UpdateEditPanel();

    private void OnResultCellEditEnding(object Sender, DataGridCellEditEndingEventArgs E)
    {
        if (ActiveCellDraft is { } Draft && ReferenceEquals(E.Row.Item, Draft.Cell.Row) &&
            ResultsGrid.Columns.IndexOf(E.Column) == Draft.Cell.Ordinal)
        {
            FinishCellDraft(E.EditAction == DataGridEditAction.Cancel);
        }
    }

    internal void CommitActiveEdit()
    {
        if (ActiveCellDraft is not null)
        {
            ResultsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            FinishCellDraft(Cancelled: false);
        }
    }

    private void FinishCellDraft(bool Cancelled)
    {
        if (ActiveCellDraft is not { } Draft)
        {
            return;
        }
        ActiveCellDraft = null;
        var Cell = Draft.Cell;
        Cell.Row.PropertyChanged -= OnDraftValueChanged;
        Cell.Row.EndDraft();
        if (Cancelled)
        {
            Cell.Row.SetDraftValue(Cell.Ordinal, Draft.Plan, Draft.ValueBeforeEdit);
        }
        UpdateEditPanel();
    }

    private void UpdateEditPanel()
    {
        var Result = SelectedResult;
        int Count = Result is null ? 0 : Provider.ResultEdits?.CountRows(Result.PendingEdits.Values) ?? 0;
        bool Show = Count > 0 || (Result is not null && (Result.EditError is not null || ActiveCellDraft?.Cell.Result == Result));
        ResultEditPanel.Visibility = Show ? Visibility.Visible : Visibility.Collapsed;
        OutputRow.MinHeight = IsOutputVisible ? (Show ? 132 : 92) +
            (ResultSearchPanel.Visibility == Visibility.Visible ? 30 : 0) : 0;
        EditTarget.Text = Count switch
        {
            0 => "Edit a cell, then preview your changes.",
            1 => "1 edited row",
            _ => $"{Count:N0} edited rows"
        };
        PreviewEditsButton.IsEnabled = Count > 0 && !ApplyingEdits;
        DiscardEditsButton.IsEnabled = Count > 0 && !ApplyingEdits;
        EditProblem.Text = Result?.EditError ?? "";
        EditProblem.Visibility = Result?.EditError is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DiscardEdits(object Sender, RoutedEventArgs E)
    {
        if (SelectedResult is not { } Result || ApplyingEdits)
        {
            return;
        }
        CommitActiveEdit();
        Result.PendingEdits.Clear();
        Result.MarkSearchValuesChanged();
        Result.EditError = null;
        RefreshVisibleEdits(Result);
    }

    private async void PreviewEditsAsync(object Sender, RoutedEventArgs E)
    {
        if (SelectedResult is not { } Result || ApplyingEdits || Operation is not null ||
            Provider.ResultEdits is not { } Edits || ApplyEditsAsync is not { } Apply || Window.GetWindow(this) is not { } OwnerValue)
        {
            return;
        }

        CommitActiveEdit();
        if (Result.PendingEdits.Count == 0)
        {
            return;
        }

        IReadOnlyList<IResultUpdate> Updates;
        try
        {
            Updates = Edits.Build(Result.PendingEdits.OrderBy(Entry => Entry.Key.Row)
                .ThenBy(Entry => Entry.Key.Column).Select(Entry => Entry.Value));
            Result.EditError = null;
        }
        catch (Exception Error) when (Error is InvalidOperationException or EncoderFallbackException)
        {
            Result.EditError = Error.Message;
            UpdateEditPanel();
            return;
        }

        bool CanExecute = !Result.EditsRequireRefresh && Session is { IsConnected: true } && ReferenceEquals(Session, Result.Session);
        var Dialog = new ResultUpdatePreview(Updates, Edits.Script(Updates), CanExecute) { Owner = OwnerValue };
        if (Dialog.ShowDialog() != true)
        {
            UpdateEditPanel();
            return;
        }

        ApplyingEdits = true;
        UpdateEditPanel();
        try
        {
            var Applied = await Apply(this, Result, Updates);
            var StoredCells = new Dictionary<ResultEditChange, ResultView.StoredCell?>();
            var RowVersions = new Dictionary<ResultEditChange, (ResultColumnOrigin Origin, string? Value)>();
            foreach (var (Update, Row) in Applied)
            {
                for (int Ordinal = 0; Ordinal < Update.Changes.Count; Ordinal++)
                {
                    var Change = Update.Changes[Ordinal];
                    StoredCells[Change] = Row is null && Update.RequiresReadBack ? null :
                        Row is null ? new(Change.Value, false) : new(Row[Ordinal], Row.IsTruncated(Ordinal), Row.GetFullValue(Ordinal));
                    if (Update.ConcurrencyColumn is { } Revision && Row is not null)
                    {
                        RowVersions[Change] = (Revision, Row[Update.Changes.Count]);
                    }
                }
            }
            foreach (var (Address, Change) in Result.PendingEdits)
            {
                if (StoredCells.TryGetValue(Change, out var Stored))
                {
                    if (Stored is { } Value)
                    {
                        Result.UpdateStoredCell(Address.Row, Address.Column, Value);
                    }
                    else
                    {
                        Result.EditsRequireRefresh = true;
                    }
                    if (RowVersions.TryGetValue(Change, out var Version) && Result.Origins is { } Origins)
                    {
                        for (int Ordinal = 0; Ordinal < Origins.Count; Ordinal++)
                        {
                            if (Origins[Ordinal] == Version.Origin)
                            {
                                Result.UpdateStoredCell(Address.Row, Ordinal, new ResultView.StoredCell(Version.Value, false));
                            }
                        }
                    }
                    Result.PendingEdits.Remove(Address);
                }
            }
            if (Applied.Count > 0)
            {
                Result.MarkSearchValuesChanged();
                MarkResultChanged(Result);
            }
            Result.EditError = Applied.Count < Updates.Count || Applied.Values.Any(Row => Row is null) ? Messages.Text : null;
        }
        finally
        {
            ApplyingEdits = false;
            RefreshVisibleEdits(Result);
        }
    }

    private void RefreshVisibleEdits(ResultView Result)
    {
        if (ReferenceEquals(Result, SelectedResult))
        {
            foreach (var Row in ResultsGrid.Items.OfType<ResultGridRow>())
            {
                Row.RefreshValues();
            }
            UpdateEditPanel();
        }
    }

    private readonly record struct EditableCell(ResultView Result, ResultGridRow Row, int Ordinal);

    private sealed record CellDraft(EditableCell Cell, IResultEdit Plan, string? ValueBeforeEdit);
}
