using System.Xml;
using System.Xml.Linq;

namespace SqlWorkbay.SqlServer;

internal static class SqlServerEventXml
{
    internal static XElement? ReadRoot(string Xml)
    {
        using var Reader = XmlReader.Create(new StringReader(Xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 8 * 1024 * 1024
        });
        return XDocument.Load(Reader).Root;
    }

    internal static bool IsIncomplete(XElement Root) =>
        (string?)Root.Attribute("truncated") == "1" || (long?)Root.Attribute("droppedCount") > 0;

    internal static XElement? ValueElement(XElement Element, string Kind, string Name) =>
        Element.Elements(Kind).FirstOrDefault(Item => (string?)Item.Attribute("name") == Name)?.Element("value");

    internal static string? Value(XElement Element, string Kind, string Name) => ValueElement(Element, Kind, Name)?.Value;
}
