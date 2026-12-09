using System.Windows;
using System.Windows.Threading;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private ConnectionPreferences[]? StartupConnections;

    private async void OpenStartupConnectionAsync(object Sender, RoutedEventArgs E)
    {
        Loaded -= OpenStartupConnectionAsync;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!IsVisible || !CanConnectNow || Servers.Count > 0)
        {
            return;
        }

        bool LegacyWorkspace = StartupConnections is null;
        var Candidates = StartupConnections ?? GetLegacyStartupConnections().ToArray();
        var Requests = Candidates.Distinct().Select(GetStartupRequest).OfType<ConnectionRequest>().ToArray();
        var Warnings = new List<string>();
        (ConnectionPreferences Preferences, string Message)? StartupFailure = null;
        bool ShowDialog = Requests.Length == 0;
        if (Requests.Length > 0)
        {
            await RunOperationAsync(null, "Restoring connections…", async Token =>
            {
                foreach (var Request in Requests)
                {
                    Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (await RestoreConnectionAsync(Request, LegacyWorkspace, Token) is { } Warning)
                        {
                            Warnings.Add($"{Request.Preferences.TargetName}: {Warning}");
                        }
                    }
                    catch (Exception Error) when (!Token.IsCancellationRequested)
                    {
                        string Message = $"Could not reconnect to {Request.Preferences.TargetName}. {Error.Message}";
                        Warnings.Add(Message);
                        if (StartupFailure is null || (ActiveQuery is { } Active && TargetsConnection(Active, Request.Preferences)))
                        {
                            StartupFailure = (Request.Preferences, Message);
                        }
                    }
                }

                Token.ThrowIfCancellationRequested();
                ShowDialog = Servers.Count == 0;
                WorkspaceActivity = ShowDialog ? "Could not restore connections" : Warnings.Count > 0
                    ? "Connections restored with warnings" : "Connections restored";
                if (Warnings.Count > 0)
                {
                    ActiveQuery?.ShowMessage(string.Join(Environment.NewLine, Warnings), SelectMessages: true);
                }
            });
        }

        if (ShowDialog && IsVisible && CanConnectNow)
        {
            var Active = ActiveQuery;
            if (StartupFailure is { } Failure && Active is { Target: not null } && !TargetsConnection(Active, Failure.Preferences))
            {
                Active = Queries.FirstOrDefault(Pane => TargetsConnection(Pane, Failure.Preferences));
            }
            await ConnectAsync(Active, StartupFailure: StartupFailure);
        }
    }

    private IEnumerable<ConnectionPreferences> GetLegacyStartupConnections()
    {
        // Older snapshots only recorded the query tab's target and selected database.
        foreach (var Query in Queries)
        {
            if (Query.Target is not null && GetPreviousConnection(Query) is { } Preferences &&
                TargetsConnection(Query, Preferences) && (Query.Database is not null ||
                    (LastConnection is { } LastConnectionValue && TargetsConnection(Query, LastConnectionValue))))
            {
                yield return Preferences;
            }
        }
        if (ActiveQuery is not { RequireConnectionSelection: true } && ActiveQuery?.Target is null && LastConnection is { } Last)
        {
            yield return Last;
        }
    }

    private ConnectionRequest? GetStartupRequest(ConnectionPreferences Preferences)
    {
        if (Preferences is null || !ConnectionPreferencesFile.IsValid(Preferences))
        {
            return null;
        }

        Preferences = RefreshProfileDetails(Preferences with { Database = Preferences.Database ?? "", CaCertificateFile = Preferences.CaCertificateFile ?? "" });
        var Provider = DatabaseProviders.Get(Preferences.Engine);
        if (Provider.IsFile || Provider.UsesRdsData || (Provider.WindowsAuthentication && Preferences.IntegratedSecurity))
        {
            return new ConnectionRequest(Preferences, "");
        }

        if (Preferences is not { RememberPassword: true, ProfileId: { } Id })
        {
            return null;
        }

        // A named profile can be edited while a workspace still points to its former server or account.
        var Saved = Profiles.FirstOrDefault(Profile => Profile.ProfileId == Id) ??
            (LastConnection?.ProfileId == Id ? LastConnection : null);
        return Saved is { RememberPassword: true } && WindowsCredentials.SameTarget(Saved, Preferences) &&
            WindowsCredentials.Read(Saved) is { } Secret
            ? new ConnectionRequest(Preferences, Secret) : null;
    }

    private async Task<string?> RestoreConnectionAsync(ConnectionRequest Request, bool LegacyWorkspace, CancellationToken Token)
    {
        var Preferences = Request.Preferences;
        var Matching = Queries.Where(Pane => Pane.Server is null && TargetsConnection(Pane, Preferences)).ToArray();
        var Active = ActiveQuery;
        var Query = Active is not null && (Matching.Contains(Active) ||
            (LegacyWorkspace && Active is { Server: null, Target: null, RequireConnectionSelection: false } && Preferences == LastConnection))
            ? Active : Matching.FirstOrDefault();

        var Server = new WorkbayServer(Request);
        IDatabaseSession? Session = null;
        bool Attached = false;
        bool Connected = false;
        try
        {
            Session = await Server.ConnectAsync(Query?.Database, Token);
            var (Databases, Warning) = await LoadConnectionDatabasesAsync(Server, Token);
            Token.ThrowIfCancellationRequested();
            Server.Version = Session.ServerVersion;
            Server.Database = NormalizeDatabase(Session.CurrentDatabase);
            if (Query is not null)
            {
                await SetQueryServerAsync(Query, Server, Session);
                Query.Activity = "Ready";
                Attached = true;
            }

            foreach (var Pane in Matching.Where(Pane => Pane != Query))
            {
                Pane.Database ??= Server.Database;
                Pane.AttachServer(Server);
                Pane.Activity = "Ready";
            }

            Servers.Add(Server);
            Connected = true;
            if (SelectedServer is null || ActiveQuery?.Server == Server)
            {
                SelectedServer = Server;
            }
            QueueDraftCheckpoint();
            ShowDatabases(Server, Databases ?? [], Databases is null ? "Use Refresh to load databases." : null);
            return Warning;
        }
        finally
        {
            if (!Attached && Session is not null)
            {
                await Session.DisposeAsync();
            }
            if (!Connected)
            {
                Server.DisposeConnection();
            }
        }
    }

    private static bool TargetsConnection(QueryPane Query, ConnectionPreferences Preferences) => !Query.RequireConnectionSelection && Query.Engine == Preferences.Engine &&
        Query.Target == Preferences.Endpoint && Query.ProfileId == Preferences.ProfileId &&
        (Query.ConnectionIdentity is null || Query.ConnectionIdentity == Preferences.QueryTargetFingerprint);
}
