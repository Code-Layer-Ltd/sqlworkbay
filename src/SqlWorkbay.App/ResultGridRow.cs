using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed class ResultGridRow(ResultView result, ResultRow source, long rowIndex) : INotifyPropertyChanged
{
    private int _draftColumn = -1;
    private IResultEdit? _draftPlan;

    internal ResultRow Original { get; } = source;
    internal ResultRow Source => result.GetStoredRow(Original, RowIndex);
    internal long RowIndex { get; } = rowIndex;
    internal bool IsTruncated(int column) => result.GetStoredCell(Original, RowIndex, column).IsTruncated;

    public string? this[int column]
    {
        get => result.PendingEdits.TryGetValue((RowIndex, column), out var change) ? change.Value :
            result.GetStoredCell(Original, RowIndex, column).Value;
        set
        {
            if (column == _draftColumn && _draftPlan is { } plan)
            {
                SetDraftValue(column, plan, value);
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void BeginDraft(int column, IResultEdit plan)
    {
        _draftColumn = column;
        _draftPlan = plan;
    }

    internal void EndDraft()
    {
        _draftColumn = -1;
        _draftPlan = null;
    }

    internal void SetDraftValue(int column, IResultEdit plan, string? value)
    {
        if (this[column] == value)
        {
            return;
        }

        if (value == plan.OriginalValue)
        {
            result.PendingEdits.Remove((RowIndex, column));
        }
        else
        {
            result.PendingEdits[(RowIndex, column)] = new ResultEditChange(plan, value);
        }
        result.EditError = null;
        RefreshValues();
    }

    internal void RefreshValues() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Binding.IndexerName));
}

internal sealed class ResultValueColumn(string path) : DataGridTextColumn
{
    protected override FrameworkElement GenerateEditingElement(DataGridCell cell, object dataItem)
    {
        var editor = (TextBox)base.GenerateEditingElement(cell, dataItem);
        editor.AcceptsReturn = true;
        editor.SetBinding(TextBox.TextProperty, new Binding(path)
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        return editor;
    }
}
