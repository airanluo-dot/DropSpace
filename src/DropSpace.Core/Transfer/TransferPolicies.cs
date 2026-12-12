using System.Buffers;
using System.Text;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;

namespace DropSpace.Core.Transfer;

public static class TransferManifestPolicy
{
    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    public static TransferManifest Create(
        Guid sessionId,
        IReadOnlyList<TransferItemManifest> items,
        TransferLimits? limits = null,
        DateTimeOffset? nowUtc = null)
    {
        limits ??= new TransferLimits();
        var total = ValidateItems(sessionId, items, limits);
        return new TransferManifest(
            sessionId,
            DropLinkProtocolVersion.V1,
            items.ToArray(),
            total,
            (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime(),
            limits.ChunkBytes);
    }

    private static long ValidateItems(Guid sessionId, IReadOnlyList<TransferItemManifest> items, TransferLimits limits)
    {
        ArgumentNullException.ThrowIfNull(items);
        limits.Validate();
        if (sessionId == Guid.Empty)
        {
            throw new InvalidDataException("A transfer session identifier is required.");
        }
        if (items.Count is < 1 || items.Count > limits.MaxItems)
        {
            throw new InvalidDataException("The transfer item count exceeds the configured limit.");
        }

        var total = 0L;
        var ids = new HashSet<Guid>(items.Count);
        var paths = new HashSet<string>(items.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var destination = ValidateItem(item, limits);
            if (!ids.Add(item.Id) || !paths.Add(destination))
            {
                throw new InvalidDataException("Transfer item identifiers and relative paths must be unique.");
            }

            checked { total += item.Size; }
        }

        if (total > limits.MaxTotalBytes)
        {
            throw new InvalidDataException("The transfer byte count exceeds the configured limit.");
        }

        return total;
    }

    public static void Validate(TransferManifest manifest, TransferLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!manifest.Protocol.IsCompatibleWith(DropLinkProtocolVersion.V1))
        {
            throw new InvalidDataException("The transfer protocol version is not supported.");
        }

        limits ??= new TransferLimits();
        limits = limits with { ChunkBytes = manifest.ChunkBytes };
        var total = ValidateItems(manifest.SessionId, manifest.Items, limits);
        if (total != manifest.TotalBytes)
        {
            throw new InvalidDataException("The transfer manifest total or timestamp is invalid.");
        }
    }

    public static string NormalizeRelativePath(string path, int maxLength = TransferLimits.DefaultMaxRelativePathLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = path.Replace('\\', '/');
        // Check the wire path before trimming separators. Otherwise absolute and UNC
        // paths become relative, and Windows drive prefixes pass on non-Windows hosts.
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized) ||
            normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            throw new InvalidDataException("A transfer path must be relative and bounded.");
        }

        normalized = normalized.TrimEnd('/');
        if (normalized.Length == 0 || normalized.Length > maxLength)
        {
            throw new InvalidDataException("A transfer path must be relative and bounded.");
        }

        var pathSpan = normalized.AsSpan();
        var repeatedSeparator = false;
        foreach (var part in pathSpan.Split('/'))
        {
            var segment = pathSpan[part];
            if (segment.IsEmpty) repeatedSeparator = true;
            else if (segment is "." or ".." || segment.ContainsAny(InvalidFileNameChars))
                throw new InvalidDataException("A transfer path contains an invalid segment.");
        }

        // Keep the original string for canonical paths, including during revalidation.
        return repeatedSeparator ? string.Join('/', normalized.Split('/', StringSplitOptions.RemoveEmptyEntries)) : normalized;
    }

    public static string SafeDisplayName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var value = name.Replace('\0', ' ').Trim();
        value = Path.GetFileName(value.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Length > 512)
        {
            throw new InvalidDataException("A transfer display name is invalid.");
        }

        return value;
    }

    private static string ValidateItem(TransferItemManifest item, TransferLimits limits)
    {
        if (item is null || !Enum.IsDefined(item.Kind) || item.Id == Guid.Empty || item.Size < 0 ||
            string.IsNullOrWhiteSpace(item.RelativePath) || item.RelativePath.Length > limits.MaxRelativePathLength ||
            string.IsNullOrWhiteSpace(item.Sha256) || item.Sha256.Length != 64 || item.Sha256.AsSpan().ContainsAnyExcept(HexDigits))
        {
            throw new InvalidDataException("A transfer item manifest is invalid.");
        }

        if (string.IsNullOrWhiteSpace(item.MimeType) || item.MimeType.Length > 128)
        {
            throw new InvalidDataException("A transfer item MIME type is invalid.");
        }

        _ = SafeDisplayName(item.DisplayName);
        var destination = NormalizeRelativePath(item.RelativePath, limits.MaxRelativePathLength);
        if (item.ChunkCount is < 0)
        {
            throw new InvalidDataException("A transfer chunk count cannot be negative.");
        }

        var expectedChunks = item.Size == 0 ? 0 : checked((int)Math.Ceiling(item.Size / (double)limits.ChunkBytes));
        if (item.ChunkCount != expectedChunks)
        {
            throw new InvalidDataException("The transfer chunk count does not match the item size.");
        }

        return destination;
    }
}

