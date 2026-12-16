using DropSpace.Core.Lyrics;

namespace DropSpace.Infrastructure.Lyrics;

internal static class CatalogueTitles
{
    internal static string[] ReleaseAliases(LyricsQuery query, string title, string album, double duration,
        string? canonical = null)
    {
        var (name, alternate) = NamePair(title);
        return DifferentScripts(name, alternate) &&
            (canonical is null || canonical == title || LyricsMatcher.AreTitlesEquivalent(canonical, name)) &&
            LyricsCandidateRules.SameReleaseTitle(query.Album, album) &&
            LyricsMatcher.DurationError(query, duration) <= 1 && !LyricsMatcher.HasFeaturedArtistCredit(title) &&
            !LyricsMatcher.HasVersionConflict(name, title) ? [name, alternate] : [];
    }

    internal static (string Name, string Alternate) NamePair(string text)
    {
        var open = text.LastIndexOf('(');
        return open > 0 && text.EndsWith(')') ? (text[..open].Trim(), text[(open + 1)..^1].Trim()) : (text, "");
    }

    internal static bool DifferentScripts(string first, string second)
    {
        if (string.IsNullOrWhiteSpace(second)) return false;
        static bool Latin(string text) => text.Any(char.IsLetter) && text.Where(char.IsLetter).All(c => c <= '\u024f');
        static bool Other(string text) => text.Count(c => char.IsLetter(c) && c > '\u024f') >= 2;
        return Latin(first) && Other(second) || Latin(second) && Other(first);
    }
}
