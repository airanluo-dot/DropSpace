using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace DropSpace.Infrastructure.Storage;

public static class FileFingerprint
{
    /// <summary>Hashes exactly the checked file length from a newly opened read handle.</summary>
    public static async Task<string> ComputeAsync(FileStream file, long length, CancellationToken cancellationToken)
        => Convert.ToHexStringLower(await ComputeHashAsync(file, length, cancellationToken).ConfigureAwait(false));

    // A verified path alone cannot identify a subsequent open. Return the
    // same read-only, non-reparse handle at offset zero for the caller to own.
    internal static async Task<FileStream?> OpenVerifiedAsync(string path, long length, byte[] expected,
        CancellationToken token, int bufferSize = 1)
    {
        var file = ReparseSafeFileOpen.OpenRead(path, bufferSize);
        try
        {
            if (file.Length == length && CryptographicOperations.FixedTimeEquals(
                await ComputeHashAsync(file, length, token).ConfigureAwait(false), expected))
            {
                token.ThrowIfCancellationRequested();
                file.Position = 0;
                return file;
            }
        }
        catch { await file.DisposeAsync().ConfigureAwait(false); throw; }
        await file.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    internal static async Task<byte[]> ComputeHashAsync(FileStream file, long length, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await AppendAsync(file, length, sha, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (file.Length != length)
            throw new InvalidDataException("The file changed while it was being hashed.");
        return sha.GetHashAndReset();
    }

    // Process exactly one interval in file order. A model part can also
    // extend a tentative aggregate hash and migrate an old standalone copy.
    // Both callers await once, so a small file need not allocate an extra task.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask AppendAsync(FileStream file, long length, IncrementalHash sha,
        CancellationToken token, IncrementalHash? aggregate = null, FileStream? copy = null)
    {
        if (length >= 16 * 1024 * 1024 && Environment.ProcessorCount > 1)
        {
            await AppendLargeAsync(file, length, sha, aggregate, copy, token).ConfigureAwait(false);
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(length, 4096L, 128 * 1024L));
        try
        {
            while (length > 0)
            {
                var block = buffer.AsMemory(0, (int)Math.Min(length, buffer.Length));
                await file.ReadExactlyAsync(block, token).ConfigureAwait(false);
                sha.AppendData(block.Span);
                aggregate?.AppendData(block.Span);
                if (copy is not null) await copy.WriteAsync(block, token).ConfigureAwait(false);
                length -= block.Length;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static async Task AppendLargeAsync(FileStream file, long length, IncrementalHash sha,
        IncrementalHash? aggregate, FileStream? copy, CancellationToken token)
    {
        // Two fixed slots overlap reading the next block with hashing the
        // previous one. Each digest has one owner, even when we need both.
        const int size = 512 * 1024;
        var options = new BoundedChannelOptions(2) { SingleReader = true, SingleWriter = true };
        var free = Channel.CreateBounded<int>(options);
        var ready = Channel.CreateBounded<(int Offset, int Count)>(options);
        var buffer = ArrayPool<byte>.Shared.Rent(2 * size);
        free.Writer.TryWrite(0);
        free.Writer.TryWrite(size);
        var hashing = HashReadyAsync();
        try
        {
            while (length > 0)
            {
                var offset = await free.Reader.ReadAsync(token).ConfigureAwait(false);
                var block = buffer.AsMemory(offset, (int)Math.Min(length, size));
                await file.ReadExactlyAsync(block, token).ConfigureAwait(false);
                aggregate?.AppendData(block.Span);
                if (copy is not null) await copy.WriteAsync(block, token).ConfigureAwait(false);
                ready.Writer.TryWrite((offset, block.Length));
                length -= block.Length;
            }
        }
        finally
        {
            ready.Writer.TryComplete();
            try { await hashing.ConfigureAwait(false); }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        async Task HashReadyAsync()
        {
            try
            {
                await foreach (var (offset, count) in ready.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    sha.AppendData(buffer, offset, count);
                    free.Writer.TryWrite(offset);
                }
            }
            finally { free.Writer.TryComplete(); }
        }
    }
}
