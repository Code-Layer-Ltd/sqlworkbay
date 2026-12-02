using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public static class SqlServerPlan
{
    private static readonly XNamespace Showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private static readonly PlanRuntimeLabels RuntimeLabels = new(
        Rows: "Actual rows across workers", Executions: "Executions across workers", Elapsed: "Longest worker elapsed (ms)",
        Cpu: "CPU across workers (ms)", RowsRead: "Rows read across workers");

    public static ExecutionPlan Read(IReadOnlyList<string> Documents, bool IsActual = false)
    {
        int Remaining = 200;
        bool Limited = false;
        var Statements = new List<PlanOperator>();
        foreach (string Xml in Documents)
        {
            using var Reader = CreateReader(Xml);
            var Document = XDocument.Load(Reader);
            if (Document.Root?.Name != Showplan + "ShowPlanXML")
            {
                throw new InvalidOperationException("SQL Server did not return a showplan document.");
            }

            foreach (var Plan in Document.Descendants(Showplan + "QueryPlan"))
            {
                foreach (var Element in Plan.Elements(Showplan + "RelOp"))
                {
                    Limited |= Remaining == 0;
                    if (Remaining > 0)
                    {
                        Statements.Add(ReadOperator(Element));
                    }
                }
            }
        }

        PlanOperator? Root = Statements.Count switch
        {
            0 => null,
            1 => Statements[0],
            _ => new PlanOperator("Statement plans", null, null, null, null, [], Statements)
            {
                Comparison = new(Grouping: PlanGrouping.Always)
            }
        };
        return new ExecutionPlan(string.Join(Environment.NewLine, Documents), "XML", Root, Limited, IsActual)
        {
            RuntimeLabels = RuntimeLabels
        };

        PlanOperator ReadOperator(XElement Element)
        {
            Remaining--;
            var Children = new List<PlanOperator>();
            foreach (var Child in Element.Elements().SelectMany(Operation => Operation.Elements(Showplan + "RelOp")))
            {
                if (Remaining == 0)
                {
                    Limited = true;
                    break;
                }
                Children.Add(ReadOperator(Child));
            }

            var Operations = Element.Elements().ToArray();
            var Source = Operations.SelectMany(Operation => Operation.Elements(Showplan + "Object")).FirstOrDefault();
            var Properties = Element.Attributes().Select(AttributeArgument => KeyValuePair.Create(AttributeArgument.Name.LocalName, AttributeArgument.Value)).ToList();
            if (Source is not null)
            {
                Properties.AddRange(Source.Attributes().Select(AttributeArgument => KeyValuePair.Create(AttributeArgument.Name.LocalName, AttributeArgument.Value)));
            }
            if (Element.Element(Showplan + "Warnings") is { } Warnings)
            {
                Properties.AddRange(Warnings.Attributes().Select(AttributeArgument => KeyValuePair.Create(AttributeArgument.Name.LocalName, AttributeArgument.Value)));
                Properties.AddRange(Warnings.Elements().Select(Warning => KeyValuePair.Create(Warning.Name.LocalName,
                    string.Join(", ", Warning.Attributes().Select(AttributeArgument => $"{AttributeArgument.Name.LocalName} {AttributeArgument.Value}")))));
            }
            string Detail = string.Join(Environment.NewLine, Operations.SelectMany(Operation => Operation.Elements())
                .Where(Predicate => Predicate.Name == Showplan + "Predicate" || Predicate.Name == Showplan + "SeekPredicates")
                .SelectMany(Predicate => Predicate.Descendants(Showplan + "ScalarOperator").Attributes("ScalarString"))
                .Select(AttributeArgument => AttributeArgument.Value).Distinct(StringComparer.Ordinal));
            return new PlanOperator(Attribute(Element, "PhysicalOp") ?? Attribute(Element, "LogicalOp") ?? "Operator",
                Attribute(Source, "Table"), Attribute(Source, "Index"), Attribute(Element, "EstimateRows"),
                Attribute(Element, "EstimatedTotalSubtreeCost"), Properties, Children,
                IsActual ? ReadRuntime(Element) : null, Detail.Length == 0 ? null : Detail)
            {
                Comparison = new(
                    Source: (Attribute(Source, "Database"), Attribute(Source, "Schema")),
                    Details: Properties.Where(Property => Property.Key is "LogicalOp" or "Parallel")
                        .DistinctBy(Property => Property.Key).OrderBy(Property => Property.Key, StringComparer.Ordinal).ToArray())
            };
        }
    }

    internal static bool HasPlanRoot(string Xml)
    {
        if (!Xml.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var Reader = CreateReader(Xml);
            return Reader.MoveToContent() == XmlNodeType.Element && Reader.LocalName == "ShowPlanXML" &&
                Reader.NamespaceURI == Showplan.NamespaceName;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static XmlReader CreateReader(string Xml) => XmlReader.Create(new StringReader(Xml), new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Prohibit,
        MaxCharactersInDocument = 32 * 1024 * 1024
    });

    private static PlanRuntime? ReadRuntime(XElement Element)
    {
        var Threads = Element.Element(Showplan + "RunTimeInformation")?.Elements(Showplan + "RunTimeCountersPerThread").ToArray();
        if (Threads is null or { Length: 0 })
        {
            return null;
        }

        var Executions = Threads.Select(Thread => long.TryParse(Attribute(Thread, "ActualExecutions"), NumberStyles.None,
            CultureInfo.InvariantCulture, out var Value) ? (long?)Value : null).OfType<long>().ToArray();
        long? TotalExecutions = Executions.Length == 0 ? null : Executions.Sum();
        return new PlanRuntime(Sum("ActualRows"), TotalExecutions, Threads.Max(Thread => Number(Thread, "ActualElapsedms")),
            CpuMilliseconds: Sum("ActualCPUms"), RowsRead: Sum("ActualRowsRead"), WasSkipped: TotalExecutions == 0);

        decimal? Sum(string Name)
        {
            var Values = Threads.Select(Thread => Number(Thread, Name)).OfType<decimal>().ToArray();
            return Values.Length == 0 ? null : Values.Sum();
        }
    }

    private static decimal? Number(XElement Element, string Name) =>
        decimal.TryParse(Attribute(Element, Name), NumberStyles.Float, CultureInfo.InvariantCulture, out var Value) ? Value : null;

    private static string? Attribute(XElement? Element, string Name) => (string?)Element?.Attribute(Name);
}
