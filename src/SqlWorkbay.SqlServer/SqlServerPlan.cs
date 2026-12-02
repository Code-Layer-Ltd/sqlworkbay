using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public static class SqlServerPlan
{
    private static readonly XNamespace Showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    public static ExecutionPlan Read(IReadOnlyList<string> documents, bool isActual = false)
    {
        int remaining = 200;
        bool limited = false;
        var statements = new List<PlanOperator>();
        foreach (string xml in documents)
        {
            using var reader = CreateReader(xml);
            var document = XDocument.Load(reader);
            if (document.Root?.Name != Showplan + "ShowPlanXML")
            {
                throw new InvalidOperationException("SQL Server did not return a showplan document.");
            }

            foreach (var plan in document.Descendants(Showplan + "QueryPlan"))
            {
                foreach (var element in plan.Elements(Showplan + "RelOp"))
                {
                    limited |= remaining == 0;
                    if (remaining > 0)
                    {
                        statements.Add(ReadOperator(element));
                    }
                }
            }
        }

        PlanOperator? root = statements.Count switch
        {
            0 => null,
            1 => statements[0],
            _ => new PlanOperator("Statement plans", null, null, null, null, [], statements)
        };
        return new ExecutionPlan(string.Join(Environment.NewLine, documents), "XML", root, limited, isActual);

        PlanOperator ReadOperator(XElement element)
        {
            remaining--;
            var children = new List<PlanOperator>();
            foreach (var child in element.Elements().SelectMany(operation => operation.Elements(Showplan + "RelOp")))
            {
                if (remaining == 0)
                {
                    limited = true;
                    break;
                }
                children.Add(ReadOperator(child));
            }

            var operations = element.Elements().ToArray();
            var source = operations.SelectMany(operation => operation.Elements(Showplan + "Object")).FirstOrDefault();
            var properties = element.Attributes().Select(attribute => KeyValuePair.Create(attribute.Name.LocalName, attribute.Value)).ToList();
            if (source is not null)
            {
                properties.AddRange(source.Attributes().Select(attribute => KeyValuePair.Create(attribute.Name.LocalName, attribute.Value)));
            }
            if (element.Element(Showplan + "Warnings") is { } warnings)
            {
                properties.AddRange(warnings.Attributes().Select(attribute => KeyValuePair.Create(attribute.Name.LocalName, attribute.Value)));
                properties.AddRange(warnings.Elements().Select(warning => KeyValuePair.Create(warning.Name.LocalName,
                    string.Join(", ", warning.Attributes().Select(attribute => $"{attribute.Name.LocalName} {attribute.Value}")))));
            }
            string detail = string.Join(Environment.NewLine, operations.SelectMany(operation => operation.Elements())
                .Where(predicate => predicate.Name == Showplan + "Predicate" || predicate.Name == Showplan + "SeekPredicates")
                .SelectMany(predicate => predicate.Descendants(Showplan + "ScalarOperator").Attributes("ScalarString"))
                .Select(attribute => attribute.Value).Distinct(StringComparer.Ordinal));
            return new PlanOperator(Attribute(element, "PhysicalOp") ?? Attribute(element, "LogicalOp") ?? "Operator",
                Attribute(source, "Table"), Attribute(source, "Index"), Attribute(element, "EstimateRows"),
                Attribute(element, "EstimatedTotalSubtreeCost"), properties, children,
                isActual ? ReadRuntime(element) : null, detail.Length == 0 ? null : detail);
        }
    }

    internal static bool HasPlanRoot(string xml)
    {
        if (!xml.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var reader = CreateReader(xml);
            return reader.MoveToContent() == XmlNodeType.Element && reader.LocalName == "ShowPlanXML" &&
                reader.NamespaceURI == Showplan.NamespaceName;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static XmlReader CreateReader(string xml) => XmlReader.Create(new StringReader(xml), new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Prohibit,
        MaxCharactersInDocument = 32 * 1024 * 1024
    });

    private static PlanRuntime? ReadRuntime(XElement element)
    {
        var threads = element.Element(Showplan + "RunTimeInformation")?.Elements(Showplan + "RunTimeCountersPerThread").ToArray();
        if (threads is null or { Length: 0 })
        {
            return null;
        }

        var executions = threads.Select(thread => long.TryParse(Attribute(thread, "ActualExecutions"), NumberStyles.None,
            CultureInfo.InvariantCulture, out var value) ? (long?)value : null).OfType<long>().ToArray();
        long? totalExecutions = executions.Length == 0 ? null : executions.Sum();
        return new PlanRuntime(Sum("ActualRows"), totalExecutions, threads.Select(thread => Number(thread, "ActualElapsedms")).Max(),
            CpuMilliseconds: Sum("ActualCPUms"), RowsRead: Sum("ActualRowsRead"), WasSkipped: totalExecutions == 0);

        decimal? Sum(string name)
        {
            var values = threads.Select(thread => Number(thread, name)).OfType<decimal>().ToArray();
            return values.Length == 0 ? null : values.Sum();
        }
    }

    private static decimal? Number(XElement element, string name) =>
        decimal.TryParse(Attribute(element, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string? Attribute(XElement? element, string name) => (string?)element?.Attribute(name);
}
