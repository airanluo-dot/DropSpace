using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;

namespace DropSpace.Infrastructure.Storage;

public sealed class FilePayloadStore : IPayloadStore
{
    // A segment is bounded so recovery never needs to rewrite an unbounded file. The
    // journal itself is intentionally not capped: an owned delete obligation is retained
    // until the file is gone or an operator repairs the storage state.
    private const int DeferredDeleteSegmentEntries = 1_024;
    private readonly AppStoragePaths paths;
    private readonly object _deferredDeleteGate = new();
    private readonly string _deferredDeletePath;

    public FilePayloadStore(AppStoragePaths paths)
    {
        this.paths = paths;
        _deferredDeletePath = Path.Combine(paths.Data, "payload-delete.queue");
        TryDrainDeferredDeletes();
    }
    public Task<PayloadRecord> WriteAsync(
        string kind,
        Stream source,
        long maximumBytes,
        CancellationToken cancellationToken = default) =>
        WriteFileAsync(kind, null, source, maximumBytes, cancellationToken);

    public Task<PayloadRecord> WriteFileAsync(
        string kind,
        string? extension,
        Stream source,
        long maximumBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(source);
        return WriteCoreAsync(kind, extension, source, null, maximumBytes, cancellationToken);
    }

    public Task<PayloadRecord> WriteClipboardImageAsync(
        ClipboardImageSnapshot image,
        long maximumBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        return WriteCoreAsync("images", ".png", null, image, maximumBytes, cancellationToken);
    }

    private async Task<PayloadRecord> WriteCoreAsync(
        string kind, string? extension, Stream? source, ClipboardImageSnapshot? image,
        long maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);

        cancellationToken.ThrowIfCancellationRequested();
        if (image is not null && image.Bytes.Length > maximumBytes)
            throw new InvalidDataException($"Payload exceeded the {maximumBytes} byte limit.");
        TryDrainDeferredDeletes();
        var id = Guid.NewGuid();
        var storedExtension = string.IsNullOrWhiteSpace(extension)
            ? string.Equals(kind, "images", StringComparison.OrdinalIgnoreCase) ? ".png" : ".txt"
            : extension;
        var relativePath = PayloadPathPolicy.CreateRelativePath(kind, id, storedExtension);
        var destinationPath = ReparseSafePathPolicy.PrepareContainedFileDestination(paths.Payloads, relativePath);

