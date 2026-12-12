using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using DropSpace.Core.Policies;

namespace DropSpace.Core.Transfer;

public static class HandoffMessagePolicy
{
    public const int MaximumTextBytes = 1 * 1024 * 1024;
    public const int MaximumUrlBytes = 32 * 1024;
    public const int MaximumDisplayLabelCharacters = 160;

    public static HandoffMessage Create(
        Guid senderDeviceId,
        string senderDisplayName,
        HandoffMessageKind kind,
        string payload,
        string? displayLabel = null,
        DateTimeOffset? nowUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        var normalized = NormalizePayload(kind, payload);
        var sender = SafeDisplayName(senderDisplayName);
        ValidateSender(senderDeviceId, sender);
        var length = Encoding.UTF8.GetByteCount(normalized);
        if (length > MaximumBytes(kind))
            throw new InvalidDataException("The handoff message integrity or size is invalid.");

        return new HandoffMessage(
            Guid.NewGuid(),
            senderDeviceId,
            sender,
            kind,
            length,
            FingerprintService.ForText(normalized),
            normalized,
            NormalizeLabel(displayLabel),
            (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime());
    }

    public static void Validate(HandoffMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateSender(message.SenderDeviceId, message.SenderDisplayName);
        Span<byte> declaredHash = stackalloc byte[SHA256.HashSizeInBytes];
        if (message.SessionId == Guid.Empty || message.ByteLength < 1 ||
            message.Sha256 is not { Length: SHA256.HashSizeInBytes * 2 } ||
            Convert.FromHexString(message.Sha256, declaredHash, out _, out _) != OperationStatus.Done ||
            message.CreatedAtUtc.Offset != TimeSpan.Zero || string.IsNullOrEmpty(message.Utf8Payload))
        {
            throw new InvalidDataException("The handoff message metadata is invalid.");
        }

        var normalized = NormalizePayload(message.Kind, message.Utf8Payload);
        if (!string.Equals(normalized, message.Utf8Payload, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The handoff message payload is not normalized.");
        }

        if (message.ByteLength > MaximumBytes(message.Kind) ||
            Encoding.UTF8.GetByteCount(message.Utf8Payload) != message.ByteLength)
        {
            throw new InvalidDataException("The handoff message integrity or size is invalid.");
        }

        Span<byte> actualHash = stackalloc byte[SHA256.HashSizeInBytes];
        FingerprintService.WriteTextHash(message.Utf8Payload, actualHash);
        if (!CryptographicOperations.FixedTimeEquals(actualHash, declaredHash))
        {
            throw new InvalidDataException("The handoff message integrity or size is invalid.");
        }

        if (message.DisplayLabel is { } displayLabel &&
            (string.IsNullOrWhiteSpace(displayLabel) || displayLabel.Contains('\0') || displayLabel.Length > MaximumDisplayLabelCharacters ||
             !string.Equals(displayLabel, displayLabel.Trim(), StringComparison.Ordinal)))
        {
            throw new InvalidDataException("The handoff display label is too long.");
        }
    }

    private static void ValidateSender(Guid id, string name)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Any(char.IsControl))
            throw new InvalidDataException("The handoff message metadata is invalid.");
    }

    private static int MaximumBytes(HandoffMessageKind kind) =>
        kind == HandoffMessageKind.Url ? MaximumUrlBytes : MaximumTextBytes;

    private static string NormalizePayload(HandoffMessageKind kind, string payload) => kind switch
    {
        HandoffMessageKind.Text => NormalizeText(payload),
        HandoffMessageKind.Url => NormalizeUrl(payload),
        _ => throw new InvalidDataException("The handoff message kind is not supported."),
    };

    public static string NormalizeText(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var normalized = payload.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (string.IsNullOrWhiteSpace(normalized)) throw new InvalidDataException("The handoff text cannot be empty.");
        return normalized;
    }

    public static string NormalizeUrl(string payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        if (payload.Any(char.IsWhiteSpace) || !Uri.TryCreate(payload, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            throw new InvalidDataException("The handoff URL must be an absolute HTTP(S) URL.");
        }

        // Preserve hash routes and encryption keys when handing a URL to another device.
        return uri.AbsoluteUri;
    }

    private static string SafeDisplayName(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var normalized = value.Replace('\0', ' ').Trim();
        return normalized.Length is < 1 or > 64 ? throw new InvalidDataException("The handoff sender name is invalid.") : normalized;
    }

    private static string? NormalizeLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Replace('\0', ' ').Trim();
        return normalized.Length is < 1 or > MaximumDisplayLabelCharacters
            ? throw new InvalidDataException("The handoff display label is invalid.")
            : normalized;
    }
}
