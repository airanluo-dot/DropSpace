using System.Buffers;
using System.Security.Cryptography;

namespace DropSpace.Infrastructure.Storage;

public static class FileFingerprint
{
    /// <summary>Hashes exactly the checked file length from a newly opened read handle.</summary>
    public static async Task<string> ComputeAsync(FileStream file, long length, CancellationToken cancellationToken)
        => Convert.ToHexStringLower(await ComputeHashAsync(file, length, cancellationToken).ConfigureAwait(false));

    internal static async Task<byte[]> ComputeHashAsync(FileStream file, long length, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(length, 4096L, 128 * 1024L));
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var remaining = length;
            while (remaining > 0)
            {
                var count = (int)Math.Min(remaining, buffer.Length);
                await file.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                sha.AppendData(buffer, 0, count);
                remaining -= count;
            }
            if (file.Length != length)
                throw new InvalidDataException("The file changed while it was being hashed.");
            return sha.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
