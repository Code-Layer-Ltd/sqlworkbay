using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand ExecuteActualPlanCommand { get; } =
        new("Execute with Actual Plan", nameof(ExecuteActualPlanCommand), typeof(MainWindow));
    public static RoutedUICommand ComparePlansCommand { get; } =
        new("Compare Plans", nameof(ComparePlansCommand), typeof(MainWindow));

    private readonly Dictionary<DatabaseEngine, List<CapturedPlan>> PlanHistory = [];
    private int PlanNumber;

    private async void ExecuteActualPlanAsync(object Sender, ExecutedRoutedEventArgs E) => await ExecuteQueryAsync(WithActualPlan: true);

    private void ShowCapturedPlan(QueryPane Query, ExecutionPlan Plan)
    {
        if (Plan.Root is not null)
        {
            if (!PlanHistory.TryGetValue(Query.Engine, out var History))
            {
                History = [];
                PlanHistory.Add(Query.Engine, History);
            }

            var Source = Query.Server?.Preferences.TargetName ?? Query.Target ?? Query.EngineName;
            History.Insert(0, new CapturedPlan(++PlanNumber, DateTimeOffset.Now, Query.DocumentName, Source, Query.Database, Plan));
            const int RetainedCharacters = 32 * 1024 * 1024;
            while (History.Count > 1 && (History.Count > 12 || History.Sum(Item => (long)Item.Plan.Raw.Length) > RetainedCharacters))
            {
                History.RemoveAt(History.Count - 1);
            }
            CommandManager.InvalidateRequerySuggested();
        }
        Query.ShowPlan(Plan);
    }

    private void CanComparePlans(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = !IsClosing && ActiveQuery is { } Query &&
            PlanHistory.TryGetValue(Query.Engine, out var Plans) && Plans.Count >= 2;

    private void ComparePlans(object Sender, ExecutedRoutedEventArgs E)
    {
        if (IsClosing || ActiveQuery is not { } Query ||
            !PlanHistory.TryGetValue(Query.Engine, out var Plans) || Plans.Count < 2)
        {
            return;
        }
        var Current = (Query.PlanHost.Content as ExecutionPlanPane)?.Plan;
        new PlanComparisonDialog(Plans.ToArray(), Query.EngineName, Current) { Owner = this }.ShowDialog();
    }
}

internal sealed record CapturedPlan(
    int Number, DateTimeOffset At, string QueryName, string Target, string? Database, ExecutionPlan Plan)
{
    public string Label => $"#{Number} · {(Plan.IsActual ? "Actual" : "Estimated")} · {QueryName} · {Target}" +
        $"{(Database is null ? "" : $" / {Database}")} · {At:HH:mm:ss}";
}
