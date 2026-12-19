namespace DropSpace.Core.Media;

public sealed partial class MediaPlaybackClock
{
    // The Windows MediaPlayer used in the native trace publishes positions about every
    // six seconds. One report can arrive after the transport command already succeeded.
    public static readonly TimeSpan SeekObservationWindow = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SeekEchoWindow = TimeSpan.FromSeconds(2);
    private sealed record AcceptedSeek(TimeSpan Target, double AnchorPosition, long Anchor, long AcceptedAt,
        DateTimeOffset SentAt, MediaTimelineSnapshot Before);
    private readonly record struct SeekConfirmation(bool Observed, TimeSpan? Target, double? Displayed);
    private AcceptedSeek? _acceptedSeek;
    private AcceptedSeek? _confirmedSeek;
    private long _confirmedAt;
    private readonly List<AcceptedSeek> _supersededSeeks = [];
    public bool IsSeekEstimate => _acceptedSeek is { } seek && _time.GetElapsedTime(seek.AcceptedAt) >= SeekObservationWindow;
    public bool IsAwaitingSeek => _acceptedSeek is not null && !IsSeekEstimate;

    public void AcceptSeek(MediaSessionSnapshot before, TimeSpan target, DateTimeOffset sentAt, bool superseded = false)
    {
        if (!_hasSnapshot || !_session.IsSameTrack(before) || !_session.IsActive) return;
        _supersededSeeks.RemoveAll(seek => _time.GetElapsedTime(seek.AcceptedAt) >= SeekObservationWindow);
        var now = Timestamp;
        var pending = new AcceptedSeek(target, target.TotalSeconds, now, now, sentAt, before.Timeline);
        if (superseded) { _supersededSeeks.Add(pending); return; }
        if (_acceptedSeek is { } previous) _supersededSeeks.Add(previous);
        if (_confirmedSeek is { } confirmed && _time.GetElapsedTime(_confirmedAt, now) <= SeekEchoWindow)
            _supersededSeeks.Add(confirmed);
        _confirmedSeek = null;
        _appleHandoff = null;
        var early = _provisional;
        _provisional = null;
        _acceptedSeek = pending;
        // A native event can win the race with the asynchronous command
        // reply. Release a matching provisional sample without waiting for
        // another update from the player (there may be none while paused).
        if (early is not null && early.IsSameTrack(before) && NearTarget(pending, early.Timeline) &&
            IsNewSeekObservation(before.Timeline, early.Timeline, pending)) Apply(early);
        else if (IsNewSeekObservation(before.Timeline, _session.Timeline, pending))
            CompleteSeek(_session.Timeline, now);
    }

    private bool IsNewSeekObservation(MediaTimelineSnapshot? before, MediaTimelineSnapshot reported, AcceptedSeek pending)
    {
        if (before is null || !reported.HasReportedPosition) return false;
        if (reported.Position == before.Position && (reported.LastUpdated == before.LastUpdated ||
            reported.Position != pending.Target)) return false;
        // Fixed-stamp publishers signal a fresh observation by changing position.
        if (reported.LastUpdated != before.LastUpdated && reported.LastUpdated < pending.SentAt) return false;
        if (NearTarget(pending, reported)) return true;
        return !ReplaysPreviousPosition(pending, reported);
    }

    private bool NearTarget(AcceptedSeek seek, MediaTimelineSnapshot reported)
    {
        var elapsed = _session.PlaybackState == MediaPlaybackState.Playing
            ? Math.Clamp((reported.LastUpdated - seek.SentAt).TotalSeconds, 0, SeekObservationWindow.TotalSeconds) : 0;
        var delta = (reported.Position - seek.Target).TotalSeconds;
        return delta >= -1 && delta <= elapsed * Rate(_session.Timeline) + 1;
    }

