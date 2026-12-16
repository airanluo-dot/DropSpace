using System.Net;
using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using static DropSpace.Infrastructure.Lyrics.LyricsHttpClient;

namespace DropSpace.Infrastructure.Lyrics;

public sealed partial class LrclibLyricsProvider(LyricsHttpClient http) : IProgressiveLyricsProvider
{
    internal const int DataRevision = 2;
    public LyricsProviderKind Kind => LyricsProviderKind.Lrclib;
    public async Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, cancellationToken, _ => { }).ConfigureAwait(false);

    public async Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken,
        Action<LyricsDocument> reportCandidate)
    {
        var original = LyricsDocument.Empty;
        var target = LyricsTranslationPolicy.NormalizeLanguage(query.PreferredTranslationLanguage);
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        var remaining = LyricsCandidateRequests.MaximumCandidates;
        var requests = new LyricsCandidateRequests();
        // A later search term may expose two incompatible originals for this release.
        // Do not publish or cache the first one before its catalogue comparison ends.
        var checkRelease = query.Duration > TimeSpan.Zero && query.ArtistCandidates.Count > 0 && !string.IsNullOrWhiteSpace(query.Album);
        var held = new List<LyricsDocument>();
        void Report(LyricsDocument document)
        {
            if (checkRelease) held.Add(document);
            else reportCandidate(document);
        }
        if (checkRelease)
        {
            foreach (var artist in LyricsMatcher.SearchArtists(query).Take(2))
            {
                try
                {
                    var exactDocument = await requests.TryAsync(async () =>
                    {
                        try
                        {
                            using var exact = await http.GetAsync($"https://lrclib.net/api/get?track_name={Escape(query.Title)}&artist_name={Escape(artist)}&album_name={Escape(query.Album)}&duration={(long)Math.Round(query.Duration.TotalSeconds, MidpointRounding.AwayFromZero)}", cancellationToken);
                            if (exact.RootElement.ValueKind != JsonValueKind.Object ||
                                string.IsNullOrWhiteSpace(Text(exact.RootElement, "id")) ||
                                !exact.RootElement.TryGetProperty("trackName", out var titleField) || titleField.ValueKind != JsonValueKind.String)
                                throw new InvalidDataException("Unsupported LRCLIB exact response.");
                            var match = MatchRow(query, exact.RootElement);
                            if (match.Score < 4) return LyricsDocument.Empty;
                            cancellationToken.ThrowIfCancellationRequested();
                            var parsed = RowBody(exact.RootElement);
                            cancellationToken.ThrowIfCancellationRequested();
                            return BindRow(parsed, query, match);
                        }
                        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
                        { return LyricsDocument.Empty; }
                    });
                    if (exactDocument.Match is not null && exactDocument.Lines.Count == 0)
                    {
                        LyricsRequestTrace.Active?.Write("provider-body", LyricsRequestTrace.Describe(exactDocument));
                        if (exactDocument.BodyQuality == LyricsBodyQuality.ConfirmedInstrumental)
                        {
                            // Preserve already verified evidence even if later
                            // catalogue requests fail or exhaust their budget.
                            Report(exactDocument);
                            if (original.Lines.Count == 0) original = exactDocument;
                        }
                    }
                    if (exactDocument.Lines.Count > 0 && attempted.Add(exactDocument.Match!.CandidateId!))
                    {
                        Report(exactDocument);
                        remaining--;
                        original = LyricsCandidateRules.Best([
                            LyricsCandidateRules.Describe("current", original, target),
                            LyricsCandidateRules.Describe("candidate", exactDocument, target),
                        ], query, Kind, null);
                    }
                }
                catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest) { }
            }
        }
        // /get can return plain text even when the same release has a timed
        // copy outside the first page of broad results. Stay within three searches.
        var searches = LyricsMatcher.SearchTerms(query, out var scriptFallback)
            .Select(terms => (Parameters: "q=" + Escape(terms), ScriptFallback: terms == scriptFallback));
        if (checkRelease && original.Lines.Count > 0 && !original.HasSynchronizedTiming)
            searches = searches.Prepend(($"track_name={Escape(query.Title)}&artist_name={Escape(query.ArtistCandidates[0])}&album_name={Escape(query.Album)}", false));
        foreach (var (terms, fallback) in searches.Take(3))
        {
            if (remaining == 0 || fallback && original.HasSynchronizedTiming) break;
            using var search = await http.GetAsync($"https://lrclib.net/api/search?{terms}", cancellationToken);
            if (search.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Unsupported LRCLIB search response.");
            LyricsRequestTrace.Active?.Write("search-result", new { provider = "Lrclib", terms, count = search.RootElement.GetArrayLength() });
            var corroborated = await CheckAlternateOriginalAsync(query, search.RootElement, cancellationToken).ConfigureAwait(false);
            if (corroborated is not null)
            {
                if (corroborated.Lines.Count > 0) reportCandidate(corroborated);
                return corroborated;
            }
            var candidates = Array(search.RootElement)
                .Where(item => !string.IsNullOrWhiteSpace(Text(item, "syncedLyrics")) || !string.IsNullOrWhiteSpace(Text(item, "plainLyrics")) ||
                    item.TryGetProperty("instrumental", out var flag) && flag.ValueKind == JsonValueKind.True)
                .Select(item => (Item: item, Match: MatchRow(query, item)))
                .Where(candidate => candidate.Match.Score >= 4 && !string.IsNullOrWhiteSpace(candidate.Match.CandidateId));
            foreach (var best in LyricsCandidateRequests.OrderCatalogue(candidates, query, value => value.Match))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bestId = best.Match.CandidateId!;
                if (remaining == 0) break;
                if (!attempted.Add(bestId)) continue;
                remaining--;
                var parsed = await requests.TryAsync(() =>
                {
                    var body = RowBody(best.Item);
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.FromResult(body);
                });
                var document = BindRow(parsed, query, best.Match);
                LyricsRequestTrace.Active?.Write("provider-body", LyricsRequestTrace.Describe(document));
                if (parsed.Lines.Count > 0)
                {
                    Report(document);
                    original = LyricsCandidateRules.Best([
                        LyricsCandidateRules.Describe("current", original, target),
                        LyricsCandidateRules.Describe("candidate", document, target),
                    ], query, Kind, null);
                }
                else if (document.BodyQuality == LyricsBodyQuality.ConfirmedInstrumental)
                {
                    Report(document);
                    if (original.Lines.Count == 0) original = document;
                }
            }
            if (!LyricsCandidateRequests.NeedsMoreSearch(query, original, target)) break;
        }
        foreach (var document in held) reportCandidate(document);
        if (LyricsCandidateRequests.NeedsMoreSearch(query, original, target)) requests.ThrowIfFailed();
        return original;
    }

    private static LyricsMatchInfo MatchRow(LyricsQuery query, JsonElement item)
    {
        var title = Text(item, "trackName");
        var artist = Text(item, "artistName");
        var album = Text(item, "albumName");
        var duration = Number(item, "duration");
        // Retain the same row's bilingual names through ordinary admission
        // and cache validation, not just the conflicting-original check.
        var (name, alternate) = NamePair(title);
        string[] aliases = DifferentScripts(name, alternate) &&
            LyricsCandidateRules.SameReleaseTitle(query.Album, album) &&
            LyricsMatcher.DurationError(query, duration) <= 1 &&
            !LyricsMatcher.HasFeaturedArtistCredit(title)
                ? [name, alternate] : [];
        var score = LyricsMatcher.CandidateScore(query, title, artist, album, duration, null, aliases);
        return new(title, artist, album, duration, score, Text(item, "id"), query.TrackIdentity)
            { TitleAliases = aliases };
    }

    private static LyricsDocument BindRow(LyricsDocument body, LyricsQuery query, LyricsMatchInfo match) =>
        body.Bind(query, match.Title, match.Artist, match.Album, match.DurationSeconds, match.Score, match.CandidateId)
            with { Match = match };

    private LyricsDocument ParseBody(JsonElement response, string text)
    {
        var parsed = LyricsParser.Parse(text, Kind) with { ProviderDataRevision = DataRevision };
        // Only the explicit provider flag is evidence; a placeholder sentence is not.
        return parsed.Lines.Count == 0 && response.TryGetProperty("instrumental", out var flag) && flag.ValueKind == JsonValueKind.True
            ? parsed with { BodyQuality = LyricsBodyQuality.ConfirmedInstrumental } : parsed;
    }
}
