using SqlWorkbay.Core;

namespace SqlWorkbay.Drivers;

public readonly record struct DriverIdentifierQuoting(string Prefix, string Suffix)
{
    public static DriverIdentifierQuoting Ansi { get; } = new("\"", "\"");

    public string Quote(string identifier)
    {
        if (string.IsNullOrEmpty(Suffix))
        {
            // Some ODBC drivers only allow ordinary, unquoted identifiers.
            return identifier.Length > 0 && (char.IsLetter(identifier[0]) || identifier[0] == '_') &&
                identifier.All(character => char.IsLetterOrDigit(character) || character == '_')
                ? identifier : Ansi.Quote(identifier);
        }
        return Prefix + identifier.Replace(Suffix, Suffix + Suffix, StringComparison.Ordinal) + Suffix;
    }

    public string QualifiedName(DatabaseObject item) =>
        item.Schema.Length == 0 ? Quote(item.Name) : Quote(item.Schema) + "." + Quote(item.Name);
}
