using System.Buffers;
using System.Security.Cryptography;
using DropSpace.Infrastructure.Storage;
using Microsoft.Win32.SafeHandles;

namespace DropSpace.Infrastructure.Downloads;

/// <summary>One private file for ordered, independently pinned packages.
/// A block contributes to the whole-file digest only after its own hash matches.</summary>
internal sealed class VerifiedDownloadAssembly : IDisposable
{
    private readonly FileStream _file;
    private readonly long _length;
    private IncrementalHash _whole;

    public VerifiedDownloadAssembly(string path, long length)
    {
        _length = length;
        _file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous);
        try
        {
            if (_file.Length > length) _file.SetLength(length);
            _whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }
        catch { _file.Dispose(); throw; }
    }

    public SafeFileHandle Handle => _file.SafeFileHandle;
    public long Offset { get; private set; }

    public long EndOfPart(long bytes)
    {
        if (bytes <= 0 || bytes > _length - Offset) throw new InvalidDataException("Package exceeds the assembly size.");
        return Offset + bytes;
    }

    // Read directly from the assembled region, or import a standalone legacy
    // or sequential part. The output handle is exclusive for the entire run.
    public async Task<bool> VerifyPartAsync(string? standalone, long bytes, byte[] expected, CancellationToken token)
    {
        var end = EndOfPart(bytes);
        await using var source = standalone is null ? null : ReparseSafeFileOpen.OpenRead(standalone, 1);
        if (source is not null && source.Length != bytes || source is null && _file.Length < end) return false;
        if (source is not null && _file.Length < end) DownloadStorage.CheckSpace(_file.Name, end - _file.Length);
        _file.Position = Offset;
        using var part = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var pending = _whole.Clone();
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            var remaining = bytes;
            while (remaining > 0)
            {
                var block = buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length));
                await (source ?? _file).ReadExactlyAsync(block, token).ConfigureAwait(false);
                part.AppendData(block.Span);
                pending.AppendData(block.Span);
                if (source is not null) await _file.WriteAsync(block, token).ConfigureAwait(false);
                remaining -= block.Length;
            }
            token.ThrowIfCancellationRequested();
            if (!CryptographicOperations.FixedTimeEquals(part.GetHashAndReset(), expected)) return false;
            if (source is not null) _file.Flush(true);
            (_whole, pending) = (pending, _whole);
            Offset = end;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            pending.Dispose();
        }
    }

    public void VerifyComplete(string expected)
    {
        if (Offset != _length || _file.Length != _length ||
            !CryptographicOperations.FixedTimeEquals(_whole.GetHashAndReset(), Convert.FromHexString(expected)))
            throw new InvalidDataException("Assembled model SHA256 mismatch.");
        _file.Flush(true);
    }

    public void Dispose()
    {
        _whole.Dispose();
        _file.Dispose();
    }
}
