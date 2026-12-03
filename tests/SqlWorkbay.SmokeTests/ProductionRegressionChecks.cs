using System.IO;
using System.Reflection;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static async Task CheckProductionRegressionsAsync(string DirectoryPath)
    {
        string Settings = Path.Combine(Directory.CreateDirectory(Path.Combine(DirectoryPath, "production-regressions")).FullName, "connection.json");
        var First = CreateWindow(Settings);
        var Second = CreateWindow(Settings);
        First.Show();
        Second.Show();
        try
        {
            var Preferences = new ConnectionPreferences("fixture.invalid", 3306, "fixture", "original_database", default, "");
            var Save = typeof(MainWindow).GetMethod("SaveConnectionAsync", PrivateInstance)!;
            var Profiles = new[] { Preferences with { ProfileId = Guid.NewGuid(), Name = "First fixture" },
                Preferences with { ProfileId = Guid.NewGuid(), Name = "Second fixture" } };
            var Saves = new[] { First, Second }.Zip(Profiles, (Window, Profile) =>
                (Task<string?>)Save.Invoke(Window, [new ConnectionRequest(Profile, ""), CancellationToken.None])!);
            Program.Check((await Task.WhenAll(Saves)).All(Error => Error is null), "Both windows must be able to save a profile.");
            var Saved = new LocalJsonFile<ConnectionPreferences[]>(Path.Combine(Path.GetDirectoryName(Settings)!, UserDataDirectory.ProfilesFile),
                ConnectionPreferencesFile.JsonOptions).Load();
            Program.Check(Saved?.SequenceEqual(Profiles) == true, "Saving concurrently must retain the other window's profile.");

            var Server = new WorkbayServer(new(Preferences, ""));
            var Guard = new DelayedPreflightConnection();
            typeof(WorkbayServer).GetField("<Connection>k__BackingField", PrivateInstance)!.SetValue(Server, Guard);
            ((List<WorkbayServer>)typeof(MainWindow).GetField("Servers", PrivateInstance)!.GetValue(First)!).Add(Server);
            var Query = GetActiveQuery(First);
            var Attach = typeof(MainWindow).GetMethod("SetQueryServerAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            await (Task)Attach.Invoke(null, [Query, Server, Guard.Session])!;
            Query.Editor.Text = "SELECT 1;";
            var Execute = (Task)typeof(MainWindow).GetMethod("ExecuteQueryAsync", PrivateInstance)!
                .Invoke(First, [false, null, false])!;
            try
            {
                await Guard.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await (Task)typeof(MainWindow).GetMethod("ActivateDatabaseAsync", PrivateInstance)!.Invoke(First, ["other_database"])!;
                Program.Check(Query.Database == "other_database", "The fixture must switch databases during preflight.");
            }
            finally
            {
                Guard.Resume.TrySetResult();
            }
            await Execute;
            Program.Check(Guard.Session.Executions == 0, "A query prepared against the original database must never execute against the new one.");

            var OpenHistory = typeof(MainWindow).GetMethod("OpenHistoryEntry", PrivateInstance)!;
            var Entry = new QueryHistoryEntry(DateTimeOffset.UtcNow, Preferences.Endpoint, "fixture", "SELECT 1;");
            OpenHistory.Invoke(First, [Entry]);
            Program.Check(GetActiveQuery(First).CaptureDraft() is { RequireConnectionSelection: true } &&
                GetActiveQuery(First).Server is null, "Legacy history must open disconnected until a connection is selected.");
            OpenHistory.Invoke(First, [Entry with { ConnectionIdentity = WindowsCredentials.TargetFingerprint(Preferences with { User = "other" }) }]);
            Program.Check(GetActiveQuery(First).Server is null, "Matching endpoints must not override a history entry's originating account.");
            OpenHistory.Invoke(First, [Entry with { ConnectionIdentity = WindowsCredentials.TargetFingerprint(Preferences) }]);
            Program.Check(GetActiveQuery(First).Server == Server, "An exact history connection match may open attached.");
        }
        finally
        {
            await CloseAsync(Second);
            await CloseAsync(First);
        }
        Console.WriteLine("PASS execution target pinning, account-safe history, and concurrent profile saves");
    }

    private static async Task CheckManyResultSetsAsync(QueryPane Query)
    {
        Query.ClearOutput();
        var Publish = Query.CreateResultPublisher();
        const int Count = 500;
        await Task.Run(async () =>
        {
            for (int Number = 1; Number <= Count; Number++)
            {
                await Publish(new ResultStarted(["Value"]));
                if (Number == Count)
                {
                    await Publish(new RowsReceived([new ResultRow(["last"])]));
                }
                await Publish(new ResultFinished(Number == Count ? 1 : 0, false));
            }
        });
        Query.FinishQuery();
        var Picker = Find<ComboBox>(Query, "MoreResultsPicker");
        int InitialTabs = GetResultTabs(Query).Length;
        Program.Check(InitialTabs == 8 && Picker.Items.Count == Count - InitialTabs, "Only the first eight result tabs should be created eagerly.");
        Picker.SelectedIndex = Picker.Items.Count - 1;
        Program.Check(GetResultTabs(Query).Length == InitialTabs + 1 &&
            Query.ResultsGrid.Items.OfType<ResultGridRow>().Single()[0] == "last",
            "The last result should open on demand with its stored rows.");
        var Last = (ResultView)((TabItem)Query.OutputTabs.SelectedItem).Tag;
        Last.PendingEdits[(0, 0)] = new ResultEditChange(null!, "pending");
        Picker.SelectedIndex = 0;
        Program.Check(GetResultTabs(Query).Length == InitialTabs + 1 && Query.ResultsGrid.Items.Count == 0 && Query.HasPendingEdits,
            "Switching overflow results must reuse one tab slot and preserve pending edits in hidden results.");
        Query.ClearOutput();
        Program.Check(Picker.Items.Count == 0 && GetResultTabs(Query).Length == 0, "Clearing output must release all result sets.");
        Console.WriteLine("PASS lazy tabs and navigation across 500 result sets");
    }

    private sealed class DelayedPreflightConnection : DatabaseConnection
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TestSession Session { get; } = new();
        internal override Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) => Task.FromResult<IDatabaseSession>(Session);
        internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) => Task.FromResult<IReadOnlyList<string>>([]);
        internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
            Task.FromResult<IReadOnlyList<DatabaseObject>>([]);
        internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table, CancellationToken Token) =>
            Task.FromResult<IReadOnlyList<CatalogColumn>>([]);

        internal override async Task<bool> RequiresConfirmationAsync(string Sql, string Version, int FirstLine)
        {
            Started.TrySetResult();
            await Resume.Task.ConfigureAwait(false);
            return false;
        }
    }

    private sealed class TestSession : IDatabaseSession
    {
        public string ServerVersion => "8.4";
        public string CurrentDatabase { get; private set; } = "original_database";
        public bool IsConnected { get; private set; } = true;
        internal int Executions { get; private set; }

        public Task ChangeDatabaseAsync(string Database, CancellationToken Token)
        {
            CurrentDatabase = Database;
            return Task.CompletedTask;
        }

        public Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish, CancellationToken Token, int? DefaultSelectLimit = null)
        {
            Executions++;
            return Task.FromResult(new QuerySummary(0, 0, null, false));
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}
