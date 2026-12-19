namespace DropSpace.Core.Media;

public sealed partial class MediaPlaybackClock
{
    // The first few seconds may alternate between two counters, even when
    // their timestamps keep increasing. A contradictory sample is provisional
    // for at most one short burst. Keep interpolating the accepted position.
    private static readonly TimeSpan OpeningWindow = TimeSpan.FromSeconds(12);
    // Wait at most one integer report plus delivery jitter for an old
    // counter. A distinct confirmation can resolve an external move sooner.
    private static readonly TimeSpan CounterWindow = TimeSpan.FromMilliseconds(1250);
    private static readonly TimeSpan JumpWindow = TimeSpan.FromMilliseconds(550);
    private sealed record AppleHandoff(MediaTimelineSnapshot Outgoing, string Title, long At, bool AwaitingTitle);
    private AppleHandoff? _appleHandoff;
    private MediaSessionSnapshot? _provisional;
    private long _provisionalAt;
    private TimeSpan _confirmationWindow;

    public bool HasProvisionalSample => _provisional is not null;

    /// <summary>Resolve a lone external jump on an existing frame if no follow-up event arrives.</summary>
    public bool ResolveProvisionalSample()
    {
        if (_provisional is not { } sample || IsSuspended ||
            _time.GetElapsedTime(_provisionalAt, Timestamp) < _confirmationWindow) return false;
        _provisional = null;
        Apply(sample);
        return true;
    }

    private bool DeferOpeningConflict(ref MediaSessionSnapshot next, long tick)
    {
        var window = OpeningConflictWindow(next, tick);
        if (window != TimeSpan.Zero)
        {
            if (_provisional is null)
            {
                _provisionalAt = tick;
                _confirmationWindow = window;
            }
            else if (_provisional.IsSameTrack(next) && _provisional.PlaybackState == next.PlaybackState)
            {
                var first = _provisional.Timeline;
                var current = next.Timeline;
                var samePosition = first.Position == current.Position;
                // A new forward target outside both known counters can be
                // confirmed immediately. Re-stamped old positions or zeros
                // cannot confirm a restart. Wait for the new counter to move.
                if (next.PlaybackState == MediaPlaybackState.Playing && next.IsSameTrack(_session) &&
                    current.LastUpdated > first.LastUpdated &&
                    (samePosition && window == JumpWindow && _appleHandoff is not null ||
                        current.Position < _lastNativeTimeline!.Position && AdvancesInStep(first, current)))
                    _confirmationWindow = TimeSpan.Zero;

                // If this is a genuine edit, keep its first timestamp. The
                // time spent waiting for confirmation is still playing time.
                if (samePosition) next = next with { Timeline = first };
            }
            if (_time.GetElapsedTime(_provisionalAt, tick) < _confirmationWindow)
            {
                _provisional = next;
                return true;
            }
        }
        _provisional = null;
        return false;
    }

