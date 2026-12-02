using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class PlanComparisonDialog : Window
{
    internal PlanComparisonDialog(IReadOnlyList<CapturedPlan> Captures, string Engine, ExecutionPlan? Current)
    {
        InitializeComponent();
        Title = $"Compare {Engine} Execution Plans";
        BaselinePlan.ItemsSource = Captures;
        ComparisonPlan.ItemsSource = Captures;
        var Comparison = Captures.FirstOrDefault(Capture => ReferenceEquals(Capture.Plan, Current)) ?? Captures[0];
        BaselinePlan.SelectedItem = Captures.FirstOrDefault(Capture => Capture.Number < Comparison.Number) ?? Captures[0];
        ComparisonPlan.SelectedItem = Comparison;
    }

    private void RefreshComparison(object Sender, RoutedEventArgs E)
    {
        if (BaselinePlan?.SelectedItem is not CapturedPlan Baseline || ComparisonPlan?.SelectedItem is not CapturedPlan Comparison)
        {
            return;
        }

        var Before = Baseline.Plan;
        var After = Comparison.Plan;
        var Differences = ExecutionPlanComparison.Compare(Before, After);
        var Rows = Differences.Where(Difference => ChangesOnly.IsChecked != true || Difference.Change != PlanChange.Unchanged)
            .Select(Difference => new ComparisonRow(Difference, Before: ReadSide(Difference.Before, Before),
                After: ReadSide(Difference.After, After))).ToArray();
        DifferencesGrid.ItemsSource = Rows;
        DifferencesGrid.SelectedIndex = Rows.Length > 0 ? 0 : -1;
        int Changed = Differences.Count(Row => Row.Change == PlanChange.Changed);
        int Runtime = Differences.Count(Row => Row.Change == PlanChange.RuntimeChanged);
        int Added = Differences.Count(Row => Row.Change == PlanChange.Added);
        int Removed = Differences.Count(Row => Row.Change == PlanChange.Removed);
        int Unchanged = Differences.Count - Changed - Runtime - Added - Removed;
        ComparisonSummary.Text = ReferenceEquals(Baseline, Comparison) ? "Select two different captures to compare." :
            $"{Changed} changed · {Runtime} runtime only · {Added} added · {Removed} removed · {Unchanged} unchanged";
        ComparisonNote.Text = PlanDisplay.Join("Operators are matched by name, object, and position where possible.",
            Before.Format != After.Format ? $"{Before.Format} and {After.Format} can describe different plan structures and estimates." : null,
            Before.GraphLimited || After.GraphLimited || Before.Note is not null || After.Note is not null
                ? "This comparison covers the available diagrammed operators." : null);
    }

    private void ShowOperatorDetails(object Sender, RoutedEventArgs E)
    {
        var Selected = DifferencesGrid.SelectedItem as ComparisonRow;
        ChangeDetails.Text = Selected is null ? "Operator details" : PlanDisplay.Join("Operator details", Selected.Difference.Description);
        BaselineDetails.Text = Selected?.Before.Details ?? "";
        ComparisonDetails.Text = Selected?.After.Details ?? "";
    }

    private static OperatorSide ReadSide(PlanLocation? Location, ExecutionPlan Plan)
    {
        if (Location is null)
        {
            return new OperatorSide("—", "", new Thickness(7, 4, 7, 4), "");
        }

        var Operation = Location.Operator;
        bool Mysql = Plan.Format == "TREE";
        string Title = PlanDisplay.Join(Operation.Name, Operation.Table, Operation.Index);
        string Metrics = PlanDisplay.Join(PlanDisplay.Estimates(Operation), PlanDisplay.Runtime(Operation, Mysql));
        string Details = $"Operator {Location.Path} · {Title}{Environment.NewLine}{PlanDisplay.Describe(Operation, Mysql)}";
        return new OperatorSide(Title, Metrics, new Thickness(7 + (Math.Min(Location.Depth, 6) * 10), 4, 7, 4), Details);
    }

    private sealed record ComparisonRow(PlanDifference Difference, OperatorSide Before, OperatorSide After)
    {
        public string Status => Difference.Change == PlanChange.RuntimeChanged ? "Runtime changed" : Difference.Change.ToString();
    }

    private sealed record OperatorSide(string Name, string Metrics, Thickness Indent, string Details);
}
