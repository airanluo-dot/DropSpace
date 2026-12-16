using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using static DropSpace.Infrastructure.Lyrics.LyricsHttpClient;

namespace DropSpace.Infrastructure.Lyrics;

public sealed partial class QqMusicLyricsProvider(LyricsHttpClient http, ILyricsLanguageIdentifier? languageIdentifier = null) : IProgressiveLyricsProvider
{
    public const int DataRevision = 4;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string[] StatusFields = ["code", "retcode", "subcode"];
    private static readonly Regex VocalCredit = new(
        @"^(?:演唱(?:\s*Artist)?|歌手|Artist|Vocals?|Singer)\s*[:：]\s*(.{1,128})$",
        RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    public LyricsProviderKind Kind => LyricsProviderKind.QqMusic;
    public async Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, cancellationToken, _ => { }).ConfigureAwait(false);

    public async Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken,
        Action<LyricsDocument> reportCandidate)
    {
        if (http.QqSession is { } session)
        {
            await session.LoadAsync(cancellationToken).ConfigureAwait(false);
            session.EnsureUsable();
        }
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        var remaining = LyricsCandidateRequests.MaximumCandidates;
        var requests = new LyricsCandidateRequests();
        var original = LyricsDocument.Empty;
        var target = LyricsTranslationPolicy.NormalizeLanguage(query.PreferredTranslationLanguage);
        // Only strip a featured credit for the bounded proof lookup. The
        // original query still decides whether a returned recording is safe.
        var proofQuery = query.Duration > TimeSpan.Zero && LyricsMatcher.HasFeaturedArtistCredit(query.Title)
            ? query with { Title = LyricsMatcher.TitleWithoutFeaturedArtists(query.Title), CollectSelectionCandidates = false }
            : null;
        var searches = LyricsMatcher.SearchTerms(query, out var scriptFallback);
        LyricsProviderRejectedException? filtered = null;
        HashSet<string>? suggestions = null;
        for (var index = 0; index <= searches.Count; index++)
        {
            // Only a filtered, anonymous search can spend its last unused
            // term on the original release. Keep the shared three-term limit.
            var albumSearch = index == searches.Count;
            if (albumSearch && (filtered is null || index >= 3 || original.Lines.Count != 0 ||
                query.ArtistCandidates.Count == 0 || string.IsNullOrWhiteSpace(query.Album) ||
                query.Duration <= TimeSpan.Zero)) break;
            var terms = albumSearch ? $"{query.Album} {query.ArtistCandidates[0]}" : searches[index];
            if (terms == scriptFallback && original.HasSynchronizedTiming) break;
            if (remaining == 0) break;
            LyricsRequestTrace.Active?.Write("search", new { provider = "QqMusic", terms });
            var generation = http.QqSession?.Generation ?? 0;
            using var search = filtered is null ? await SearchDesktopAsync(terms, cancellationToken).ConfigureAwait(false) : null;
            JsonElement songs = default;
            if (search is not null)
            {
                try
                {
                    ThrowIfRejected(search.RootElement);
                    songs = SearchSongs(search.RootElement);
                    if (songs.GetArrayLength() > 0) http.QqSession?.ReportAccess(generation, true);
                }
                catch (LyricsProviderRejectedException error)
                {
                    http.QqSession?.ReportAccess(generation, false, error.ApiCode);
                    if (error.ApiCode != -2 || !SignedOut || generation != (http.QqSession?.Generation ?? 0) ||
                        !FilteredDesktopSearch(search.RootElement)) throw;
                    filtered = error;
                    LyricsRequestTrace.Active?.Write("search-filtered", new { provider = "QqMusic", filter = -2 });
                }
            }
            IEnumerable<JsonElement> rows;
            if (filtered is null) rows = songs.EnumerateArray();
            else
            {
                if (!SignedOut) break;
                if (albumSearch) rows = await AlbumTracksAsync(query, terms, cancellationToken).ConfigureAwait(false);
                else
                {
                    suggestions ??= new(StringComparer.Ordinal);
                    if (suggestions.Count >= LyricsCandidateRequests.MaximumCandidates) continue;
                    rows = await PublicDetailsAsync(terms, suggestions, cancellationToken).ConfigureAwait(false);
                }
            }
            var candidates = rows.Take(100).Select(song =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Field(song, "name", "songname");
                var display = Text(song, "title");
                var title = LyricsMatcher.RecordingTitle(name, display);
                var artist = string.Join("; ", Array(song, "singer").Select(item => Text(item, "name")));
                var album = NestedText(song, "album", "name");
                if (string.IsNullOrWhiteSpace(album)) album = Text(song, "albumname");
                var duration = Number(song, "interval");
                var aliases = CatalogueTitles.ReleaseAliases(query, display, album, duration, name);
                var score = LyricsMatcher.CandidateScore(query, title, artist, album, duration, null, aliases);
                return new
                {
                    Song = song, Title = title, Artist = artist, Album = album, Duration = duration, Score = score,
                    Aliases = aliases,
                    NeedsVocalProof = score < 4 && proofQuery is not null &&
                        CanReadMissingFeaturedCredit(proofQuery, title, artist, album, duration),
                };
            }).ToArray();
            if (LyricsRequestTrace.Active is { } trace)
                foreach (var candidate in candidates)
                    trace.Write("candidate", new { provider = "QqMusic", id = Field(candidate.Song, "mid", "songmid"),
                        candidate.Title, candidate.Artist, candidate.Album, candidate.Duration, candidate.Score,
                        reason = candidate.Score >= 4 ? "recording-matched" : candidate.NeedsVocalProof
                            ? "missing-featured-credit-requires-lyric-proof" : "canonical-recording-not-confirmed" });
            LyricsRequestTrace.Active?.Write("search-result", new { provider = "QqMusic", count = candidates.Length,
                catalogue = filtered is null ? "desktop" : "public-details" });
            var eligible = candidates.Where(candidate => (candidate.Score >= 4 || candidate.NeedsVocalProof) &&
                (filtered is null || query.Duration <= TimeSpan.Zero || LyricsMatcher.DurationError(query, candidate.Duration) <= 1));
            foreach (var best in LyricsCandidateRequests.OrderCatalogue(eligible, query, value =>
                new(value.Title, value.Artist, value.Album, value.Duration, value.Score)))
            {
                var songId = Field(best.Song, "mid", "songmid");
                if (string.IsNullOrWhiteSpace(songId) || !attempted.Add(songId)) continue;
                if (remaining == 0) break;
                remaining--;
                string[] vocalCredits = [];
                var document = await requests.TryAsync(() => ReadLyricsAsync(songId, cancellationToken, value => vocalCredits = value));
                if (document.Lines.Count == 0) continue;
                // The catalogue sometimes names the production group alone. A
                // same-ID response's explicit early vocal credit can complete it,
                // but this read is never permission to publish an unverified body.
                var completeArtist = vocalCredits.Length == 0 ? best.Artist : best.Artist + "; " + string.Join("; ", vocalCredits);
                var confirmedScore = vocalCredits.Length == 0 ? best.Score :
                    LyricsMatcher.Score(query, best.Title, completeArtist, best.Album, best.Duration);
                if (confirmedScore < 4 || best.Score < 4 && vocalCredits.Length == 0)
                {
                    LyricsRequestTrace.Active?.Write("candidate-rejected", new { provider = "QqMusic", id = songId,
                        reason = "featured-performer-not-confirmed", vocalCredits });
                    continue;
                }
                document = document.Bind(query, best.Title, best.Artist, best.Album, best.Duration, confirmedScore, songId);
                if (vocalCredits.Length > 0 || best.Aliases.Length > 0)
                    document = document with { Match = document.Match! with
                        { ArtistAliases = vocalCredits.Length > 0 ? [completeArtist] : [], TitleAliases = best.Aliases } };
                LyricsRequestTrace.Active?.Write("parse", new { provider = "QqMusic", id = songId, document = LyricsRequestTrace.Describe(document) });
                if (languageIdentifier is not null && target.Length > 0)
                    document = await languageIdentifier.PrepareAsync(document, target, cancellationToken).ConfigureAwait(false);
                reportCandidate(document);
                original = LyricsCandidateRules.Best([
                    LyricsCandidateRules.Describe("current", original, target),
                    LyricsCandidateRules.Describe("candidate", document, target),
                ], query, Kind, null);
            }
            if (!LyricsCandidateRequests.NeedsMoreSearch(query, original, target)) break;
        }
        if (LyricsCandidateRequests.NeedsMoreSearch(query, original, target)) requests.ThrowIfFailed();
        // Suggestions are incomplete by design. A miss does not turn a
        // suppressed catalogue into an authoritative empty search.
        if (filtered is not null && original.Lines.Count == 0) throw filtered;
        return original;
    }

    private bool SignedOut => http.QqSession is null or { State: QqMusicSessionState.SignedOut };
    private const string MusicUrl = "https://u.y.qq.com/cgi-bin/musicu.fcg";

    private static object WebClient((string Uin, int Gtk) identity) => new
    {
        ct = 24, cv = 4747474, format = "json", inCharset = "utf-8", outCharset = "utf-8",
        notice = 0, platform = "yqq.json", needNewCode = 1, uin = identity.Uin,
        g_tk = identity.Gtk, g_tk_new_20200303 = identity.Gtk,
    };

    private Task<JsonDocument> SearchDesktopAsync(string terms, CancellationToken token)
    {
        var payload = JsonSerializer.Serialize(new
        {
            comm = WebClient(http.QqSession?.Identity() ?? ("0", 5381)),
            req_1 = new { module = "music.search.SearchCgiService", method = "DoSearchForQQMusicDesktop",
                param = new { query = terms, search_type = 0, num_per_page = 20, page_num = 1 } },
        });
        return http.PostAsync(MusicUrl, payload, token, "https://y.qq.com/");
    }

    private static bool CanReadMissingFeaturedCredit(LyricsQuery probe, string title, string artist, string album, double duration) =>
        double.IsFinite(duration) && duration > 0 && Math.Abs(probe.Duration.TotalSeconds - duration) <= 3 &&
        LyricsMatcher.Score(probe, title, artist, album, duration) >= 4;

    private async Task<LyricsDocument> ReadLyricsAsync(string songId, CancellationToken token, Action<string[]> reportVocalCredits)
    {
        var identity = http.QqSession?.Identity() ?? (Uin: "0", Gtk: 5381);
        var generation = http.QqSession?.Generation ?? 0;
        var payload = JsonSerializer.Serialize(new
        {
            comm = WebClient(identity),
            req_1 = new { module = "music.musichallSong.PlayLyricInfo", method = "GetPlayLyricInfo",
                param = new { songMID = songId, trans = 1 } },
        });
        using var lyric = await http.PostAsync(MusicUrl, payload, token,
            "https://y.qq.com/", LyricsDiagnosticStage.Lyric);
        try
        {
            var document = ParseLyrics(lyric.RootElement, token);
            var credits = document.Lines.Take(24).Where(line => line.Start <= TimeSpan.FromSeconds(10))
                .Select(line => VocalCredit.Match(line.Text.Trim())).Where(match => match.Success)
                .Select(match => match.Groups[1].Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
            reportVocalCredits(credits);
            return document;
        }
        catch (LyricsProviderRejectedException error)
        {
            if (error.ApiCode is 1000 or 2001 or 101010 or 401 or 429)
                http.QqSession?.ReportAccess(generation, false, error.ApiCode);
            throw;
        }
    }

    private LyricsDocument ParseLyrics(JsonElement root, CancellationToken token)
    {
        ThrowIfRejected(root);
        var encoded = root.TryGetProperty("req_1", out var reply);
        var body = root;
        if (encoded)
        {
            ThrowIfRejected(reply);
            if (!reply.TryGetProperty("data", out body) || body.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("QQ lyrics returned unsupported data.");
        }
        if (!body.TryGetProperty("lyric", out var text) || text.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("QQ lyrics returned an unsupported lyric shape.");
        token.ThrowIfCancellationRequested();
        string Decode(string value)
        {
            if (encoded && value.Length > 0)
            {
                try { value = StrictUtf8.GetString(Convert.FromBase64String(value)); }
                catch (Exception error) when (error is FormatException or DecoderFallbackException)
                { throw new InvalidDataException("QQ lyrics returned invalid encoded text.", error); }
            }
            return WebUtility.HtmlDecode(value);
        }
        var original = Decode(Text(body, "lyric"));
        var translated = Decode(Text(body, "trans"));
        LyricsRequestTrace.Active?.Write("lyric-fields", new { provider = "QqMusic", originalPresent = original.Length > 0,
            translationPresent = translated.Length > 0, encoded });
        var document = LyricsParser.Parse(original, Kind, translated) with { ProviderDataRevision = DataRevision };
        // QQ's own renderer treats // as a missing translation, including credit rows.
        LyricsLine[]? cleaned = null;
        for (var i = 0; i < document.Lines.Count; i++)
        {
            var line = document.Lines[i];
            if (!line.Secondary.AsSpan().Trim().SequenceEqual("//")) continue;
            cleaned ??= document.Lines.ToArray();
            cleaned[i] = line with { Secondary = null, TranslationOrigin = LyricsTranslationOrigin.None,
                TranslationLanguage = null, TranslationLanguageIsExplicit = null };
        }
        if (cleaned is not null) document = document with { Lines = cleaned };
        token.ThrowIfCancellationRequested();
        return document;
    }

    internal static JsonElement SearchSongs(JsonElement root)
    {
        // Accept the legacy data/song shape as well as the current batched wrapper.
        // Both still pass independent status, array and recording validation.
        var modern = root.TryGetProperty("req_1", out var reply);
        if (!modern) reply = root;
        if (reply.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("QQ search returned an unsupported request wrapper.");
        ThrowIfRejected(reply);
        if (!reply.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("QQ search returned unsupported data.");
        if (data.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            var filtered = Number(meta, "is_filter");
            var code = Number(meta, "ret");
            LyricsRequestTrace.Active?.Write("search-status", new { provider = "QqMusic", code, filtered });
            // A success envelope can still suppress every result. This is a rejected
            // request, not proof that the recording or its translation does not exist.
            if (filtered < 0 || code != 0)
                throw new LyricsProviderRejectedException("QQ search result access was rejected.", (int)(code != 0 ? code : filtered));
        }
        var body = data;
        if (modern && (!data.TryGetProperty("body", out body) || body.ValueKind != JsonValueKind.Object))
            throw new InvalidDataException("QQ search returned an unsupported body.");
        if (
            !body.TryGetProperty("song", out var song) || song.ValueKind != JsonValueKind.Object ||
            !song.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("QQ search returned an unsupported result shape.");
        return list;
    }

    private static string Field(JsonElement item, string primary, string legacy)
    {
        var value = Text(item, primary);
        return string.IsNullOrWhiteSpace(value) ? Text(item, legacy) : value;
    }

    private static void ThrowIfRejected(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("QQ returned an unsupported response shape.");
        foreach (var property in StatusFields)
        {
            if (!root.TryGetProperty(property, out var value)) continue;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var code))
                throw new InvalidDataException("QQ returned an unsupported status code.");
            if (code != 0) throw new LyricsProviderRejectedException("QQ lyrics API rejected the request.", code);
        }
    }
}
