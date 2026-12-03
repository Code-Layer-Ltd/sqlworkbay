using System.Globalization;
using System.IO;
using System.Text;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal static class ResultCsv
{
    internal static async Task ExportAsync(string FilePath, ResultView Result, IReadOnlyList<ResultRow> FirstPage,
        CancellationToken Token, bool SpreadsheetSafe = false)
    {
        string TemporaryPath = Path.Combine(Path.GetDirectoryName(FilePath)!, $".sqlworkbay-{Guid.NewGuid():N}.csv.tmp");
        try
        {
            await using (var Stream = new FileStream(TemporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var Writer = new StreamWriter(Stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)) { NewLine = "\r\n" })
            {
                var Line = new StringBuilder();
                foreach (string Column in Result.Columns)
                {
                    AppendField(Line, Column, SpreadsheetSafe);
                    Line.Append(',');
                }
                Line.Length--;
                await Writer.WriteLineAsync(Line, Token).ConfigureAwait(false);

                long RowIndex = 0;
                for (int Page = 0; Page < Result.PageCount; Page++)
                {
                    Token.ThrowIfCancellationRequested();
                    var Rows = Page == 0 ? FirstPage : Result.Pages.ReadPage(Page).Rows;
                    foreach (var Original in Rows)
                    {
                        var Row = Result.GetStoredRow(Original, RowIndex++);
                        Line.Clear();
                        for (int Index = 0; Index < Result.Columns.Count; Index++)
                        {
                            AppendField(Line, Row[Index], SpreadsheetSafe);
                            Line.Append(',');
                        }
                        Line.Length--;
                        await Writer.WriteLineAsync(Line, Token).ConfigureAwait(false);
                    }
                }
            }
            Token.ThrowIfCancellationRequested();
            File.Move(TemporaryPath, FilePath, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(TemporaryPath);
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException)
            {
                // Preserve the export error.
            }
        }
    }

    private static void AppendField(StringBuilder Line, string? Value, bool SpreadsheetSafe)
    {
        if (Value is null)
        {
            return;
        }
        var Start = Value.AsSpan().TrimStart();
        if (SpreadsheetSafe && Value.Length > 0 && (char.IsControl(Value[0]) ||
            (!Start.IsEmpty && (Start[0] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠' ||
                char.GetUnicodeCategory(Start[0]) is UnicodeCategory.Control or UnicodeCategory.Format))))
        {
            Value = "'" + Value;
        }
        if (Value.Length == 0 || Value.AsSpan().ContainsAny(',', '"', '\r') || Value.Contains('\n'))
        {
            Line.Append('"').Append(Value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }
        else
        {
            Line.Append(Value);
        }
    }
}
