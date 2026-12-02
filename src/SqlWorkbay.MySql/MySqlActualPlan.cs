using System.Globalization;
using System.Text.RegularExpressions;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public static partial class MySqlActualPlan
{
    private const int OperatorLimit = 200;
    private const string Number = @"[+-]?(?:\d+(?:\.\d+)?|\.\d+)(?:[eE][+-]?\d+)?";

    private static readonly PlanRuntimeLabels RuntimeLabels = new(
        Rows: "Actual rows per loop", RowUnit: "rows/loop", Executions: "Loops", ExecutionUnit: "loops",
        Elapsed: "Elapsed per loop (ms)", ElapsedUnit: "ms/loop", FirstRow: "Time to first row per loop (ms)");

    public static ExecutionPlan Read(string Tree)
    {
        var Roots = new List<TreeNode>();
        var Parents = new Stack<TreeNode>();
        using var Lines = new StringReader(Tree);
        int Count = 0;
        bool Limited = false;
        while (Lines.ReadLine() is { } Line)
        {
            string Content = Line.TrimStart();
            if (!Content.StartsWith("-> ", StringComparison.Ordinal))
            {
                continue;
            }
            if (Count == OperatorLimit)
            {
                Limited = true;
                break;
            }

            var Node = new TreeNode(Line.Length - Content.Length, ReadOperator(Content[3..].Trim()));
            while (Parents.TryPeek(out var Parent) && Parent.Indent >= Node.Indent)
            {
                Parents.Pop();
            }
            if (Parents.TryPeek(out var InputTo))
            {
                InputTo.Children.Add(Node);
            }
            else
            {
                Roots.Add(Node);
            }
            Parents.Push(Node);
            Count++;
        }

        PlanOperator? Root = Roots.Count switch
        {
            0 => null,
            1 => Roots[0].Build(),
            _ => new PlanOperator("Statement plans", null, null, null, null, [], Roots.Select(Node => Node.Build()).ToArray())
            {
                Comparison = new(Grouping: PlanGrouping.Always)
            }
        };
        return new ExecutionPlan(Tree, "TREE", Root, Limited, IsActual: true) { RuntimeLabels = RuntimeLabels };
    }

    internal static PlanOperator ReadOperator(string Text)
    {
        PlanRuntime? Runtime = null;
        var Timing = ActualSuffix().Match(Text);
        if (Timing.Success)
        {
            Runtime = Timing.Groups["skipped"].Success
                ? new PlanRuntime(null, 0, null, WasSkipped: true)
                : new PlanRuntime(ReadNumber(Timing, "rows"), ReadInteger(Timing, "loops"),
                    ReadNumber(Timing, "last"), FirstRowMilliseconds: ReadNumber(Timing, "first"));
            Text = Text[..Timing.Index].TrimEnd();
        }

        string? Cost = null;
        string? Rows = null;
        var Estimate = EstimateSuffix().Match(Text);
        if (Estimate.Success)
        {
            Cost = Value(Estimate, "cost");
            Rows = Value(Estimate, "rows");
            Text = Text[..Estimate.Index].TrimEnd();
        }

        var Access = TableAccess().Match(Text);
        int Colon = Text.IndexOf(": ", StringComparison.Ordinal);
        string Name = Access.Success ? Access.Groups["name"].Value : Colon >= 0 ? Text[..Colon] : Text;
        string? Table = Value(Access, "table");
        string? Index = Value(Access, "index");
        return new PlanOperator(Name, Table, Index, Rows, Cost, [], [], Runtime, Detail: Text)
        {
            Comparison = ComparisonFor(Name, Table, Index)
        };
    }

    internal static PlanOperatorComparison ComparisonFor(string Name, string? Table, string? Index,
        PlanGrouping Grouping = PlanGrouping.None)
    {
        string CrossFormatName = Name.StartsWith("Covering ", StringComparison.OrdinalIgnoreCase) ? Name[9..] : Name;
        if (CrossFormatName is "Single-row index lookup" or "Single row lookup")
        {
            CrossFormatName = "Index lookup";
        }
        return new(Grouping, CrossFormatName, Unquote(Table), Unquote(Index));

        static string? Unquote(string? Value) => Value is { Length: >= 2 } && Value[0] == '`' && Value[^1] == '`'
            ? Value[1..^1].Replace("``", "`", StringComparison.Ordinal) : Value;
    }

    private static string? Value(Match MatchArgument, string Group) =>
        MatchArgument.Groups[Group].Success ? MatchArgument.Groups[Group].Value : null;

    private static decimal? ReadNumber(Match MatchArgument, string Group) =>
        decimal.TryParse(MatchArgument.Groups[Group].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var Value) ? Value : null;

    private static long? ReadInteger(Match MatchArgument, string Group) =>
        long.TryParse(MatchArgument.Groups[Group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long Value) ? Value : null;

    [GeneratedRegex(@"(?:\(actual time=(?<first>" + Number + @")\.\.(?<last>" + Number + @") rows=(?<rows>" +
        Number + @") loops=(?<loops>\d+)\)|(?<skipped>\((?:never|not) executed\)|<(?:never|not) executed>))$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ActualSuffix();

    [GeneratedRegex(@"\(cost=(?<cost>" + Number + @"(?:\.\." + Number + @")?)(?: rows=(?<rows>" + Number + @"))?\)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex EstimateSuffix();

    [GeneratedRegex(@"^(?<name>(?:.*? )?(?:scan|lookup|search)) on (?<table>\x60(?:\x60\x60|[^\x60])+\x60|[^\s]+)" +
        @"(?: using (?<index>\x60(?:\x60\x60|[^\x60])+\x60|[^\s]+))?", RegexOptions.CultureInvariant)]
    private static partial Regex TableAccess();

    private sealed record TreeNode(int Indent, PlanOperator Operator)
    {
        public List<TreeNode> Children { get; } = [];

        public PlanOperator Build() => Operator with { Children = Children.Select(Child => Child.Build()).ToArray() };
    }
}
