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
    private readonly LinkedList<Waiter> _waiting = [];

    private sealed class Waiter(DownloadConnectionBudget owner, CancellationToken token, DownloadConcurrencyController? transfer)
        : TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public DownloadConnectionBudget Owner { get; } = owner;
        public CancellationToken Token { get; } = token;
        public DownloadConcurrencyController? Transfer { get; } = transfer;
        public CancellationTokenRegistration Registration { get; set; }
    }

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
        // The manual preference is deliberately ignored in automatic mode.
        if (automatic) limit = Maximum;
        if (limit is < 1 or > Maximum) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_gate)
        {
            if (_limit == limit && _automatic == automatic) return;
            _limit = limit;
            _automatic = automatic;
            GrantAvailableSlots();
        }
    }

    internal int SetTarget(DownloadConcurrencyController transfer, int target)
    {
        lock (_gate)
        {
            var raised = target > transfer.Target;
            transfer.Target = target;
            if (raised && _automatic) GrantAvailableSlots();
            return target;
        }
    }

    public ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken) =>
        AcquireAsync(cancellationToken, null);

    internal ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken, DownloadConcurrencyController? transfer)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<IDisposable>(cancellationToken);
        lock (_gate)
        {
            if (_active < _limit && CanAdmit(transfer))
                return ValueTask.FromResult<IDisposable>(Reserve(transfer));

            var pending = _waiting.AddLast(new Waiter(this, cancellationToken, transfer));
            pending.Value.Registration = cancellationToken.UnsafeRegister(static state =>
            {
                var node = (LinkedListNode<Waiter>)state!;
                node.Value.Owner.Cancel(node);
            }, pending);
            return new ValueTask<IDisposable>(pending.Value.Task);
        }
    }

    private void Cancel(LinkedListNode<Waiter> pending)
    {
        lock (_gate)
        {
            if (pending.List is null) return;
            _waiting.Remove(pending);
            pending.Value.SetCanceled(pending.Value.Token);
        }
    }

    // A retry may wake after the server has asked this transfer to slow
    // down. Admit against both limits together, never holding one to get the other.
    private bool CanAdmit(DownloadConcurrencyController? transfer) =>
        !_automatic || transfer is null || transfer.Active < transfer.Target;

    private Lease Reserve(DownloadConcurrencyController? transfer)
    {
        _active++;
        if (transfer is not null) transfer.Active++;
        return new Lease(this, transfer);
    }

    private void Release(DownloadConcurrencyController? transfer)
    {
        lock (_gate)
        {
            _active--;
            if (transfer is not null) transfer.Active--;
            GrantAvailableSlots();
        }
    }

    // Grant the oldest eligible waiter. A saturated transfer cannot block
    // another file, and decreasing a limit never interrupts a healthy request.
    private void GrantAvailableSlots()
    {
        var pending = _waiting.First;
        while (_active < _limit && pending is not null)
        {
            var node = pending;
            pending = node.Next;
            var waiter = node.Value;
            if (!CanAdmit(waiter.Transfer)) continue;
            _waiting.Remove(node);
            // Do not wait under the lock for a cancellation callback that
            // might be acquiring it. The detached node can no longer cancel.
            waiter.Registration.Unregister();
            if (waiter.Token.IsCancellationRequested)
            {
                waiter.SetCanceled(waiter.Token);
                continue;
            }
            waiter.SetResult(Reserve(waiter.Transfer));
        }
    }

    private sealed class Lease(DownloadConnectionBudget owner, DownloadConcurrencyController? transfer) : IDisposable
    {
        private DownloadConnectionBudget? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(transfer);
    }
}
