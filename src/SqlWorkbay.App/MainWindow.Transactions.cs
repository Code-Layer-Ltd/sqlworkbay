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

    private readonly Func<bool, bool> _confirmEndTransaction;

    private bool CanEndTransaction(QueryPane query, bool commit) =>
        WorkspaceIdle && query.Operation is null && query.Session is ITransactionSession { IsConnected: true } &&
        (query.Transaction == TransactionState.Open || !commit && query.Transaction == TransactionState.RollbackOnly ||
            query.Transaction == TransactionState.Unknown && query.Engine == DatabaseEngine.MySql);

    private void CanEndTransaction(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = ActiveQuery is { } query && CanEndTransaction(query, e.Command == CommitTransactionCommand);

    private async void EndTransaction(object sender, ExecutedRoutedEventArgs e)
    {
        bool commit = e.Command == CommitTransactionCommand;
        if (ActiveQuery is not { Session: ITransactionSession session } query || !CanEndTransaction(query, commit) ||
            !_confirmEndTransaction(commit) || ActiveQuery != query || query.Session != session || !CanEndTransaction(query, commit))
        {
            return;
        }

        await RunOperationAsync(query, commit ? "Committing transaction…" : "Rolling back transaction…", async token =>
        {
            try
            {
                await session.EndTransactionAsync(commit, token);
            }
            catch (Exception exception) when (!session.IsConnected)
            {
                throw new InvalidOperationException($"The transaction outcome is unknown. {exception.Message}", exception);
            }
            finally
            {
                if (!_closing)
                {
                    await RefreshTransactionAsync(query);
                }
            }
            string message = commit ? "Commit completed" : "Rollback completed";
            SetActivity(query, message);
            query.ShowMessage(AppendQueryMessages(query, message + (query.Transaction == TransactionState.Open
                ? ". A transaction is still open in this tab." : ".")), selectMessages: false);
        }, canCancel: false);
    }

    private bool ConfirmEndTransaction(bool commit) => MessageBox.Show(this,
        commit ? "Commit the transaction in this query tab?" : "Roll back the transaction in this query tab and discard its uncommitted changes?",
        commit ? "Commit Transaction" : "Rollback Transaction",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private static async Task RefreshTransactionAsync(QueryPane query)
    {
        if (query.Session is not ITransactionSession { IsConnected: true } session)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            query.Transaction = await session.ReadTransactionStateAsync(timeout.Token);
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            query.Transaction = TransactionState.Unknown;
        }
    }

    private static void UpdateTransactionPanel(QueryPane query)
    {
        bool connected = query.Session is ITransactionSession { IsConnected: true };
        query.TransactionPanel.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        query.TransactionStatus.Text = query.Transaction switch
        {
            TransactionState.None => "No open transaction",
            TransactionState.Open => "Transaction open",
            TransactionState.RollbackOnly => "Transaction requires rollback",
            _ => "Transaction status unavailable"
        };
        query.TransactionStatus.SetResourceReference(TextBlock.ForegroundProperty,
            query.Transaction is TransactionState.Open or TransactionState.RollbackOnly ? "Danger" : "SecondaryInk");
    }
}
