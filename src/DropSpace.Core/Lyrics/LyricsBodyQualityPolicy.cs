namespace DropSpace.Core.Lyrics;

public enum LyricsBodyQuality { Usable, PlaceholderOnly, NoLyrics, ConfirmedInstrumental, RequestFailed, Ambiguous }

/// <summary>Whole-line service placeholders are not proof that a recording is instrumental.</summary>
public static class LyricsBodyQualityPolicy
{
    public const string Version = "body-quality-v1";
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "纯音乐，请欣赏", "纯音乐,请欣赏", "纯音乐请欣赏", "純音樂，請欣賞", "純音樂請欣賞",
        "此歌曲为没有填词的纯音乐，请您欣赏", "此歌曲为没有填词的纯音乐,请您欣赏",
        "此歌曲为没有填词的纯音乐", "暂无歌词", "暫無歌詞", "没有歌词", "純音樂", "纯音乐",
        "instrumental", "no lyrics", "no lyrics available", "lyrics not available", "lyrics unavailable",
    };
    public static LyricsBodyQuality Classify(LyricsDocument document, bool confirmedInstrumental = false)
    {
        var placeholders = Placeholders.GetAlternateLookup<ReadOnlySpan<char>>();
        var found = false;
        // A single sung line establishes a usable body. Only all-credit or
        // all-placeholder documents need a complete scan.
        foreach (var line in document.Lines)
        {
            var text = line.Text.AsSpan();
            foreach (var range in text.SplitAny("\r\n"))
            {
                var value = text[range].Trim();
                if (value.IsEmpty || LyricsLanguagePolicy.IsCredit(value)) continue;
                if (!placeholders.Contains(value.Trim("[]()【】。.!！").Trim())) return LyricsBodyQuality.Usable;
                found = true;
            }
        }
        if (found) return LyricsBodyQuality.PlaceholderOnly;
        return confirmedInstrumental ? LyricsBodyQuality.ConfirmedInstrumental : LyricsBodyQuality.NoLyrics;
    }

    public static LyricsDocument Normalize(LyricsDocument document)
    {
        var quality = document.Lines.Count == 0 && document.BodyQuality != LyricsBodyQuality.Usable
            ? document.BodyQuality : Classify(document);
        if (quality == document.BodyQuality && (quality == LyricsBodyQuality.Usable || document.Lines.Count == 0)) return document;
        return document with { Lines = quality == LyricsBodyQuality.Usable ? document.Lines : [], BodyQuality = quality };
    }
}
