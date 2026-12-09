using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private bool UpdatingServerSelector;

    private bool CanEditServer => CanConnectNow && ActiveQuery is not null;

    private void UpdateActiveServer()
    {
        var Query = ActiveQuery;
        var ActiveServer = Query is { SessionLost: false } ? Query.Server : null;
        var Reconnect = Query?.DisconnectedConnection;
        string ConnectLabel = Reconnect is null ? "Connect to server…" : $"Reconnect to {Reconnect.TargetName}…";
        var Choices = Servers.Select(Server =>
        {
            string? EnvironmentId = RefreshProfileDetails(Server.Preferences).EnvironmentId;
            var Environment = ProfileEnvironments.FirstOrDefault(Item => Item.HasId(EnvironmentId));
            string Label = $"{Server.Name} · {Server.ConnectionLabel}";
            return new ServerChoice(Environment is null ? Label : $"{Environment.Name} · {Label}", Server.Provider.Icon, Server);
        })
            .Append(new ServerChoice(ConnectLabel, Reconnect is null ? null : DatabaseProviders.Get(Reconnect.Engine).Icon)).ToArray();

        UpdatingServerSelector = true;
        try
        {
            ActiveServerBox.IsEnabled = CanEditServer;
            if (ActiveServerBox.ItemsSource is ServerChoice[] Current && Current.SequenceEqual(Choices))
            {
                Choices = Current;
            }
            else
            {
                ActiveServerBox.ItemsSource = Choices;
            }
            ActiveServerBox.SelectedItem = ActiveServer is null ? null : Choices.FirstOrDefault(Choice => Choice.Server == ActiveServer);
        }
        finally
        {
            UpdatingServerSelector = false;
        }
    }

    private async void ChooseServerAsync(object Sender, SelectionChangedEventArgs E)
    {
        if (UpdatingServerSelector || !CanEditServer ||
            ActiveQuery is not { } Query || ActiveServerBox.SelectedItem is not ServerChoice Choice)
        {
            return;
        }

        ActiveServerBox.IsDropDownOpen = false;
        UpdateActiveServer();
        if (Choice.Server is { } Existing && Existing == Query.Server)
        {
            if (Query.SessionLost)
            {
                await ReconnectQueryAsync(Query, Existing);
            }
            return;
        }

        Query.CommitActiveEdit();
        if (!ConfirmReleaseTransactions([Query]) || !ConfirmDiscardEdits([Query]))
        {
            return;
        }

        if (Choice.Server is { } Server)
        {
            await SwitchQueryServerAsync(Query, Server);
        }
        else
        {
            await ConnectAsync(Query, ChangeActiveServer: true);
        }
    }

    private Task SwitchQueryServerAsync(QueryPane Query, WorkbayServer Server) =>
        RunOperationAsync(null, "Changing query server…", async Token =>
        {
            string? Database = MatchesTarget(Query, Server) && Query.DisconnectedConnection?.Database is { Length: > 0 } Previous &&
                Server.DatabaseNodes.ContainsKey(Previous) ? Previous : null;
            await ReplaceQuerySessionAsync(Query, Server, Database, Token);

            if (ActiveQuery == Query)
            {
                SelectedServer = Server;
            }
            WorkspaceActivity = "Query server changed";
        });

    private static async Task ReplaceQuerySessionAsync(QueryPane Query, WorkbayServer Server, string? Database, CancellationToken Token)
    {
        var Session = await Server.ConnectAsync(Database, Token);
        try
        {
            Token.ThrowIfCancellationRequested();
            await SetQueryServerAsync(Query, Server, Session);
        }
        catch
        {
            await Session.DisposeAsync();
            throw;
        }
    }

    private static async Task SetQueryServerAsync(QueryPane Query, WorkbayServer Server, IDatabaseSession Session)
    {
        if (Query.Session is not null)
        {
            await ReleaseSessionAsync(Query);
        }
        Query.ClearOutput();
        SetQuerySession(Query, Session);
        if (Query.Server != Server)
        {
            Query.AttachServer(Server);
        }
    }

    private sealed record ServerChoice(string Label, DatabaseIcon? Icon, WorkbayServer? Server = null);
}
