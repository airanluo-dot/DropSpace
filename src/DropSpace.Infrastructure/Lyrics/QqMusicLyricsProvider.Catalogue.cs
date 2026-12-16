using System.Text.Json;
using DropSpace.Core.Lyrics;
using static DropSpace.Infrastructure.Lyrics.LyricsHttpClient;

namespace DropSpace.Infrastructure.Lyrics;

public sealed partial class QqMusicLyricsProvider
{
    internal static bool FilteredDesktopSearch(JsonElement root) =>
        Success(root) && root.TryGetProperty("req_1", out var part) && Success(part) &&
        part.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
        Number(meta, "is_filter") == -2 && Text(meta, "ret") == "0" && Text(meta, "sum") == "0" &&
        data.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object &&
        body.TryGetProperty("song", out var song) && song.ValueKind == JsonValueKind.Object &&
        song.TryGetProperty("list", out var rows) && rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() == 0;

    private async Task<List<JsonElement>> PublicDetailsAsync(string terms, HashSet<string> seen, CancellationToken token)
    {
        // A suggestion is only a pointer. It lacks release, timing and structured
        // credits. Resolve the bounded set in one public song-detail request
        // and bind each result to its exact ID before ordinary catalogue scoring.
        using var hints = await HintsAsync(terms, token).ConfigureAwait(false);
        var list = HintList(hints.RootElement, "song");
        var ids = new List<string>(4);
        var payload = new Dictionary<string, object> { ["comm"] = WebClient(("0", 5381)) };
        foreach (var item in list.EnumerateArray().Take(4))
        {
            if (seen.Count == LyricsCandidateRequests.MaximumCandidates) break;
            var mid = Text(item, "mid");
            if (!ValidId(mid) || !seen.Add(mid)) continue;
            ids.Add(mid);
            payload["req_" + ids.Count] = new { module = "music.pf_song_detail_svr", method = "get_song_detail_yqq",
                param = new { song_mid = mid } };
        }
        if (ids.Count == 0 || !SignedOut) return [];
        using var details = await http.PublicQqSearchAsync(MusicUrl, JsonSerializer.Serialize(payload), token).ConfigureAwait(false);
        RequireSuccess(details.RootElement);
        var rows = new List<JsonElement>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            if (!details.RootElement.TryGetProperty("req_" + (i + 1), out var part)) continue;
            RequireSuccess(part);
            if (!part.TryGetProperty("data", out var fields) || fields.ValueKind != JsonValueKind.Object ||
                !fields.TryGetProperty("track_info", out var track) || Text(track, "mid") != ids[i] || !Complete(track)) continue;
            rows.Add(track.Clone());
        }
        if (rows.Count == 0) throw new InvalidDataException("QQ returned no verifiable song details.");
        return rows;
    }

    private async Task<List<JsonElement>> AlbumTracksAsync(LyricsQuery query, string terms, CancellationToken token)
    {
        using var hints = await HintsAsync(terms, token).ConfigureAwait(false);
        var albums = HintList(hints.RootElement, "album").EnumerateArray().Take(4).Where(album =>
            LyricsCandidateRules.SameReleaseTitle(query.Album, Text(album, "name")) &&
            LyricsMatcher.AreArtistCreditsCompatible(query.ArtistCandidates[0], Text(album, "singer"))).ToArray();
        if (albums.Length != 1 || !SignedOut) return [];
        var mid = Text(albums[0], "mid");
        if (!ValidId(mid) || !long.TryParse(Text(albums[0], "id"), out var id) || id <= 0) return [];
        var payload = JsonSerializer.Serialize(new
        {
            comm = WebClient(("0", 5381)),
            req_1 = new { module = "music.musichallAlbum.AlbumSongList", method = "GetAlbumSongList",
                param = new { albumID = id, order = 2, begin = 0, num = 50 } },
        });
        using var response = await http.PublicQqSearchAsync(MusicUrl, payload, token).ConfigureAwait(false);
        RequireSuccess(response.RootElement);
        if (!response.RootElement.TryGetProperty("req_1", out var reply))
            throw new InvalidDataException("Missing QQ album response.");
        RequireSuccess(reply);
        if (!reply.TryGetProperty("data", out var data) || Text(data, "albumMid") != mid ||
            !data.TryGetProperty("songList", out var songs) || songs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Unconfirmed QQ release.");
        var rows = new List<JsonElement>();
        foreach (var entry in songs.EnumerateArray().Take(50))
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("songInfo", out var song) ||
                NestedText(song, "album", "mid") != mid || !Complete(song) ||
                !LyricsCandidateRules.SameReleaseTitle(query.Album, NestedText(song, "album", "name")) ||
                LyricsMatcher.DurationError(query, Number(song, "interval")) > 1) continue;
            rows.Add(song.Clone());
        }
        return rows;
    }

    private Task<JsonDocument> HintsAsync(string terms, CancellationToken token)
    {
        var url = "https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?inCharset=utf-8&outCharset=utf-8&format=json&key=" + Escape(terms);
        return http.PublicQqSearchAsync(url, null, token);
    }

    private static JsonElement HintList(JsonElement root, string type)
    {
        RequireSuccess(root);
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty(type, out var set) || set.ValueKind != JsonValueKind.Object ||
            !set.TryGetProperty("itemlist", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Unexpected QQ catalogue suggestions.");
        return list;
    }

    private static bool ValidId(string mid) => mid.Length is > 0 and <= 64 && mid.All(char.IsAsciiLetterOrDigit);

    private static bool Complete(JsonElement song) =>
        ValidId(Text(song, "mid")) && Number(song, "interval") > 0 &&
        !string.IsNullOrWhiteSpace(Text(song, "name")) && !string.IsNullOrWhiteSpace(NestedText(song, "album", "name")) &&
        song.TryGetProperty("singer", out var singers) && singers.ValueKind == JsonValueKind.Array &&
        singers.GetArrayLength() is > 0 and <= 100 &&
        singers.EnumerateArray().All(singer => !string.IsNullOrWhiteSpace(Text(singer, "name")));

    private static bool Success(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && Text(value, "code") == "0";

    private static void RequireSuccess(JsonElement value)
    {
        ThrowIfRejected(value);
        if (!Success(value)) throw new InvalidDataException("Missing QQ catalogue status.");
    }
}
