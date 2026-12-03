using System.Data.Common;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand CommitTransactionCommand { get; } =
        new("Commit Transaction", nameof(CommitTransactionCommand), typeof(MainWindow));
    public static RoutedUICommand RollbackTransactionCommand { get; } =
        new("Rollback Transaction", nameof(RollbackTransactionCommand), typeof(MainWindow));

    private readonly Func<bool, bool> RequestEndTransactionConfirmation;
    private readonly Func<int, bool> RequestReleaseTransactionConfirmation;

    private bool ConfirmReleaseTransactions(IEnumerable<QueryPane> Queries)
    {
        int Count = Queries.Count(Query => Query.Session is ITransactionSession { IsConnected: true } &&
            MayHaveOpenTransaction(Query));
        return Count == 0 || RequestReleaseTransactionConfirmation(Count);
    }

    private static bool MayHaveOpenTransaction(QueryPane Query) =>
        Query.Transaction is TransactionState.Open or TransactionState.RollbackOnly ||
            Query.Transaction == TransactionState.Unknown && Query.HasExecutedOnSession;

    private bool ConfirmReleaseTransaction(int Count) => MessageBox.Show(this,
        Count == 1
            ? "A query tab has or may have an open transaction. Closing its session will roll back any uncommitted changes. Continue?"
            : $"{Count:N0} query tabs have or may have open transactions. Closing their sessions will roll back any uncommitted changes. Continue?",
        "Open Transactions", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private bool CanEndTransaction(QueryPane Query, bool Commit) =>
        WorkspaceIdle && Query.Operation is null && Query.Session is ITransactionSession { IsConnected: true } &&
        (Query.Transaction == TransactionState.Open || (!Commit && Query.Transaction == TransactionState.RollbackOnly) ||
            (Query.Transaction == TransactionState.Unknown && Query.Provider.Supports(DatabaseFeatures.EndUnknownTransaction)));

    private void CanEndTransaction(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = ActiveQuery is { } Query && CanEndTransaction(Query, E.Command == CommitTransactionCommand);

    private async void EndTransactionAsync(object Sender, ExecutedRoutedEventArgs E)
    {
        bool Commit = E.Command == CommitTransactionCommand;
        if (ActiveQuery is not { Session: ITransactionSession Session } Query || !CanEndTransaction(Query, Commit) ||
            !RequestEndTransactionConfirmation(Commit) || ActiveQuery != Query || Query.Session != Session || !CanEndTransaction(Query, Commit))
        {
            return;
        }

        await RunOperationAsync(Query, Commit ? "Committing transaction…" : "Rolling back transaction…", async Token =>
        {
            try
            {
                await Session.EndTransactionAsync(Commit, Token);
            }
            catch (Exception Error) when (!Session.IsConnected)
            {
                throw new InvalidOperationException($"The transaction outcome is unknown. {Error.Message}", Error);
            }
            finally
            {
                await RefreshTransactionAsync(Query);
            }
            if (!Commit)
            {
                Query.InvalidateTransactionResults("Transaction rolled back.");
            }
            string Message = Commit ? "Commit completed" : "Rollback completed";
            SetActivity(Query, Message);
            Query.ShowMessage(AppendQueryMessages(Query, Message + (Query.Transaction == TransactionState.Open
                ? ". A transaction is still open in this tab." : ".")), SelectMessages: false);
        }, CanCancel: false);
    }

    private bool ConfirmEndTransaction(bool Commit) => MessageBox.Show(this,
        Commit ? "Commit the transaction in this query tab?" : "Roll back the transaction in this query tab and discard its uncommitted changes?",
        Commit ? "Commit Transaction" : "Rollback Transaction",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private static async Task RefreshTransactionAsync(QueryPane Query)
    {
        if (Query.Session is not ITransactionSession { IsConnected: true } Session)
        {
            return;
        }

        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            Query.Transaction = await Session.ReadTransactionStateAsync(Timeout.Token);
        }
        catch (Exception Error) when (Error is DbException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            Query.Transaction = TransactionState.Unknown;
        }
    }

    private static void UpdateTransactionPanel(QueryPane Query)
    {
        bool Connected = Query.Session is ITransactionSession { IsConnected: true };
        Query.TransactionPanel.Visibility = Connected ? Visibility.Visible : Visibility.Collapsed;
        Query.TransactionStatus.Text = Query.Transaction switch
        {
            TransactionState.None => "No open transaction",
            TransactionState.Open => "Transaction open",
            TransactionState.RollbackOnly => "Transaction requires rollback",
            _ => "Transaction status unavailable"
        };
        Query.TransactionStatus.SetResourceReference(TextBlock.ForegroundProperty,
            Query.Transaction is TransactionState.Open or TransactionState.RollbackOnly ? "Danger" : "SecondaryInk");
    }
}