    private bool ReplaysPreviousPosition(AcceptedSeek seek, MediaTimelineSnapshot reported)
    {
        foreach (var previous in _supersededSeeks)
            if (_time.GetElapsedTime(previous.AcceptedAt) < SeekObservationWindow &&
                NearTarget(previous, reported)) return true;

        // A command can succeed just before the publisher sends its last tick
        // from the old trajectory. A different seek is still authoritative.
        if (_session.PlaybackState != MediaPlaybackState.Playing ||
            _time.GetElapsedTime(seek.AcceptedAt) >= SeekObservationWindow) return false;
        var advance = (reported.Position - seek.Before.Position).TotalSeconds;
        var elapsed = reported.LastUpdated == seek.Before.LastUpdated
            ? _time.GetElapsedTime(seek.AcceptedAt).TotalSeconds
            : (reported.LastUpdated - seek.Before.LastUpdated).TotalSeconds;
        return advance >= 0 && Math.Abs(advance - elapsed * Rate(seek.Before)) < 1;
    }

    private void CompleteSeek(MediaTimelineSnapshot timeline, long tick)
    {
        // The latest request can be confirmed before an earlier one is
        // delivered. Retain just the evidence needed to reject those echoes.
        if (_acceptedSeek is { } pending && !IsSeekEstimate &&
            MediaProcessIdentityPolicy.IsAppleMusic(_session.SourceAppUserModelId) && NearTarget(pending, timeline))
        {
            _confirmedSeek = pending;
            _confirmedAt = tick;
            _acceptedSeek = null;
        }
        else ClearAcceptedSeek();
    }

    private bool IsSeekEcho(MediaTimelineSnapshot timeline, long tick)
    {
        if (_confirmedSeek is not { } confirmed) return false;
        if (_time.GetElapsedTime(_confirmedAt, tick) > SeekEchoWindow)
        {
            ClearAcceptedSeek();
            return false;
        }
        if (!timeline.HasReportedPosition || NearTarget(confirmed, timeline)) return false;
        if (timeline.Position > timeline.Start && ReplaysPreviousPosition(confirmed, timeline)) return true;
        ClearAcceptedSeek();
        return false;
    }

    private void ClearAcceptedSeek()
    {
        _acceptedSeek = null;
        _confirmedSeek = null;
        _supersededSeeks.Clear();
    }

    private SeekConfirmation ObserveSeek(in TimelineReading sample, long tick, double delivery, double afterRead)
    {
        var session = sample.Session;
        var timeline = sample.Timeline;
        var previous = sample.Previous ?? _session.Timeline;
        var observedSeek = sample.SameTrack && sample.Native && _acceptedSeek is { } seek && IsNewSeekObservation(previous, timeline, seek);
        // A timed lyric often targets a fraction of a second. An integer
        // report containing that target does not revoke the requested phase.
        var confirmation = observedSeek && !sample.TransportChanged && !IsSeekEstimate && _acceptedSeek is { } pending &&
            (pending.Target == timeline.Position || sample.Apple && sample.WholeSecond &&
                (pending.Target - timeline.Position).TotalSeconds is > 0 and < 1) ? pending : null;
        var confirmingPosition = confirmation is null ? (double?)null :
            ReadPosition(confirmation.AnchorPosition, confirmation.Anchor, at: tick);
        if (!sample.SameTrack || !session.IsActive || !session.CanSeek && (!sample.Apple || timeline.HasReportedPosition))
            ClearAcceptedSeek();
        else if (observedSeek) CompleteSeek(timeline, tick);
        else if (_acceptedSeek is { } awaiting && sample.TransportChanged)
        {
            var resumed = _session.PlaybackState == MediaPlaybackState.Paused && session.PlaybackState == MediaPlaybackState.Playing;
            _acceptedSeek = awaiting with
            {
                AnchorPosition = ReadPosition(awaiting.AnchorPosition, awaiting.Anchor, delivery, tick) + afterRead,
                Anchor = tick,
                AcceptedAt = resumed ? tick : awaiting.AcceptedAt,
            };
        }
        return new(observedSeek, confirmation?.Target, confirmingPosition);
    }
}
