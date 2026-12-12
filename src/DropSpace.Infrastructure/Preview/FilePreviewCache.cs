using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Preview;
using DropSpace.Infrastructure.Storage;

namespace DropSpace.Infrastructure.Preview;

public sealed class FilePreviewCache(AppStoragePaths paths) : IPreviewCache
{
    internal const long MaximumEntryBytes = 16L * 1024 * 1024;
    internal const long MaximumCacheBytes = 64L * 1024 * 1024;
    internal const int MaximumEntries = 64;
    internal static readonly TimeSpan MaximumAge = TimeSpan.FromDays(1);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _generation;
    private bool _clearPending;

    public long Generation => Interlocked.Read(ref _generation);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    public async Task<PreviewDescriptor?> TryGetAsync(
        Guid itemId,
        int revision,
        PreviewKind kind,
        int page,
        int targetPixelWidth,
        CancellationToken cancellationToken = default)
    {
        var path = GetPath(itemId, revision, kind, page, targetPixelWidth);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_clearPending) return null;
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            ReparseSafePathPolicy.ResolveExistingContainedPath(paths.Root, path);
            if (info.Length > MaximumEntryBytes || DateTime.UtcNow - info.LastWriteTimeUtc > MaximumAge)
            {
                TryDelete(path);
                return null;
            }
            PreviewDescriptor? descriptor;
            // JsonSerializer already buffers both reads and writes.
            await using (var stream = ReparseSafeFileOpen.OpenRead(path, bufferSize: 1))
            {
                if (stream.Length > MaximumEntryBytes) return null;
                descriptor = await JsonSerializer.DeserializeAsync<PreviewDescriptor>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
            }
            // JSON null bypasses non-nullable constructor annotations. Derived cache
            // data must satisfy the collections the UI reads, or be rebuilt from source.
            if (descriptor is null || descriptor.ItemId != itemId || descriptor.Kind != kind || descriptor.Metadata is null)
            {
                TryDelete(path);
                return null;
            }
            return descriptor;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            TryDelete(path);
            return null;
        }
        finally { _gate.Release(); }
    }

    public Task PutAsync(PreviewRequest request, PreviewDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Item.HasExternalSource || descriptor.Bytes?.LongLength > MaximumEntryBytes / 2 ||
            descriptor.Text?.Length > MaximumEntryBytes / 6)
            return Task.CompletedTask;
        // Directory enumeration and metadata operations must not execute on the UI thread.
        return Task.Run(() => PutCoreAsync(request, descriptor, cancellationToken), cancellationToken);
    }

    private async Task PutCoreAsync(PreviewRequest request, PreviewDescriptor descriptor, CancellationToken cancellationToken)
    {
        var path = GetPath(request.Item.Id, request.Item.Revision, descriptor.Kind, request.Page, request.TargetPixelWidth);
        string? temporary = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (descriptor.CacheGeneration != Generation) return;
            if (_clearPending)
            {
                ClearOwnedFiles(cancellationToken);
                _clearPending = false;
            }
            temporary = string.Concat(path, ".", Guid.NewGuid().ToString("N"), ".tmp");
            ReparseSafePathPolicy.PrepareContainedFileDestination(paths.Root, Path.GetRelativePath(paths.Root, path));
            ReparseSafePathPolicy.PrepareContainedFileDestination(paths.Root, Path.GetRelativePath(paths.Root, temporary));
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, descriptor, JsonOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (stream.Length > MaximumEntryBytes) return;
            }
            cancellationToken.ThrowIfCancellationRequested();
            ReparseSafePathPolicy.RevalidatePreparedDestination(paths.Root, temporary);
            ReparseSafePathPolicy.RevalidatePreparedDestination(paths.Root, path);
            File.Move(temporary, path, true);
            temporary = null;
            Trim(cancellationToken);
        }
        finally
        {
            if (temporary is not null) TryDelete(temporary);
            _gate.Release();
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref _generation);
            _clearPending = true;
            ClearOwnedFiles(cancellationToken);
            _clearPending = false;
        }
        finally { _gate.Release(); }
    }, cancellationToken);

    private void Trim(CancellationToken cancellationToken)
    {
        var entries = new List<FileInfo>();
        ReparseSafePathPolicy.ResolveExistingContainedPath(paths.Root, paths.Previews);
        var cutoff = DateTime.UtcNow - MaximumAge;
        foreach (var info in new DirectoryInfo(paths.Previews).EnumerateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsOwnedFileName(info.Name)) continue;
            ReparseSafePathPolicy.ResolveExistingContainedPath(paths.Root, info.FullName);
            if (info.Extension != ".json" || info.Length > MaximumEntryBytes || info.LastWriteTimeUtc < cutoff)
                TryDelete(info.FullName);
            else entries.Add(info);
        }
        long retainedBytes = 0;
        var retainedCount = 0;
        foreach (var entry in entries.OrderByDescending(entry => entry.LastWriteTimeUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++retainedCount > MaximumEntries || retainedBytes + entry.Length > MaximumCacheBytes)
                TryDelete(entry.FullName);
            else retainedBytes += entry.Length;
        }
    }

    private string GetPath(Guid itemId, int revision, PreviewKind kind, int page, int targetPixelWidth)
    {
        var key = $"{itemId:N}|{revision}|{(int)kind}|{page}|{targetPixelWidth}";
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(key), hash);
        return Path.Combine(paths.Previews, string.Concat(Convert.ToHexStringLower(hash), ".json"));
    }

    private void ClearOwnedFiles(CancellationToken token)
    {
        // Directory.Exists also returns false for access denied. Only an absent
        // cache counts as an already completed clear.
        try { ReparseSafePathPolicy.ResolveExistingContainedPath(paths.Root, paths.Previews); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return; }
        foreach (var path in Directory.EnumerateFiles(paths.Previews))
        {
            token.ThrowIfCancellationRequested();
            if (!IsOwnedFileName(Path.GetFileName(path.AsSpan()))) continue;
            // A failed clear must keep the cache invalidated. Best-effort eviction is
            // appropriate for Trim, but swallowing errors here can revive stale entries.
            ReparseSafePathPolicy.ResolveExistingContainedPath(paths.Root, path);
            File.Delete(path);
        }
        ReparseSafePathPolicy.ResolveExistingContainedPath(paths.Root, paths.Previews);
        if (!Directory.EnumerateFileSystemEntries(paths.Previews).Any()) Directory.Delete(paths.Previews);
    }

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    private static bool IsOwnedFileName(ReadOnlySpan<char> name)
    {
        // <64 hex>.json or its <32 hex>.tmp sibling only.
        const int hashLength = 64;
        if (name.Length < hashLength || name[..hashLength].ContainsAnyExcept(HexDigits)) return false;
        var suffix = name[hashLength..];
        if (suffix.SequenceEqual(".json")) return true;
        return suffix.Length == ".json.".Length + 32 + ".tmp".Length &&
            suffix.StartsWith(".json.", StringComparison.Ordinal) && suffix.EndsWith(".tmp", StringComparison.Ordinal) &&
            !suffix.Slice(".json.".Length, 32).ContainsAnyExcept(HexDigits);
    }

    private void TryDelete(string path)
    {
        try
        {
            if (!IsOwnedFileName(Path.GetFileName(path.AsSpan())) || !File.Exists(path)) return;
            ReparseSafePathPolicy.ResolveExistingContainedPath(paths.Root, path);
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidDataException) { }
    }
}
