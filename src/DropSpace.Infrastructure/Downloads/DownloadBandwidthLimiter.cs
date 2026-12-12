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
    private readonly LinkedList<Waiter> _waiting = [];
    private ITimer? _timer;

    private sealed class Waiter(DownloadBandwidthLimiter owner, int remaining, CancellationToken token)
        : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public DownloadBandwidthLimiter Owner { get; } = owner;
        public int Remaining = remaining;
        public CancellationToken Token { get; } = token;
        public CancellationTokenRegistration Registration;
    }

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

    private double Capacity => Math.Max(1, _rate / 10d);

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
            _tokens = Capacity;
            _updated = _clock.GetTimestamp();
            if (_waiting.Count != 0) GrantWaiting(_updated);
        }
    }

    public ValueTask ConsumeAsync(int bytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (bytes == 0) return ValueTask.CompletedTask;
        if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled(cancellationToken);
        lock (_gate)
        {
            if (_rate == 0) return ValueTask.CompletedTask;
            if (_waiting.Count == 0)
            {
                Refill();
                bytes = Consume(bytes);
                if (bytes == 0) return ValueTask.CompletedTask;
            }

            // One timer for the entire bucket. A newly arrived reader must
            // not take a refill from an older reader still waiting to wake.
            var node = _waiting.AddLast(new Waiter(this, bytes, cancellationToken));
            node.Value.Registration = cancellationToken.UnsafeRegister(static state =>
            {
                var pending = (LinkedListNode<Waiter>)state!;
                pending.Value.Owner.Cancel(pending);
            }, node);
            if (_waiting.First == node) Schedule(bytes, _updated);
            return new ValueTask(node.Value.Task);
        }
    }

    private void Cancel(LinkedListNode<Waiter> node)
    {
        lock (_gate)
        {
            if (node.List is null) return;
            var first = node == _waiting.First;
            _waiting.Remove(node);
            node.Value.SetCanceled(node.Value.Token);
            if (first) GrantWaiting(Refill());
        }
    }

    private long Refill()
    {
        var now = _clock.GetTimestamp();
        _tokens = Math.Min(Capacity, _tokens + _clock.GetElapsedTime(_updated, now).TotalSeconds * _rate);
        return _updated = now;
    }

    private int Consume(int bytes)
    {
        var granted = Math.Min(bytes, (int)_tokens);
        _tokens -= granted;
        return bytes - granted;
    }

    private void GrantWaiting(long now)
    {
        while (_waiting.First is { } node)
        {
            var waiter = node.Value;
            if (!waiter.Token.IsCancellationRequested && _rate != 0)
            {
                waiter.Remaining = Consume(waiter.Remaining);
                if (waiter.Remaining > 0)
                {
                    Schedule(waiter.Remaining, now);
                    return;
                }
            }
            _waiting.RemoveFirst();
            // A racing callback may itself be waiting for _gate.
            waiter.Registration.Unregister();
            if (waiter.Token.IsCancellationRequested) waiter.SetCanceled(waiter.Token);
            else waiter.SetResult();
        }
        _timer?.Dispose();
        _timer = null;
    }

    private void Schedule(int bytes, long now)
    {
        _lastWait = now;
        // Keep some headroom for timer jitter at low rates. The 100 ms
        // aggregate burst cap and fractional bytes live in Refill.
        var target = Math.Min(bytes, Math.Max(1, Capacity * .8));
        var delay = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling((target - _tokens) * 1000 / _rate)));
        if (_timer is null)
            _timer = _clock.CreateTimer(static state => ((DownloadBandwidthLimiter)state!).OnTimer(), this, delay, Timeout.InfiniteTimeSpan);
        else _timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        lock (_gate)
            if (_waiting.Count != 0) GrantWaiting(Refill());
    }
}
