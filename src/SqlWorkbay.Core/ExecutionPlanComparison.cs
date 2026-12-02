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
            Identifier(First.Operator.Table) == Identifier(Second.Operator.Table));

        var Differences = Left.ConvertAll(Item => Pairs.TryGetValue(Item.Path, out var MatchValue)
            ? Difference(Item, MatchValue, DifferentFormats, Before.IsActual && After.IsActual)
            : new PlanDifference(Item, null, PlanChange.Removed, "Only in the baseline"));
        Differences.AddRange(Available.Select(Item => new PlanDifference(null, Item, PlanChange.Added, "Only in the comparison")));
        return Differences;

        bool SameOperator(PlanLocation First, PlanLocation Second) =>
            Name(First.Operator.Name, DifferentFormats).Equals(Name(Second.Operator.Name, DifferentFormats), StringComparison.OrdinalIgnoreCase) &&
            Identifier(First.Operator.Table) == Identifier(Second.Operator.Table) &&
            Identifier(First.Operator.Index) == Identifier(Second.Operator.Index);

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
            Operation.Children.Count > 0 && (Operation.Name == "Statement plans" ||
                (DifferentFormats && (Operation.Name.StartsWith("Query block", StringComparison.Ordinal) ||
                    Operation.Name is "Join inputs" or "Join input" or "Query input" or "Query inputs")))
                ? Operation.Children.SelectMany(Expand)
                : [Operation];
    }

    private static PlanDifference Difference(PlanLocation First, PlanLocation Second, bool DifferentFormats, bool CompareRuntime)
    {
        var Left = First.Operator;
        var Right = Second.Operator;
        var Changes = new List<string>();
        if (!Name(Left.Name, DifferentFormats).Equals(Name(Right.Name, DifferentFormats), StringComparison.OrdinalIgnoreCase))
        {
            Changes.Add("Operator");
        }
        if (Identifier(Left.Table) != Identifier(Right.Table) || Identifier(Left.Index) != Identifier(Right.Index) ||
            Property(Left, "Schema") != Property(Right, "Schema") || Property(Left, "Database") != Property(Right, "Database"))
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
            Property(Left, "LogicalOp") != Property(Right, "LogicalOp") || Property(Left, "Parallel") != Property(Right, "Parallel")))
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

    private static string? Property(PlanOperator Operation, string Name) =>
        Operation.Properties.FirstOrDefault(Property => Property.Key == Name).Value;

    private static string Name(string Name, bool DifferentFormats)
    {
        if (!DifferentFormats)
        {
            return Name;
        }
        if (Name.StartsWith("Covering ", StringComparison.OrdinalIgnoreCase))
        {
            Name = Name[9..];
        }
        return Name switch
        {
            "Single-row index lookup" => "Index lookup",
            "Single row lookup" => "Index lookup",
            _ => Name
        };
    }

    private static string? Identifier(string? Name) => Name is { Length: >= 2 } && Name[0] == '`' && Name[^1] == '`'
        ? Name[1..^1].Replace("``", "`", StringComparison.Ordinal) : Name;

    private static bool SameNumber(string? First, string? Second) => First == Second ||
        (decimal.TryParse(First, NumberStyles.Float, CultureInfo.InvariantCulture, out var Left) &&
        decimal.TryParse(Second, NumberStyles.Float, CultureInfo.InvariantCulture, out var Right) && Left == Right);
}