        var temporaryPath = string.Concat(destinationPath, ".", Guid.NewGuid().ToString("N"), ".tmp");
        var created = false;
        try
        {
            long total;
            string hash;
            await using (var destination = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 1, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                created = true;
                if (image is not null)
                {
                    total = image.Bytes.Length;
                    hash = image.Fingerprint;
                    await destination.WriteAsync(image.Bytes, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    (total, hash) = await CopyAndHashAsync(source!, destination, maximumBytes, cancellationToken).ConfigureAwait(false);
                }
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            ReparseSafePathPolicy.RevalidatePreparedDestination(paths.Payloads, destinationPath);
            File.Move(temporaryPath, destinationPath);
            return new PayloadRecord(id, kind, relativePath, total, hash, DateTimeOffset.UtcNow, 1);
        }
        catch
        {
            // A failed non-overwriting rename does not grant ownership of an
            // existing destination. Only the temporary file was created here.
            if (created) TryDelete(temporaryPath);
            throw;
        }
    }

    private static async Task<(long Length, string Hash)> CopyAndHashAsync(
        Stream source, Stream destination, long maximumBytes, CancellationToken cancellationToken)
    {
        // Keep write-through durability while avoiding an OS flush per small
        // provider read. Size the rented block to the known input when possible.
        const int maximumBlock = 1024 * 1024;
        var block = source is FileStream or MemoryStream && source.CanSeek
            ? (int)Math.Clamp(source.Length - source.Position, 4096L, maximumBlock)
            : 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(block);
        try
        {
            long total = 0;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (true)
            {
                var remaining = maximumBytes - total;
                var count = remaining < buffer.Length ? (int)remaining + 1 : buffer.Length;
                var read = await source.ReadAtLeastAsync(buffer.AsMemory(0, count), count,
                    throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                if (read > remaining) throw new InvalidDataException($"Payload exceeded the {maximumBytes} byte limit.");
                if (read == 0) break;
                total += read;
                hasher.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                if (read < count) break;
            }
            return (total, Convert.ToHexStringLower(hasher.GetHashAndReset()));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public Task<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stream stream = new FileStream(
            ResolvePath(relativePath),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult(stream);
    }

    public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ResolvePath(relativePath);
        try { DeleteFileIfPresent(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            QueueDeferredDelete(relativePath);
            throw;
        }

        TryDrainDeferredDeletes();
        return Task.CompletedTask;
    }

    public Task DeleteQueuedAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The database already owns this obligation. Do not scan or append to
        // the separate journal for uncommitted payloads on every outbox entry.
        DeleteFileIfPresent(ResolvePath(relativePath));
        return Task.CompletedTask;
    }

    private static void DeleteFileIfPresent(string path)
    {
        // File.Exists also returns false on access failure or for a directory.
        // Only a missing file (already a no-op) or missing parent is success.
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
    }

    public async Task ExportAsync(
        string relativePath,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var sourcePath = ResolvePath(relativePath);
        var fullDestinationPath = Path.GetFullPath(destinationPath);
        var temporaryPath = string.Concat(fullDestinationPath, ".", Guid.NewGuid().ToString("N"), ".tmp");
        try
        {
            await using (var source = new FileStream(
                             sourcePath,
                             FileMode.Open,
                             FileAccess.Read,
                             FileShare.Read,
                             81_920,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var destination = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             81_920,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, fullDestinationPath, true);
        }
        catch
        {
            TryDelete(temporaryPath);
            throw;
        }
    }

    public string ResolvePath(string relativePath) =>
        ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(paths.Payloads, relativePath);

    private void QueueDeferredDelete(string relativePath)
    {
        lock (_deferredDeleteGate)
        {
            try
            {
                paths.EnsureCreated();
                // Failed deletes are appended to a bounded segment and flushed before
                // the caller is told that deletion failed. Duplicates are harmless and
                // are coalesced during recovery; avoiding a whole-journal rewrite here
                // keeps the failure path bounded even when the backlog is large.
                var segment = GetAppendSegmentPath();
                var bytes = Encoding.UTF8.GetBytes(string.Concat(relativePath, Environment.NewLine));
                using var stream = new FileStream(
                    segment,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.Read,
                    4_096,
                    FileOptions.WriteThrough);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Returning from here would lose the only durable cleanup obligation. Surface
                // the journal failure so the caller can keep the item in a retryable state.
                throw new IOException("The owned payload delete journal could not be persisted.", exception);
            }
        }
    }

    private void TryDrainDeferredDeletes()
    {
        lock (_deferredDeleteGate)
        {
            try
            {
                var journals = EnumerateJournalPaths().ToArray();
                if (journals.Length == 0) return;
                var remaining = new List<string>();
                foreach (var relativePath in journals.SelectMany(File.ReadLines)
                             .Where(line => !string.IsNullOrWhiteSpace(line))
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var path = ResolvePath(relativePath);
                        DeleteFileIfPresent(path);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        remaining.Add(relativePath);
                    }
                    catch (Exception exception) when (exception is InvalidDataException or ArgumentException)
                    {
                        // A malformed journal line is not an owned path and must never be
                        // retried as if it were. Valid owned obligations remain durable.
                        System.Diagnostics.Debug.WriteLine($"Discarded malformed payload delete journal entry: {exception.GetType().Name}");
                    }
                }
                RewriteDeferredDeleteJournal(journals, remaining);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Payload delete journal drain deferred: {exception.GetType().Name}");
            }
        }
    }

    private void RewriteDeferredDeleteJournal(string[] oldJournalPaths, List<string> entries)
    {
        paths.EnsureCreated();
        if (entries.Count == 0)
        {
            foreach (var path in oldJournalPaths) TryDelete(path);
            return;
        }

        var generation = Guid.NewGuid().ToString("N");
        var segmentPaths = new string[(entries.Count - 1) / DeferredDeleteSegmentEntries + 1];
        var temporaryPaths = new List<string>(segmentPaths.Length);
        try
        {
            for (var index = 0; index < segmentPaths.Length; index++)
            {
                segmentPaths[index] = GetCompactionSegmentPath(generation, index);
                var temporary = string.Concat(segmentPaths[index], ".", Guid.NewGuid().ToString("N"), ".tmp");
                temporaryPaths.Add(temporary);
                using var stream = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    4_096,
                    FileOptions.WriteThrough);
                using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 4_096, leaveOpen: true);
                var first = index * DeferredDeleteSegmentEntries;
                var count = Math.Min(DeferredDeleteSegmentEntries, entries.Count - first);
                for (var offset = 0; offset < count; offset++)
                    writer.WriteLine(entries[first + offset]);

                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            // Publish each complete segment under a fresh generation before removing any
            // old segment. A crash at any point therefore leaves either the old complete
            // journal or a complete replacement (or both); recovery reads the union and
            // coalesces duplicates.
            for (var index = 0; index < segmentPaths.Length; index++)
            {
                File.Move(temporaryPaths[index], segmentPaths[index]);
            }

            foreach (var oldPath in oldJournalPaths)
            {
                TryDelete(oldPath);
            }
        }
        finally
        {
            foreach (var temporary in temporaryPaths) TryDelete(temporary);
        }
    }

    private IEnumerable<string> EnumerateJournalPaths()
    {
        if (File.Exists(_deferredDeletePath))
        {
            yield return _deferredDeletePath;
        }

        if (!Directory.Exists(paths.Data)) yield break;
        foreach (var path in Directory.EnumerateFiles(paths.Data, "payload-delete.queue.*", SearchOption.TopDirectoryOnly)
                     .Where(path => IsSegmentPath(path))
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            yield return path;
        }
    }

    private string GetSegmentPath(int index) =>
        string.Concat(_deferredDeletePath, ".", index.ToString("D8", System.Globalization.CultureInfo.InvariantCulture));

    private string GetAppendSegmentPath()
    {
        var current = EnumerateJournalPaths().LastOrDefault(IsAppendSegmentPath);
        if (current is null)
        {
            return GetSegmentPath(0);
        }

        var count = File.ReadLines(current).Count();
        if (count < DeferredDeleteSegmentEntries && EndsWithLineBreak(current))
        {
            return current;
        }

        var index = int.Parse(Path.GetFileName(current)[^8..], System.Globalization.CultureInfo.InvariantCulture);
        return GetSegmentPath(checked(index + 1));
    }

    private static bool EndsWithLineBreak(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length == 0) return true;
        stream.Position = stream.Length - 1;
        return stream.ReadByte() is '\n' or '\r';
    }

    private string GetCompactionSegmentPath(string generation, int index) =>
        string.Concat(_deferredDeletePath, ".", generation, ".", index.ToString("D8", System.Globalization.CultureInfo.InvariantCulture));

    private static bool IsSegmentPath(string path)
    {
        var name = Path.GetFileName(path);
        var suffix = name.Split('.').LastOrDefault();
        return name.StartsWith("payload-delete.queue.", StringComparison.Ordinal) &&
            suffix is { Length: 8 } && suffix.All(static character => character is >= '0' and <= '9');
    }

    private static bool IsAppendSegmentPath(string path) =>
        IsSegmentPath(path) && Path.GetFileName(path).Length == "payload-delete.queue.".Length + 8;

    private static void TryDelete(string path)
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
            System.Diagnostics.Debug.WriteLine(exception.GetType().Name);
        }
        catch (UnauthorizedAccessException exception)
        {
            System.Diagnostics.Debug.WriteLine(exception.GetType().Name);
        }
    }
}
