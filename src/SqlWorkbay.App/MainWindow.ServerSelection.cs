using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private bool _updatingServerSelector;

    private bool CanEditServer => CanConnectNow && ActiveQuery is not null;

    private void UpdateActiveServer()
    {
        var query = ActiveQuery;
        var activeServer = query is { SessionLost: false } ? query.Server : null;
        var reconnect = query?.DisconnectedConnection;
        string connectLabel = reconnect is null ? "Connect to server…" : $"Reconnect to {reconnect.TargetName}…";
        var choices = _servers.Select(server => new ServerChoice($"{server.Name} · {server.ConnectionLabel}", server.Engine, server))
            .Append(new ServerChoice(connectLabel, reconnect?.Engine)).ToArray();

        _updatingServerSelector = true;
        try
        {
            ActiveServerBox.IsEnabled = CanEditServer;
            if (ActiveServerBox.ItemsSource is ServerChoice[] current && current.SequenceEqual(choices))
            {
                choices = current;
            }
            else
            {
                ActiveServerBox.ItemsSource = choices;
            }
            ActiveServerBox.SelectedItem = activeServer is null ? null : choices.FirstOrDefault(choice => choice.Server == activeServer);
        }
        finally
        {
            _updatingServerSelector = false;
        }
    }

    private async void ChooseServer(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingServerSelector || !CanEditServer ||
            ActiveQuery is not { } query || ActiveServerBox.SelectedItem is not ServerChoice choice)
        {
            return;
        }

        ActiveServerBox.IsDropDownOpen = false;
        UpdateActiveServer();
        if (choice.Server is { } existing && existing == query.Server)
        {
            if (query.SessionLost)
            {
                await ReconnectQueryAsync(query, existing);
            }
            return;
        }

        query.CommitActiveEdit();
        if (!ConfirmDiscardEdits([query]))
        {
            return;
        }

        if (choice.Server is { } server)
        {
            await SwitchQueryServerAsync(query, server);
        }
        else
        {
            await ConnectAsync(query, changeActiveServer: true);
        }
    }

    private Task SwitchQueryServerAsync(QueryPane query, WorkbayServer server) =>
        RunOperationAsync(null, "Changing query server…", async token =>
        {
            string? database = MatchesTarget(query, server) && query.DisconnectedConnection?.Database is { Length: > 0 } previous &&
                server.DatabaseNodes.ContainsKey(previous) ? previous : null;
            await ReplaceQuerySessionAsync(query, server, database, token);

            if (ActiveQuery == query)
            {
                _selectedServer = server;
            }
            _workspaceActivity = "Query server changed";
        });

    private static async Task ReplaceQuerySessionAsync(QueryPane query, WorkbayServer server, string? database, CancellationToken token)
    {
        var session = await server.ConnectAsync(database, token);
        try
        {
            token.ThrowIfCancellationRequested();
            await SetQueryServerAsync(query, server, session);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    private static async Task SetQueryServerAsync(QueryPane query, WorkbayServer server, IDatabaseSession session)
    {
        if (query.Session is not null)
        {
            await ReleaseSessionAsync(query);
        }
        query.ClearOutput();
        SetQuerySession(query, session);
        if (query.Server != server)
        {
            query.AttachServer(server);
        }
    }

    private sealed record ServerChoice(string Label, DatabaseEngine? Engine, WorkbayServer? Server = null);
}
