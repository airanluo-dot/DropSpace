using System.Net;

namespace DropSpace.Infrastructure.Downloads;

/// <summary>Adjust admission to one file. Reducing the target lets in-flight
/// requests finish and never discards data from a healthy connection.</summary>
internal sealed class DownloadConcurrencyController(DownloadConnectionBudget connections,
    DownloadTransferBudget? transfers, DownloadBandwidthLimiter bandwidth, long length, int manualStart = 16,
    int maximumConnections = DownloadConnectionBudget.Maximum)
{
    private const int AutomaticStart = 32;
    private bool _automatic;
    private long _sampleTime;
    private long _sampleBytes;
    private long _startupMs;
    private long _holdUntil;
    private double _baselineRate;
    private int _baselineWorkers;
    private int _retries;
    private int _busyWaitMs;
    private bool _recovering;

    public int PlanLimit { get; private set; }
    public int Free { get; private set; }
    public bool Throttled { get; private set; }
    internal int Active { get; set; } // Only accessed under the connection budget lock.
    internal int Target { get; set; } // Updated under the same lock as leases.

    public ValueTask<IDisposable> AcquireAsync(CancellationToken token) => connections.AcquireAsync(token, this);

    public void Retrying(Exception error, TimeSpan delay)
    {
        if (error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable })
            Volatile.Write(ref _busyWaitMs, Math.Max(3000, (int)delay.TotalMilliseconds));
        Interlocked.Increment(ref _retries);
    }

    public int Update(long elapsedMs, long bytes, bool canGrow, int workers = 0)
    {
        var capacity = connections.Capacity(this);
        var retries = Interlocked.Exchange(ref _retries, 0);
        PlanLimit = Math.Min(capacity.Limit, maximumConnections);
        Free = capacity.Free;
        Throttled = bandwidth.RecentlyThrottled;
        var limit = capacity.Automatic
            ? capacity.Limit / Math.Max(1, transfers?.Active ?? 1)
            : capacity.Limit;
        // Give peers a chance to ramp up, then borrow idle slots from small,
        // sequential or rate-limited transfers. The global budget stays binding.
        if (capacity.Automatic && Target >= limit && elapsedMs >= 250)
            limit = Math.Max(limit, capacity.Current + capacity.Free);
        limit = Math.Min(limit, maximumConnections);
        var rateLimit = bandwidth.BytesPerSecond;
        // With an explicit speed limit start with roughly one stream per
        // 256 KiB/s. Still grow if the source can't reach that speed.
        var start = capacity.Automatic && rateLimit > 0
            ? (int)Math.Clamp(rateLimit / (256 * 1024), 1, AutomaticStart)
            : AutomaticStart;
        if (Target == 0 || capacity.Automatic != _automatic)
        {
            _automatic = capacity.Automatic;
            _recovering = false;
            _busyWaitMs = 0;
            return Reset(Math.Min(_automatic ? start : manualStart, limit), 0);
        }
        if (!_automatic)
        {
            // A single running slice has no queued peers. Restore the normal
            // starting allowance when the user raises a small manual limit.
            var next = Math.Min(limit, Throttled ? Target : canGrow ? Target * 2 : Math.Max(Target, manualStart));
            return next == Target ? Target : connections.SetTarget(this, next);
        }

        if (retries > 0)
        {
            // A server may accept just a few of a large burst. Don't let
            // all the sleeping retries re-enter the network at the same time.
            var group = Math.Min(Target, workers);
            var busy = Interlocked.Exchange(ref _busyWaitMs, 0);
            _recovering |= busy > 0;
            var admitted = _recovering ? group - retries : Math.Min(group / 2, group - retries);
            return Reset(Math.Clamp(admitted, 1, limit), Math.Max(1000, busy));
        }
        if (Throttled) return Reset(Math.Min(Target, Math.Min(start, limit)), 250);
        if (limit < Target) return Reset(limit, 0);
        var sampleMs = elapsedMs - _sampleTime;
        if (!canGrow || workers > Target || elapsedMs < _holdUntil || sampleMs < 40) return Target;
        if (_recovering)
        {
            // Drain queued retries before probing a known server ceiling.
            // Test one extra stream before resuming exponential growth.
            _recovering = false;
            return Reset(Math.Min(limit, Target + 1), 500);
        }

        var rate = (double)(bytes - _sampleBytes) / sampleMs;
        // Estimate connection setup from the first productive sample. If the
        // current streams can finish before new ones deliver a byte, reuse them.
        if (_startupMs == 0) _startupMs = sampleMs;
        if (length - bytes <= rate * _startupMs) return Target;
        // Probe the next level on every productive tick. New connections
        // take time to warm up, so only back off on a sustained plateau.
        if (_baselineWorkers != 0 && rate <= _baselineRate)
        {
            if (sampleMs < 250) return Target;
            return Reset(_baselineWorkers, 500);
        }
        if (Target == limit) return Target;

        _baselineWorkers = Target;
        _baselineRate = rate;
        _sampleBytes = bytes;
        _sampleTime = elapsedMs;
        return connections.SetTarget(this, Math.Min(limit, Target * 2));

        int Reset(int workers, int holdMs)
        {
            _baselineWorkers = 0;
            _sampleBytes = bytes;
            _sampleTime = elapsedMs;
            _holdUntil = elapsedMs + holdMs;
            return connections.SetTarget(this, workers);
        }
    }
}
