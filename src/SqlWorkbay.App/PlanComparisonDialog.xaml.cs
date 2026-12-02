using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class PlanComparisonDialog : Window
{
    internal PlanComparisonDialog(IReadOnlyList<CapturedPlan> captures, string engine, ExecutionPlan? current)
    {
        InitializeComponent();
        Title = $"Compare {engine} Execution Plans";
        BaselinePlan.ItemsSource = captures;
        ComparisonPlan.ItemsSource = captures;
        var comparison = captures.FirstOrDefault(capture => ReferenceEquals(capture.Plan, current)) ?? captures[0];
        BaselinePlan.SelectedItem = captures.FirstOrDefault(capture => capture.Number < comparison.Number) ?? captures[0];
        ComparisonPlan.SelectedItem = comparison;
    }

    private void RefreshComparison(object sender, RoutedEventArgs e)
    {
        if (BaselinePlan?.SelectedItem is not CapturedPlan baseline || ComparisonPlan?.SelectedItem is not CapturedPlan comparison)
        {
            return;
        }

        var before = baseline.Plan;
        var after = comparison.Plan;
        var differences = ExecutionPlanComparison.Compare(before, after);
        var rows = differences.Where(difference => ChangesOnly.IsChecked != true || difference.Change != PlanChange.Unchanged)
            .Select(difference => new ComparisonRow(difference, Before: ReadSide(difference.Before, before),
                After: ReadSide(difference.After, after))).ToArray();
        DifferencesGrid.ItemsSource = rows;
        DifferencesGrid.SelectedIndex = rows.Length > 0 ? 0 : -1;
        int changed = differences.Count(row => row.Change == PlanChange.Changed);
        int runtime = differences.Count(row => row.Change == PlanChange.RuntimeChanged);
        int added = differences.Count(row => row.Change == PlanChange.Added);
        int removed = differences.Count(row => row.Change == PlanChange.Removed);
        int unchanged = differences.Count - changed - runtime - added - removed;
        ComparisonSummary.Text = ReferenceEquals(baseline, comparison) ? "Select two different captures to compare." :
            $"{changed} changed · {runtime} runtime only · {added} added · {removed} removed · {unchanged} unchanged";
        ComparisonNote.Text = PlanDisplay.Join("Operators are matched by name, object, and position where possible.",
            before.Format != after.Format ? "MySQL JSON and TREE describe different plan structures and estimates." : null,
            before.GraphLimited || after.GraphLimited || before.Note is not null || after.Note is not null
                ? "This comparison covers the available diagrammed operators." : null);
    }

    private void ShowOperatorDetails(object sender, RoutedEventArgs e)
    {
        var selected = DifferencesGrid.SelectedItem as ComparisonRow;
        ChangeDetails.Text = selected is null ? "Operator details" : PlanDisplay.Join("Operator details", selected.Difference.Description);
        BaselineDetails.Text = selected?.Before.Details ?? "";
        ComparisonDetails.Text = selected?.After.Details ?? "";
    }

    private static OperatorSide ReadSide(PlanLocation? location, ExecutionPlan plan)
    {
        if (location is null)
        {
            return new OperatorSide("—", "", new Thickness(7, 4, 7, 4), "");
        }

        var operation = location.Operator;
        bool mysql = plan.Format == "TREE";
        string title = PlanDisplay.Join(operation.Name, operation.Table, operation.Index);
        string metrics = PlanDisplay.Join(PlanDisplay.Estimates(operation), PlanDisplay.Runtime(operation, mysql));
        string details = $"Operator {location.Path} · {title}{Environment.NewLine}{PlanDisplay.Describe(operation, mysql)}";
        return new OperatorSide(title, metrics, new Thickness(7 + Math.Min(location.Depth, 6) * 10, 4, 7, 4), details);
    }

    private sealed record ComparisonRow(PlanDifference Difference, OperatorSide Before, OperatorSide After)
    {
        public string Status => Difference.Change == PlanChange.RuntimeChanged ? "Runtime changed" : Difference.Change.ToString();
    }

    private sealed record OperatorSide(string Name, string Metrics, Thickness Indent, string Details);
}
