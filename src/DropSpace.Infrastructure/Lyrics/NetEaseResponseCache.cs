using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using DropSpace.Core.Lyrics;

namespace DropSpace.Infrastructure.Lyrics;

public interface ILyricsResponseCache
{
    void ClearResponseCache();
}

// Bounded ten-minute reuse covers originals already satisfying the target and
// matching translations. Originals still needing translation live for one second
// to coalesce metadata handoffs without hiding recovery. Refresh
// and clear always fence old owners. No failures are retained for later callers.
// Reuse public responses, never matched documents: every caller still validates
// its exact title/credits/album/duration and binds its own track identity.
internal sealed class NetEaseResponseCache(LyricsHttpClient http, TimeProvider? timeProvider = null)
{
    private const int MaximumEntries = 128;
    private const int MaximumBytes = 16 * 1024 * 1024;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _bytes;
    private long _order;
    private long _searchRevision;
    private long? _catalogueSince;
    private static readonly TimeSpan PositiveLifetime = TimeSpan.FromMinutes(10);

    private sealed class Entry
    {
        public TaskCompletionSource<ResponseResult>? Completion;
        public int Users, Bytes;
        public long Order, Timestamp;
        public TimeSpan Lifetime;
        public string TranslationTarget = string.Empty;
        public ReadOnlyMemory<byte> Payload;
        public bool Pending;
        public CancellationToken OwnerToken;
    }

    private readonly record struct ResponseResult(ReadOnlyMemory<byte> Payload, ExceptionDispatchInfo? Error);

