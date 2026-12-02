using SqlWorkbay.Core;

namespace SqlWorkbay.Drivers;

public readonly record struct DriverIdentifierQuoting(string Prefix, string Suffix)
{
    public static DriverIdentifierQuoting Ansi { get; } = new("\"", "\"");

    public string Quote(string Identifier)
    {
        if (string.IsNullOrEmpty(Suffix))
        {
            // Some ODBC drivers only allow ordinary, unquoted identifiers.
            return Identifier.Length > 0 && (char.IsLetter(Identifier[0]) || Identifier[0] == '_') &&
                Identifier.All(Character => char.IsLetterOrDigit(Character) || Character == '_')
                ? Identifier : Ansi.Quote(Identifier);
        }
        return Prefix + Identifier.Replace(Suffix, Suffix + Suffix, StringComparison.Ordinal) + Suffix;
    }

    public string QualifiedName(DatabaseObject Item) =>
        Item.Schema.Length == 0 ? Quote(Item.Name) : Quote(Item.Schema) + "." + Quote(Item.Name);
}
