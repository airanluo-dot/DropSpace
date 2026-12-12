namespace DropSpace.Core.Transfer;

/// <summary>Bounded, time-limited duplicate guard used by the cross-device clipboard bridge.</summary>
public sealed class ClipboardLoopGuard
{
    public const int DefaultMaximumEntries = 10_000;
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(24);

    private readonly object _gate = new();
    private readonly record struct EventKey(Guid Origin, long Sequence, Guid Event, string Hash, long Length);
    private readonly record struct Receipt(EventKey Key, DateTimeOffset SeenAtUtc);

    private readonly Dictionary<EventKey, LinkedListNode<Receipt>> _entries = [];
    private readonly LinkedList<Receipt> _order = new();
    private readonly int _maximumEntries;
    private readonly TimeSpan _lifetime;

    public ClipboardLoopGuard(int maximumEntries = DefaultMaximumEntries, TimeSpan? lifetime = null)
    {
        if (maximumEntries is < 1 or > 100_000) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
        _maximumEntries = maximumEntries;
        _lifetime = lifetime ?? DefaultLifetime;
        if (_lifetime <= TimeSpan.Zero || _lifetime > TimeSpan.FromDays(7)) throw new ArgumentOutOfRangeException(nameof(lifetime));
    }

    public bool TryAccept(ClipboardEnvelope envelope, DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        // Content alone is not an event identity: two devices may intentionally copy the same
        // text or image. Keep the original event identity so only a retransmission of the same
        // network envelope is suppressed.
        var key = CreateKey(envelope);
        lock (_gate)
        {
            Prune(now);
            if (_entries.TryGetValue(key, out var previous))
            {
                if (now - previous.Value.SeenAtUtc <= _lifetime) return false;
                // A clock change can leave this expired receipt behind a newer one.
                _order.Remove(previous);
            }
            _entries[key] = _order.AddLast(new Receipt(key, now));
            if (_entries.Count > _maximumEntries) RemoveFirst();
            return true;
        }
    }

    public void Remove(ClipboardEnvelope envelope, DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var key = CreateKey(envelope);
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        lock (_gate)
        {
            Prune(now);
            // Failed sends can be retried without copying all other receipts.
            if (_entries.Remove(key, out var node)) _order.Remove(node);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _order.Clear();
        }
    }

    private void Prune(DateTimeOffset now)
    {
        while (_order.First is { } oldest && now - oldest.Value.SeenAtUtc > _lifetime) RemoveFirst();
    }

    private void RemoveFirst()
    {
        _entries.Remove(_order.First!.Value.Key);
        _order.RemoveFirst();
    }

    private static EventKey CreateKey(ClipboardEnvelope envelope) => new(
        envelope.OriginDeviceId, envelope.OriginSequence, envelope.EventId,
        envelope.Sha256.ToLowerInvariant(), envelope.ByteLength);
}