public static class ClipboardEnvelopePolicy
{
    public const long AutomaticTextLimitBytes = 256 * 1024;
    public const long HardTextLimitBytes = 2 * 1024 * 1024;
    public const long AutomaticImageLimitBytes = 10 * 1024 * 1024;
    public const long HardImageLimitBytes = 50 * 1024 * 1024;

    public static ClipboardEnvelope CreateText(
        Guid originDeviceId,
        long originSequence,
        string text,
        ClipboardPayloadKind kind = ClipboardPayloadKind.Text,
        DateTimeOffset? nowUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (kind is not (ClipboardPayloadKind.Text or ClipboardPayloadKind.Url))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        var length = Encoding.UTF8.GetByteCount(text);
        if (length > HardTextLimitBytes)
        {
            throw new InvalidDataException("Clipboard text exceeds the hard transfer limit.");
        }

        return new ClipboardEnvelope(
            Guid.NewGuid(),
            originDeviceId,
            originSequence,
            kind,
            (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime(),
            FingerprintService.ForText(text),
            length,
            kind == ClipboardPayloadKind.Url ? "text/uri-list" : "text/plain",
            text,
            null);
    }

    public static ClipboardEnvelope CreateImage(
        Guid originDeviceId,
        long originSequence,
        ReadOnlySpan<byte> bytes,
        string mime,
        DateTimeOffset? nowUtc = null) =>
        CreateImageCore(originDeviceId, originSequence, bytes, mime, nowUtc, null);

    /// <summary>Transfers exclusive ownership of a newly read image to the envelope.</summary>
    public static ClipboardEnvelope CreateOwnedImage(
        Guid originDeviceId,
        long originSequence,
        byte[] bytes,
        string mime,
        DateTimeOffset? nowUtc = null) =>
        CreateImageCore(originDeviceId, originSequence, bytes, mime, nowUtc, bytes);

    private static ClipboardEnvelope CreateImageCore(
        Guid originDeviceId,
        long originSequence,
        ReadOnlySpan<byte> bytes,
        string mime,
        DateTimeOffset? nowUtc,
        byte[]? owned)
    {
        if (bytes.Length == 0 || bytes.Length > HardImageLimitBytes || string.IsNullOrWhiteSpace(mime))
        {
            throw new InvalidDataException("Clipboard image is empty, oversized, or missing a MIME type.");
        }

        var image = owned ?? bytes.ToArray();
        return new ClipboardEnvelope(
            Guid.NewGuid(),
            originDeviceId,
            originSequence,
            ClipboardPayloadKind.Image,
            (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime(),
            FingerprintService.ForBytes(image),
            image.Length,
            mime,
            null,
            image);
    }

    public static bool SupportsAutomatic(ClipboardPayloadKind kind, ClipboardSyncMode mode) =>
        kind switch
        {
            ClipboardPayloadKind.Text or ClipboardPayloadKind.Url =>
                mode is ClipboardSyncMode.AutomaticTextAndUrl or ClipboardSyncMode.AutomaticTextUrlAndImage,
            ClipboardPayloadKind.Image => mode == ClipboardSyncMode.AutomaticTextUrlAndImage,
            _ => false,
        };

    public static bool IsAllowedAutomatically(ClipboardEnvelope envelope, ClipboardSyncMode mode) =>
        SupportsAutomatic(envelope.Kind, mode) &&
        envelope.ByteLength <= (envelope.IsTextLike ? AutomaticTextLimitBytes : AutomaticImageLimitBytes);

    public static void Validate(ClipboardEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.EventId == Guid.Empty || envelope.OriginDeviceId == Guid.Empty || envelope.OriginSequence < 0 ||
            envelope.ByteLength < 1 || string.IsNullOrWhiteSpace(envelope.Sha256) || envelope.Sha256.Length != 64 ||
            string.IsNullOrWhiteSpace(envelope.Mime) || envelope.CreatedAtUtc.Offset != TimeSpan.Zero)
        {
            throw new InvalidDataException("The clipboard envelope metadata is invalid.");
        }

        var actualLength = envelope.Kind switch
        {
            ClipboardPayloadKind.Text or ClipboardPayloadKind.Url when envelope.Text is not null =>
                Encoding.UTF8.GetByteCount(envelope.Text),
            ClipboardPayloadKind.Image when envelope.ImageBytes is not null => envelope.ImageBytes.LongLength,
            _ => throw new InvalidDataException("The clipboard envelope payload is missing or mismatched."),
        };
        var hardLimit = envelope.IsTextLike ? HardTextLimitBytes : HardImageLimitBytes;
        if (actualLength != envelope.ByteLength || actualLength > hardLimit || envelope.Mime.Length > 128)
        {
            throw new InvalidDataException("The clipboard payload length or MIME type is invalid.");
        }

        var actual = envelope.IsTextLike
            ? FingerprintService.ForText(envelope.Text!)
            : FingerprintService.ForBytes(envelope.ImageBytes!);
        if (!string.Equals(actual, envelope.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Clipboard payload integrity validation failed.");
        }
    }
}
