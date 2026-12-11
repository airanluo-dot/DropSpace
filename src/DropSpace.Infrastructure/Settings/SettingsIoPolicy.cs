using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DropSpace.Infrastructure.Settings;

public static class SettingsIoPolicy
{
    public const long MaximumSettingsBytes = 1_048_576;
    public const int MaximumReadAttempts = 3;
    public const int ReadBufferBytes = 16 * 1024;
    public const int RetryDelayMilliseconds = 40;
    public const int MaximumQuarantineFiles = 20;

    public static async Task<byte[]> ReadBoundedAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Exception? lastException = null;

        for (var attempt = 0; attempt < MaximumReadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!File.Exists(path))
                {
                    return [];
                }

                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    ReadBufferBytes,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var length = stream.Length;
                if (length > MaximumSettingsBytes)
                    throw new JsonException("settings.json exceeds the supported size limit.");

                // Read at most the admitted length. A concurrent truncate/grow
                // uses the existing finite read retry instead of an unbounded copy.
                var bytes = new byte[(int)length];
                await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                if (stream.Length != length) throw new IOException("settings.json changed while being read.");
                return bytes;
            }
            catch (IOException exception) when (attempt + 1 < MaximumReadAttempts)
            {
                lastException = exception;
            }
            catch (UnauthorizedAccessException exception) when (attempt + 1 < MaximumReadAttempts)
            {
                lastException = exception;
            }

            await Task.Delay(
                    TimeSpan.FromMilliseconds(RetryDelayMilliseconds * (attempt + 1)),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        throw lastException ?? new IOException("The settings file could not be read.");
    }

    internal static async ValueTask<bool> ContentMatchesAsync(
        string path, ReadOnlyMemory<byte> validated, CancellationToken cancellationToken)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (RandomAccess.GetLength(handle) != validated.Length) return false;
            var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(validated.Length, ReadBufferBytes));
            try
            {
                var offset = 0;
                while (offset < validated.Length)
                {
                    var count = Math.Min(buffer.Length, validated.Length - offset);
                    var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, count), offset, cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0 || !buffer.AsSpan(0, read).SequenceEqual(validated.Span.Slice(offset, read))) return false;
                    offset += read;
                }
                return RandomAccess.GetLength(handle) == validated.Length;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // This is a reuse check only. The standard reader owns error handling.
            return false;
        }
    }

    public static void TryDeleteTemporary(string path, ILogger logger)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException exception)
        {
            logger.LogDebug(exception, "A settings temporary file could not be removed.");
        }
        catch (UnauthorizedAccessException exception)
        {
            logger.LogDebug(exception, "A settings temporary file could not be removed.");
        }
    }

    public static void TrimQuarantine(string directory, ILogger logger)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            var stale = Directory.EnumerateFiles(directory, "settings-*.json", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(MaximumQuarantineFiles)
                .ToArray();
            foreach (var file in stale)
            {
                TryDeleteTemporary(file.FullName, logger);
            }
        }
        catch (IOException exception)
        {
            logger.LogDebug(exception, "Settings quarantine cleanup was deferred.");
        }
        catch (UnauthorizedAccessException exception)
        {
            logger.LogDebug(exception, "Settings quarantine cleanup was deferred.");
        }
    }
}
