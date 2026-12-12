// Ported from NovaClip Beta8, b798c571dad1cae03c16129e4b4c43b85b428d7a.
namespace DropSpace.Infrastructure.Downloads;

/// <summary>Shared, live-configurable ceiling for active HTTP transfers across queued tasks.</summary>
public sealed class DownloadConnectionBudget
{
    public const int Maximum = 256;
    private readonly object _gate = new();
    private int _limit;
    private bool _automatic;
    private int _active;
    private TaskCompletionSource? _changed;

    public DownloadConnectionBudget(int limit = 64) => SetLimit(limit);
    public int Limit { get { lock (_gate) return _limit; } }
    public int Active { get { lock (_gate) return _active; } }

    internal (bool Automatic, int Limit, int Free, int Current) Capacity(DownloadConcurrencyController? transfer = null)
    {
        lock (_gate) return (_automatic, _limit, Math.Max(0, _limit - _active), transfer?.Active ?? 0);
    }

    public void SetLimit(int limit) => SetLimit(limit, automatic: false);

    public void SetLimit(int limit, bool automatic)
    {
        // The saved manual value is only a preference while automatic mode is on.
        if (automatic) limit = Maximum;
        if (limit is < 1 or > Maximum) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_gate)
        {
            if (_limit == limit && _automatic == automatic) return;
            _limit = limit;
            _automatic = automatic;
            Pulse();
        }
    }

    public ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken) =>
        AcquireAsync(cancellationToken, null);

    internal async ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken, DownloadConcurrencyController? transfer)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task wait;
            lock (_gate)
            {
                // A retry can wake up after the scheduler has reduced its
                // target. Admit against both limits without holding one lease
                // while waiting for the other.
                if (_active < _limit && (!_automatic || transfer is null || transfer.Active < transfer.Target))
                {
                    _active++;
                    if (transfer is not null) transfer.Active++;
                    return new Lease(this, transfer);
                }
                wait = (_changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void Release(DownloadConcurrencyController? transfer)
    {
        lock (_gate)
        {
            _active--;
            if (transfer is not null) transfer.Active--;
            Pulse();
        }
    }
    private void Pulse()
    {
        _changed?.TrySetResult();
        _changed = null;
    }
    private sealed class Lease(DownloadConnectionBudget owner, DownloadConcurrencyController? transfer) : IDisposable
    {
        private DownloadConnectionBudget? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(transfer);
    }
}
