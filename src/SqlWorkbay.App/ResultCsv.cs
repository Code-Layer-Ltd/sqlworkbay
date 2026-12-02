using System.IO;
using System.Text;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal static class ResultCsv
{
    internal static async Task ExportAsync(string path, ResultView result, IReadOnlyList<ResultRow> firstPage,
        CancellationToken cancellationToken)
    {
        string temporaryPath = Path.Combine(Path.GetDirectoryName(path)!, $".sqlworkbay-{Guid.NewGuid():N}.csv.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)) { NewLine = "\r\n" })
            {
                var line = new StringBuilder();
                foreach (string column in result.Columns)
                {
                    AppendField(line, column);
                    line.Append(',');
                }
                line.Length--;
                await writer.WriteLineAsync(line, cancellationToken).ConfigureAwait(false);

                long rowIndex = 0;
                for (int page = 0; page < result.PageCount; page++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rows = page == 0 ? firstPage : result.Pages.ReadPage(page).Rows;
                    foreach (var original in rows)
                    {
                        var row = result.GetStoredRow(original, rowIndex++);
                        line.Clear();
                        for (int index = 0; index < result.Columns.Count; index++)
                        {
                            AppendField(line, row[index]);
                            line.Append(',');
                        }
                        line.Length--;
                        await writer.WriteLineAsync(line, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Preserve the export error.
            }
        }
    }

    private static void AppendField(StringBuilder line, string? value)
    {
        if (value is null)
        {
            return;
        }
        if (value.Length == 0 || value.AsSpan().ContainsAny(',', '"', '\r') || value.Contains('\n'))
        {
            line.Append('"').Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }
        else
        {
            line.Append(value);
        }
    }
}
