using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using DropSpace.Core.Models;
using DropSpace.Infrastructure.Lyrics;
using static DropSpace.Core.Models.LyricsProviderKind;

// Real provider adapters and Rules orchestration, no accounts or network.
// All bodies are invented. Each run owns a fresh cache and local LRC folder.
var root = Directory.CreateTempSubdirectory("DropSpace-lyrics-");
try
{
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var token = stop.Token;
    var query = LyricsQuery.FromSession(MediaSessionSnapshot.Empty with
    {
        SourceAppUserModelId = "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App",
        TrackTitle = "又是艷陽天", Artist = "郭靜", AlbumArtist = "郭靜", AlbumTitle = "陪著我的時候想著她",
        Timeline = new(TimeSpan.FromSeconds(30), TimeSpan.Zero, TimeSpan.FromSeconds(282), 1, DateTimeOffset.UtcNow),
    });
    var settings = new LyricsSettings { Provider = NetEase, BackupProvider = Lrclib, SearchRemainingProviders = false };
    var cache = new LyricsCache(Path.Combine(root.FullName, "cache"));
    var diagnostics = new ConcurrentQueue<LyricsDiagnostic>();
    var transport = new Fixtures();
    using var client = new HttpClient(transport);
    LyricsService Create() => new(new LyricsProviderRegistry(new LyricsHttpClient(client, diagnostics.Enqueue),
        () => root.FullName), cache, diagnostics.Enqueue);
    var service = Create();
    var previews = new ConcurrentQueue<LyricsDocument>();
    var result = await service.QueryDetailedAsync(query, settings, token, reportOriginal: previews.Enqueue);
    Check(result.Document.Match?.CandidateId == "233846" && result.Document.HasSynchronizedTiming &&
        result.Document.Lines[0].Words.Count == 2 && previews.Any(x => x.Provider == NetEase), "Timed duet vs plain fallback");
    Check(diagnostics.Any(d => d is { Outcome: LyricsDiagnosticOutcome.Malformed, ApiCode: 200, HttpStatus: 200 }),
        "Opaque NetEase success envelope");
    Check(transport.Requests.Count(url => url.Host == "music.163.com") == 3 &&
        transport.Requests.All(url => url.Host is "music.163.com" or "lrclib.net"), "Allowed providers and bounded recovery");
    var count = transport.Requests.Count;
    transport.Offline = true;
    var warm = await Create().QueryDetailedAsync(query, settings, token);
    Check(warm.Document.Match?.CandidateId == result.Document.Match?.CandidateId && transport.Requests.Count == count,
        "Disk reuse after restart");
    var refresh = await service.QueryDetailedAsync(query, settings, token, refresh: true);
    Check(transport.Requests.Count > count && refresh.Document.Match?.CandidateId == "233846", "Refresh offline keeps verified body");
    transport.Offline = false;
    var simple = new LyricsQuery("Example", "Singer", "Record", TimeSpan.FromSeconds(180));
    foreach (var provider in new[] { QqMusic, Kugou, Amll })
    {
        var single = settings with { Provider = provider, BackupProvider = null };
        var match = await service.QueryDetailedAsync(simple, single, token);
        Check(match.Status == LyricsQueryStatus.Found && match.Document.Provider == provider &&
            match.Document.HasSynchronizedTiming && match.Document.Lines.Count == 2, provider + " adapter");
        if (provider == Amll)
            Check(match.Document.Match?.DurationSeconds == 0 && match.Document.Lines[0].Words.Count == 2, "TTML without fabricated duration");
        if (provider == QqMusic)
            Check(match.Document.Lines[0].Secondary is null && match.Document.Lines[1].Secondary is not null, "Missing translation marker");
    }

    var lrclib = settings with { Provider = Lrclib, BackupProvider = null };
    var korean = new LyricsQuery("밤편지", "아이유", "Palette", TimeSpan.FromSeconds(253.293));
    var bilingual = await service.QueryDetailedAsync(korean, lrclib, token);
    Check(bilingual.Document.Match?.CandidateId == "40716430" &&
        LyricsMatcher.Score(korean, bilingual.Document.Match) >= 4, "Bilingual release with complete performer credit");
    count = transport.Requests.Count;
    Check((await Create().QueryDetailedAsync(korean, lrclib, token)).Status == LyricsQueryStatus.Found &&
        transport.Requests.Count == count, "Bilingual aliases survive disk validation");
    var shortTrack = simple with { Title = "Cue", Duration = TimeSpan.FromSeconds(9) };
    var timed = await service.QueryDetailedAsync(shortTrack, lrclib, token);
    Check(timed.Document.Match?.CandidateId == "short-timed" && timed.Document.Lines.Count == 1, "Short timed release outranks plain get");
    var instrumental = await service.QueryDetailedAsync(simple with { Title = "Instrumental" }, lrclib, token);
    Check(instrumental.Document.BodyQuality == LyricsBodyQuality.ConfirmedInstrumental &&
        instrumental.Status == LyricsQueryStatus.Found, "Explicit instrumental");
    var wrong = await service.QueryDetailedAsync(korean with { Artist = "Other" }, lrclib, token);
    Check(wrong.Status == LyricsQueryStatus.NotFound, "Wrong artist rejected");
    Check(diagnostics.Any(d => d is { Provider: Lrclib, HttpStatus: 404, Outcome: LyricsDiagnosticOutcome.NoMatch }),
        "Exact miss distinguished from transport failure");

    // Use the actual Beta 4 key shape. An older hit still has to pass current
    // canonical recording and timing checks, even with no network available.
    var oldQuery = simple with { Title = "Earlier", TrackIdentity = "previous" };
    var oldKey = JsonSerializer.Serialize(new
    {
        version = "source-v11-recording-timing", matcher = "recording-identity-v7-corroborated-catalogue",
        primary = Lrclib, backup = (LyricsProviderKind?)null, lrclib.SearchRemainingProviders,
        oldQuery.TrackIdentity, oldQuery.Title, oldQuery.Artist, oldQuery.AlbumArtist, oldQuery.Album,
        durationTicks = oldQuery.Duration.Ticks,
    });
    var oldDocument = LyricsParser.Parse("[00:02]one\n[00:03]two", Lrclib)
        .Bind(oldQuery, oldQuery.Title, oldQuery.Artist, oldQuery.Album, 180, 13, "legacy") with { ProviderDataRevision = 2 };
    await cache.WriteDocumentAsync(oldKey, oldDocument, cache.Generation, token);
    count = transport.Requests.Count;
    transport.Offline = true;
    var previous = await Create().QueryDetailedAsync(oldQuery, lrclib, token);
    Check(previous.Document.Match?.CandidateId == "legacy" && transport.Requests.Count == count, "Verified Beta 4 cache stays offline");
    var incorrect = oldDocument with { Match = oldDocument.Match! with { CanonicalTitle = "Earlier (Live)" } };
    await cache.WriteDocumentAsync(oldKey, incorrect, cache.Generation, token);
    var refused = await Create().QueryDetailedAsync(oldQuery, lrclib, token);
    Check(refused.Status == LyricsQueryStatus.Failed && refused.Document.Lines.Count == 0, "Conflicting cached edition rejected");
    transport.Offline = false;

    var local = settings with { Mode = LyricsMode.LocalLrc, SearchRemainingProviders = true };
    count = transport.Requests.Count;
    await File.WriteAllTextAsync(Path.Combine(root.FullName, "郭静 - 又是艳阳天.lrc"),
        "[offset:250]\n[00:30.00]one\n[00:32.00]two", token);
    var file = await service.QueryDetailedAsync(query, local, token);
    Check(file.Document.Provider == LocalLrc && file.Document.Lines[0].Start == TimeSpan.FromSeconds(29.75) &&
        transport.Requests.Count == count, "Local LRC across scripts stays offline");

    await QqCatalogueChecks.RunAsync(Check, token);

    // The local translation worker can lose memory admission between rows.
    // Keep valid earlier rows, but a partial result must not reach disk.
    Check(CpuInferenceMemoryPolicy.RequiredForModel(AiLyricsModelCatalog.ExperimentalPlain) == 4L << 30 &&
        CpuInferenceMemoryPolicy.RequiredForModel(AiLyricsModelCatalog.ExperimentalLargePlain) == 13L << 30,
        "Displayed CPU admission includes the system reserve for each model");
    var aiCache = new AiLyricsCache(cache);
    var coordinator = new PlainHyLyricsCoordinator(aiCache);
    var englishDocument = LyricsLanguagePolicy.Prepare(new LyricsDocument([
        new LyricsLine(TimeSpan.Zero, TimeSpan.FromSeconds(4), "The first bus crosses the empty square.", null, []),
        new LyricsLine(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), "There is one light left in the rain.", null, [])
    ], LocalLrc), "zh-Hans", new("__label__en", .99));
    var identity = PlainHyLyricsProtocol.InferenceIdentity(new string('a', 64));
    var called = 0;
    var partial = await coordinator.TranslateAsync(simple, englishDocument, "zh-Hans", identity, aiCache.Generation,
        (_, _) => ++called == 1 ? Task.FromResult("首班车驶过空荡的广场。") : throw new InferenceResourcesUnavailableException(), token);
    Check(called == 2 && partial.Outcome == LyricsTranslationOutcome.ResourcesUnavailable &&
        partial.Document.Lines[0].Secondary == "首班车驶过空荡的广场。" &&
        partial.Document.Lines[1].TranslationReason == "inference-resources-unavailable",
        "Memory admission preserves useful rows without counting a worker failure");
    Check(await coordinator.TryGetCachedAsync(simple, englishDocument, "zh-Hans", identity, token) is null,
        "Resource-limited partial translations stay out of the cache");
    var broken = await coordinator.TranslateAsync(simple, englishDocument, "zh-Hans", identity, aiCache.Generation,
        (_, _) => throw new IOException(), token);
    Check(broken.Outcome == LyricsTranslationOutcome.Failed, "Actual worker I/O failures stay failures");
    var retried = await coordinator.TranslateAsync(simple, englishDocument, "zh-Hans", identity, aiCache.Generation,
        (text, _) => Task.FromResult(text.Contains("bus", StringComparison.Ordinal) ?
            "首班车驶过空荡的广场。" : "雨中还剩一盏灯。"), token);
    Check(retried.Outcome == LyricsTranslationOutcome.Translated && retried.Document.Lines.All(
        line => line.TranslationOrigin == LyricsTranslationOrigin.LocalAi), "Retry after memory admission succeeds");
    var clock = new CatalogueClock();
    var sessionSource = new NetEaseLyricsProvider(new(client), clock);
    await sessionSource.QueryAsync(query, token);
    count = transport.Requests.Count;
    var nextSong = query with { Title = "又是艳阳天", Artist = "郭静", Album = "陪着我的时候想着她" };
    var nextResult = await sessionSource.QueryAsync(nextSong, token);
    Check(nextResult.HasSynchronizedTiming && transport.Requests.Skip(count).First().AbsolutePath == "/api/search/get",
        "A working catalogue shape avoids repeated opaque lookups");
    count = transport.Requests.Count;
    clock.Minutes = 11;
    await sessionSource.QueryAsync(query, token);
    Check(transport.Requests.Skip(count).First().AbsolutePath == "/api/search/get/web", "Catalogue hint expires");
    count = transport.Requests.Count;
    await sessionSource.QueryAsync(query with { BypassProviderResponseCache = true }, token);
    Check(transport.Requests.Skip(count).First().AbsolutePath == "/api/search/get/web", "Manual refresh probes the default representation");
    sessionSource.ClearResponseCache();
    count = transport.Requests.Count;
    await sessionSource.QueryAsync(query, token);
    Check(transport.Requests.Skip(count).First().AbsolutePath == "/api/search/get/web", "Clearing the cache retires endpoint hints");

    // The HTTP body arrives before language identification. A complete
    // publication should keep its bytes when late metadata changes the key.
    clock.Minutes = 0;
    var identified = new NetEaseLyricsProvider(new(client), clock, new EnglishFixture());
    var english = simple with { Title = "Daybreak", PreferredTranslationLanguage = "en", TrackIdentity = "first" };
    var firstBody = await identified.QueryAsync(english, token);
    count = transport.Requests.Count;
    clock.Minutes = 1;
    var returned = await identified.QueryAsync(english with { Duration = TimeSpan.FromSeconds(180.25), TrackIdentity = "next" }, token);
    Check(firstBody.TranslationAdmission?.Decision == LyricsWholeTrackDecision.OriginalTarget &&
        returned.Match?.TrackIdentity == "next" && transport.Requests.Count == count,
        "Confirmed originals retain their response without inheriting the previous request identity");
    clock.Minutes = 2;
    await identified.QueryAsync(english with { PreferredTranslationLanguage = "zh-Hans" }, token);
    Check(transport.Requests.Skip(count).Count(url => url.AbsolutePath == "/api/song/lyric") == 1,
        "An unsatisfied translation target still fetches a fresh response");

    var solo = settings with { BackupProvider = null };
    var limited = await service.QueryDetailedAsync(simple with { Title = "Limited" }, solo, token);
    count = transport.Requests.Count;
    var cooled = await service.QueryDetailedAsync(simple, solo, token, refresh: true);
    Check(limited.Status == LyricsQueryStatus.Failed && cooled.Status == LyricsQueryStatus.Failed &&
        transport.Requests.Count == count && diagnostics.Any(d => d.Outcome == LyricsDiagnosticOutcome.RateLimited),
        "No alternate search or manual bypass on rate limit");

    var late = new LateProvider();
    var pending = new LyricsService(new LyricsProviderRegistry([late]));
    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
    var stalePublished = false;
    var old = pending.QueryDetailedAsync(simple with { Title = "Old" }, solo, cancel.Token,
        reportOriginal: _ => stalePublished = true);
    await late.Started.Task.WaitAsync(token);
    cancel.Cancel();
    var next = await pending.QueryDetailedAsync(simple, solo, token);
    late.Release.SetResult();
    await late.Returned.Task.WaitAsync(token);
    try { await old; throw new InvalidOperationException("Cancelled query returned a winner."); }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    Check(!stalePublished && next.Document.Match?.Title == "Example", "Ignored cancellation cannot overwrite next song");
    await TranslationServiceChecks.RunAsync(Path.Combine(root.FullName, "translation"), Check);
}
finally { root.Delete(recursive: true); }

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}

