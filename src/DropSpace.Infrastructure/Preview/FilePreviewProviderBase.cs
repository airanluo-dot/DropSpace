using System.Text;
using DropSpace.Core.Content;
using DropSpace.Core.Preview;

namespace DropSpace.Infrastructure.Preview;

public abstract class FilePreviewProviderBase(PreviewLimits limits, IItemContentResolver contentResolver)
{
    protected PreviewLimits Limits { get; } = limits.Validate();

    protected internal IItemContentResolver ContentResolver { get; } = contentResolver;

    public ValueTask<PreviewCapability> ProbeAsync(DropItemSnapshot item, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ProbeResolved(item, ContentResolver.Resolve(item)));
    }

    protected internal abstract PreviewCapability ProbeResolved(DropItemSnapshot item, ResolvedItemContent content);

    private static readonly Encoding BigEndianUtf32 = new UTF32Encoding(bigEndian: true, byteOrderMark: true);

    protected static FileStream OpenFile(ResolvedItemContent content)
    {
        if (!content.HasReadablePath)
        {
            throw new InvalidDataException(content.UnavailableReason ?? "The item has no readable source path.");
        }

        return new FileStream(
            content.ReadablePath!,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    protected static async Task<byte[]> ReadBoundedAsync(
        FileStream stream,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // OpenFile holds a read-only share. Check that handle, not the possibly
        // outdated length recorded when the item was added.
        var length = stream.Length;
        if (length > maximumBytes) throw new InvalidDataException("The preview source exceeds its bounded read limit.");
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)length));
        await stream.ReadExactlyAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
        if (stream.Length != length)
            throw new InvalidDataException("The preview source changed during the read.");
        return bytes;
    }

    protected static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        // UTF-32 little endian shares UTF-16's leading BOM bytes.
        if (bytes.StartsWith(Encoding.UTF32.Preamble)) return Encoding.UTF32.GetString(bytes[4..]);
        if (bytes.StartsWith(BigEndianUtf32.Preamble)) return BigEndianUtf32.GetString(bytes[4..]);
        if (bytes.StartsWith(Encoding.Unicode.Preamble)) return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[3..];
        return Encoding.UTF8.GetString(bytes);
    }

    protected static IReadOnlyDictionary<string, string> Metadata(params (string Key, string Value)[] entries) =>
        entries.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
}
