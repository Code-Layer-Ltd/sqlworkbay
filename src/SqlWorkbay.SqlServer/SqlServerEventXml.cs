using System.Xml;
using System.Xml.Linq;

namespace SqlWorkbay.SqlServer;

internal static class SqlServerEventXml
{
    internal static XElement? ReadRoot(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 8 * 1024 * 1024
        });
        return XDocument.Load(reader).Root;
    }

    internal static bool IsIncomplete(XElement root) =>
        (string?)root.Attribute("truncated") == "1" || (long?)root.Attribute("droppedCount") > 0;

    internal static XElement? ValueElement(XElement element, string kind, string name) =>
        element.Elements(kind).FirstOrDefault(item => (string?)item.Attribute("name") == name)?.Element("value");

    internal static string? Value(XElement element, string kind, string name) => ValueElement(element, kind, name)?.Value;
}