    // Only the caller that computed the cache lifetime may carry its freshly
    // parsed, unbound original into matching. Entries and waiters retain bytes only.
    internal readonly record struct Response(JsonDocument Document, LyricsDocument? Original = null,
        ReadOnlyMemory<byte> Stored = default) : IDisposable
    {
        internal JsonElement RootElement => Document.RootElement;
        public void Dispose() => Document.Dispose();
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _bytes = 0;
            _catalogueSince = null;
            _searchRevision++;
        }
    }

    // Once an opaque web response has been resolved to a usable song, the
    // next tracks can start with the working public representation. Only
    // the response shape is shared, never a recording or a failure. Do not
    // extend the lifetime just because another track took the fast path.
    public (long Revision, bool Catalogue) BeginSearch(bool refresh)
    {
        lock (_gate)
        {
            if (refresh || _catalogueSince is { } start && _clock.GetElapsedTime(start) >= PositiveLifetime)
            {
                _searchRevision++;
                _catalogueSince = null;
            }
            return (_searchRevision, _catalogueSince.HasValue);
        }
    }

    public void ConfirmCatalogue(long revision)
    {
        lock (_gate)
            if (_searchRevision == revision) _catalogueSince ??= _clock.GetTimestamp();
    }

    public async Task<Response> GetAsync(string url, CancellationToken token, bool refresh = false, string? translationTarget = null)
    {
        var target = LyricsTranslationPolicy.NormalizeLanguage(translationTarget);
        var isSearch = new Uri(url).AbsolutePath.Contains("search", StringComparison.Ordinal);
        if (refresh)
            lock (_gate)
                if (_entries.Remove(url, out var old)) _bytes -= old.Bytes;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var entry = Acquire(url);
            var ownsRequest = false;
            ResponseResult result = new(default, null);
            try
            {
                CancellationToken owner = default;
                Task<ResponseResult>? pending = null;
                ReadOnlyMemory<byte> saved;
                lock (_gate)
                {
                    var lifetime = !isSearch && target != entry.TranslationTarget
                        ? TimeSpan.FromSeconds(1) : entry.Lifetime;
                    saved = !entry.Payload.IsEmpty &&
                        _clock.GetElapsedTime(entry.Timestamp) < lifetime ? entry.Payload : default;
                    if (saved.IsEmpty)
                    {
                        if (entry.Pending) { owner = entry.OwnerToken; pending = entry.Completion!.Task; }
                        else
                        {
                            entry.Pending = true; entry.OwnerToken = token;
                            entry.Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            ownsRequest = true;
                        }
                    }
                }
                token.ThrowIfCancellationRequested();
                if (!saved.IsEmpty)
                {
                    LyricsRequestTrace.Active?.Write("response-cache", new { key = LyricsRequestTrace.Key(url), isSearch, target });
                    http.ReportNetEaseReuse();
                    return new(JsonDocument.Parse(saved), Stored: saved);
                }
                if (pending is not null)
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, owner);
                    try
                    {
                        var shared = await pending.WaitAsync(wait.Token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        shared.Error?.Throw();
                        if (!shared.Payload.IsEmpty) return new(JsonDocument.Parse(shared.Payload));
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && owner.IsCancellationRequested) { }
                    // Atomically captured ownership prevents a waiter from missing
                    // cancellation while another request takes over the entry.
                    continue;
                }
                var response = await http.GetForReuseAsync(url, token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    var payload = response.Json;
                    result = new(payload, null);
                    var root = response.Document.RootElement;
                    LyricsDocument? original = null;
                    ReadOnlyMemory<byte> stored = default;
                    if (Reusable(root, isSearch))
                    {
                        var lifetime = ReuseLifetime(root, isSearch, target, out original);
                        stored = Store(url, entry, payload, lifetime, target);
                    }
                    return new(response.Document, original, stored);
                }
                catch { response.Document.Dispose(); throw; }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                result = new(default, ExceptionDispatchInfo.Capture(error));
                throw;
            }
            finally
            {
                TaskCompletionSource<ResponseResult>? completed = null;
                lock (_gate)
                {
                    if (ownsRequest)
                    {
                        completed = entry.Completion;
                        entry.Completion = null;
                        entry.Pending = false; entry.OwnerToken = default;
                    }
                    entry.Users--;
                }
                completed?.TrySetResult(result);
            }
        }
    }

    private Entry Acquire(string url)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(url, out var entry) && !(entry.Pending && entry.OwnerToken.IsCancellationRequested))
            { entry.Users++; entry.Order = ++_order; return entry; }
            if (entry is not null) { _entries.Remove(url); _bytes -= entry.Bytes; }
            while (_entries.Count >= MaximumEntries)
            {
                var oldest = _entries.Where(pair => pair.Value.Users == 0).MinBy(pair => pair.Value.Order);
                if (oldest.Value is null) return new() { Users = 1 };
                _entries.Remove(oldest.Key); _bytes -= oldest.Value.Bytes;
            }
            entry = new() { Users = 1, Order = ++_order };
            _entries.Add(url, entry);
            return entry;
        }
    }

    // The identifier runs after parsing and binding. Only the exact bytes it
    // saw can gain a longer lifetime. A refresh, clear or replacement retires
    // this evidence. Neither the original timestamp nor the target changes.
    internal void ConfirmLanguage(string url, ReadOnlyMemory<byte> stored, LyricsDocument prepared, string target)
    {
        if (stored.IsEmpty || prepared.TranslationAdmission?.Decision is not
            (LyricsWholeTrackDecision.OriginalTarget or LyricsWholeTrackDecision.ProviderTarget) ||
            !LyricsLanguagePolicy.IsAdmissionCurrent(prepared, target)) return;
        lock (_gate)
            if (_entries.TryGetValue(url, out var current) && current.Payload.Equals(stored) &&
                current.TranslationTarget == target)
                current.Lifetime = PositiveLifetime;
    }

    private ReadOnlyMemory<byte> Store(string url, Entry entry, ReadOnlyMemory<byte> payload, TimeSpan lifetime, string target)
    {
        // Chunked replies may have unused growth capacity or a large discarded
        // envelope. Retain only the actual payload within the cache byte budget.
        var bytes = payload.Length;
        if (!MemoryMarshal.TryGetArray(payload, out var segment) || segment.Array!.Length > bytes + 1)
            payload = payload.ToArray();
        lock (_gate)
        {
            if (!_entries.TryGetValue(url, out var current) || !ReferenceEquals(current, entry)) return default;
            while (_bytes - entry.Bytes + bytes > MaximumBytes)
            {
                var oldest = _entries.Where(pair => pair.Value.Users == 0 && pair.Value.Bytes > 0).MinBy(pair => pair.Value.Order);
                if (oldest.Value is null) return default;
                _entries.Remove(oldest.Key); _bytes -= oldest.Value.Bytes;
            }
            _bytes += bytes - entry.Bytes;
            entry.Bytes = bytes; entry.Payload = payload; entry.Timestamp = _clock.GetTimestamp(); entry.Lifetime = lifetime; entry.TranslationTarget = target;
            return payload;
        }
    }

    private static TimeSpan ReuseLifetime(JsonElement root, bool isSearch, string target, out LyricsDocument? original)
    {
        original = null;
        if (isSearch)
            return root.GetProperty("result").GetProperty("songs").GetArrayLength() > 0
                ? PositiveLifetime : TimeSpan.FromSeconds(1);
        // Use the exact provider pairing/admission policy, not just the presence
        // of tlyric: credit-only, wrong-language and unaligned text are not a win.
        original = NetEaseLyricsProvider.ParseLyrics(root);
        var document = LyricsLanguagePolicy.IdentifyProviderTranslations(original);
        var complete = document.Lines.Count > 0 && (target.Length == 0 ||
            !LyricsTranslationPolicy.NeedsProviderTranslation(document, target) ||
            LyricsTranslationPolicy.HasMatchingProviderTranslation(document, target));
        return complete ? PositiveLifetime : TimeSpan.FromSeconds(1);
    }

    private static bool Reusable(JsonElement root, bool isSearch)
    {
        if (root.ValueKind != JsonValueKind.Object || LyricsHttpClient.Number(root, "code") != 200) return false;
        if (isSearch)
            return root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array &&
                songs.EnumerateArray().All(song => song.ValueKind == JsonValueKind.Object &&
                    song.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
                    song.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String);
        return (HasLyric(root, "lrc") || HasLyric(root, "yrc")) &&
            OptionalLyric(root, "lrc") && OptionalLyric(root, "yrc") &&
            OptionalLyric(root, "tlyric") && OptionalLyric(root, "ytlrc");
    }

    // Null/empty optional fields mean no data, not a corrupt successful response.
    // Strings/arrays or non-string lyric properties remain non-reusable.
    private static bool OptionalLyric(JsonElement root, string name) =>
        !root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null ||
        value.ValueKind == JsonValueKind.Object &&
        (!value.TryGetProperty("lyric", out var lyric) || lyric.ValueKind is JsonValueKind.String or JsonValueKind.Null);

    private static bool HasLyric(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("lyric", out var lyric) && lyric.ValueKind == JsonValueKind.String;
}
