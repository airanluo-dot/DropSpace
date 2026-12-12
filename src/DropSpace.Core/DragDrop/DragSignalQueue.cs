using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace DropSpace.Core.DragDrop;

/// <summary>
/// Single-reader Smart Drag queue. A move can replace only another move at the
/// tail. A lifecycle signal commits that last position before starting a new run.
/// The channel carries one readable notification, never the pointer history.
/// </summary>
[SuppressMessage("Naming", "CA1711", Justification = "Queue is the established name for this Smart Drag signal contract.")]
public sealed class DragSignalQueue<T>
{
    private readonly Lock _gate = new();
    private readonly Queue<T> _ready = new();
    private readonly int _capacity;
    private readonly Channel<byte> _readable = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        AllowSynchronousContinuations = false,
    });
    private T? _tail;
    private bool _hasTail, _replaceable, _completed;
    private long _replacedWrites;
    private long _writeFailures;

    public DragSignalQueue(bool reliable, int lossyCapacity = 1)
    {
        if (!reliable && lossyCapacity < 1) throw new ArgumentOutOfRangeException(nameof(lossyCapacity));
        _capacity = reliable ? int.MaxValue : lossyCapacity;
    }

    public long ReplacedWriteCount => Interlocked.Read(ref _replacedWrites);

    public long WriteFailureCount => Interlocked.Read(ref _writeFailures);

    public bool TryWrite(T value) => Enqueue(value, replaceable: false);

    public bool TryWriteLatest(T value) => Enqueue(value, replaceable: true);

    private bool Enqueue(T value, bool replaceable)
    {
        lock (_gate)
        {
            if (_completed)
            {
                Interlocked.Increment(ref _writeFailures);
                return false;
            }

            if (!_hasTail)
            {
                // Never run the consumer on the native callback thread.
                _readable.Writer.TryWrite(0);
                _hasTail = true;
            }
            else if (replaceable && _replaceable)
            {
                Interlocked.Increment(ref _replacedWrites);
            }
            else
            {
                _ready.Enqueue(_tail!);
                if (_ready.Count >= _capacity)
                {
                    _ready.Dequeue();
                    Interlocked.Increment(ref _replacedWrites);
                }
            }
            _tail = value;
            _replaceable = replaceable;
            return true;
        }
    }

    public bool TryPeek([MaybeNullWhen(false)] out T value)
    {
        lock (_gate)
        {
            if (_ready.TryPeek(out value)) return true;
            value = _tail!;
            return _hasTail;
        }
    }

    public bool TryRead([MaybeNullWhen(false)] out T value)
    {
        lock (_gate)
        {
            if (_ready.TryDequeue(out value)) return true;
            value = _tail!;
            if (!_hasTail) return false;
            _tail = default;
            _hasTail = false;
            // Disarm under the producer lock so an arrival cannot lose its wake.
            _readable.Reader.TryRead(out _);
            return true;
        }
    }

    public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken) =>
        _readable.Reader.WaitToReadAsync(cancellationToken);

    public void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            _readable.Writer.TryComplete();
        }
    }
}
