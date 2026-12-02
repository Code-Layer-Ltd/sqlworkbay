using System.Globalization;

namespace SqlWorkbay.Core;

public enum PlanChange { Unchanged, Changed, RuntimeChanged, Added, Removed }

public sealed record PlanLocation(PlanOperator Operator, string Path, int Depth);

public sealed record PlanDifference(PlanLocation? Before, PlanLocation? After, PlanChange Change, string Description);

public static class ExecutionPlanComparison
{
    public static IReadOnlyList<PlanDifference> Compare(ExecutionPlan Before, ExecutionPlan After)
    {
        bool DifferentFormats = Before.Format != After.Format;
        var Left = Flatten(Before.Root, DifferentFormats);
        var Pairs = new Dictionary<string, PlanLocation>(StringComparer.Ordinal);
        var Available = Flatten(After.Root, DifferentFormats);

        Match((First, Second) => First.Path == Second.Path && SameOperator(First, Second));
        Match(SameOperator);
        Match((First, Second) => First.Path == Second.Path &&
            Table(First.Operator) == Table(Second.Operator));

        var Differences = Left.ConvertAll(Item => Pairs.TryGetValue(Item.Path, out var MatchValue)
            ? Difference(Item, MatchValue, DifferentFormats, Before.IsActual && After.IsActual)
            : new PlanDifference(Item, null, PlanChange.Removed, "Only in the baseline"));
        Differences.AddRange(Available.Select(Item => new PlanDifference(null, Item, PlanChange.Added, "Only in the comparison")));
        return Differences;

        bool SameOperator(PlanLocation First, PlanLocation Second) =>
            SameName(First.Operator, Second.Operator, DifferentFormats) &&
            Table(First.Operator) == Table(Second.Operator) && IndexName(First.Operator) == IndexName(Second.Operator);

        void Match(Func<PlanLocation, PlanLocation, bool> Matches)
        {
            foreach (var Item in Left.Where(Item => !Pairs.ContainsKey(Item.Path)))
            {
                int Index = Available.FindIndex(Candidate => Matches(Item, Candidate));
                if (Index >= 0)
                {
                    Pairs.Add(Item.Path, Available[Index]);
                    Available.RemoveAt(Index);
                }
            }
        }
    }

    private static List<PlanLocation> Flatten(PlanOperator? Root, bool DifferentFormats)
    {
        var Locations = new List<PlanLocation>();
        if (Root is not null)
        {
            Add([Root], "", 0);
        }
        return Locations;

        void Add(IEnumerable<PlanOperator> Siblings, string Parent, int Depth)
        {
            int Position = 0;
            foreach (var Operation in Siblings.SelectMany(Expand))
            {
                Position++;
                string Path = Parent.Length == 0 ? Position.ToString(CultureInfo.InvariantCulture) : $"{Parent}.{Position}";
                Locations.Add(new PlanLocation(Operation, Path, Depth));
                Add(Operation.Children, Path, Depth + 1);
            }
        }

        IEnumerable<PlanOperator> Expand(PlanOperator Operation) =>
            Operation.Children.Count > 0 && (Operation.Comparison?.Grouping == PlanGrouping.Always ||
                (DifferentFormats && Operation.Comparison?.Grouping == PlanGrouping.AcrossFormats))
                ? Operation.Children.SelectMany(Expand)
                : [Operation];
    }

    private static PlanDifference Difference(PlanLocation First, PlanLocation Second, bool DifferentFormats, bool CompareRuntime)
    {
        var Left = First.Operator;
        var Right = Second.Operator;
        var Changes = new List<string>();
        if (!SameName(Left, Right, DifferentFormats))
        {
            Changes.Add("Operator");
        }
        if (Table(Left) != Table(Right) || IndexName(Left) != IndexName(Right) ||
            (Left.Comparison?.Source ?? default) != (Right.Comparison?.Source ?? default))
        {
            Changes.Add("Source or index");
        }
        if (First.Path != Second.Path)
        {
            Changes.Add("Position");
        }
        if (!SameNumber(Left.EstimatedRows, Right.EstimatedRows))
        {
            Changes.Add("Estimated rows");
        }
        if (!SameNumber(Left.Cost, Right.Cost))
        {
            Changes.Add("Cost");
        }
        if (!DifferentFormats && (Left.Detail != Right.Detail ||
            !(Left.Comparison?.Details ?? []).SequenceEqual(Right.Comparison?.Details ?? [])))
        {
            Changes.Add("Operator details");
        }

        bool RuntimeChanged = CompareRuntime && Left.Runtime != Right.Runtime;
        var Change = Changes.Count > 0 ? PlanChange.Changed : RuntimeChanged ? PlanChange.RuntimeChanged : PlanChange.Unchanged;
        if (RuntimeChanged)
        {
            Changes.Add("Runtime metrics");
        }
        return new PlanDifference(First, Second, Change, string.Join(", ", Changes));
    }

    private static bool SameName(PlanOperator Left, PlanOperator Right, bool DifferentFormats)
    {
        string LeftName = DifferentFormats ? Left.Comparison?.CrossFormatName ?? Left.Name : Left.Name;
        string RightName = DifferentFormats ? Right.Comparison?.CrossFormatName ?? Right.Name : Right.Name;
        return LeftName.Equals(RightName, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Table(PlanOperator Operation) => Operation.Comparison?.Table ?? Operation.Table;
    private static string? IndexName(PlanOperator Operation) => Operation.Comparison?.Index ?? Operation.Index;

    private static bool SameNumber(string? First, string? Second) => First == Second ||
        (decimal.TryParse(First, NumberStyles.Float, CultureInfo.InvariantCulture, out var Left) &&
        decimal.TryParse(Second, NumberStyles.Float, CultureInfo.InvariantCulture, out var Right) && Left == Right);
}
