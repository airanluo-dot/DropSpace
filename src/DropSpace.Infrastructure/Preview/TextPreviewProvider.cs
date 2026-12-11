using System.Text;
using System.Text.Json;
using DropSpace.Core.Models;
using DropSpace.Core.Content;
using DropSpace.Core.Preview;

namespace DropSpace.Infrastructure.Preview;

public sealed class TextPreviewProvider(IItemContentResolver contentResolver, PreviewLimits? limits = null) : FilePreviewProviderBase(limits ?? new PreviewLimits(), contentResolver), IPreviewProvider
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".csv", ".tsv", ".xml", ".yaml", ".yml", ".ini", ".cfg", ".conf", ".env",
        ".cs", ".cpp", ".c", ".h", ".hpp", ".js", ".mjs", ".ts", ".tsx", ".jsx", ".java", ".kt",
        ".swift", ".rs", ".go", ".py", ".rb", ".php", ".sh", ".ps1", ".sql", ".html", ".css",
        ".json", ".md", ".markdown", ".tex", ".toml",
    };

    public string Id => "text";

    public int Priority => 80;

    public ValueTask<PreviewCapability> ProbeAsync(
        DropItemSnapshot item,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var content = ContentResolver.Resolve(item);
        var extension = content.Extension ?? string.Empty;
        var isTextLike = item.Kind is ItemKind.Text or ItemKind.Code or ItemKind.Color || TextExtensions.Contains(extension);
        var canPreview = content.IsAvailable && isTextLike;
        var kind = extension is ".json" ? PreviewKind.Json : extension is ".md" or ".markdown" ? PreviewKind.Markdown :
            item.Kind == ItemKind.Code ? PreviewKind.Code : PreviewKind.Text;
        return ValueTask.FromResult(new PreviewCapability(
            canPreview,
            kind,
            Id,
            "text/plain",
            canPreview ? null : "The file is not recognized as bounded text.",
            content.KnownBytes,
            null,
            null,
            null));
    }

    public async Task<PreviewDescriptor> LoadAsync(
        PreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Item.Text is { } text)
        {
            if (text.Length > Limits.MaxTextBytes)
                throw new InvalidDataException("The text preview exceeds the configured limit.");
            // The ordinary case already has the final string. Preserve the previous
            // UTF-8 replacement behavior for malformed input and strip only one BOM.
            var replace = false;
            int byteCount;
            try { byteCount = StrictUtf8.GetByteCount(text); }
            catch (EncoderFallbackException)
            {
                replace = true;
                byteCount = Encoding.UTF8.GetByteCount(text);
            }
            if (byteCount > Limits.MaxTextBytes)
                throw new InvalidDataException("The text preview exceeds the configured limit.");
            cancellationToken.ThrowIfCancellationRequested();
            if (replace) text = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
            if (text.StartsWith('\uFEFF')) text = text[1..];
            return CreateDescriptor(request, ContentResolver.Resolve(request.Item).Extension, text, byteCount);
        }

        var content = ContentResolver.Resolve(request.Item);
        await using var source = OpenFile(content);
        var fileBytes = await ReadBoundedAsync(source, Limits.MaxTextBytes, cancellationToken).ConfigureAwait(false);
        return CreateDescriptor(request, content.Extension, DecodeText(fileBytes), fileBytes.Length);
    }

    private static PreviewDescriptor CreateDescriptor(PreviewRequest request, string? extension, string text, int byteCount)
    {
        text = text.Replace("\0", string.Empty, StringComparison.Ordinal);
        var kind = extension is ".json" ? PreviewKind.Json : extension is ".md" or ".markdown" ? PreviewKind.Markdown :
            request.Item.Kind == ItemKind.Code ? PreviewKind.Code : PreviewKind.Text;
        if (kind == PreviewKind.Json)
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                text = JsonSerializer.Serialize(document.RootElement, Indented);
            }
            catch (JsonException)
            {
                kind = PreviewKind.Code;
            }
        }

        return new PreviewDescriptor(
            request.Item.Id,
            kind,
            request.Item.Title,
            "text/plain",
            text,
            null,
            null,
            null,
            null,
            null,
            Metadata(("byteLength", byteCount.ToString(System.Globalization.CultureInfo.InvariantCulture))));
    }
}
