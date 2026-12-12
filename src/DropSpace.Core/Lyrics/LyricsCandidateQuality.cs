namespace DropSpace.Core.Lyrics;

public readonly record struct LyricsCandidateQuality(double DurationCloseness, double TimedLineCoverage, double WordCoverage)
{
    // Quality breaks ties only after recording identity and source/translation priority.
    // No number here is evidence that two recordings are the same song.
    public static LyricsCandidateQuality Describe(LyricsQuery query, LyricsDocument document)
        => Describe(query.Duration.TotalSeconds, document);

    internal static double WordCoverageForRanking(LyricsDocument document)
    {
        // Most LRC providers expose only line timing. With no timed words
        // the ratio is zero regardless of credits or the recording duration.
        foreach (var line in document.Lines)
            if (line.Words.Count > 0) return Describe(0, document).WordCoverage;
        return 0;
    }

    private static LyricsCandidateQuality Describe(double expected, LyricsDocument document)
    {
        var actual = document.Match?.DurationSeconds ?? 0;
        // Catalogues round duration differently. Sub-second offsets are not
        // evidence that one otherwise identical recording is a better match.
        var duration = expected > 0 && double.IsFinite(actual) && actual > 0
            ? Math.Max(0, 1 - Math.Max(0, Math.Abs(actual - expected) - 1) / expected) : 0;
        var limit = expected > 0 ? expected + 2 : double.IsFinite(actual) && actual > 0 ? actual + 2 : 86_400;
        TimeSpan? firstStart = null;
        var multipleStarts = false;
        var total = 0;
        long timed = 0, words = 0, unconfirmedStart = 0;
        foreach (var line in document.Lines)
        {
            if (string.IsNullOrWhiteSpace(line.Text) || LyricsLanguagePolicy.IsCredit(line.Text)) continue;
            firstStart ??= line.Start;
            multipleStarts |= line.Start != firstStart;
            var length = CompactLength(line.Text);
            total = checked(total + length);
            if (line.Start < TimeSpan.Zero || line.End <= line.Start || line.End.TotalSeconds > limit) continue;
            var wordsBefore = words;
            if (line.Words.Count > 0)
            {
                var text = Compact(line.Text, length);
                var cursor = 0;
                var previousEnd = line.Start;
                foreach (var word in line.Words)
                {
                    if (word.Start < previousEnd || word.Start < line.Start || word.End <= word.Start || word.End > line.End) continue;
                    var value = Compact(word.Text, CompactLength(word.Text));
                    if (value.Length == 0) continue;
                    var position = text.IndexOf(value, cursor, StringComparison.Ordinal);
                    if (position < 0) continue;
                    words += value.Length;
                    cursor = position + value.Length;
                    previousEnd = word.End;
                }
            }
            // A zero-start block alone has no timing evidence. A distinct sung
            // start anywhere in the document also establishes timing for this block.
            if (line.Start > TimeSpan.Zero || words > wordsBefore) timed += length;
            else unconfirmedStart += length;
        }
        if (total == 0) return new(duration, 0, 0);
        if (multipleStarts) timed += unconfirmedStart;
        return new(duration, timed / (double)total, words / (double)total);
    }

    private static int CompactLength(string value)
    {
        var count = 0;
        foreach (var character in value)
            if (!char.IsWhiteSpace(character)) count++;
        return count;
    }

    private static string Compact(string value, int length) => length == value.Length ? value :
        string.Create(length, value, static (span, text) =>
        {
            var index = 0;
            foreach (var character in text)
                if (!char.IsWhiteSpace(character)) span[index++] = character;
        });
}
