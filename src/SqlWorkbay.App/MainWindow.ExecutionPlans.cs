using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand ExecuteActualPlanCommand { get; } =
        new("Execute with Actual Plan", nameof(ExecuteActualPlanCommand), typeof(MainWindow));
    public static RoutedUICommand ComparePlansCommand { get; } =
        new("Compare Plans", nameof(ComparePlansCommand), typeof(MainWindow));

    private readonly Dictionary<DatabaseEngine, List<CapturedPlan>> _planHistory = [];
    private int _planNumber;

    private async void ExecuteActualPlan(object sender, ExecutedRoutedEventArgs e) => await ExecuteQueryAsync(withActualPlan: true);

    private void ShowCapturedPlan(QueryPane query, ExecutionPlan plan)
    {
        if (plan.Root is not null)
        {
            if (!_planHistory.TryGetValue(query.Engine, out var history))
            {
                history = [];
                _planHistory.Add(query.Engine, history);
            }

            var source = query.Server?.Preferences.TargetName ?? query.Target ?? query.EngineName;
            history.Insert(0, new CapturedPlan(++_planNumber, DateTimeOffset.Now, query.DocumentName, source, query.Database, plan));
            const int retainedCharacters = 32 * 1024 * 1024;
            while (history.Count > 1 && (history.Count > 12 || history.Sum(item => (long)item.Plan.Raw.Length) > retainedCharacters))
            {
                history.RemoveAt(history.Count - 1);
            }
            CommandManager.InvalidateRequerySuggested();
        }
        query.ShowPlan(plan);
    }

    private void CanComparePlans(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = !_closing && ActiveQuery is { } query &&
            _planHistory.TryGetValue(query.Engine, out var plans) && plans.Count >= 2;

    private void ComparePlans(object sender, ExecutedRoutedEventArgs e)
    {
        if (_closing || ActiveQuery is not { } query ||
            !_planHistory.TryGetValue(query.Engine, out var plans) || plans.Count < 2)
        {
            return;
        }
        var current = (query.PlanHost.Content as ExecutionPlanPane)?.Plan;
        new PlanComparisonDialog(plans.ToArray(), query.EngineName, current) { Owner = this }.ShowDialog();
    }
}

internal sealed record CapturedPlan(
    int Number, DateTimeOffset At, string QueryName, string Target, string? Database, ExecutionPlan Plan)
{
    public string Label => $"#{Number} · {(Plan.IsActual ? "Actual" : "Estimated")} · {QueryName} · {Target}" +
        $"{(Database is null ? "" : $" / {Database}")} · {At:HH:mm:ss}";
}
