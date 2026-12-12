using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;

namespace DropSpace.App.Services;

/// <summary>Transfer encoded bytes directly between arrays and native memory streams.</summary>
internal static class NativeBufferStream
{
    internal static async Task<InMemoryRandomAccessStream> CreateAsync(byte[] bytes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var stream = new InMemoryRandomAccessStream();
        try
        {
            // AsBuffer shares the input. Keep it alive through actual native
            // completion, including any cancellation already in flight.
            var offset = 0;
            while (offset < bytes.Length)
            {
                var remaining = bytes.Length - offset;
                var written = await NativeAsyncLifetime.AwaitAsync(
                    stream.WriteAsync(bytes.AsBuffer(offset, remaining)), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (written == 0 || written > remaining) throw new IOException("Incomplete native stream write.");
                offset += (int)written;
            }
            stream.Seek(0);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static async Task<byte[]> ReadExactlyAsync(InMemoryRandomAccessStream stream, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes = new byte[count];
        using var input = stream.GetInputStreamAt(0);
        var target = bytes.AsBuffer();
        target.Length = 0;
        var result = await NativeAsyncLifetime.AwaitAsync(
            input.ReadAsync(target, (uint)count, InputStreamOptions.None), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result.Length != count) throw new EndOfStreamException("Incomplete native stream read.");
        // WinRT permits an implementation to return a different buffer.
        if (!result.IsSameData(target)) result.CopyTo(bytes);
        return bytes;
    }
}
