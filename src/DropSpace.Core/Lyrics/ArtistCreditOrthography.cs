using System.Collections.Frozen;
using System.Text;

namespace DropSpace.Core.Lyrics;

internal static class ArtistCreditOrthography
{
    private static readonly Lazy<FrozenDictionary<Rune, Rune>> TraditionalToSimplified = new(Load);

    // Whole metadata strings only (artist credits and comparable titles).
    // Ambiguous dictionary mappings are deliberately not guessed.
    internal static string Fold(string credit) => FoldNormalized(LyricsMatcher.Normalize(credit));

    internal static string FoldNormalized(string normalized)
    {
        if (Ascii.IsValid(normalized)) return normalized;
        var map = TraditionalToSimplified.Value;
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
