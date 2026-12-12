// Ported from NovaClip Beta8, b798c571dad1cae03c16129e4b4c43b85b428d7a.

namespace DropSpace.Infrastructure.Downloads;

/// <summary>One aggregate token bucket shared by every HTTP transfer; zero disables throttling.</summary>
public sealed class DownloadBandwidthLimiter
{
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private long _rate;
    private double _tokens;
    private long _updated;
    private long? _lastWait;
    private TaskCompletionSource _changed = NewSignal();

    public DownloadBandwidthLimiter() : this(TimeProvider.System) { }

    internal DownloadBandwidthLimiter(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _updated = clock.GetTimestamp();
    }

    public long BytesPerSecond { get { lock (_gate) return _rate; } }

    internal bool IsLimited => Volatile.Read(ref _rate) != 0;

    // A configured ceiling above the actual network speed should still
    // allow tail recovery. Only suppress it when the bucket delayed a reader.
    internal bool RecentlyThrottled
    {
        get { lock (_gate) return _lastWait is { } wait && _clock.GetElapsedTime(wait).TotalSeconds < 1; }
    }

    public void SetLimit(long bytesPerSecond)
    {
        if (bytesPerSecond is < 0 or > 1_073_741_824) throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        lock (_gate)
        {
            // Settings transactions also publish unchanged limits. They must not
            // mint a fresh burst or wake every blocked transfer without a rate change.
            if (_rate == bytesPerSecond) return;
            Volatile.Write(ref _rate, bytesPerSecond);
            _lastWait = null;
            _tokens = Math.Max(1, _rate / 10d);
            _updated = _clock.GetTimestamp();
            var old = _changed;
            _changed = NewSignal();
            old.TrySetResult();
        }
    }

    public async ValueTask ConsumeAsync(int bytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        var remaining = bytes;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task changed;
            TimeSpan delay;
            lock (_gate)
            {
                if (_rate == 0) return;
                var now = _clock.GetTimestamp();
                var capacity = Math.Max(1, _rate / 10d);
                _tokens = Math.Min(capacity, _tokens + _clock.GetElapsedTime(_updated, now).TotalSeconds * _rate);
                _updated = now;
                var granted = (int)Math.Min(remaining, Math.Floor(_tokens));
                _tokens -= granted;
                remaining -= granted;
                if (remaining == 0) return;
                _lastWait = now;
                delay = TimeSpan.FromSeconds(Math.Clamp((Math.Min(remaining, capacity) - _tokens) / _rate, .001, .1));
                changed = _changed.Task;
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try { await Task.WhenAny(Task.Delay(delay, wait.Token), changed).WaitAsync(cancellationToken).ConfigureAwait(false); }
            finally { await wait.CancelAsync().ConfigureAwait(false); }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
