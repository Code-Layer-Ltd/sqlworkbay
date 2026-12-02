using System.Text;

namespace SqlWorkbay.Mdb;

internal sealed record Jet3Column(string Name, int Type, int Slot, bool IsFixed, int Offset, int Size, Encoding Encoding)
{
    internal string TypeName => Type switch
    {
        0x01 => "Yes/No",
        0x02 => "Byte",
        0x03 => "Integer",
        0x04 => "Long Integer",
        0x05 => "Currency",
        0x06 => "Single",
        0x07 => "Double",
        0x08 => "Date/Time",
        0x09 => $"Binary ({Size})",
        0x0a => $"Text ({Size})",
        0x0b => "OLE Object",
        0x0c => "Memo",
        0x0f => "Replication ID",
        _ => $"Unsupported Access type 0x{Type:X2}"
    };

    internal bool IsComparable => Type is >= 0x01 and <= 0x08 or 0x0a or 0x0f;
}

internal sealed class Jet3Row(Func<string, bool, object> readValue)
{
    internal object this[string column] => readValue(column, true);

    internal string? ReadPatternText(string column) => readValue(column, false) switch
    {
        string text => text,
        Jet3LongValue memo => memo.Text,
        _ => null
    };
}

internal sealed record Jet3LongValue(string Text, bool Truncated);
