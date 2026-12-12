// Ported from NovaClip Beta8, b798c571dad1cae03c16129e4b4c43b85b428d7a.
namespace DropSpace.Infrastructure.Downloads;

/// <summary>Shared, live-configurable ceiling for active HTTP transfers across queued tasks.</summary>
public sealed class DownloadConnectionBudget
{
    public const int Maximum = 256;
    private readonly object _gate = new();
    private int _limit;
    private int _active;
    private readonly LinkedList<Waiter> _waiting = [];

    private sealed class Waiter(DownloadConnectionBudget owner, CancellationToken token)
        : TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public DownloadConnectionBudget Owner { get; } = owner;
        public CancellationToken Token { get; } = token;
        public CancellationTokenRegistration Registration { get; set; }
    }

    public DownloadConnectionBudget(int limit = 64) => SetLimit(limit);
    public int Limit { get { lock (_gate) return _limit; } }
    public int Active { get { lock (_gate) return _active; } }

    public void SetLimit(int limit)
    {
        if (limit is < 1 or > Maximum) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_gate)
        {
            if (limit == _limit) return;
            _limit = limit;
            GrantAvailableSlots();
        }
    }

    public ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<IDisposable>(cancellationToken);
        lock (_gate)
        {
            if (_active < _limit)
            {
                _active++;
                return ValueTask.FromResult<IDisposable>(new Lease(this));
            }

            var pending = _waiting.AddLast(new Waiter(this, cancellationToken));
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

    private void Release()
    {
        lock (_gate)
        {
            _active--;
            GrantAvailableSlots();
        }
    }

    // Reserve each free slot for the oldest live waiter before waking it. A
    // lower limit drains naturally, without interrupting current downloads.
    private void GrantAvailableSlots()
    {
        while (_active < _limit && _waiting.First is { } first)
        {
            var waiter = first.Value;
            _waiting.RemoveFirst();
            // Do not wait under the lock for a cancellation callback that
            // might be acquiring it. The detached node can no longer cancel.
            waiter.Registration.Unregister();
            if (waiter.Token.IsCancellationRequested)
            {
                waiter.SetCanceled(waiter.Token);
                continue;
            }
            _active++;
            waiter.SetResult(new Lease(this));
        }
    }

    private sealed class Lease(DownloadConnectionBudget owner) : IDisposable
    {
        private DownloadConnectionBudget? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
