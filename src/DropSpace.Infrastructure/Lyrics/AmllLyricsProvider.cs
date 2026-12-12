using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using static DropSpace.Infrastructure.Lyrics.LyricsHttpClient;

namespace DropSpace.Infrastructure.Lyrics;

public sealed class AmllLyricsProvider(LyricsHttpClient http, ILyricsLanguageIdentifier? languageIdentifier = null) : IProgressiveLyricsProvider, ILyricsResponseCache
{
    internal const int DataRevision = 1;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, CachedLyrics> _cache = new(StringComparer.Ordinal);
    private int _cacheBytes;
    private long _generation, _order;
    private sealed record CachedLyrics(string Text, int Bytes, long Order);
    private sealed record Candidate(string Id, string Title, string Artist, string Album, double Score);
    public LyricsProviderKind Kind => LyricsProviderKind.Amll;
    public void ClearResponseCache()
    { lock (_cacheGate) { _cache.Clear(); _cacheBytes = 0; _generation++; } }
    public async Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, cancellationToken, _ => { }).ConfigureAwait(false);

    public async Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken,
        Action<LyricsDocument> reportCandidate)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (query.BypassProviderResponseCache) ClearResponseCache();
        var original = LyricsDocument.Empty;
        var target = LyricsTranslationPolicy.NormalizeLanguage(query.PreferredTranslationLanguage);
        var searchUrl = $"https://api.amll.dev/v1/lyrics/search?musicName={Escape(LyricsMatcher.SearchTitle(query.Title))}&pageSize=100";
        using var search = await http.GetAsync(searchUrl, cancellationToken);
        var data = Data(search.RootElement);
        var more = HasMore(data);
        var candidates = Candidates(data, query, cancellationToken).ToArray();
        // Only a truncated, identity-empty wide search gets one narrower request.
        // No unbounded pagination or retry around rejection; the caller's provider
        // and shared translation deadlines govern both requests.
        if (candidates.Length == 0 && more)
        {
            var artist = LyricsMatcher.SearchArtists(query).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(artist))
            {
                using var narrowed = await http.GetAsync(searchUrl + "&artistName=" + Escape(artist), cancellationToken);
                candidates = Candidates(Data(narrowed.RootElement), query, cancellationToken).ToArray();
            }
        }
        LyricsRequestTrace.Active?.Write("search-result", new { provider = "Amll", count = Array(data, "items").Count(), eligible = candidates.Length, more });
        var requests = new LyricsCandidateRequests();
        foreach (var best in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = await requests.TryAsync(async () =>
            {
                string? text;
                long generation;
                lock (_cacheGate)
                {
                    generation = _generation;
                    text = null;
                    if (!query.BypassProviderResponseCache && _cache.TryGetValue(best.Id, out var entry))
                    { text = entry.Text; _cache[best.Id] = entry with { Order = ++_order }; }
                }
                var downloaded = text is null;
                if (!downloaded) http.ReportReuse(Kind);
                if (downloaded)
                {
                    using var lyric = await http.GetAsync($"https://api.amll.dev/v1/lyrics/get?id={Escape(best.Id)}", cancellationToken);
                    var lyricData = Data(lyric.RootElement);
                    if (Text(lyricData, "id") != best.Id) throw new InvalidDataException("AMLL returned a different lyric ID.");
                    if (!lyricData.TryGetProperty("lyrics", out var field) || field.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("Unsupported AMLL lyric payload.");
                    text = ReadString(field);
                    if (text.AsSpan().TrimStart() is not ['<', ..] || !text.Contains("<tt", StringComparison.OrdinalIgnoreCase) ||
                        lyricData.TryGetProperty("format", out var format) &&
                            (format.ValueKind != JsonValueKind.String || ReadString(format) != "ttml"))
                        throw new InvalidDataException("AMLL returned unsupported lyric format.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                var parsed = LyricsParser.Parse(text!, Kind);
                cancellationToken.ThrowIfCancellationRequested();
                if (downloaded && parsed.Lines.Count > 0) Store(best.Id, text!, generation);
                // SongItem does not expose audio duration. Neither player duration
                // nor the last sung timestamp may be presented as source evidence.
                return parsed.Bind(query, best.Title, best.Artist, best.Album, 0, best.Score, best.Id)
                    with { ProviderDataRevision = DataRevision };
            });
            if (document.Lines.Count == 0) continue;
            LyricsRequestTrace.Active?.Write("parse", new { provider = "Amll", best.Id, document = LyricsRequestTrace.Describe(document) });
            if (languageIdentifier is not null && target.Length > 0)
                document = await languageIdentifier.PrepareAsync(document, target, cancellationToken).ConfigureAwait(false);
            reportCandidate(document);
            original = LyricsCandidateRules.Best([
                LyricsCandidateRules.Describe("current", original, target),
                LyricsCandidateRules.Describe("candidate", document, target),
            ], query, Kind, null);
        }
        if (LyricsCandidateRequests.NeedsMoreSearch(query, original, target)) requests.ThrowIfFailed();
        return original;
    }

    private static JsonElement Data(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("status", out var status) ||
            status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var code))
            throw new InvalidDataException("Unsupported AMLL response wrapper.");
        if (code != 200) throw new LyricsProviderRejectedException("AMLL lyrics API rejected the request.", code);
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Unsupported AMLL response data.");
        return data;
    }

    private static bool HasMore(JsonElement data)
    {
        if (!data.TryGetProperty("pagination", out var pagination)) return false;
        if (pagination.ValueKind != JsonValueKind.Object || !pagination.TryGetProperty("hasMore", out var more) ||
            more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Unsupported AMLL pagination.");
        return more.GetBoolean();
    }

    private static IEnumerable<string> Names(JsonElement item, string property)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(property, out var names) ||
            names.ValueKind != JsonValueKind.Array) yield break;
        // Preserve both catalogue limits, counting non-string fields only
        // against the outer bound.
        int scanned = 0, emitted = 0;
        foreach (var name in names.EnumerateArray())
        {
            if (++scanned > 100) yield break;
            if (name.ValueKind != JsonValueKind.String) continue;
            yield return ReadString(name);
            if (++emitted == 16) yield break;
        }
    }

    private static IEnumerable<Candidate> Candidates(JsonElement data, LyricsQuery query, CancellationToken token)
    {
        if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Unsupported AMLL catalogue.");
        var matches = new List<Candidate>();
        foreach (var item in items.EnumerateArray().Take(100))
        {
            token.ThrowIfCancellationRequested();
            var artist = string.Join("; ", Names(item, "artistNames"));
            // Unknown duration requires a complete title and corroborating artist.
            // Contributors (authorUsernames) are never artist aliases. A title
            // alias cannot erase explicit version evidence in another source name.
            if (!query.CollectSelectionCandidates &&
                !query.ArtistCandidates.Any(value => LyricsMatcher.AreArtistCreditsCompatible(value, artist))) continue;
            var titles = Names(item, "musicNames").ToArray();
            if (titles.Any(title => LyricsMatcher.HasVersionConflict(query.Title, title))) continue;
            var album = string.Join("; ", Names(item, "albumNames"));
            var best = titles.Where(title => LyricsMatcher.AreTitlesEquivalent(query.Title, title))
                .Select(title => new Candidate(Text(item, "id"), title, artist, album, LyricsMatcher.CandidateScore(query, title, artist, album, 0)))
                .OrderByDescending(candidate => candidate.Score).FirstOrDefault();
            if (best is not null && best.Score >= 4 && !string.IsNullOrWhiteSpace(best.Id)) matches.Add(best);
        }
        return LyricsCandidateRequests.OrderCatalogue(matches, query, value =>
                new(value.Title, value.Artist, value.Album, 0, value.Score)).DistinctBy(candidate => candidate.Id)
            .Take(LyricsCandidateRequests.MaximumCandidates);
    }

    private void Store(string id, string text, long generation)
    {
        var bytes = checked(text.Length * 2);
        if (bytes > 4 * 1024 * 1024) return;
        lock (_cacheGate)
        {
            if (generation != _generation) return;
            if (_cache.Remove(id, out var old)) _cacheBytes -= old.Bytes;
            while (_cache.Count >= 128 || _cacheBytes + bytes > 16 * 1024 * 1024)
            {
                var oldest = _cache.MinBy(pair => pair.Value.Order);
                _cache.Remove(oldest.Key);
                _cacheBytes -= oldest.Value.Bytes;
            }
            _cache[id] = new(text, bytes, ++_order);
            _cacheBytes += bytes;
        }
    }
}
