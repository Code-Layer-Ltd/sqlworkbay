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

    internal static async Task<(string Sql, SqlFileReference File)> ReadAsync(string Path, CancellationToken Token)
    {
        byte[] Bytes = await File.ReadAllBytesAsync(Path, Token).ConfigureAwait(false);
        foreach (var (Kind, Encoding) in Encodings)
        {
            var Preamble = Encoding.Preamble;
            if (Bytes.AsSpan().StartsWith(Preamble))
            {
                string Sql = Encoding.GetString(Bytes.AsSpan(Preamble.Length));
                return (Sql, new SqlFileReference(Path, Kind, Convert.ToHexString(SHA256.HashData(Bytes))));
            }
        }

        throw new InvalidOperationException("The default SQL file encoding is missing.");
    }

    internal static async Task<SqlFileReference> SaveAsync(string FilePath, string Sql, SqlFileReference? Original,
        CancellationToken Token)
    {
        var Kind = Original?.Encoding ?? SqlFileEncoding.Utf8;
        var Encoding = Encodings.First(Candidate => Candidate.Kind == Kind).Encoding;
        byte[] Preamble = Encoding.GetPreamble();
        byte[] Bytes = Encoding.GetBytes(Sql);
        using var Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Hash.AppendData(Preamble);
        Hash.AppendData(Bytes);

        string TemporaryPath = Path.Combine(Path.GetDirectoryName(FilePath)!, $".sqlworkbay-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var Stream = new FileStream(TemporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous))
            {
                await Stream.WriteAsync(Preamble, Token).ConfigureAwait(false);
                await Stream.WriteAsync(Bytes, Token).ConfigureAwait(false);
            }

            if (Original is not null)
            {
                string DiskHash;
                await using (var Stream = File.OpenRead(FilePath))
                {
                    DiskHash = Convert.ToHexString(await SHA256.HashDataAsync(Stream, Token).ConfigureAwait(false));
                }
                if (!string.Equals(DiskHash, Original.Hash, StringComparison.Ordinal))
                {
                    throw new IOException("The query file changed on disk. Use Save As to save your edits to another file.");
                }
            }

            Token.ThrowIfCancellationRequested();
            if (Original is not null || File.Exists(FilePath))
            {
                File.Replace(TemporaryPath, FilePath, destinationBackupFileName: null);
            }
            else
            {
                File.Move(TemporaryPath, FilePath);
            }
            return new SqlFileReference(FilePath, Kind, Convert.ToHexString(Hash.GetHashAndReset()));
        }
        finally
        {
            try
            {
                File.Delete(TemporaryPath);
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException)
            {
                // Preserve the original write error.
            }
        }
    }
}
