using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SqlWorkbay.App;

internal enum SqlFileEncoding
{
    Utf8,
    Utf8WithBom,
    Utf16LittleEndian,
    Utf16BigEndian,
    Utf32LittleEndian,
    Utf32BigEndian
}

internal sealed record SqlFileReference(string Path, SqlFileEncoding Encoding, string Hash);

internal static class SqlQueryFile
{
    private static readonly (SqlFileEncoding Kind, Encoding Encoding)[] Encodings =
    [
        (SqlFileEncoding.Utf32LittleEndian, new UTF32Encoding(false, true, true)),
        (SqlFileEncoding.Utf32BigEndian, new UTF32Encoding(true, true, true)),
        (SqlFileEncoding.Utf8WithBom, new UTF8Encoding(true, true)),
        (SqlFileEncoding.Utf16LittleEndian, new UnicodeEncoding(false, true, true)),
        (SqlFileEncoding.Utf16BigEndian, new UnicodeEncoding(true, true, true)),
        (SqlFileEncoding.Utf8, new UTF8Encoding(false, true))
    ];

    internal static async Task<(string Sql, SqlFileReference File)> ReadAsync(string path, CancellationToken token)
    {
        byte[] bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        foreach (var (kind, encoding) in Encodings)
        {
            var preamble = encoding.Preamble;
            if (bytes.AsSpan().StartsWith(preamble))
            {
                string sql = encoding.GetString(bytes.AsSpan(preamble.Length));
                return (sql, new SqlFileReference(path, kind, Convert.ToHexString(SHA256.HashData(bytes))));
            }
        }

        throw new InvalidOperationException("The default SQL file encoding is missing.");
    }

    internal static async Task<SqlFileReference> SaveAsync(string path, string sql, SqlFileReference? original,
        CancellationToken token)
    {
        var kind = original?.Encoding ?? SqlFileEncoding.Utf8;
        var encoding = Encodings.First(candidate => candidate.Kind == kind).Encoding;
        byte[] preamble = encoding.GetPreamble();
        byte[] bytes = encoding.GetBytes(sql);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(preamble);
        hash.AppendData(bytes);

        string temporaryPath = Path.Combine(Path.GetDirectoryName(path)!, $".sqlworkbay-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(preamble, token).ConfigureAwait(false);
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            }

            if (original is not null)
            {
                string diskHash;
                await using (var stream = File.OpenRead(path))
                {
                    diskHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
                }
                if (!string.Equals(diskHash, original.Hash, StringComparison.Ordinal))
                {
                    throw new IOException("The SQL file changed on disk. Use Save As to save your edits to another file.");
                }
            }

            token.ThrowIfCancellationRequested();
            if (original is not null || File.Exists(path))
            {
                File.Replace(temporaryPath, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temporaryPath, path);
            }
            return new SqlFileReference(path, kind, Convert.ToHexString(hash.GetHashAndReset()));
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Preserve the original write error.
            }
        }
    }
}