    private TimeSpan OpeningConflictWindow(MediaSessionSnapshot next, long tick)
    {
        if (_lastNativeTimeline is not { } active || active.Position - active.Start > OpeningWindow ||
            _retiredTimeline is not null ||
            _acceptedSeek is not null || _confirmedSeek is not null ||
            _session.PlaybackState != MediaPlaybackState.Playing ||
            next.PlaybackState is not (MediaPlaybackState.Playing or MediaPlaybackState.Unknown) ||
            !_session.IsActive || _session.SessionId != next.SessionId ||
            _session.SourceAppUserModelId != next.SourceAppUserModelId ||
            !MediaProcessIdentityPolicy.IsAppleMusic(next.SourceAppUserModelId)) return TimeSpan.Zero;

        if (string.IsNullOrWhiteSpace(next.TrackTitle)) return JumpWindow;
        var current = next.Timeline;
        if (!current.HasReportedPosition || current.LastUpdated.Year < 2000 || current.LastUpdated < active.LastUpdated ||
            Rate(current) != 1 || Rate(active) != 1) return TimeSpan.Zero;
        var shown = ReadPosition(_position + RemainingLead(tick), _anchor, at: tick);
        // A short recording looping naturally must restart immediately.
        if (shown - active.Start.TotalSeconds > OpeningWindow.TotalSeconds ||
            active.End > active.Start && active.End.TotalSeconds - shown <= 1) return TimeSpan.Zero;

        var sameTitle = string.Equals(next.TrackTitle, _session.TrackTitle, StringComparison.OrdinalIgnoreCase);
        if (_appleHandoff is { } change && _time.GetElapsedTime(change.At, tick) <= OpeningWindow)
        {
            var previous = change.Outgoing;
            var elapsed = _time.GetElapsedTime(change.At, tick);
            // Accept late corrections to the duration, but verify a return to
            // the exact *outgoing* length or the other song's running counter.
            if (sameTitle && previous.Duration > TimeSpan.Zero && previous.Duration == current.Duration &&
                !MediaSessionSnapshot.DurationsAgree(current.Duration.TotalSeconds, active.Duration.TotalSeconds)) return CounterWindow;
            if (!sameTitle && next.TrackTitle == change.Title && current.Position == active.Position &&
                current.Position > current.Start && current.LastUpdated == active.LastUpdated) return CounterWindow;
            if ((sameTitle || next.TrackTitle == change.Title) && current.Position.TotalSeconds > shown + 2 &&
                current.Position >= previous.Position && current.Position - previous.Position <= elapsed + TimeSpan.FromSeconds(1))
                return CounterWindow;
        }

        if (!sameTitle) return TimeSpan.Zero;
        // Transiently losing a credit would otherwise cancel the lookup
        // and replace the displayed document twice. New credits go through.
        if (next.Artist.Length == 0 && _session.Artist.Length != 0 ||
            next.AlbumTitle.Length == 0 && _session.AlbumTitle.Length != 0 ||
            next.AlbumArtist.Length == 0 && _session.AlbumArtist.Length != 0 ||
            next.TrackNumber == 0 && _session.TrackNumber > 0) return JumpWindow;

        var established = _appleHandoff is null || _time.GetElapsedTime(_appleHandoff.At, tick) > CounterWindow;
        if (current.Position < active.Position ||
            next.PlaybackState == MediaPlaybackState.Unknown && current.Position <= active.Position) return CounterWindow;
        if (established && (_restampedSecond || active.Position > active.Start) && current.Position.TotalSeconds > shown + 2)
            return _appleHandoff is null ? CounterWindow : JumpWindow;
        return TimeSpan.Zero;
    }

    private static bool AdvancesInStep(MediaTimelineSnapshot previous, MediaTimelineSnapshot current)
    {
        var advance = (current.Position - previous.Position).TotalSeconds;
        var elapsed = current.LastUpdated - previous.LastUpdated;
        return advance > 0 && elapsed >= TimeSpan.Zero && elapsed <= MaximumEstimatedObservationGap &&
            Math.Abs(advance - elapsed.TotalSeconds * Rate(previous)) < 1;
    }

    private bool ContinuesOutgoingCounter(MediaTimelineSnapshot old, MediaTimelineSnapshot current, bool waiting)
    {
        if (!current.HasReportedPosition) return true;
        if (current.Position <= current.Start) return false;
        if (current.Position == old.Position)
            return waiting || current.LastUpdated > _session.LastUpdated || current.Position > current.End;
        // The new duration can arrive in the same event as the new title
        // while the position still advances on the outgoing song.
        return AdvancesInStep(old, current);
    }

    private bool KeepsAppleCounter(MediaTimelineSnapshot? outgoing, MediaTimelineSnapshot current,
        bool titleChanged, bool waiting, long tick)
    {
        if (waiting) return !titleChanged;
        if (outgoing is null) return false;
        if (titleChanged && (_appleHandoff is not { AwaitingTitle: true } split ||
            _time.GetElapsedTime(split.At, tick) > MaximumEstimatedObservationGap)) return false;
        // A reset may precede the title, including during a nonzero overlap.
        // Credits can then arrive on another tick of the same counter.
        return current.Position == outgoing.Position || AdvancesInStep(outgoing, current);
    }

    private void ObserveAppleHandoff(MediaTimelineSnapshot outgoing, MediaTimelineSnapshot timeline, long tick,
        bool titleChanged, bool sameTrack, bool native, bool awaitingNewTimeline)
    {
        if (titleChanged)
        {
            var previous = sameTrack && _appleHandoff is { AwaitingTitle: true } reset ? reset.Outgoing : outgoing;
            _appleHandoff = new(previous, _session.TrackTitle, tick, AwaitingTitle: false);
        }
        else if (native && !awaitingNewTimeline && _acceptedSeek is null &&
            timeline.Position < outgoing.Position && (timeline.Duration != outgoing.Duration ||
                timeline.Position - timeline.Start <= MaximumEstimatedObservationGap))
            _appleHandoff = new(outgoing, _session.TrackTitle, tick, AwaitingTitle: true);
    }
}