sealed class EnglishFixture : ILyricsLanguageIdentifier
{
    public Task<LyricsDocument> PrepareAsync(LyricsDocument document, string targetLanguage, CancellationToken token) =>
        Task.FromResult(LyricsLanguagePolicy.Prepare(document, targetLanguage, new("__label__en", .99)));
}

sealed class CatalogueClock : TimeProvider
{
    public int Minutes { get; set; }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => TimeSpan.FromMinutes(Minutes).Ticks;
}

sealed class LateProvider : IProgressiveLyricsProvider
{
    public LyricsProviderKind Kind => NetEase;
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken token) => QueryAsync(query, token, _ => { });
    public async Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken token, Action<LyricsDocument> report)
    {
        if (query.Title == "Old") { Started.SetResult(); await Release.Task; }
        var doc = LyricsParser.Parse("[00:01]one\n[00:03]two", Kind).Bind(query, query.Title, query.Artist,
            query.Album, 180, 13, query.Title);
        report(doc);
        if (query.Title == "Old") Returned.SetResult();
        return doc;
    }
}

sealed class Fixtures : HttpMessageHandler
{
    public ConcurrentQueue<Uri> Requests { get; } = new();
    public bool Offline { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue(uri);
        if (Offline) throw new HttpRequestException("offline");
        var query = Uri.UnescapeDataString(uri.Query);
        HttpResponseMessage Json(object data, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { RequestMessage = request, Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json") };
        const string lrc = "[00:01]one\n[00:03]two";
        static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        switch (uri.Host)
        {
            case "music.163.com":
                if (query.Contains("Limited")) return Json(new { code = 405 });
                if (query.Contains("Daybreak")) return Json(new { code = 200, result = new { songs = new[] {
                    new { id = 42, name = "Daybreak", artists = new[] { new { name = "Singer" } },
                        album = new { name = "Record" }, duration = 180000 } } } });
                if (query.Contains("id=42&")) return Json(new { code = 200, lrc = new
                    { lyric = "[00:01]The morning has just begun\n[00:04]The light is moving over the windows" } });
                if (uri.AbsolutePath.EndsWith("/web", StringComparison.Ordinal)) return Json(new { code = 200, result = "opaque" });
                if (uri.AbsolutePath == "/api/search/get")
                    return Json(new { code = 200, result = new { songs = new[] {
                        new { id = 1, name = "又是艳阳天 (Live)", artists = new[] { new { name = "郭静" } },
                            album = new { name = "陪着我的时候想着她" }, duration = 282000 },
                        new { id = 233846, name = "又是艳阳天", artists = new[] { new { name = "郭静" }, new { name = "韦礼安" } },
                            album = new { name = "陪着我的时候想着她" }, duration = 282320 },
                    } } });
                if (query.Contains("id=233846"))
                    return Json(new { code = 200, yrc = new { lyric = "[1000,2000](1000,1000,0)a(2000,1000,0)b\n[3000,1000](3000,1000,0)c" } });
                break;
            case "lrclib.net":
                if (query.Contains("Instrumental"))
                    return Json(uri.AbsolutePath == "/api/get" ? new { id = 5, trackName = "Instrumental",
                        artistName = "Singer", albumName = "Record", duration = 180, instrumental = true } : Array.Empty<object>());
                if (query.Contains("Cue"))
                {
                    if (!query.Contains("album_name")) return Json(Array.Empty<object>());
                    var row = new { id = "short", trackName = "Cue", artistName = "Singer", albumName = "Record",
                        duration = 9, plainLyrics = "body", syncedLyrics = "" };
                    return Json(uri.AbsolutePath == "/api/get" ? row : new[] {
                        row with { id = "short-timed", syncedLyrics = "[00:01]body" } });
                }
                if (uri.AbsolutePath == "/api/get") return Json(new { }, HttpStatusCode.NotFound);
                if (query.Contains("밤편지"))
                    return Json(new[] { new { id = 40716430, trackName = "Through the Night (밤편지)",
                        artistName = "IU", albumName = "Palette", duration = 253, syncedLyrics = lrc } });
                return Json(new[] { new { id = 2, trackName = "又是艷陽天", artistName = "郭靜",
                    albumName = "陪著我的時候想著她", duration = 282, plainLyrics = "ab\nc" } });
            case "u.y.qq.com":
                var payload = await request.Content!.ReadAsStringAsync(token);
                if (payload.Contains("DoSearchForQQMusicDesktop"))
                    return Json(new { code = 0, req_1 = new { code = 0, data = new { body = new { song = new {
                        list = new[] { new { mid = "qq", name = "Example", singer = new[] { new { name = "Singer" } },
                            album = new { name = "Record" }, interval = 180 } } } } } } });
                return Json(new { code = 0, req_1 = new { code = 0, data = new { lyric = Encode(lrc), trans = Encode("[00:01]//\n[00:03]二") } } });
            case "lyrics.kugou.com":
                if (uri.AbsolutePath == "/search") return Json(new { status = 200, candidates = new[] {
                    new { id = 3, song = "Example", singer = "Singer", album = "Record", duration = 180000, accesskey = "fixture" } } });
                return Json(new { status = 200, content = query.Contains("fmt=krc") ? "invalid" : Encode(lrc) });
            case "api.amll.dev":
                if (uri.AbsolutePath.EndsWith("/search", StringComparison.Ordinal))
                    return Json(new { status = 200, data = new { items = new[] {
                        new { id = 4, musicNames = new[] { "Example" }, artistNames = new[] { "Singer" }, albumNames = new[] { "Record" } } } } });
                return Json(new { status = 200, data = new { id = 4, format = "ttml", lyrics =
                    """<tt><body><p begin="1s" end="3s"><span begin="1s" end="2s">a</span><span begin="2s" end="3s">b</span></p><p begin="3s" end="4s">c</p></body></tt>""" } });
        }
        throw new InvalidOperationException("Unexpected endpoint.");
    }
}
