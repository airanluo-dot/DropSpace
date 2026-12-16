using System.Net;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using DropSpace.Infrastructure.Lyrics;

internal static class QqCatalogueChecks
{
    internal static async Task RunAsync(Action<bool, string> check, CancellationToken token)
    {
        var query = new LyricsQuery("Home", "Singer", "Record", TimeSpan.FromSeconds(180));
        var settings = new LyricsSettings { Provider = LyricsProviderKind.QqMusic, SearchRemainingProviders = false };
        async Task<LyricsQueryResult> LookupAsync(Responses responses, LyricsQuery input)
        {
            using var client = new HttpClient(responses);
            var service = new LyricsService(new LyricsProviderRegistry(new LyricsHttpClient(client), () => ""));
            return await service.QueryDetailedAsync(input, settings, token);
        }
        var matches = new Responses("songs");
        var found = await LookupAsync(matches, query);
        check(found.Document.Match?.CandidateId == "right" && matches is { Count: 4, Cookies: 0 } &&
            matches.Bodies.SequenceEqual(["right"]), "QQ suggestions require matching IDs and exclude a hidden Live version");

        var release = new Responses("album");
        var bilingual = await LookupAsync(release, query with { Title = "별밤" });
        check(bilingual.Document.Match?.CandidateId == "albumTrack" && release.Bodies.SequenceEqual(["albumTrack"]) &&
            release.Hints == 3 && release.Cookies == 0, "QQ bilingual title found through the verified album");
        var mismatch = new Responses("otherAlbum");
        check((await LookupAsync(mismatch, query with { Title = "별밤" })).Document.Lines.Count == 0 && mismatch.Bodies.Count == 0,
            "QQ ignores tracks from an unrelated release in a batch response");
        var empty = new Responses("empty");
        check((await LookupAsync(empty, query)).Status == LyricsQueryStatus.NotFound && empty.Hints == 0,
            "A completed QQ miss stays distinct from an unavailable catalogue");
        foreach (var refusal in new[] { "403", "2001" })
        {
            var denied = new Responses(refusal);
            check((await LookupAsync(denied, query)).Status == LyricsQueryStatus.Failed && denied.Count == 1,
                "No extra QQ calls on refusal " + refusal);
        }
        foreach (var status in new[] { "429", "nested-limit" })
        {
            var limited = new Responses(status);
            using var client = new HttpClient(limited);
            var service = new LyricsService(new LyricsProviderRegistry(new LyricsHttpClient(client), () => ""));
            var first = await service.QueryDetailedAsync(query, settings, token);
            var again = await service.QueryDetailedAsync(query, settings, token, refresh: true);
            check(first.Status == LyricsQueryStatus.Failed && again.Status == LyricsQueryStatus.Failed &&
                limited.Count == 1, "QQ refresh respects " + status);
        }
    }

    private sealed class Responses(string scenario) : HttpMessageHandler
    {
        public int Count, Cookies, Hints;
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            if (request.Headers.Contains("Cookie")) Cookies++;
            HttpResponseMessage Reply(object data, HttpStatusCode status = HttpStatusCode.OK) => new(status)
            {
                RequestMessage = request, Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json"),
            };
            if (request.RequestUri?.Host == "c.y.qq.com")
            {
                Hints++;
                var ids = scenario == "songs" ? new[] { "live", "mismatch", "right", "right" } : [];
                return Reply(new { code = 0, data = new
                {
                    song = new { itemlist = ids.Select(mid => new { mid }) },
                    album = new { itemlist = new[] { new { id = "55", mid = "rec", name = "Record", singer = "Singer" } } },
                } });
            }
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (json.RootElement.GetProperty("comm").EnumerateObject().Any(property =>
                property.Name is not ("ct" or "cv" or "format" or "inCharset" or "outCharset" or "notice" or "platform" or "needNewCode")))
                throw new InvalidDataException("Unexpected account metadata.");
            var first = json.RootElement.GetProperty("req_1");
            object Song(string mid, string name = "Home", string title = "Home") => new
            {
                mid, name, title, interval = 180, singer = new[] { new { name = "Singer" } }, album = new { name = "Record", mid = "rec" },
            };
            static object Detail(object track) => new { code = 0, data = new { track_info = track } };
            switch (first.GetProperty("method").GetString())
            {
                case "DoSearchForQQMusicDesktop":
                    if (scenario == "403") return Reply(new { }, HttpStatusCode.Forbidden);
                    if (scenario == "429") return Reply(new { }, HttpStatusCode.TooManyRequests);
                    if (scenario == "nested-limit") return Reply(new { code = 0, req_1 = new { code = 429 } });
                    if (scenario == "2001") return Reply(new { code = 0, req_1 = new { code = 2001 } });
                    return Reply(new { code = 0, req_1 = new { code = 0, data = new
                    {
                        meta = new { ret = 0, sum = 0, is_filter = scenario == "empty" ? 0 : -2 },
                        body = new { song = new { list = Array.Empty<object>() } },
                    } } });
                case "get_song_detail_yqq":
                    return Reply(new { code = 0, req_1 = Detail(Song("live", title: "Home (Live)")),
                        req_2 = Detail(Song("unrequested")), req_3 = Detail(Song("right")) });
                case "GetAlbumSongList":
                    return Reply(new { code = 0, req_1 = new { code = 0, data = new
                    {
                        albumMid = scenario == "otherAlbum" ? "other" : "rec",
                        songList = new[] { new { songInfo = Song("albumTrack", "Starlight", "Starlight (별밤)") } },
                    } } });
                case "GetPlayLyricInfo":
                    Bodies.Add(first.GetProperty("param").GetProperty("songMID").GetString()!);
                    return Reply(new { code = 0, req_1 = new { code = 0, data = new
                    { lyric = Convert.ToBase64String(Encoding.UTF8.GetBytes("[00:01]one\n[00:05]two")) } } });
                default: throw new InvalidDataException("Unexpected provider operation.");
            }
        }
    }
}
