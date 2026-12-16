using System.Collections.Frozen;
using System.Text;

namespace DropSpace.Core.Lyrics;

internal static class ArtistCreditOrthography
{
    private static readonly Lazy<FrozenDictionary<Rune, Rune>> TraditionalToSimplified = new(Load);
    // A reverse spelling is useful for recall only. Some simplified characters
    // have multiple originals, so never use this projection for admission.
    private static readonly Lazy<FrozenDictionary<Rune, Rune>> SearchVariants = new(() =>
        TraditionalToSimplified.Value.GroupBy(pair => pair.Value)
            .ToFrozenDictionary(group => group.Key, group => group.Min(pair => pair.Key)));

    // Whole metadata strings only (artist credits and comparable titles).
    // Ambiguous dictionary mappings are deliberately not guessed.
    internal static string Fold(string credit) => FoldNormalized(LyricsMatcher.Normalize(credit));

    internal static string FoldNormalized(string normalized) =>
        Ascii.IsValid(normalized) ? normalized : Convert(normalized, TraditionalToSimplified.Value);

    internal static string FoldTitle(string value) => FoldParticle(Fold(value));

    internal static string AlternateSearchTitle(string title)
    {
        if (!title.AsSpan().ContainsAnyInRange('\u3400', '\u9fff') ||
            title.AsSpan().ContainsAnyInRange('\u3040', '\u30ff')) return title;
        var simplified = FoldParticle(FoldNormalized(title));
        return simplified != title ? simplified : Convert(title, SearchVariants.Value);
    }

    // Taiwan uses 著 for the aspect particle 着. Keep lexical uses such as
    // 著作 and 名著 distinct. Never apply this to a performer's name.
    private static string FoldParticle(string text)
    {
        if (!text.Contains('著') || text.AsSpan().ContainsAnyInRange('\u3040', '\u30ff')) return text;
        char[]? folded = null;
        for (var i = 1; i < text.Length; i++)
        {
            if (text[i] != '著' || text[i - 1] is < '\u3400' or > '\u9fff' or '合' or '名' or '巨' or '钜' or '昭' or '显' ||
                i + 1 < text.Length && "作名式志于於书白称者述录".Contains(text[i + 1])) continue;
            (folded ??= text.ToCharArray())[i] = '着';
        }
        return folded is null ? text : new string(folded);
    }

    private static string Convert(string normalized, FrozenDictionary<Rune, Rune> map)
    {
        StringBuilder? result = null;
        var start = 0;
        var position = 0;
        Span<char> replacement = stackalloc char[2];
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (!rune.IsAscii && map.TryGetValue(rune, out var mapped) && mapped != rune)
            {
                result ??= new StringBuilder(normalized.Length);
                result.Append(normalized.AsSpan(start, position - start));
                result.Append(replacement[..mapped.EncodeToUtf16(replacement)]);
                start = position + rune.Utf16SequenceLength;
            }
            position += rune.Utf16SequenceLength;
        }
        return result is null ? normalized : result.Append(normalized.AsSpan(start)).ToString();
    }

    private static FrozenDictionary<Rune, Rune> Load()
    {
        using var stream = typeof(ArtistCreditOrthography).Assembly.GetManifestResourceStream(
            "DropSpace.Core.Lyrics.Data.TSCharacters.txt") ?? throw new InvalidOperationException("Missing pinned artist orthography data.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var mappings = new Dictionary<Rune, Rune>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length < 3 || line.StartsWith('#')) continue;
            if (Rune.TryGetRuneAt(line, 0, out var from) && line.Length > from.Utf16SequenceLength + 1 &&
                line[from.Utf16SequenceLength] == '\t' &&
                Rune.TryGetRuneAt(line, from.Utf16SequenceLength + 1, out var to) && to.Value is not (' ' or '\t') &&
                from.Utf16SequenceLength + 1 + to.Utf16SequenceLength == line.Length)
                mappings[from] = to;
        }
        return mappings.ToFrozenDictionary();
    }
}
