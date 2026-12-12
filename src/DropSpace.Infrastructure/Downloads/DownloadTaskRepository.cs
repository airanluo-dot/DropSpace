using System.Buffers;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using DropSpace.Core.Downloads;
using DropSpace.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace DropSpace.Infrastructure.Downloads;

/// <summary>Operational task journal, independent of the existing preferences transaction.</summary>
public sealed class DownloadTaskRepository(string root, ILogger<DownloadTaskRepository>? logger = null) : IDownloadTaskRepository
{
    private const int MaximumJournalBytes = 64 * 1024;
    // Keep multilingual paths and URLs in UTF-8 instead of spelling out each
    // character as a six-byte JSON escape. The reader accepts both formats.
    private static readonly JsonSerializerOptions JournalJson = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    public string? RecoveryError { get; private set; }
    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        File.Delete(DownloadStorage.Safe(root, Path.Combine(root, id.ToString("N") + ".json")));
        return Task.CompletedTask;
    }
    public Task UpsertAsync(DownloadTaskSnapshot snapshot, CancellationToken cancellationToken = default) =>
        DownloadStorage.WriteAsync(Path.Combine(root, snapshot.Id.ToString("N") + ".json"), snapshot, cancellationToken, JournalJson, MaximumJournalBytes);

    public async Task<IReadOnlyList<DownloadTaskSnapshot>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        RecoveryError = null;
        var result = new List<DownloadTaskSnapshot>();
        byte[]? buffer = null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path.AsSpan()), "N", out var id)) continue;
                    var candidate = ReparseSafePathPolicy.ResolveExistingContainedPath(root, path);
                    await using var file = ReparseSafeFileOpen.OpenRead(candidate, bufferSize: 1);
                    var length = file.Length;
                    if (length > MaximumJournalBytes) throw new InvalidDataException("Oversized task journal.");
                    buffer ??= ArrayPool<byte>.Shared.Rent(MaximumJournalBytes);
                    await file.ReadExactlyAsync(buffer.AsMemory(0, (int)length), cancellationToken).ConfigureAwait(false);
                    if (file.Length != length) throw new InvalidDataException("Task journal changed during recovery.");
                    var item = ReadSnapshot(buffer, (int)length);
                    if (item?.Id == id && item.Request is { } request && request.TaskId == id && DirectFileRequestFactory.IsStoredUrl(request.Url) &&
                        Path.IsPathFullyQualified(request.OutputDirectory) &&
                        !string.IsNullOrWhiteSpace(request.OutputFileName) &&
                        request.OutputFileName == FileNameSanitizer.Shared.Sanitize(request.OutputFileName) &&
                        Enum.IsDefined(item.State) &&
                        Path.GetDirectoryName(item.OutputPath) is { } parent && DownloadStorage.SameDirectory(parent, request.OutputDirectory))
                        result.Add(item);
                    else { RecoveryError = "InvalidJournal"; logger?.LogWarning("Download journal rejected: invalid task identity or directory."); }
                }
                catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
                { RecoveryError = error.GetType().Name; logger?.LogWarning("Download journal recovery skipped an entry: {Reason}", error.GetType().Name); }
            }
        }
        catch (DirectoryNotFoundException) { /* A new installation has no task journal yet. */ }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { RecoveryError = error.GetType().Name; logger?.LogWarning("Download journal enumeration stopped: {Reason}; recovered {Count} entries", error.GetType().Name, result.Count); }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        return result;
    }

    private static DownloadTaskSnapshot? ReadSnapshot(byte[] bytes, int length)
    {
        // The journal writer emits a UTF-8 object without a BOM. Preserve the
        // previous reader's BOM detection for files from earlier installations.
        if (length > 0 && bytes[0] == (byte)'{')
            return JsonSerializer.Deserialize<DownloadTaskSnapshot>(bytes.AsSpan(0, length));

        using var reader = new StreamReader(new MemoryStream(bytes, 0, length, writable: false));
        return JsonSerializer.Deserialize<DownloadTaskSnapshot>(reader.ReadToEnd());
    }
}
