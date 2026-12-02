using System.IO;
using System.Text.Json;

namespace SqlWorkbay.App;

internal sealed class LocalJsonFile<T>(string path, JsonSerializerOptions? options = null, int sizeLimit = 64 * 1024) where T : class
{
    private static readonly JsonSerializerOptions DefaultOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal T? Load()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > sizeLimit)
            {
                throw new JsonException("The settings file is too large.");
            }

            return JsonSerializer.Deserialize<T>(stream, options ?? DefaultOptions)
                ?? throw new JsonException("The settings file must contain an object.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal async Task SaveAsync(T settings, CancellationToken cancellationToken)
    {
        // Replace the target only after a complete write in the same directory.
        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, settings, options ?? DefaultOptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            for (int attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temporaryPath, path, overwrite: true);
                    break;
                }
                catch (Exception exception) when (attempt < 3 && IsWindowsFileInUse(exception))
                {
                    // Windows can reject replacement briefly while another handle has the old file open.
                    await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
                }
            }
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

    private static bool IsWindowsFileInUse(Exception exception) => OperatingSystem.IsWindows() &&
        exception.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070020) or unchecked((int)0x80070021);
}
