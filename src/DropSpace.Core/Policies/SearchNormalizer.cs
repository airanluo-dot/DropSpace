using System.Globalization;
using System.Text;

namespace DropSpace.Core.Policies;

public static class SearchNormalizer
{
    public static string Normalize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        string decomposed;
        try
        {
            decomposed = value.Normalize(NormalizationForm.FormKD);
        }
        catch (ArgumentException)
        {
            // Windows clipboard strings can contain unpaired UTF-16 surrogates. Match
            // UTF-8 persistence's replacement behavior. Normalization also rejects
            // U+FFFE, which is a valid Rune and needs explicit replacement here.
            var repaired = string.Create(value.Length, value, static (destination, input) =>
            {
                foreach (var rune in input.EnumerateRunes())
                {
                    var safe = rune.Value == 0xfffe ? Rune.ReplacementChar : rune;
                    destination = destination[safe.EncodeToUtf16(destination)..];
                }
            });
            decomposed = repaired.Normalize(NormalizationForm.FormKD);
        }
        var builder = new StringBuilder(decomposed.Length);
        var pendingSpace = false;
        Span<char> pair = stackalloc char[2];

        foreach (var rune in decomposed.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                continue;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            var lower = Rune.ToLowerInvariant(rune);
            if (lower.IsBmp) builder.Append((char)lower.Value);
            else builder.Append(pair[..lower.EncodeToUtf16(pair)]);
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }
}
