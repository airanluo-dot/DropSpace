namespace DropSpace.Infrastructure.Network;

/// <summary>
/// Bounded replay protection for one-time handoff sessions. A TTL alone is not sufficient because
/// a peer can otherwise fill the process heap before the sweep runs.
/// </summary>
public sealed class DropLinkReplayCache
{
    private readonly PeerReservations<Guid> _reservations = new(
        DropLinkProtocolPolicy.MaximumHandoffReplayEntries,
        DropLinkProtocolPolicy.MaximumHandoffReplayEntriesPerPeer,
        DropLinkProtocolPolicy.HandoffReplayRetention);

    public int Count => _reservations.Count;

    public bool TryReserve(Guid peerId, Guid sessionId, DateTimeOffset now) =>
        TryReserve(peerId, sessionId, now, now);

    public bool TryReserve(Guid peerId, Guid sessionId, DateTimeOffset now, DateTimeOffset createdAtUtc)
    {
        if (peerId == Guid.Empty || sessionId == Guid.Empty ||
            createdAtUtc < now - DropLinkProtocolPolicy.HandoffReplayRetention ||
            createdAtUtc > now + DropLinkProtocolPolicy.HandoffMaximumFutureSkew)
        {
            return false;
        }

        // Include a sender's permitted future clock skew in the validity window.
        return _reservations.TryReserve(peerId, sessionId, now, createdAtUtc > now ? createdAtUtc : now);
    }

    public void Remove(Guid peerId, Guid sessionId)
    {
        if (peerId == Guid.Empty || sessionId == Guid.Empty)
        {
            return;
        }

        _reservations.Remove(peerId, sessionId);
    }

    public void Clear() => _reservations.Clear();
}
