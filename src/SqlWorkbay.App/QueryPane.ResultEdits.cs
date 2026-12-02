using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SqlWorkbay.Core;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

public partial class QueryPane
{
    private CellDraft? _activeCellDraft;
    private bool _preparingEdit;
    private bool _applyingEdits;

    internal Func<QueryPane, ResultView, ResultRow, int, Task<IResultEdit?>>? PrepareEditAsync { get; set; }
    internal Func<QueryPane, ResultView, IReadOnlyList<IResultUpdate>, Task<IReadOnlyDictionary<IResultUpdate, ResultRow?>>>? ApplyEditsAsync { get; set; }
    internal bool HasPendingEdits => _resultTabs.Any(tab => ((ResultView)tab.Tag).PendingEdits.Count > 0);

    private void OnCellMenuOpened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        bool editable = GetEditableCell(ResultsGrid.CurrentCell) is not null;
        ((MenuItem)menu.Items[1]).IsEnabled = editable;
        ((MenuItem)menu.Items[2]).IsEnabled = editable;
    }

    private void OnResultsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _activeCellDraft is not null)
        {
            e.Handled = true;
            ResultsGrid.CancelEdit(DataGridEditingUnit.Cell);
            FinishCellDraft(cancelled: true);
        }
    }

    private void EditCellFromMenu(object sender, RoutedEventArgs e)
    {
        var current = ResultsGrid.CurrentCell;
        if (GetEditableCell(current) is not null)
        {
            ResultsGrid.ScrollIntoView(current.Item, current.Column);
            ResultsGrid.UpdateLayout();
            ResultsGrid.Focus();
            ResultsGrid.BeginEdit();
        }
    }

    private EditableCell? GetEditableCell(DataGridCellInfo cell)
    {
        if (_applyingEdits || _loadingPage || Operation is not null || Session is not { IsConnected: true } session ||
            SelectedResult is not { Completion: not null, EditsRequireRefresh: false, Origins: { } origins } result || !ReferenceEquals(result.Session, session) ||
            cell is not { Item: ResultGridRow row, Column: { } column })
        {
            return null;
        }

        int ordinal = ResultsGrid.Columns.IndexOf(column);
        return ordinal >= 0 && origins[ordinal] is not null && !row.IsTruncated(ordinal) ? new(result, row, ordinal) : null;
    }

    private async void BeginResultCellEdit(object sender, DataGridBeginningEditEventArgs e)
    {
        if (GetEditableCell(new DataGridCellInfo(e.Row.Item, e.Column)) is not { } cell)
        {
            e.Cancel = true;
            return;
        }
        if (_activeCellDraft is { } draft && draft.Cell == cell)
        {
            return;
        }

        e.Cancel = true;
        CommitActiveEdit();
        int request = _pageRequest;
        string? typedText = (e.EditingEventArgs as TextCompositionEventArgs)?.Text;
        var plan = await PrepareCellAsync(cell);
        await Dispatcher.Yield(DispatcherPriority.Input);
        if (plan is null || request != _pageRequest || !IsVisible || !IsOutputVisible ||
            !ReferenceEquals(ResultsGrid.CurrentCell.Item, cell.Row) || !ReferenceEquals(ResultsGrid.CurrentCell.Column, e.Column) ||
            GetEditableCell(ResultsGrid.CurrentCell) != cell)
        {
            return;
        }

        _activeCellDraft = new CellDraft(cell, plan, cell.Row[cell.Ordinal]);
        cell.Row.BeginDraft(cell.Ordinal, plan);
        cell.Row.PropertyChanged += OnDraftValueChanged;
        if (!string.IsNullOrEmpty(typedText))
        {
            cell.Row[cell.Ordinal] = typedText;
        }
        UpdateEditPanel();
        if (!ResultsGrid.BeginEdit())
        {
            FinishCellDraft(cancelled: true);
        }
    }

    private async void SetNullFromMenu(object sender, RoutedEventArgs e)
    {
        if (GetEditableCell(ResultsGrid.CurrentCell) is not { } cell)
        {
            return;
        }
        CommitActiveEdit();
        int request = _pageRequest;
        var plan = await PrepareCellAsync(cell);
        if (plan is null || request != _pageRequest)
        {
            return;
        }
        if (!plan.AllowsNull)
        {
            ShowResultHint(cell.Result, $"{plan.Target.Column} requires a value.");
            return;
        }
        cell.Row.SetDraftValue(cell.Ordinal, plan, null);
        UpdateEditPanel();
    }

    private async Task<IResultEdit?> PrepareCellAsync(EditableCell cell)
    {
        if (cell.Result.PendingEdits.TryGetValue((cell.Row.RowIndex, cell.Ordinal), out var existing))
        {
            return existing.Edit;
        }
        if (_preparingEdit || PrepareEditAsync is not { } prepare)
        {
            return null;
        }

        _preparingEdit = true;
        try
        {
            return await prepare(this, cell.Result, cell.Row.Source, cell.Ordinal);
        }
        finally
        {
            _preparingEdit = false;
        }
    }

    private void OnDraftValueChanged(object? sender, PropertyChangedEventArgs e) => UpdateEditPanel();

    private void OnResultCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (_activeCellDraft is { } draft && ReferenceEquals(e.Row.Item, draft.Cell.Row) &&
            ResultsGrid.Columns.IndexOf(e.Column) == draft.Cell.Ordinal)
        {
            FinishCellDraft(e.EditAction == DataGridEditAction.Cancel);
        }
    }

    internal void CommitActiveEdit()
    {
        if (_activeCellDraft is not null)
        {
            ResultsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            FinishCellDraft(cancelled: false);
        }
    }

    private void FinishCellDraft(bool cancelled)
    {
        if (_activeCellDraft is not { } draft)
        {
            return;
        }
        _activeCellDraft = null;
        var cell = draft.Cell;
        cell.Row.PropertyChanged -= OnDraftValueChanged;
        cell.Row.EndDraft();
        if (cancelled)
        {
            cell.Row.SetDraftValue(cell.Ordinal, draft.Plan, draft.ValueBeforeEdit);
        }
        UpdateEditPanel();
    }

    private void UpdateEditPanel()
    {
        var result = SelectedResult;
        int count = result is null ? 0 : ResultUpdates.CountRows(result.PendingEdits.Values);
        bool show = count > 0 || result is not null && (result.EditError is not null || _activeCellDraft?.Cell.Result == result);
        ResultEditPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        OutputRow.MinHeight = IsOutputVisible ? (show ? 132 : 92) : 0;
        EditTarget.Text = count switch
        {
            0 => "Edit a cell, then preview your changes.",
            1 => "1 edited row",
            _ => $"{count:N0} edited rows"
        };
        PreviewEditsButton.IsEnabled = count > 0 && !_applyingEdits;
        DiscardEditsButton.IsEnabled = count > 0 && !_applyingEdits;
        EditProblem.Text = result?.EditError ?? "";
        EditProblem.Visibility = result?.EditError is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DiscardEdits(object sender, RoutedEventArgs e)
    {
        if (SelectedResult is not { } result || _applyingEdits)
        {
            return;
        }
        CommitActiveEdit();
        result.PendingEdits.Clear();
        result.EditError = null;
        RefreshVisibleEdits(result);
    }

    private async void PreviewEdits(object sender, RoutedEventArgs e)
    {
        if (SelectedResult is not { } result || _applyingEdits || Operation is not null ||
            ApplyEditsAsync is not { } apply || Window.GetWindow(this) is not { } owner)
        {
            return;
        }

        CommitActiveEdit();
        if (result.PendingEdits.Count == 0)
        {
            return;
        }

        IReadOnlyList<IResultUpdate> updates;
        try
        {
            updates = ResultUpdates.Build(result.PendingEdits.OrderBy(entry => entry.Key.Row)
                .ThenBy(entry => entry.Key.Column).Select(entry => entry.Value), Engine);
            result.EditError = null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or EncoderFallbackException)
        {
            result.EditError = exception.Message;
            UpdateEditPanel();
            return;
        }

        bool canExecute = !result.EditsRequireRefresh && Session is { IsConnected: true } && ReferenceEquals(Session, result.Session);
        var dialog = new ResultUpdatePreview(updates, Engine, canExecute) { Owner = owner };
        if (dialog.ShowDialog() != true)
        {
            UpdateEditPanel();
            return;
        }

        _applyingEdits = true;
        UpdateEditPanel();
        try
        {
            var applied = await apply(this, result, updates);
            var storedCells = new Dictionary<ResultEditChange, ResultView.StoredCell?>();
            var rowVersions = new Dictionary<ResultEditChange, (ResultColumnOrigin Origin, string? Value)>();
            foreach (var (update, row) in applied)
            {
                for (int ordinal = 0; ordinal < update.Changes.Count; ordinal++)
                {
                    var change = update.Changes[ordinal];
                    storedCells[change] = row is null && update is SqlServerResultUpdate ? null :
                        row is null ? new(change.Value, false) : new(row[ordinal], row.IsTruncated(ordinal));
                    if (update is SqlServerResultUpdate { RowVersion: { } revision } && row is not null)
                    {
                        rowVersions[change] = (revision, row[update.Changes.Count]);
                    }
                }
            }
            foreach (var (address, change) in result.PendingEdits)
            {
                if (storedCells.TryGetValue(change, out var stored))
                {
                    if (stored is { } value)
                    {
                        result.UpdateStoredCell(address.Row, address.Column, value);
                    }
                    else
                    {
                        result.EditsRequireRefresh = true;
                    }
                    if (rowVersions.TryGetValue(change, out var version) && result.Origins is { } origins)
                    {
                        for (int ordinal = 0; ordinal < origins.Count; ordinal++)
                        {
                            if (origins[ordinal] == version.Origin)
                            {
                                result.UpdateStoredCell(address.Row, ordinal, new ResultView.StoredCell(version.Value, false));
                            }
                        }
                    }
                    result.PendingEdits.Remove(address);
                }
            }
            if (applied.Count > 0)
            {
                MarkResultChanged(result);
            }
            result.EditError = applied.Count < updates.Count || applied.Values.Any(row => row is null) ? Messages.Text : null;
        }
        finally
        {
            _applyingEdits = false;
            RefreshVisibleEdits(result);
        }
    }

    private void RefreshVisibleEdits(ResultView result)
    {
        if (ReferenceEquals(result, SelectedResult))
        {
            foreach (var row in ResultsGrid.Items.OfType<ResultGridRow>())
            {
                row.RefreshValues();
            }
            UpdateEditPanel();
        }
    }

    private readonly record struct EditableCell(ResultView Result, ResultGridRow Row, int Ordinal);

    private sealed record CellDraft(EditableCell Cell, IResultEdit Plan, string? ValueBeforeEdit);
}
