// Adapted from NovaClip Beta8 DirectFileRequestFactory; ordinary files only.
using DropSpace.Core.Downloads;

namespace DropSpace.Infrastructure.Downloads;

public static class DirectFileRequestFactory
{
    private const int MaximumUrlCharacters = 16384;

    public static bool TryParseUrl(string? value, out Uri? uri)
    {
        uri = null;
        return value is { Length: <= MaximumUrlCharacters } && TryParseHttp(value, out uri);
    }

    // Older journals stored the escaped AbsoluteUri even when the original
    // address fit the input cap. Decode only to measure it, never for the GET.
    internal static bool IsStoredUrl(string? value) => value is not null &&
        (value.Length <= MaximumUrlCharacters || Uri.UnescapeDataString(value).Length <= MaximumUrlCharacters) &&
        TryParseHttp(value, out _);

    private static bool TryParseHttp(string value, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var candidate) ||
            candidate.Scheme is not ("http" or "https") || candidate.Host.Length == 0 || candidate.UserInfo.Length != 0) return false;
        uri = candidate; return true;
    }
    public static string SuggestFileName(Uri uri)
    {
        var path = uri.AbsolutePath;
        return FileNameSanitizer.Shared.Sanitize(Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]), "download.bin");
    }

    public static DownloadRequest Create(string url, string directory, string? fileName)
    {
        if (!TryParseUrl(url, out var uri)) throw new ArgumentException("An HTTP(S) URL without embedded credentials is required.");
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("An absolute output directory is required.");
        fileName = string.IsNullOrWhiteSpace(fileName) ? SuggestFileName(uri!) : fileName.Trim();
        if (fileName is "." or ".." || FileNameSanitizer.Shared.Sanitize(fileName) != fileName) throw new ArgumentException("Invalid file name.");
        var canonical = uri!.AbsoluteUri;
        var address = canonical.Length <= MaximumUrlCharacters ? canonical : uri.OriginalString;
        return new(Guid.NewGuid(), address, Path.GetFullPath(directory), fileName);
    }
}
