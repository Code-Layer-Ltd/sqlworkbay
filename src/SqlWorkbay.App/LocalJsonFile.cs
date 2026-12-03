using System.IO;
using System.Text.Json;

namespace SqlWorkbay.App;

internal sealed class LocalJsonFile<T>(string Path, JsonSerializerOptions? Options = null, int SizeLimit = 64 * 1024) where T : class
{
    private static readonly JsonSerializerOptions DefaultOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal async Task<FileStream> AcquireWriteLeaseAsync(CancellationToken Token)
    {
        using var Timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Timeout.CancelAfter(TimeSpan.FromSeconds(4));
        while (true)
        {
            Token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(Path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException Error) when (Error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
            {
                try
                {
                    await Task.Delay(35, Timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!Token.IsCancellationRequested)
                {
                    throw new IOException("Another window is writing this file.", Error);
                }
            }
        }
    }

    internal T? Load()
    {
        try
        {
            using var Stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (Stream.Length > SizeLimit)
            {
                throw new JsonException("The settings file is too large.");
            }

            return JsonSerializer.Deserialize<T>(Stream, Options ?? DefaultOptions)
                ?? throw new JsonException("The settings file must contain an object.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal async Task SaveAsync(T Settings, CancellationToken Token)
    {
        // Replace the target only after a complete write in the same directory.
        string TemporaryPath = $"{Path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var Stream = new FileStream(TemporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(Stream, Settings, Options ?? DefaultOptions, Token)
                    .ConfigureAwait(false);
            }
            for (int Attempt = 0; ; Attempt++)
            {
                Token.ThrowIfCancellationRequested();
                try
                {
                    File.Move(TemporaryPath, Path, overwrite: true);
                    break;
                }
                catch (Exception Error) when (Attempt < 3 && IsWindowsFileInUse(Error))
                {
                    // Windows can reject replacement briefly while another handle has the old file open.
                    await Task.Delay(TimeSpan.FromMilliseconds(20 * (Attempt + 1)), Token).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                File.Delete(TemporaryPath);
            }
            catch (Exception ExceptionValue) when (ExceptionValue is IOException or UnauthorizedAccessException)
            {
                // Preserve the original write error.
            }
        }
    }

    private static bool IsWindowsFileInUse(Exception Error) => OperatingSystem.IsWindows() &&
        Error.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070020) or unchecked((int)0x80070021);
}
