using System.Collections.Frozen;
using System.Text.Json;

namespace DropSpace.Core.Lyrics;

// A small pinned catalogue of names, not a translation service or fuzzy identity rule.
// Search expansion never mutates the original media query or provider metadata.
internal static class LyricsNameAliases
{
    private static readonly Lazy<Catalogue> Names = new(Load);
    private sealed record Song(string Title, bool CanConfirmRecording);
    private sealed record Artist(string Name, string Key, FrozenDictionary<string, Song> Songs);
    private sealed record Catalogue(FrozenDictionary<string, Artist> Artists);

    internal static string CanonicalNormalizedArtist(string normalized)
    {
        var key = ArtistCreditOrthography.FoldNormalized(normalized);
        return Names.Value.Artists.TryGetValue(key, out var artist) ? artist.Key : key;
    }

    internal static string? SearchTerm(string searchTitle, string completeArtist)
    {
        if (!Names.Value.Artists.TryGetValue(ArtistCreditOrthography.Fold(completeArtist), out var artist)) return null;
        var original = searchTitle;
        if (artist.Songs.TryGetValue(ArtistCreditOrthography.Fold(searchTitle), out var song))
            searchTitle = LyricsMatcher.SearchTitle(song.Title);
        var expanded = $"{searchTitle} {artist.Name}".Trim();
        return string.Equals(expanded, $"{original} {completeArtist}".Trim(),
            StringComparison.OrdinalIgnoreCase) ? null : expanded;
    }

    // The caller must independently verify complete artist credits, duration,
    // and both directions of language/version compatibility before using this.
    internal static bool AreRecordingTitlesEquivalent(string left, string right, string completeArtist)
    {
        if (!Names.Value.Artists.TryGetValue(ArtistCreditOrthography.Fold(completeArtist), out var artist)) return false;
        return artist.Songs.TryGetValue(TitleKey(left), out var a) && a.CanConfirmRecording &&
            artist.Songs.TryGetValue(TitleKey(right), out var b) && b.CanConfirmRecording &&
            TitleKey(a.Title) == TitleKey(b.Title);
    }

    private static string TitleKey(string title) => ArtistCreditOrthography.Fold(LyricsMatcher.SearchTitle(title));

    private static Catalogue Load()
    {
        using var stream = typeof(LyricsNameAliases).Assembly.GetManifestResourceStream(
            "DropSpace.Core.Lyrics.Data.RecordingNameAliases.json") ??
            throw new InvalidOperationException("Missing pinned recording name aliases.");
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 5 });
        if (document.RootElement.GetProperty("ver").GetInt32() != 1)
            throw new InvalidDataException("Unsupported recording name aliases version.");
        var artists = new Dictionary<string, Artist>(StringComparer.Ordinal);
        foreach (var entry in document.RootElement.GetProperty("singers").EnumerateObject().Take(16))
        {
            var name = entry.Value.GetProperty("name").GetString() ?? string.Empty;
            if (entry.Name.Length is 0 or > 256 || name.Length is 0 or > 256)
                throw new InvalidDataException("Invalid recording artist alias.");
            var songs = new Dictionary<string, Song>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in entry.Value.GetProperty("songs").EnumerateObject().Take(256))
            {
                var title = item.Value.GetString() ?? string.Empty;
                if (item.Name.Length is 0 or > 256 || title.Length is 0 or > 256)
                    throw new InvalidDataException("Invalid recording title alias.");
                // A display-name map does not establish equivalence of guest names.
                // Keep these rows useful for lookup without dropping collaboration evidence.
                var song = new Song(title, !LyricsMatcher.HasFeaturedArtistCredit(item.Name) &&
                    !LyricsMatcher.HasFeaturedArtistCredit(title));
                foreach (var key in new[] { TitleKey(item.Name), TitleKey(title) })
                {
                    if (songs.TryGetValue(key, out var existing) && existing != song) ambiguous.Add(key);
                    else songs[key] = song;
                }
            }
            foreach (var key in ambiguous) songs.Remove(key);
            var artist = new Artist(name, ArtistCreditOrthography.Fold(name), songs.ToFrozenDictionary(StringComparer.Ordinal));
            artists.Add(ArtistCreditOrthography.Fold(entry.Name), artist);
            artists.TryAdd(artist.Key, artist);
        }
        return new(artists.ToFrozenDictionary(StringComparer.Ordinal));
    }
}
