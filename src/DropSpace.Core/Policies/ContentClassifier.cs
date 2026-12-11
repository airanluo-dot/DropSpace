using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DropSpace.Core.Models;

namespace DropSpace.Core.Policies;

// The fingerprint identifies exactly the normalized text that will be stored.
// Classification still waits until the clipboard size and duplicate checks pass.
public sealed class ClipboardTextSnapshot
{
    public ClipboardTextSnapshot(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Clipboard text cannot be empty.", nameof(text));
        Text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        Fingerprint = FingerprintService.ForText(Text);
    }

    public string Text { get; }
    public string Fingerprint { get; }

    public TextCandidate CreateCandidate()
    {
        var classificationText = Text.Trim();
        var (kind, subtype, confidence, url) = ContentClassifier.Classify(classificationText);
        return new TextCandidate(Text, Fingerprint, kind, ContentClassifier.CreateTitle(Text, url), subtype, confidence, url);
    }
}

public static partial class ContentClassifier
{
    private const int TitleLimit = 160;

    public static TextCandidate CreateTextCandidate(string text) => new ClipboardTextSnapshot(text).CreateCandidate();

    public static (ItemKind Kind, DetectedSubtype Subtype, DetectionConfidence Confidence, UrlMetadata? Url)
        Classify(string text)
    {
        if (TryCreateUrl(text, out var url))
        {
            return (ItemKind.Url, DetectedSubtype.Url, DetectionConfidence.High, url);
        }

        if (HexColorRegex().IsMatch(text) || RgbColorRegex().IsMatch(text))
        {
            return (ItemKind.Color, DetectedSubtype.Color, DetectionConfidence.High, null);
        }

        if (LooksLikeJson(text))
        {
            return (ItemKind.Code, DetectedSubtype.Json, DetectionConfidence.High, null);
        }

        if (LooksLikeCode(text))
        {
            return (ItemKind.Code, DetectedSubtype.Code, DetectionConfidence.Medium, null);
        }

        if (WindowsPathRegex().IsMatch(text))
        {
            return (ItemKind.Text, DetectedSubtype.Path, DetectionConfidence.Medium, null);
        }

        return (ItemKind.Text, DetectedSubtype.Plain, DetectionConfidence.High, null);
    }

    public static string CreateTitle(string text, UrlMetadata? url = null)
    {
        if (url is not null)
        {
            return Truncate(url.Host, TitleLimit);
        }

        var firstLine = text.AsSpan();
        var newline = firstLine.IndexOf('\n');
        if (newline >= 0) firstLine = firstLine[..newline];
        firstLine = firstLine.Trim();
        if (firstLine.Length == 0) return "Text";
        if (firstLine.Length <= TitleLimit) return firstLine.ToString();

        // Avoid copying the entire clipboard body merely to get its first line,
        // and never turn a supplementary character into a broken UTF-16 title.
        return string.Concat(firstLine[..PrefixLength(firstLine, TitleLimit - 1)], "…");
    }

    public static string Truncate(string text, int maximumCharacters) =>
        text.Length <= maximumCharacters ? text : text[..PrefixLength(text, maximumCharacters)];

    private static int PrefixLength(ReadOnlySpan<char> text, int limit) =>
        limit > 0 && char.IsSurrogatePair(text[limit - 1], text[limit]) ? limit - 1 : limit;

    public static string BuildSearchText(string title, string? body, int maximumCharacters = 65_536)
    {
        if (TryBuildAsciiSearchText(title, body, maximumCharacters, out var ascii)) return ascii;
        // Stop before a known normalization boundary only when the normalized
        // prefix is long enough. Combining marks and Hangul jamo can otherwise
        // cross a cut, even if it doesn't split a surrogate pair.
        if (body is not null && maximumCharacters > 0 && body.Length - maximumCharacters > maximumCharacters / 8)
        {
            for (var end = maximumCharacters + maximumCharacters / 8; end < body.Length; end++)
            {
                if (!char.IsAscii(body[end]) && !char.IsWhiteSpace(body[end]) &&
                    body[end] is not (>= '\u4e00' and <= '\u9fff')) continue;
                var prefix = SearchNormalizer.Normalize(string.Concat(title, " ", body.AsSpan(0, end)));
                if (prefix.Length >= maximumCharacters) return Truncate(prefix, maximumCharacters);
                break;
            }
        }
        var source = string.Concat(title, " ", body ?? string.Empty);
        var normalized = SearchNormalizer.Normalize(source);
        return Truncate(normalized, maximumCharacters);
    }

