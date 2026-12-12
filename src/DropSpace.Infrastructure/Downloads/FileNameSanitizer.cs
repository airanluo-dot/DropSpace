// Ported from NovaClip Beta8, b798c571dad1cae03c16129e4b4c43b85b428d7a.
using System.Buffers;
using DropSpace.Core.Downloads;

namespace DropSpace.Infrastructure.Downloads;

public sealed class FileNameSanitizer : IFileNameSanitizer
{
    internal static FileNameSanitizer Shared { get; } = new();
    // Include both control ranges, U+0000–001F and U+007F–009F, on every platform.
    private static readonly SearchValues<char> InvalidCharacters = SearchValues.Create(
        Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*'])
            .Concat(Enumerable.Range(0, 0xA0).Select(i => (char)i).Where(char.IsControl)).Distinct().ToArray());
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public string Sanitize(string value, string fallback = "video")
    {
        var candidate = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        if (candidate.AsSpan().ContainsAny(InvalidCharacters))
        {
            candidate = string.Create(candidate.Length, candidate, static (output, source) =>
            {
                for (var i = 0; i < source.Length; i++)
                    output[i] = InvalidCharacters.Contains(source[i]) ? '_' : source[i];
            });
        }

        candidate = candidate.Trim();
        candidate = candidate[..candidate.AsSpan().TrimEnd(". ").Length];
        if (candidate.Length == 0) candidate = fallback;
        var dot = candidate.IndexOf('.');
        var stem = dot >= 0 ? candidate.AsSpan(0, dot) : candidate.AsSpan();
        if (ReservedNames.GetAlternateLookup<ReadOnlySpan<char>>().Contains(stem.TrimEnd())) candidate = "_" + candidate;
        if (candidate.Length <= 180) return candidate;
        var length = char.IsSurrogatePair(candidate, 179) ? 179 : 180;
        return candidate.AsSpan(0, length).TrimEnd(". ").ToString();
    }

    public string GetAvailablePath(string directory, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (!Path.IsPathRooted(directory) || Path.GetFileName(fileName) != fileName) throw new ArgumentException("A rooted directory and a single file name are required.");
        Directory.CreateDirectory(directory);
        // This method is retained for compatibility only. It deliberately does not
        // claim a path is free; callers must use IOutputReservationService.
        return Path.Combine(directory, fileName);
    }
}
