using System.Windows;
using System.Windows.Threading;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private ConnectionPreferences[]? _startupConnections;

    private async void OpenStartupConnection(object sender, RoutedEventArgs e)
    {
        Loaded -= OpenStartupConnection;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!IsVisible || !CanConnectNow || _servers.Count > 0)
        {
            return;
        }

        bool legacyWorkspace = _startupConnections is null;
        var candidates = _startupConnections ?? GetLegacyStartupConnections().ToArray();
        var requests = candidates.Distinct().Select(GetStartupRequest).OfType<ConnectionRequest>().ToArray();
        var warnings = new List<string>();
        (ConnectionPreferences Preferences, string Message)? startupFailure = null;
        bool showDialog = requests.Length == 0;
        if (requests.Length > 0)
        {
            await RunOperationAsync(null, "Restoring connections…", async token =>
            {
                foreach (var request in requests)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (await RestoreConnectionAsync(request, legacyWorkspace, token) is { } warning)
                        {
                            warnings.Add($"{request.Preferences.TargetName}: {warning}");
                        }
                    }
                    catch (Exception exception) when (!token.IsCancellationRequested)
                    {
                        string message = $"Could not reconnect to {request.Preferences.TargetName}. {exception.Message}";
                        warnings.Add(message);
                        if (startupFailure is null || ActiveQuery is { } active && TargetsConnection(active, request.Preferences))
                        {
                            startupFailure = (request.Preferences, message);
                        }
                    }
                }

                token.ThrowIfCancellationRequested();
                showDialog = _servers.Count == 0;
                _workspaceActivity = showDialog ? "Could not restore connections" : warnings.Count > 0
                    ? "Connections restored with warnings" : "Connections restored";
                if (warnings.Count > 0)
                {
                    ActiveQuery?.ShowMessage(string.Join(Environment.NewLine, warnings), selectMessages: true);
                }
            });
        }

        if (showDialog && IsVisible && CanConnectNow)
        {
            var active = ActiveQuery;
            if (startupFailure is { } failure && active is { Target: not null } && !TargetsConnection(active, failure.Preferences))
            {
                active = Queries.FirstOrDefault(pane => TargetsConnection(pane, failure.Preferences));
            }
            await ConnectAsync(active, startupFailure: startupFailure);
        }
    }

    private IEnumerable<ConnectionPreferences> GetLegacyStartupConnections()
    {
        // Older snapshots only recorded the query tab's target and selected database.
        foreach (var query in Queries)
        {
            if (query.Target is not null && GetPreviousConnection(query) is { } preferences &&
                TargetsConnection(query, preferences) && (query.Database is not null ||
                    _lastConnection is { } lastConnection && TargetsConnection(query, lastConnection)))
            {
                yield return preferences;
            }
        }
        if (ActiveQuery?.Target is null && _lastConnection is { } last)
        {
            yield return last;
        }
    }

    private ConnectionRequest? GetStartupRequest(ConnectionPreferences preferences)
    {
        if (preferences is null || !ConnectionPreferencesFile.IsValid(preferences))
        {
            return null;
        }

        preferences = preferences with { Database = preferences.Database ?? "", CaCertificateFile = preferences.CaCertificateFile ?? "" };
        var provider = DatabaseProviders.Get(preferences.Engine);
        if (provider.IsFile || provider.WindowsAuthentication && preferences.IntegratedSecurity)
        {
            return new ConnectionRequest(preferences, "");
        }

        if (preferences is not { RememberPassword: true, ProfileId: { } id })
        {
            return null;
        }

        // A named profile can be edited while a workspace still points to its former server or account.
        var saved = _profiles.FirstOrDefault(profile => profile.ProfileId == id) ??
            (_lastConnection?.ProfileId == id ? _lastConnection : null);
        return saved is { RememberPassword: true } && saved.Engine == preferences.Engine &&
            saved.Endpoint == preferences.Endpoint && saved.User == preferences.User && WindowsCredentials.Read(id) is { } secret
            ? new ConnectionRequest(preferences, secret) : null;
    }

    private async Task<string?> RestoreConnectionAsync(ConnectionRequest request, bool legacyWorkspace, CancellationToken token)
    {
        var preferences = request.Preferences;
        var matching = Queries.Where(pane => pane.Server is null && TargetsConnection(pane, preferences)).ToArray();
        var active = ActiveQuery;
        var query = active is not null && (matching.Contains(active) ||
            legacyWorkspace && active is { Server: null, Target: null } && preferences == _lastConnection)
            ? active : matching.FirstOrDefault();

        var server = new WorkbayServer(request);
        var session = await server.ConnectAsync(query?.Database, token);
        bool attached = false;
        try
        {
            var (databases, warning) = await LoadConnectionDatabasesAsync(server, token);
            token.ThrowIfCancellationRequested();
            server.Version = session.ServerVersion;
            server.Database = NormalizeDatabase(session.CurrentDatabase);
            if (query is not null)
            {
                await SetQueryServerAsync(query, server, session);
                query.Activity = "Ready";
                attached = true;
            }

            foreach (var pane in matching.Where(pane => pane != query))
            {
                pane.Database ??= server.Database;
                pane.AttachServer(server);
                pane.Activity = "Ready";
            }

            _servers.Add(server);
            if (_selectedServer is null || ActiveQuery?.Server == server)
            {
                _selectedServer = server;
            }
            QueueDraftCheckpoint();
            ShowDatabases(server, databases ?? [], databases is null ? "Use Refresh to load databases." : null);
            return warning;
        }
        finally
        {
            if (!attached)
            {
                await session.DisposeAsync();
            }
        }
    }

    private static bool TargetsConnection(QueryPane query, ConnectionPreferences preferences) => query.Engine == preferences.Engine &&
        query.Target == preferences.Endpoint && query.ProfileId == preferences.ProfileId;
}
