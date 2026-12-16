using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using static DropSpace.Infrastructure.Lyrics.LyricsHttpClient;

namespace DropSpace.Infrastructure.Lyrics;

public sealed class NetEaseLyricsProvider(LyricsHttpClient http, TimeProvider? timeProvider = null,
    ILyricsLanguageIdentifier? languageIdentifier = null) : IProgressiveLyricsProvider, ILyricsResponseCache
{
    private static readonly string[] AliasFields = ["alias", "alia", "transNames", "tns"];
    private readonly NetEaseResponseCache _responses = new(http, timeProvider);
    internal const int DataRevision = 4;
    public LyricsProviderKind Kind => LyricsProviderKind.NetEase;
    public void ClearResponseCache() => _responses.Clear();

    public async Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, cancellationToken, _ => { }).ConfigureAwait(false);

    public async Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken,
        Action<LyricsDocument> reportCandidate)
    {
        var searches = LyricsMatcher.SearchTerms(query, out var scriptFallback);
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        var remaining = LyricsCandidateRequests.MaximumCandidates;
        var requests = new LyricsCandidateRequests();
        var original = LyricsDocument.Empty;
        var target = LyricsTranslationPolicy.NormalizeLanguage(query.PreferredTranslationLanguage);

        var (revision, catalogue) = _responses.BeginSearch(query.BypassProviderResponseCache);
        var recovered = false;
        foreach (var terms in searches)
        {
            if (remaining == 0 || terms == scriptFallback && original.HasSynchronizedTiming) break;
            LyricsRequestTrace.Active?.Write("search", new { provider = "NetEase", terms, remaining });
            var parameters = $"?s={Escape(terms)}&type=1&offset=0&total=true&limit=30";
            using var search = await SearchAsync(parameters).ConfigureAwait(false);
            ThrowIfRejected(search.RootElement);
            var eligible = Candidates(search.RootElement, query, cancellationToken)
                .Where(value => value.Score >= 4 && attempted.Add(value.Id));
            foreach (var candidate in LyricsCandidateRequests.OrderCatalogue(eligible, query, value => value.Match))
            {
                if (remaining == 0) break;
                // Once all requested fields and timing are corroborated, a
                // lower-evidence catalogue entry cannot win on translation
                // or word coverage. Still compare equal and ambiguous copies.
                if (!query.CollectSelectionCandidates && original.HasSynchronizedTiming &&
                    original.Match is { } current && LyricsCandidateRules.HasAllRecordingEvidence(query, current) &&
                    !LyricsMatcher.NeedsRecordingComparison(query, current) &&
                    !LyricsCandidateRules.HasAllRecordingEvidence(query, candidate.Match)) continue;
                remaining--;
                LyricsRequestTrace.Active?.Write("candidate-request", new { provider = "NetEase", candidate.Id, candidate.Title, candidate.Artist, candidate.Album, candidate.Duration, candidate.Score });
                var document = await requests.TryAsync(() => ReadLyricsAsync(candidate, query, target, cancellationToken));
                if (document.Lines.Count == 0) continue;
                cancellationToken.ThrowIfCancellationRequested();
                if (recovered && LyricsMatcher.Score(query, document.Match!) >= 4)
                {
                    _responses.ConfirmCatalogue(revision);
                    recovered = false;
                }
                reportCandidate(document);
                original = LyricsCandidateRules.Best([
                    LyricsCandidateRules.Describe("current", original, target),
                    LyricsCandidateRules.Describe("candidate", document, target),
                ], query, Kind, null);
            }
            if (!LyricsCandidateRequests.NeedsMoreSearch(query, original, target)) break;
        }
        if (LyricsCandidateRequests.NeedsMoreSearch(query, original, target)) requests.ThrowIfFailed();
        return original;

        async Task<NetEaseResponseCache.Response> SearchAsync(string parameters)
        {
            const string endpoint = "https://music.163.com/api/search/get";
            if (!catalogue)
            {
                var web = await _responses.GetAsync(endpoint + "/web" + parameters, cancellationToken,
                    query.BypassProviderResponseCache, query.PreferredTranslationLanguage).ConfigureAwait(false);
                if (!OpaqueSearchResult(web.RootElement)) return web;
                web.Dispose();
                // A successful web envelope can carry an opaque string. Retry
                // the same public query in the catalogue format, once per song.
                // Empty searches, errors and rate limits never take this path.
                catalogue = recovered = true;
            }
            return await _responses.GetAsync(endpoint + parameters, cancellationToken,
                query.BypassProviderResponseCache, query.PreferredTranslationLanguage).ConfigureAwait(false);
        }
    }

    internal static bool OpaqueSearchResult(JsonElement root) =>
        Number(root, "code") == 200 && root.TryGetProperty("result", out var result) &&
        result.ValueKind == JsonValueKind.String;

    private async Task<LyricsDocument> ReadLyricsAsync(Candidate candidate, LyricsQuery query, string target, CancellationToken token)
    {
        var url = $"https://music.163.com/api/song/lyric?id={Escape(candidate.Id)}&lv=1&kv=1&tv=-1&yv=1&ytv=1";
        using var lyric = await _responses.GetAsync(url, token, query.BypassProviderResponseCache, target);
        var root = lyric.RootElement;
        ThrowIfRejected(root);
        token.ThrowIfCancellationRequested();
        var document = (lyric.Original ?? ParseLyrics(root)).Bind(query, candidate.Title, candidate.Artist, candidate.Album,
            candidate.Duration, candidate.Score, candidate.Id);
        LyricsRequestTrace.Active?.Write("parse", new { provider = "NetEase", candidate.Id,
            fields = new[] { "lrc", "tlyric", "romalrc", "yrc", "ytlrc", "yromalrc" }.Select(field => new {
                field, present = root.TryGetProperty(field, out _),
                characters = NestedText(root, field, "lyric").Length,
                rows = NestedText(root, field, "lyric").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length }),
            document = LyricsRequestTrace.Describe(document) });
        token.ThrowIfCancellationRequested();
        document = document with { Match = document.Match! with { ArtistAliases = candidate.ArtistAliases,
            CanonicalTitle = candidate.Title, TitleAliases = candidate.TitleAliases } };
        if (document.Lines.Count > 0 && languageIdentifier is not null && target.Length > 0)
        {
            document = await languageIdentifier.PrepareAsync(document, target, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _responses.ConfirmLanguage(url, lyric.Stored, document, target);
        }
        return document;
    }

    internal static LyricsDocument ParseLyrics(JsonElement root)
    {
        var yrc = NestedText(root, "yrc", "lyric");
        var lrc = NestedText(root, "lrc", "lyric");
        var yrcTranslation = NestedText(root, "ytlrc", "lyric");
        var lrcTranslation = NestedText(root, "tlyric", "lyric");
        // Keep each provider-authored original/translation pair intact. A single
        // accidentally matching timestamp must not make a mixed YRC/tlyric pair
        // appear usable while silently dropping the rest of the translation.
        var document = string.IsNullOrWhiteSpace(yrc)
            ? LyricsParser.Parse(lrc, LyricsProviderKind.NetEase, lrcTranslation)
            : LyricsParser.Parse(yrc, LyricsProviderKind.NetEase, yrcTranslation);
        // Credit-only translations do not cover the sung lyrics. Genuine partial
        // YRC translations retain priority; otherwise try the paired LRC document.
        if (!string.IsNullOrWhiteSpace(yrc) && !string.IsNullOrWhiteSpace(lrc) &&
            (document.Lines.Count == 0 || !HasProviderTranslation(document)))
        {
            var pairedLrc = LyricsParser.Parse(lrc, LyricsProviderKind.NetEase, lrcTranslation);
            if (document.Lines.Count == 0 || HasProviderTranslation(pairedLrc))
                document = pairedLrc;
        }
        return document with { ProviderDataRevision = DataRevision };
    }

    internal static bool HasProviderTranslation(LyricsDocument document) => document.Lines.Any(line =>
        line.TranslationOrigin == LyricsTranslationOrigin.Provider && !LyricsLanguagePolicy.IsCredit(line.Text) &&
        !string.IsNullOrWhiteSpace(line.Secondary));

    private static IEnumerable<Candidate> Candidates(JsonElement root, LyricsQuery query, CancellationToken token)
    {
        // A successful HTTP/API status is not sufficient: some regional responses
        // contain an opaque string instead of the searchable catalog object.
        // Surface a provider failure so it is not mistaken for a genuine no-match.
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("result", out var result) &&
            result.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            throw new InvalidDataException("NetEase search returned an unsupported result shape.");
        var songs = Array(root, "result", "songs");
        if (!songs.Any()) songs = Array(root, "songs");
        LyricsRequestTrace.Active?.Write("search-result", new { provider = "NetEase", count = songs.Count() });
        foreach (var song in songs)
        {
            token.ThrowIfCancellationRequested();
            var id = Text(song, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var artistItems = Array(song, "artists");
            if (!artistItems.Any()) artistItems = Array(song, "ar");
            var artist = string.Join("; ", artistItems.Select(value => Text(value, "name")).Where(value => !string.IsNullOrWhiteSpace(value)));
            var album = NestedText(song, "album", "name");
            if (string.IsNullOrWhiteSpace(album)) album = NestedText(song, "al", "name");
            var duration = Number(song, "duration");
            if (duration <= 0) duration = Number(song, "dt");
            duration /= 1000;

            // An alias can translate a title but cannot erase canonical Live/Remix evidence.
            var canonical = Text(song, "name");
            if (LyricsMatcher.HasVersionConflict(query.Title, canonical))
            {
                LyricsRequestTrace.Active?.Write("candidate", new { provider = "NetEase", id, title = canonical, artist, album, duration, reason = "version-conflict" });
                continue;
            }
            var artistAliases = ArtistAliases(artistItems, query, token);
            var titles = new List<string>();
            AddTitle(titles, canonical);
            foreach (var property in AliasFields)
                foreach (var alias in StringArray(song, property)) AddTitle(titles, alias);
            // Retain alias evidence, but never replace the recording's canonical title.
            // A translated alias alone cannot distinguish a re-recorded language version.
            var titleAliases = titles.Where(title => title != canonical).ToArray();
            var score = LyricsMatcher.CandidateScore(query, canonical, artist, album, duration, artistAliases, titleAliases);
            if (!string.IsNullOrWhiteSpace(canonical))
            {
                LyricsRequestTrace.Active?.Write("candidate", new { provider = "NetEase", id, title = canonical, aliases = titles,
                    artist, artistAliases, album, duration, score,
                    reason = score >= 4 ? "eligible" : "canonical-recording-not-confirmed" });
                yield return new(id, canonical, artist, album, duration, score, artistAliases, titleAliases);
            }
        }
    }

    private static string[] ArtistAliases(IEnumerable<JsonElement> artists, LyricsQuery query, CancellationToken token)
    {
        // Each alternative remains attached to the same provider artist object.
        // Project complete collaboration credits; never treat any member's alias
        // as an alias for the entire collaboration or guess a Latin/Han suffix.
        var names = artists.Select(item =>
        {
            token.ThrowIfCancellationRequested();
            var name = Text(item, "name");
            List<string>? alternatives = null;
            foreach (var field in AliasFields)
                foreach (var alias in StringArray(item, field)) (alternatives ??= [name]).Add(alias);
            return alternatives?.ToArray() ?? [name];
        }).ToArray();
        return LyricsMatcher.ProjectArtistCredits(query, names);
    }

    private static IEnumerable<string> StringArray(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var values) ||
            values.ValueKind != JsonValueKind.Array) yield break;
        var remaining = 16;
        foreach (var value in values.EnumerateArray())
        {
            if (remaining-- == 0) break;
            if (value.ValueKind != JsonValueKind.String) continue;
            var text = ReadString(value);
            if (!string.IsNullOrWhiteSpace(text)) yield return text;
        }
    }

    private static void AddTitle(List<string> titles, string value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !titles.Contains(value, StringComparer.OrdinalIgnoreCase)) titles.Add(value);
    }

    private static void ThrowIfRejected(JsonElement root)
    {
        var code = Number(root, "code");
        if (code > 0 && code != 200) throw new LyricsProviderRejectedException("NetEase lyrics API rejected the request.", (int)code);
    }

    private sealed record Candidate(string Id, string Title, string Artist, string Album, double Duration, double Score,
        string[] ArtistAliases, string[] TitleAliases)
    {
        public LyricsMatchInfo Match { get; } = new(Title, Artist, Album, Duration, Score, Id)
            { ArtistAliases = ArtistAliases, TitleAliases = TitleAliases };
    }
}
