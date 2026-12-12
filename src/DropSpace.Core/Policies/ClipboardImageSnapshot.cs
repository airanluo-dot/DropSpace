namespace DropSpace.Core.Policies;

/// <summary>
/// A freshly encoded clipboard PNG. The producer transfers its array to this
/// snapshot and must not modify it or return it to a pool. Deduplication and
/// storage then refer to exactly the same bytes and SHA-256.
/// </summary>
public sealed class ClipboardImageSnapshot
{
    private ClipboardImageSnapshot(byte[] bytes)
    {
        Bytes = bytes;
        Fingerprint = FingerprintService.ForBytes(bytes);
    }

    public ReadOnlyMemory<byte> Bytes { get; }
    public string Fingerprint { get; }

    public static ClipboardImageSnapshot TakeOwnership(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return new ClipboardImageSnapshot(bytes);
    }
}
