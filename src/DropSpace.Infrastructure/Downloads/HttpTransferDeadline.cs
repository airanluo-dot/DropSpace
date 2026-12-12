// Ported from NovaClip Beta8, b798c571dad1cae03c16129e4b4c43b85b428d7a.
using System.Buffers;

namespace DropSpace.Infrastructure.Downloads;

internal sealed class HttpTransferDeadline
{
    public TimeSpan Timeout { get; }
    public HttpTransferDeadline(TimeSpan? timeout = null)
    {
        Timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromMinutes(10)) throw new ArgumentOutOfRangeException(nameof(timeout));
    }
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        try { return await operation(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("The download server stopped responding.", exception); }
    }

    public BodyReader OpenBody(Stream input, CancellationToken token, long remaining = long.MaxValue)
    {
        // Keep short parallel reads off the large object heap. Long streams
        // retain the wider reads to reduce the number of disk writes.
        var size = remaining > 2 * 1024 * 1024 ? 128 * 1024 : (int)Math.Clamp(remaining, 4096, 64 * 1024);
        return new(input, Timeout, token, size);
    }

    /// <summary>Single-reader lifetime. The idle timeout only covers server reads,
    /// never local writes, progress callbacks or a bandwidth budget wait.</summary>
    internal sealed class BodyReader(Stream input, TimeSpan timeout, CancellationToken token, int bufferSize) : IDisposable
    {
        private readonly CancellationTokenSource _idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(bufferSize);

        public ReadOnlyMemory<byte> Buffer => _buffer;

        public ValueTask<int> ReadAsync()
        {
            // Buffered reads need neither an idle timer nor a continuation.
            var read = input.ReadAsync(_buffer.AsMemory(0, bufferSize), _idle.Token);
            return read.IsCompletedSuccessfully ? read : AwaitReadAsync(read);
        }

        private async ValueTask<int> AwaitReadAsync(ValueTask<int> read)
        {
            _idle.CancelAfter(timeout);
            try
            {
                return await read.ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!token.IsCancellationRequested && _idle.IsCancellationRequested)
            {
                throw new TimeoutException("The download server stopped responding.", exception);
            }
            finally
            {
                _idle.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
            }
        }

        public void Dispose()
        {
            _idle.Dispose();
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        }
    }
}
