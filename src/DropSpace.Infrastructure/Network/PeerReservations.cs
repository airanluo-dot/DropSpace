namespace DropSpace.Infrastructure.Network;

/// <summary>Peer-scoped reservations with a shared limit and strict expiry boundary.</summary>
internal sealed class PeerReservations<T>(int capacity, int perPeer, TimeSpan retention) where T : notnull
{
    private readonly object _gate = new();
    private readonly HashSet<(Guid Peer, T Value)> _entries = [];
    private readonly Dictionary<Guid, int> _counts = [];
    private readonly PriorityQueue<(Guid Peer, T Value), long> _byTime = new();

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public bool TryReserve(Guid peer, T value, DateTimeOffset now, DateTimeOffset retainedFrom)
    {
        lock (_gate)
        {
            // Callers can arrive out of timestamp order. A reservation exactly
            // at the retention boundary remains valid until the next tick.
            var cutoff = now.UtcTicks - retention.Ticks;
            while (_byTime.TryPeek(out var expired, out var since) && since < cutoff)
            {
                _byTime.Dequeue();
                _entries.Remove(expired);
                Decrement(expired.Peer);
            }

            var count = _counts.GetValueOrDefault(peer);
            if (_entries.Count >= capacity || count >= perPeer || !_entries.Add((peer, value)))
                return false;

            _counts[peer] = count + 1;
            _byTime.Enqueue((peer, value), retainedFrom.UtcTicks);
            return true;
        }
    }

    public void Remove(Guid peer, T value)
    {
        lock (_gate)
        {
            if (!_entries.Remove((peer, value))) return;
            Decrement(peer);
            // Explicit rollback is uncommon. Remove its queue entry too so a
            // retry cannot be expired by its predecessor or grow a second backlog.
            _byTime.Remove((peer, value), out _, out _);
        }
    }

    private void Decrement(Guid peer)
    {
        if (_counts[peer] == 1) _counts.Remove(peer);
        else _counts[peer]--;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _counts.Clear();
            _byTime.Clear();
        }
    }
}
