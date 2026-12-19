using System.Buffers;

namespace DropSpace.Core.Lyrics;

public static class LyricsDisplayPolicy
{
    // Compact owns two single-line marquees. Untimed provider blocks retain their
    // full document text/IDs elsewhere; only these display strings lose line breaks.
    private static readonly SearchValues<char> LineBreaks = SearchValues.Create("\r\n\u0085\u2028\u2029");

    public static string CompactText(string? text)
    {
        if (text is null) return string.Empty;
        if (!text.AsSpan().ContainsAny(LineBreaks)) return text;
        return text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ')
            .Replace('\u0085', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ');
    }

    public static double CompactScrollOffset(LyricsLine? line, TimeSpan position, int delayMilliseconds,
        bool wordSyncedHighlighting, double highlightWidth, double textWidth, double viewportWidth)
    {
        if (line is null || !double.IsFinite(textWidth) || !double.IsFinite(viewportWidth) ||
            !double.IsFinite(highlightWidth) || textWidth <= 0 || viewportWidth <= 0) return 0;
        var overflow = Math.Max(0, textWidth - viewportWidth);
        var effectiveMilliseconds = position.TotalMilliseconds + Math.Clamp(delayMilliseconds, -30_000, 30_000);
        var scroll = wordSyncedHighlighting && line.Words.Count > 0
            ? highlightWidth - viewportWidth * 0.6
            : (effectiveMilliseconds - line.Start.TotalMilliseconds) / 1000 * 24 - viewportWidth / 3;
        return Math.Clamp(scroll, 0, overflow);
    }

    // The parser has already applied the file offset. Invert only the
    // user's display delay and let the session add its absolute media start.
    public static double? SeekSeconds(TimeSpan lineStart, TimeSpan duration, int delayMilliseconds)
    {
        var adjustment = Math.Clamp(delayMilliseconds, -30_000, 30_000) * TimeSpan.TicksPerMillisecond;
        var target = Math.Max(0, (double)lineStart.Ticks - adjustment);
        return target < duration.Ticks ? target / TimeSpan.TicksPerSecond : null;
    }

    public static bool IntersectsViewport(double left, double top, double width, double height,
        double viewportWidth, double viewportHeight) =>
        double.IsFinite(left) && double.IsFinite(top) && double.IsFinite(width) && double.IsFinite(height) &&
        double.IsFinite(viewportWidth) && double.IsFinite(viewportHeight) &&
        width > 0 && height > 0 && viewportWidth > 0 && viewportHeight > 0 &&
        left + width > 0 && top + height > 0 && left < viewportWidth && top < viewportHeight;

    public static LyricsPresentation Presentation(IReadOnlyList<LyricsLine> lines,
        LyricsHighlightFrame frame, TimeSpan position, int delayMilliseconds, int activeIndex = -1) =>
        Presentation(lines, frame, position, delayMilliseconds, activeIndex, null);

    public static LyricsPresentation Presentation(IReadOnlyList<LyricsLine> lines,
        LyricsHighlightFrame frame, TimeSpan position, int delayMilliseconds, int activeIndex, LyricsPresentation? previous)
    {
        if (lines.Count == 0) return new(false, null, false, false);
        if (frame.Line is { } active) return new(true, active, false, false, activeIndex);
        var time = position + TimeSpan.FromMilliseconds(Math.Clamp(delayMilliseconds, -30_000, 30_000));
        var cue = LyricsPlaybackTimeline.For(lines).At(time);
        if (cue.Anchor < 0) return new(false, null, false, false);
        var anchor = lines[cue.Anchor];
        var interlude = cue.Active < 0 && (time - cue.Start).TotalSeconds >= 3;
        var before = time < anchor.Start;
        // Clocks still drive interludes and pre-roll. An unchanged waiting
        // state can keep its record, but a new translation owns a new line.
        if (previous is { HasLyrics: true, IsWaiting: true } && previous.LineIndex == cue.Anchor &&
            ReferenceEquals(previous.Line, anchor) && previous.IsInterlude == interlude && previous.BeforeLine == before)
            return previous;
        return new(true, anchor, true, interlude, cue.Anchor, before);
    }

    // The rendered original may contain untimed punctuation and whitespace between
    // TTML spans. Both surfaces measure the provider words against that same text.
    public static (int Start, int End)[] WordTextRanges(LyricsLine line)
    {
        if (line.Words.Count == 0) return [];
        var ranges = new (int Start, int End)[line.Words.Count];
        if (MatchJoinedWords(line, ranges)) return ranges;

        var cursor = 0;
        for (var i = 0; i < ranges.Length; i++)
        {
            var word = line.Words[i].Text;
            var start = line.Text.IndexOf(word, cursor, StringComparison.Ordinal);
            if (start < 0) return [];
            cursor = start + word.Length;
            ranges[i] = (start, cursor);
        }
        return ranges;
    }

    private static bool MatchJoinedWords(LyricsLine line, (int Start, int End)[] ranges)
    {
        // Compare the trimmed concatenation without building a second complete
        // lyric. Leading/trailing word whitespace maps to a zero-width range.
        var text = line.Text.AsSpan();
        if (text.Trim().Length != text.Length) return false;
        var offset = 0;
        for (var i = 0; i < ranges.Length; i++)
        {
            var word = line.Words[i].Text.AsSpan();
            if (offset == 0) word = word.TrimStart();
            var length = Math.Min(word.Length, text.Length - offset);
            if (!word[..length].SequenceEqual(text.Slice(offset, length)) ||
                (length < word.Length && !word[length..].IsWhiteSpace())) return false;
            ranges[i] = (offset, offset + length);
            offset += length;
        }
        return offset == text.Length;
    }

    public static string? SecondaryPresentation(LyricsLine? line, string languageTag, bool enabled, bool showAiLabel = true)
    {
        var text = Secondary(line, languageTag, enabled);
        return showAiLabel && text is not null && line?.TranslationOrigin == LyricsTranslationOrigin.LocalAi ? "AI · " + text : text;
    }

    public static string? Secondary(LyricsLine? line, string languageTag, bool enabled)
    {
        if (!enabled || string.IsNullOrWhiteSpace(line?.Secondary)) return null;
        if (!string.IsNullOrWhiteSpace(line.TranslationLanguage))
            return LyricsTranslationPolicy.NormalizeLanguage(line.TranslationLanguage) ==
                LyricsTranslationPolicy.NormalizeLanguage(languageTag) ? line.Secondary : null;
        // An AI result without its target identity must never survive a language switch.
        if (line.TranslationOrigin == LyricsTranslationOrigin.LocalAi) return null;
        // An untimed provider block can contain several positively identified
        // translation segments. Use the same whole-block match as AI admission.
        if (line.TranslationOrigin == LyricsTranslationOrigin.Provider &&
            LyricsLanguagePolicy.ProviderTranslationMatches(line, LyricsTranslationPolicy.NormalizeLanguage(languageTag)))
            return line.Secondary;
        // Provider translations are optional. English mode must not present a
        // Chinese translation as though it matched the selected display language.
        if (languageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase) &&
            line.Secondary.EnumerateRunes().Any(rune => rune.Value is >= 0x3400 and <= 0x9fff or >= 0x20000 and <= 0x323af)) return null;
        return line.Secondary;
    }
}

public sealed record LyricsPresentation(bool HasLyrics, LyricsLine? Line, bool IsWaiting, bool IsInterlude,
    int LineIndex = -1, bool BeforeLine = false);
