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
    internal sealed class BodyReader(Stream input, TimeSpan timeout, CancellationToken token, int bufferSize) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(bufferSize);

        private int _offset;
        private int _pendingOffset;
        private ValueTask<int> _pending;
        private bool _end;

        public ReadOnlyMemory<byte> Buffer => _buffer.AsMemory(_offset, bufferSize - _offset);

        public ValueTask<int> ReadAsync(long combineUntil = 0)
        {
            if (_end) return default;
            var offset = _pendingOffset;
            _pendingOffset = 0;
            var read = offset == 0 ? input.ReadAsync(_buffer.AsMemory(0, bufferSize), _idle.Token) : _pending;
            return read.IsCompletedSuccessfully
                ? ValueTask.FromResult(Collect(offset, read.Result, combineUntil))
                : AwaitReadAsync(read, offset, combineUntil);
        }

        private int Collect(int offset, int count, long combineUntil)
        {
            _offset = offset;
            // TLS often delivers several short records synchronously. Combine
            // those in the current buffer. If the network would block, keep
            // the read in its own suffix and write the ready prefix immediately.
            while (count > 0 && count < combineUntil && offset + count <= bufferSize * 3 / 4)
            {
                var next = offset + count;
                var read = input.ReadAsync(_buffer.AsMemory(next, bufferSize - next), _idle.Token);
                if (!read.IsCompletedSuccessfully)
                {
                    _pending = read;
                    _pendingOffset = next;
                    break;
                }
                var received = read.Result;
                if (received == 0) { _end = true; break; }
                count += received;
            }
            return count;
        }

        private async ValueTask<int> AwaitReadAsync(ValueTask<int> read, int offset, long combineUntil)
        {
            _idle.CancelAfter(timeout);
            int count;
            try
            {
                count = await read.ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!token.IsCancellationRequested && _idle.IsCancellationRequested)
            {
                throw new TimeoutException("The download server stopped responding.", exception);
            }
            finally
            {
                _idle.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
            }
            return Collect(offset, count, combineUntil);
        }

        public async ValueTask DisposeAsync()
        {
            if (_pendingOffset != 0)
            {
                // A cancelled or failed write can leave the next read in
                // flight. Preserve the write error and retire the read before
                // returning its memory to the shared pool.
                await _idle.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await ((Task)_pending.AsTask()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            _idle.Dispose();
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        }
    }
}
