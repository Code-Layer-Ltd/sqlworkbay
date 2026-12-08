using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed class ResultGridRow(ResultView Result, ResultRow SourceArgument, long RowIndexArgument) : INotifyPropertyChanged
{
    private int DraftColumn = -1;
    private IResultEdit? DraftPlan;

    internal ResultRow Original { get; } = SourceArgument;
    internal ResultRow Source => Result.GetStoredRow(Original, RowIndex);
    internal long RowIndex { get; } = RowIndexArgument;
    internal bool IsTruncated(int Column) => Result.GetStoredCell(Original, RowIndex, Column).IsTruncated;
    internal bool DraftAllowsLineBreaks => DraftPlan?.AllowsLineBreaks == true;

    public string? this[int Column]
    {
        get => Result.PendingEdits.TryGetValue((RowIndex, Column), out var Change) ? Change.Value :
            Result.GetStoredCell(Original, RowIndex, Column).Value;
        set
        {
            if (Column == DraftColumn && DraftPlan is { } Plan)
            {
                SetDraftValue(Column, Plan, value);
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void BeginDraft(int Column, IResultEdit Plan)
    {
        DraftColumn = Column;
        DraftPlan = Plan;
    }

    internal void EndDraft()
    {
        DraftColumn = -1;
        DraftPlan = null;
    }

    internal void SetDraftValue(int Column, IResultEdit Plan, string? Value)
    {
        if (this[Column] == Value)
        {
            return;
        }

        if (Value == Plan.OriginalValue)
        {
            Result.PendingEdits.Remove((RowIndex, Column));
        }
        else
        {
            Result.PendingEdits[(RowIndex, Column)] = new ResultEditChange(Plan, Value);
        }
        Result.EditError = null;
        Result.MarkSearchValuesChanged();
        RefreshValues();
    }

    internal void RefreshValues() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Binding.IndexerName));
}

internal sealed class ResultValueColumn(string Path) : DataGridTextColumn
{
    protected override FrameworkElement GenerateEditingElement(DataGridCell Cell, object DataItem)
    {
        var Editor = (TextBox)base.GenerateEditingElement(Cell, DataItem);
        Editor.AcceptsReturn = DataItem is ResultGridRow { DraftAllowsLineBreaks: true };
        Editor.SetBinding(TextBox.TextProperty, new Binding(Path)
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        return Editor;
    }
}
