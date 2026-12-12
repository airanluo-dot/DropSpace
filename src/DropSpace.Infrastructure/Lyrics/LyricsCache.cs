using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using DropSpace.Core.Lyrics;
using DropSpace.Infrastructure.Storage;

namespace DropSpace.Infrastructure.Lyrics;

/// <summary>
/// The single, app-owned persistent store for provider documents and generated translations.
/// Entries are derived data. The directory must never be a model or user-LRC directory.
/// </summary>
public sealed class LyricsCache
{
    public const long DefaultMaximumBytes = 1_000_000_000;
    public const long MinimumMaximumBytes = 0;
    public const long MaximumMaximumBytes = 10_000_000_000;
    private const long MinimumFreeSpace = 16L * 1024 * 1024;
    private const int MaximumDocumentBytes = 4 * 1024 * 1024;
    private const string Extension = ".lyrics-cache";
    private sealed class RootState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long Generation;
        public long ExecutionGeneration;
        public long LastClearGeneration;
        public long MaximumBytes = -1;
        public readonly object PolicyGate = new();
    }
    private static readonly ConcurrentDictionary<string, RootState> Roots = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // A missing or null Lines collection must be rejected before invoking
        // the LyricsDocument constructor, which derives quality from its count.
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };
    private readonly string _root;
    private readonly Func<long> _quota;
    private readonly RootState _state;
    private readonly SemaphoreSlim _gate;

    public LyricsCache(string root, Func<long>? quota = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _quota = quota ?? (() => DefaultMaximumBytes);
        _state = Roots.GetOrAdd(_root, _ => new());
        _gate = _state.Gate;
    }

    public long Generation => Interlocked.Read(ref _state.Generation);
    public long ExecutionGeneration => Interlocked.Read(ref _state.ExecutionGeneration);
    public bool AllowsExecution(long generation) => generation >= Interlocked.Read(ref _state.LastClearGeneration);

    /// <summary>Publish persistence policy synchronously without scanning or deleting files.
    /// Disabling invalidates in-flight cache reads/writes for every store sharing this root;
    /// live translation execution remains valid.</summary>
    public void SetMaximumBytesPolicy(long bytes)
    {
        lock (_state.PolicyGate)
        {
            var wasEnabled = CurrentQuota() > 0;
            var maximum = Math.Clamp(bytes, MinimumMaximumBytes, MaximumMaximumBytes);
            Interlocked.Exchange(ref _state.MaximumBytes, maximum);
            if (wasEnabled != (maximum > 0)) Interlocked.Increment(ref _state.Generation);
        }
    }

    public Task SetMaximumBytesAsync(long bytes, CancellationToken token = default)
    {
        SetMaximumBytesPolicy(bytes);
        return TrimToCurrentQuotaAsync(token);
    }

    // A queued maintenance request must inspect the latest policy, rather than reapply
    // the quota from an old settings snapshot and accidentally turn caching back on.
    public Task TrimToCurrentQuotaAsync(CancellationToken token = default)
    {
        // Directory scans and eviction are synchronous filesystem work. Never run them
        // on the settings/UI caller, even when the semaphore is immediately available.
        return Task.Run(async () =>
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                while (true)
                {
                    var quota = CurrentQuota();
                    if (quota == 0 || !Directory.Exists(_root)) break;
                    var retainedBytes = Trim(quota, token);
                    var latestQuota = CurrentQuota();
                    if (latestQuota == 0 || retainedBytes <= latestQuota) break;
                }
            }
            finally { _gate.Release(); }
        }, token);
    }

    private long CurrentQuota()
    {
        var configured = Interlocked.Read(ref _state.MaximumBytes);
        return configured < 0 ? Math.Clamp(_quota(), MinimumMaximumBytes, MaximumMaximumBytes) : configured;
    }

    public async Task<LyricsDocument?> ReadDocumentAsync(string identity, CancellationToken token)
    {
        var payload = await ReadBytesAsync("source", identity, MaximumDocumentBytes, token).ConfigureAwait(false);
        if (payload is null) return null;
        try
        {
            var document = JsonSerializer.Deserialize<LyricsDocument>(payload, Json);
            return IsValidDocument(document) ? document : null;
        }
        catch (JsonException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    public Task WriteDocumentAsync(string identity, LyricsDocument document, long generation, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(document);
        return WriteBytesAsync("source", identity, JsonSerializer.SerializeToUtf8Bytes(document, Json),
            MaximumDocumentBytes, generation, token);
    }

    internal async Task<string?> ReadAsync(string category, string identity, int maximumBytes, CancellationToken token)
    {
        var bytes = await ReadBytesAsync(category, identity, maximumBytes, token).ConfigureAwait(false);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    private async Task<byte[]?> ReadBytesAsync(string category, string identity, int maximumBytes, CancellationToken token)
    {
        if (CurrentQuota() == 0) return null;
        var generation = Generation;
        var path = EntryPath(category, identity);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (CurrentQuota() == 0 || generation != Generation || !File.Exists(path)) return null;
            ReparseSafePathPolicy.ResolveExistingContainedPath(_root, path);
            byte[] payload;
            await using (var file = ReparseSafeFileOpen.OpenRead(path, bufferSize: 1))
            {
                var length = file.Length;
                if (length <= 0 || length > maximumBytes) return null;
                payload = GC.AllocateUninitializedArray<byte>((int)length);
                await file.ReadExactlyAsync(payload, token).ConfigureAwait(false);
                // Reject concurrent changes and malformed data, including bytes
                // in unknown JSON fields a deserializer could otherwise skip.
                if (file.Length != length || !Utf8.IsValid(payload)) return null;
            }
            // Optional filesystem metadata must not hold up synchronous policy publication.
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            lock (_state.PolicyGate)
                return CurrentQuota() == 0 || generation != Generation ? null : payload;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { return null; }
        finally { _gate.Release(); }
    }

    internal Task WriteAsync(string category, string identity, string payload, int maximumBytes, long generation,
        CancellationToken token, Func<bool>? isCurrent = null) =>
        WriteBytesAsync(category, identity, Encoding.UTF8.GetBytes(payload), maximumBytes, generation, token, isCurrent);

    private async Task WriteBytesAsync(string category, string identity, byte[] bytes, int maximumBytes, long generation,
        CancellationToken token, Func<bool>? isCurrent = null)
    {
        if (bytes.Length > maximumBytes) throw new InvalidDataException("Lyrics cache entry exceeds its bounded size.");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (CurrentQuota() == 0 || generation != Generation || isCurrent?.Invoke() == false || bytes.LongLength > CurrentQuota()) return;
            if (!HasSafeFreeSpace(bytes.LongLength)) return;
            var final = EntryPath(category, identity);
            Directory.CreateDirectory(_root);
            temporary = ReparseSafePathPolicy.PrepareContainedFileDestination(_root,
                Path.GetFileName(final) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (CurrentQuota() == 0 || generation != Generation) return;
            // Reclaim the complete post-replacement budget before publishing. If an
            // old entry cannot be evicted, the new entry must not increase disk usage.
            // Recheck at publication, after potentially slow quota scans and file writes.
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var quota = CurrentQuota();
                if (quota == 0 || generation != Generation || isCurrent?.Invoke() == false || bytes.LongLength > quota) return;
                // The filesystem gate owns eviction; policy changes remain immediately
                // available while scanning/deleting. Retry if the quota shrank meanwhile.
                var retainedBytes = Trim(quota - bytes.LongLength, token, final, temporary);
                ReparseSafePathPolicy.RevalidatePreparedDestination(_root, final);
                token.ThrowIfCancellationRequested();
                lock (_state.PolicyGate)
                {
                    quota = CurrentQuota();
                    if (quota == 0 || generation != Generation || isCurrent?.Invoke() == false || bytes.LongLength > quota) return;
                    if (retainedBytes > quota - bytes.LongLength) continue;
                    // Only the atomic publication shares the policy fence. Disable/clear
                    // cannot return before this already-admitted publication finishes.
                    File.Move(temporary, final, true);
                    temporary = null;
                    break;
                }
            }
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            _gate.Release();
        }
    }

    public async Task ClearAsync(CancellationToken token)
    {
        RetireForClear(); // Fence writers and inference before waiting for one already in progress.
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            DeleteEntries(token);
        }
        finally { _gate.Release(); }
    }

    public void Clear()
    {
        RetireForClear();
        _gate.Wait();
        try
        {
            DeleteEntries(CancellationToken.None);
        }
        finally { _gate.Release(); }
    }

    private void RetireForClear()
    {
        lock (_state.PolicyGate)
        {
            Interlocked.Increment(ref _state.ExecutionGeneration);
            Interlocked.Exchange(ref _state.LastClearGeneration, Interlocked.Increment(ref _state.Generation));
        }
    }

    private string EntryPath(string category, string identity)
    {
        if (category is not ("source" or "ai")) throw new ArgumentException("Unknown lyrics cache category.", nameof(category));
        ArgumentNullException.ThrowIfNull(identity);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(category + "\n" + identity)));
        return Path.Combine(_root, category + "-" + hash + Extension);
    }

    private readonly record struct CacheEntry(string Name, long Length, DateTimeOffset Modified, bool Temporary);

    private IEnumerable<CacheEntry> Entries()
    {
        if (File.GetAttributes(_root).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Lyrics cache must not traverse a reparse point.");

        // The Windows directory listing already includes size and last-write time.
        // Inspect owned entries and abandoned temporary files in the same pass.
        return new FileSystemEnumerable<CacheEntry>(_root, static (ref FileSystemEntry file) =>
        {
            var name = file.FileName.ToString();
            return name.EndsWith(Extension, StringComparison.Ordinal)
                ? new(name, file.Length, file.LastWriteTimeUtc, false) : new(name, 0, default, true);
        }, new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint })
        {
            ShouldIncludePredicate = static (ref FileSystemEntry file) =>
                !file.IsDirectory && (IsOwnedName(file.FileName) || IsTemporaryName(file.FileName)),
        };
    }

    private static bool IsTemporaryName(ReadOnlySpan<char> name)
    {
        const int suffixLength = 1 + 32 + 4;
        return name.Length > suffixLength && name[^suffixLength] == '.' &&
            name.EndsWith(".tmp", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            Guid.TryParseExact(name.Slice(name.Length - 36, 32), "N", out _) && IsOwnedName(name[..^suffixLength]);
    }

    private static bool IsOwnedName(ReadOnlySpan<char> name)
    {
        var separator = name.IndexOf('-');
        return separator > 0 && separator + 1 + 64 + Extension.Length == name.Length &&
            name[..separator] is "source" or "ai" && name.EndsWith(Extension, StringComparison.Ordinal) &&
            !name.Slice(separator + 1, 64).ContainsAnyExcept("0123456789ABCDEFabcdef");
    }

    private void DeleteEntries(CancellationToken token)
    {
        if (!Directory.Exists(_root)) return;
        foreach (var entry in Entries())
        {
            token.ThrowIfCancellationRequested();
            File.Delete(ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(_root, entry.Name));
        }
    }

    private long Trim(long quota, CancellationToken token, string? replacing = null, string? preserveTemporary = null)
    {
        var replacementName = Path.GetFileName(replacing);
        var temporaryName = Path.GetFileName(preserveTemporary);
        var files = new List<CacheEntry>();
        long total = 0;
        foreach (var entry in Entries())
        {
            token.ThrowIfCancellationRequested();
            if (entry.Temporary)
            {
                if (entry.Name != temporaryName)
                    File.Delete(ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(_root, entry.Name));
                continue;
            }
            if (entry.Name == replacementName) continue;
            total = checked(total + entry.Length);
            files.Add(entry);
        }
        if (total <= quota) return total;
        foreach (var file in files.OrderBy(file => file.Modified))
        {
            token.ThrowIfCancellationRequested();
            File.Delete(ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(_root, file.Name));
            total -= file.Length;
            if (total <= quota) break;
        }
        return total;
    }

    private static bool IsValidDocument(LyricsDocument? document)
    {
        if (document is not { Lines.Count: <= 10_000, Match: not null } || !Enum.IsDefined(document.Provider) ||
            !Enum.IsDefined(document.BodyQuality) ||
            (document.Lines.Count == 0 && document.BodyQuality != LyricsBodyQuality.ConfirmedInstrumental)) return false;
        var match = document.Match;
        if (match.Title is null || match.Artist is null || match.Album is null || match.TrackIdentity is null ||
            string.IsNullOrWhiteSpace(match.CandidateId) || !double.IsFinite(match.DurationSeconds) || !double.IsFinite(match.Score) ||
            match.ArtistAliases is null || match.TitleAliases is null || match.ArtistAliases.Any(alias => alias is null) ||
            match.TitleAliases.Any(alias => alias is null)) return false;
        TimeSpan? previous = null;
        foreach (var line in document.Lines)
        {
            if (line is null || line.Text is null || line.Words is null || line.End < line.Start ||
                (previous is { } start && line.Start < start) || !Enum.IsDefined(line.TranslationOrigin) ||
                !Enum.IsDefined(line.TranslationState) || line.OriginalProviderTranslation is { Text: null }) return false;
            previous = line.Start;
            TimeSpan? previousWord = null;
            foreach (var word in line.Words)
            {
                if (word is null || word.Text is null || word.End < word.Start ||
                    (previousWord is { } wordStart && word.Start < wordStart)) return false;
                previousWord = word.Start;
            }
        }
        return true;
    }

    private bool HasSafeFreeSpace(long writeBytes)
    {
        try
        {
            var root = Path.GetPathRoot(_root);
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).AvailableFreeSpace - writeBytes >= MinimumFreeSpace;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { return false; }
    }
}
