using System.Windows;
using System.Text;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.App;

public partial class QueryPane
{
    internal Func<QueryPane, ResultView, ResultGridRow?, ResultRowAction, Task<ResultRowDraft?>>? PrepareRowActionAsync { get; set; }
    internal Func<QueryPane, ResultView, ResultRowWrite, Task>? ApplyRowActionAsync { get; set; }

    private bool CanEditRows(ResultView Result) =>
        !ApplyingEdits && !PreparingEdit && !LoadingPage && Operation is null && Provider.ResultEdits is not null &&
        Result is { Completion: not null, EditsRequireRefresh: false } && Result.PendingEdits.Count == 0 &&
        Session is { IsConnected: true } && ReferenceEquals(Result.Session, Session) && ResultRowSource.Find(Result.Origins) is not null;

    private async void InsertResultRowAsync(object Sender, RoutedEventArgs E) => await EditResultRowAsync(ResultRowAction.Insert);
    private async void DuplicateResultRowAsync(object Sender, RoutedEventArgs E) => await EditResultRowAsync(ResultRowAction.Duplicate);
    private async void DeleteResultRowAsync(object Sender, RoutedEventArgs E) => await EditResultRowAsync(ResultRowAction.Delete);

    private async Task EditResultRowAsync(ResultRowAction Action)
    {
        CommitActiveEdit();
        if (SelectedResult is not { } Result || !CanEditRows(Result) || PrepareRowActionAsync is not { } Prepare ||
            ApplyRowActionAsync is not { } Apply || Window.GetWindow(this) is not { } Owner)
        {
            return;
        }
        var Row = ResultsGrid.CurrentCell.Item as ResultGridRow;
        if (Action != ResultRowAction.Insert && Row is null)
        {
            return;
        }

        var Draft = await Prepare(this, Result, Row, Action);
        if (Draft is null || !ReferenceEquals(Result, SelectedResult) || !CanEditRows(Result))
        {
            return;
        }
        string Title = Action + " Row";
        ResultRowWrite? Write;
        if (Action == ResultRowAction.Delete)
        {
            try
            {
                Write = Draft.Build([]);
            }
            catch (Exception Error) when (Error is InvalidOperationException or EncoderFallbackException)
            {
                ShowResultHint(Result, Error.Message);
                return;
            }
        }
        else
        {
            var EditorWindow = new ResultRowEditor(Draft, Title) { Owner = Owner };
            if (EditorWindow.ShowDialog() != true)
            {
                return;
            }
            Write = EditorWindow.Write;
        }

        if (Write is null || new ResultUpdatePreview(Title, Write.Sql) { Owner = Owner }.ShowDialog() != true ||
            !ReferenceEquals(Result, SelectedResult) || !CanEditRows(Result))
        {
            return;
        }
        await Apply(this, Result, Write);
        UpdateResultCaption();
    }
}
