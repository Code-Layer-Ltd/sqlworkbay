using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Xml;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class ResultValueViewer : Window
{
    private const int FormattedLimit = 4 * 1024 * 1024;
    private const int DisplayPageCharacters = 32 * 1024;
    private readonly string Raw;
    private string? Formatted;
    private bool ShowingFormatted;
    private int[] PageOffsets = [];
    private int PageIndex;

    internal ResultValueViewer(string Column, string RawArgument, bool Truncated)
    {
        InitializeComponent();
        Raw = RawArgument;
        string? Kind = Truncated ? null : StructuredKind(Raw);
        Title = $"{Kind ?? "Cell value"} · {Column}";
        Display(Raw);
        ValueStatus.Text = Truncated ? "Only the preview is available. The full value may exceed the result storage limit." :
            $"{Raw.Length:N0} characters";
        FormatButton.IsEnabled = Kind is not null;
    }

    private async void ToggleFormatAsync(object Sender, RoutedEventArgs E)
    {
        if (Formatted is null)
        {
            FormatButton.IsEnabled = false;
            ValueStatus.Text = "Formatting…";
            var Display = await Task.Run(() => Describe(Raw, Truncated: false));
            if (!IsVisible)
            {
                return;
            }
            Formatted = Display.Formatted;
            if (Formatted is null)
            {
                ValueStatus.Text = "This value could not be formatted within the viewer's limits.";
                return;
            }
            FormatButton.IsEnabled = true;
            ValueStatus.Text = $"{Raw.Length:N0} characters";
        }
        ShowingFormatted = !ShowingFormatted;
        Display(ShowingFormatted ? Formatted : Raw);
        FormatButton.Content = ShowingFormatted ? "Show _Original" : "_Format";
    }

    private void Display(string Text)
    {
        var Offsets = new List<int> { 0 };
        int End = 0;
        while (Text.Length - End > DisplayPageCharacters)
        {
            End += DisplayPageCharacters;
            if (char.IsHighSurrogate(Text[End - 1]))
            {
                End--;
            }
            Offsets.Add(End);
        }
        Offsets.Add(Text.Length);
        PageOffsets = Offsets.ToArray();
        PageIndex = 0;
        ShowPage();
    }

    private void ShowPage()
    {
        string Text = ShowingFormatted ? Formatted! : Raw;
        ValueText.Text = Text[PageOffsets[PageIndex]..PageOffsets[PageIndex + 1]];
        ValueText.ScrollToHome();
        int Count = PageOffsets.Length - 1;
        ValueNavigation.Visibility = Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        PreviousValuePage.IsEnabled = PageIndex > 0;
        NextValuePage.IsEnabled = PageIndex + 1 < Count;
        ValuePageCount.Text = $"Page {PageIndex + 1:N0} of {Count:N0}";
    }

    private void PreviousPage(object Sender, RoutedEventArgs E)
    {
        PageIndex--;
        ShowPage();
    }

    private void NextPage(object Sender, RoutedEventArgs E)
    {
        PageIndex++;
        ShowPage();
    }

    private static string? StructuredKind(string Text)
    {
        var Start = Text.AsSpan().TrimStart();
        if (Start.IsEmpty)
        {
            return null;
        }
        return Start[0] == '<' ? "XML" :
            StructuredResultValue.LooksStructured(Start) || Start[0] is '-' or >= '0' and <= '9' ||
                Start.TrimEnd().SequenceEqual("true") || Start.TrimEnd().SequenceEqual("false") || Start.TrimEnd().SequenceEqual("null")
            ? "JSON" : null;
    }

    internal static (string Format, string? Formatted) Describe(string Text, bool Truncated)
    {
        if (Truncated)
        {
            return ("Cell value", null);
        }
        try
        {
            if (Text.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
            {
                using var Input = new StringReader(Text);
                using var Reader = XmlReader.Create(Input, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    ConformanceLevel = ConformanceLevel.Fragment
                });
                using var Buffer = new LimitedXmlWriter();
                using (var Writer = XmlWriter.Create(Buffer, new XmlWriterSettings
                {
                    Indent = true,
                    OmitXmlDeclaration = true,
                    ConformanceLevel = ConformanceLevel.Fragment
                }))
                {
                    Writer.WriteNode(Reader, defattr: true);
                }
                return ("XML", Buffer.ToString());
            }
            return ("JSON", FormatJson(Text));
        }
        catch (Exception Error) when (Error is JsonException or XmlException or ArgumentException or IOException)
        {
            return ("Cell value", null);
        }
    }

    private static string FormatJson(string Text)
    {
        var Reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(Text));
        using var Output = new LimitedJsonStream();
        using var Writer = new Utf8JsonWriter(Output, new JsonWriterOptions { Indented = true });
        while (Reader.Read())
        {
            switch (Reader.TokenType)
            {
                case JsonTokenType.StartObject: Writer.WriteStartObject(); break;
                case JsonTokenType.EndObject: Writer.WriteEndObject(); break;
                case JsonTokenType.StartArray: Writer.WriteStartArray(); break;
                case JsonTokenType.EndArray: Writer.WriteEndArray(); break;
                case JsonTokenType.PropertyName: Writer.WritePropertyName(Reader.GetString()!); break;
                case JsonTokenType.String: Writer.WriteStringValue(Reader.GetString()); break;
                case JsonTokenType.Number: Writer.WriteRawValue(Reader.ValueSpan, skipInputValidation: true); break;
                case JsonTokenType.True: Writer.WriteBooleanValue(true); break;
                case JsonTokenType.False: Writer.WriteBooleanValue(false); break;
                case JsonTokenType.Null: Writer.WriteNullValue(); break;
            }
            if (Writer.BytesPending >= 32 * 1024)
            {
                Writer.Flush();
            }
        }
        Writer.Flush();
        return Encoding.UTF8.GetString(Output.GetBuffer(), 0, (int)Output.Length);
    }

    private sealed class LimitedXmlWriter : StringWriter
    {
        public override void Write(char Value)
        {
            CheckLength(1);
            base.Write(Value);
        }

        public override void Write(char[] Buffer, int Index, int Count)
        {
            CheckLength(Count);
            base.Write(Buffer, Index, Count);
        }

        public override void Write(string? Text)
        {
            CheckLength(Text?.Length ?? 0);
            base.Write(Text);
        }

        public override void Write(ReadOnlySpan<char> Buffer)
        {
            CheckLength(Buffer.Length);
            base.Write(Buffer);
        }

        private void CheckLength(int Added)
        {
            if (Added > FormattedLimit - GetStringBuilder().Length)
            {
                throw new IOException("The formatted XML is too large.");
            }
        }
    }

    private sealed class LimitedJsonStream : MemoryStream
    {
        public override void Write(byte[] Buffer, int Offset, int Count)
        {
            CheckLength(Count);
            base.Write(Buffer, Offset, Count);
        }

        public override void Write(ReadOnlySpan<byte> Buffer)
        {
            CheckLength(Buffer.Length);
            base.Write(Buffer);
        }

        private void CheckLength(int Added)
        {
            if (Added > FormattedLimit - Length)
            {
                throw new IOException("The formatted JSON is too large.");
            }
        }
    }
}