    private static bool TryBuildAsciiSearchText(string? title, string? body, int maximumCharacters, out string result)
    {
        result = string.Empty;
        if (maximumCharacters <= 0 ||
            title.AsSpan().IndexOfAnyExceptInRange('\0', '\u007f') >= 0 ||
            body.AsSpan().IndexOfAnyExceptInRange('\0', '\u007f') >= 0) return false;
        // ASCII has no decompositions or combining marks. Bound allocation and
        // per-character casing to the retained prefix instead of the entire clipboard body.
        var builder = new StringBuilder(Math.Min(maximumCharacters, 256));
        var pendingWhitespace = false;
        bool AppendPart(ReadOnlySpan<char> part)
        {
            foreach (var character in part)
            {
                if (char.IsWhiteSpace(character))
                {
                    pendingWhitespace = builder.Length > 0;
                    continue;
                }
                if (pendingWhitespace)
                {
                    builder.Append(' ');
                    pendingWhitespace = false;
                    if (builder.Length == maximumCharacters) return false;
                }
                builder.Append(character is >= 'A' and <= 'Z' ? (char)(character + ('a' - 'A')) : character);
                if (builder.Length == maximumCharacters) return false;
            }
            return true;
        }
        if (AppendPart(title.AsSpan()) && AppendPart(" ".AsSpan())) AppendPart(body.AsSpan());
        result = builder.ToString();
        return true;
    }

    private static bool TryCreateUrl(string text, out UrlMetadata? metadata)
    {
        metadata = null;
        if (!text.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
            text.Any(char.IsWhiteSpace) || !Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        // Fragments carry navigation state and encrypted-share keys. Keep them in
        // the actionable URL; the display metadata below still omits them.
        var normalized = uri.AbsoluteUri;
        metadata = new UrlMetadata(
            normalized,
            uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.PathAndQuery, UriFormat.Unescaped),
            uri.IdnHost,
            uri.Scheme);
        return true;
    }

    private static bool LooksLikeJson(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length < 2 || !((trimmed[0] == '{' && trimmed[^1] == '}') || (trimmed[0] == '[' && trimmed[^1] == ']')))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            // An unpaired clipboard surrogate cannot be transcoded as JSON.
            // It still belongs in history with the normal text classification.
            return false;
        }
    }

    private static bool LooksLikeCode(string text)
    {
        var signals = 0;
        ReadOnlySpan<string> tokens = ["=>", "{", "}", ";", "public ", "private ", "class ", "const ", "function ", "import ", "SELECT "];
        foreach (var token in tokens)
        {
            if (text.Contains(token, StringComparison.Ordinal) && ++signals == 2) return true;
        }

        return text.Contains('\n') && IndentedLineRegex().IsMatch(text);
    }

    [GeneratedRegex("^#(?:[0-9A-Fa-f]{3}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")]
    private static partial Regex HexColorRegex();

    [GeneratedRegex("^rgba?\\(\\s*(?:25[0-5]|2[0-4]\\d|1?\\d?\\d)\\s*,\\s*(?:25[0-5]|2[0-4]\\d|1?\\d?\\d)\\s*,\\s*(?:25[0-5]|2[0-4]\\d|1?\\d?\\d)(?:\\s*,\\s*(?:0|1|0?\\.\\d+))?\\s*\\)$", RegexOptions.IgnoreCase)]
    private static partial Regex RgbColorRegex();

    [GeneratedRegex("^(?:[A-Za-z]:\\\\|\\\\\\\\)[^\\r\\n]+$")]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex("(?m)^(?: {2,}|\\t)\\S")]
    private static partial Regex IndentedLineRegex();
}
