namespace DropSpace.Core.Media;

/// <summary>Monotonic playback interpolation. Missing native timelines are explicitly estimated.</summary>
public sealed partial class MediaPlaybackClock(TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan MaximumEstimatedObservationGap = TimeSpan.FromSeconds(5);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private MediaSessionSnapshot _session = MediaSessionSnapshot.Empty;
    private MediaTimelineSnapshot? _lastNativeTimeline, _retiredTimeline;
    private bool _delayedWholeSecond, _restampedSecond;
    private double _position;
    private double _displayLead;
    private long _anchor;
    private long _lastObservation;
    private double _lastObservedPosition;
    private bool _hasSnapshot;
    private long? _suspendedAt;
    private DateTimeOffset _sleepStart, _wake;
    private long Timestamp => _suspendedAt ?? _time.GetTimestamp();
    public bool IsSuspended => _suspendedAt.HasValue;

    /// <summary>The accepted timeline and the publisher's latest metadata and controls.</summary>
    public MediaSessionSnapshot Session => _session;

    // Windows can advance the monotonic clock across sleep. Minimize, by
    // contrast, never stops playback. Exclude only a real OS suspension.
    public void SetSuspended(bool suspended)
    {
        if (suspended)
        {
            if (_suspendedAt.HasValue) return;
            _sleepStart = _time.GetUtcNow();
            _suspendedAt = _time.GetTimestamp();
            return;
        }
        if (_suspendedAt is not { } start) return;
        var gap = _time.GetTimestamp() - start;
        _suspendedAt = null;
        _wake = _time.GetUtcNow();
        _anchor += gap;
        _lastObservation += gap;
        if (_acceptedSeek is { } seek) _acceptedSeek = seek with { Anchor = seek.Anchor + gap };
    }

    // The timestamp on an already queued native sample can predate
    // suspension. Charge only its delivery time while the system was awake.
    private double AwakeAge(DateTimeOffset observation, DateTimeOffset now)
    {
        var until = IsSuspended ? now : _wake;
        if (observation < until && _sleepStart < until && until <= now)
            return (now - until).TotalSeconds + Math.Max(0, (_sleepStart - observation).TotalSeconds);
        return Math.Max(0, (now - observation).TotalSeconds);
    }

    // The Windows MediaPlayer used in the native trace publishes positions about every
    // six seconds. One report can arrive after the transport command already succeeded.
    public static readonly TimeSpan SeekObservationWindow = TimeSpan.FromSeconds(8);
    private sealed record AcceptedSeek(TimeSpan Target, double AnchorPosition, long Anchor, long AcceptedAt, DateTimeOffset SentAt, MediaTimelineSnapshot Before);
    private AcceptedSeek? _acceptedSeek;
    private AcceptedSeek? _confirmedSeek;
    private long _confirmedAt;
    private readonly List<AcceptedSeek> _supersededSeeks = [];
    public bool IsSeekEstimate => _acceptedSeek is { } seek && _time.GetElapsedTime(seek.AcceptedAt) >= SeekObservationWindow;
    public bool IsAwaitingSeek => _acceptedSeek is not null && !IsSeekEstimate;
    public bool IsEstimated { get; private set; } = true;
    public TimeSpan Position
    {
        get
        {
            var source = SourcePosition;
            if (_acceptedSeek is not { } pending) return source;
            // Expiry ends active confirmation and labels this position as an estimate.
            // An unchanged native sample cannot establish a return to the old position.
            return ToTimeSpan(ReadPosition(pending.AnchorPosition, pending.Anchor));
        }
    }

    public void AcceptSeek(MediaSessionSnapshot before, TimeSpan target, DateTimeOffset sentAt, bool superseded = false)
    {
        if (!_hasSnapshot || !_session.IsSameTrack(before) || !_session.IsActive) return;
        _supersededSeeks.RemoveAll(seek => _time.GetElapsedTime(seek.AcceptedAt) >= SeekObservationWindow);
        var now = Timestamp;
        var pending = new AcceptedSeek(target, target.TotalSeconds, now, now, sentAt, before.Timeline);
        if (superseded) { _supersededSeeks.Add(pending); return; }
        if (_acceptedSeek is { } previous) _supersededSeeks.Add(previous);
        if (_confirmedSeek is { } confirmed && _time.GetElapsedTime(_confirmedAt, now) <= TimeSpan.FromSeconds(2))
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
            if (NearTarget(previous, reported)) return true;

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
        if (_time.GetElapsedTime(_confirmedAt, tick) > TimeSpan.FromSeconds(2))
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

    private TimeSpan SourcePosition
    {
        get
        {
            _lastObservation = Timestamp;
            _lastObservedPosition = ReadPosition(_position + RemainingLead(_lastObservation), _anchor, at: _lastObservation);
            return ToTimeSpan(_lastObservedPosition);
        }
    }

    // Settle confirmed whole-second drift faster than small observation
    // jitter. Keep moving forward and leave the native anchor exact.
    private double RemainingLead(long tick, double deliveryDelay = 0)
    {
        if (_displayLead <= 0) return 0;
        var elapsed = Math.Max(0, _time.GetElapsedTime(_anchor, tick).TotalSeconds - deliveryDelay) * Rate(_session.Timeline);
        var faster = Math.Min(elapsed, 2 * Math.Max(0, _displayLead - .25));
        return Math.Max(0, _displayLead - .25 * (elapsed + faster));
    }

    // Truncating a floating-point sum just below a cue boundary can leave
    // the previous word visible for one extra display frame.
    private static TimeSpan ToTimeSpan(double seconds)
    {
        var ticks = Math.Round(seconds * TimeSpan.TicksPerSecond);
        return ticks >= long.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromTicks((long)ticks);
    }

    private static double Rate(MediaTimelineSnapshot timeline) =>
        timeline.PlaybackRate is > 0 and <= 8 ? timeline.PlaybackRate : 1;

    private double ReadPosition(double position, long anchor, double deliveryDelay = 0, long? at = null)
    {
        var elapsed = _hasSnapshot && _session.PlaybackState == MediaPlaybackState.Playing
            ? Math.Max(0, _time.GetElapsedTime(anchor, at ?? Timestamp).TotalSeconds - deliveryDelay) * Rate(_session.Timeline) : 0;
        var minimum = Math.Max(0, _session.Timeline.Start.TotalSeconds);
        var maximum = _session.Timeline.End > _session.Timeline.Start ? _session.Timeline.End.TotalSeconds : 86_400;
        return Math.Clamp(position + elapsed, minimum, Math.Max(minimum, maximum));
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

    public void Update(MediaSessionSnapshot session)
    {
        if (!DeferOpeningConflict(ref session, Timestamp)) Apply(session);
    }

    private void Apply(MediaSessionSnapshot session)
    {
        var tick = Timestamp;
        var now = _time.GetUtcNow();
        var timeline = session.Timeline;
        var samePublisher = _session.IsActive && session.IsActive && _session.SessionId == session.SessionId &&
            _session.SourceAppUserModelId == session.SourceAppUserModelId;
        var apple = MediaProcessIdentityPolicy.IsAppleMusic(session.SourceAppUserModelId);
        var titleChanged = !string.Equals(session.TrackTitle, _session.TrackTitle, StringComparison.OrdinalIgnoreCase);
        if (!apple || !samePublisher || _appleHandoff is { } transition &&
            _time.GetElapsedTime(transition.At, tick) > OpeningWindow) _appleHandoff = null;
        if (apple && samePublisher && !titleChanged && _lastNativeTimeline is not null &&
            _confirmedSeek is not null && _session.IsSameTrack(session) && IsSeekEcho(timeline, tick))
        {
            timeline = _lastNativeTimeline;
            session = session with { Timeline = timeline };
        }
        // A duration correction can change lyric lookup evidence without
        // changing clock ownership. Keep the watermark for late samples.
        var sameTrack = _hasSnapshot && (_session.IsSameTrack(session) ||
            apple && samePublisher && _session.TrackIdentity == session.TrackIdentity);
        var awaitingNewTimeline = _retiredTimeline is not null;
        var outgoing = _retiredTimeline ?? _lastNativeTimeline;
        var handoff = samePublisher && (titleChanged || awaitingNewTimeline);

        // Apple can deliver the reset before the title. Keep that already-running
        // counter (including a nonzero overlap), even through album/length updates.
        var repeated = outgoing is not null && timeline.Position == outgoing.Position &&
            timeline.LastUpdated == outgoing.LastUpdated;
        if (apple && samePublisher && !sameTrack)
        {
            var resetBeforeTitle = _appleHandoff is { AwaitingTitle: true } split &&
                _time.GetElapsedTime(split.At, tick) <= MaximumEstimatedObservationGap;
            // The title or credits can arrive on a later tick, not just
            // in an identical copy of the reset. Keep the counter's phase.
            if ((!titleChanged || resetBeforeTitle) &&
                (awaitingNewTimeline && !titleChanged || outgoing is not null && !awaitingNewTimeline &&
                    (timeline.Position == outgoing.Position || AdvancesInStep(outgoing, timeline))))
            {
                ClearAcceptedSeek();
                sameTrack = true;
                handoff = awaitingNewTimeline;
            }
        }

        // When the title arrives first, a timestamp refresh
        // or one more tick of the old counter does not start the new song.
        if (awaitingNewTimeline || !sameTrack)
            _retiredTimeline = handoff && outgoing is not null && outgoing.Position > outgoing.Start &&
                (repeated || apple && ContinuesOutgoingCounter(outgoing, timeline, awaitingNewTimeline))
                ? outgoing : null;

        var previousNative = sameTrack ? _lastNativeTimeline : null;
        var previousReport = previousNative ?? (sameTrack ? _session.Timeline : null);
        // A reset that reuses the old song's timestamp happened at the new
        // read, not several seconds before the user skipped.
        var positionChangedWithoutTimestamp =
            (previousReport?.LastUpdated == timeline.LastUpdated && previousReport.Position != timeline.Position) ||
            apple && handoff && outgoing is not null && timeline.LastUpdated <= outgoing.LastUpdated ||
            apple && (!sameTrack || handoff) && timeline.Position == timeline.Start &&
                session.LastUpdated - timeline.LastUpdated >= TimeSpan.FromSeconds(1);
        // A paused sample does not age out. Some SMTC publishers also keep their timestamp
        // fixed while publishing new positions, including after an explicit seek.
        var validTimelineTimestamp = timeline.LastUpdated.Year >= 2000 && timeline.LastUpdated <= now.AddMinutes(5) &&
            (timeline.LastUpdated >= now.AddMinutes(-5) || session.PlaybackState == MediaPlaybackState.Paused ||
             previousNative?.LastUpdated == timeline.LastUpdated || positionChangedWithoutTimestamp);
        var validSessionTimestamp = session.LastUpdated.Year >= 2000 &&
            session.LastUpdated >= now.AddMinutes(-5) &&
            session.LastUpdated <= now.AddMinutes(5);
        // Playback state and timeline are separate SMTC publications. Keep a
        // newer position even if a subsequent read returns an older timeline.
        // Equal stamps with a different position remain valid. A local wall
        // clock adjustment must not pin playback until UTC catches up.
        var late = previousNative is not null && validTimelineTimestamp && timeline.HasReportedPosition &&
            timeline.LastUpdated < previousNative.LastUpdated && previousNative.LastUpdated <= now;
        // A publisher can leave the Windows epoch in every report. A
        // changed, bounded position is still useful at read time. Retain
        // estimated status and never turn borrowed bounds into a seek.
        var undatedChange = !validTimelineTimestamp && positionChangedWithoutTimestamp &&
            timeline.LastUpdated.Year < 2000 && !timeline.BoundsFromPreviousSnapshot &&
            timeline.End > timeline.Start && timeline.Position >= timeline.Start && timeline.Position <= timeline.End;
        var native = !late && _retiredTimeline is null && (validTimelineTimestamp || undatedChange) && timeline.HasReportedPosition;
        if (apple && samePublisher && outgoing is not null)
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
        // A repeated read stamp gives no evidence of queue latency. It is
        // common for a state-only event to reuse the previous snapshot.
        var readAt = validSessionTimestamp && (!sameTrack || session.LastUpdated > _session.LastUpdated)
            ? session.LastUpdated : now;
        var transportChanged = sameTrack && (_session.PlaybackState != session.PlaybackState ||
            Rate(_session.Timeline) != Rate(timeline));
        var delivery = transportChanged ? AwakeAge(readAt, now) : 0;
        var afterRead = session.PlaybackState == MediaPlaybackState.Playing ? delivery * Rate(timeline) : 0;
        // Apple Music refreshes timestamps several times within the same whole
        // second. Timestamp-only updates are not new position observations and
        // must not repeatedly rewind the interpolated word highlight.
        var nativeChanged = previousNative is null || timeline.Position != previousNative.Position ||
            session.PlaybackState != _session.PlaybackState || (IsEstimated && timeline.LastUpdated != previousNative.LastUpdated &&
                (!apple || previousNative.LastUpdated.Year < 2000));
        var elapsedSinceObservation = _hasSnapshot ? _time.GetElapsedTime(_lastObservation, tick) : TimeSpan.Zero;
        var wholeSecond = timeline.Position.Ticks % TimeSpan.TicksPerSecond == 0;
        var lastObservedPosition = _lastObservedPosition;
        // Integrate to the read instant at the previous rate. Only delivery
        // after that instant belongs to the new transport state and rate.
        var initial = _retiredTimeline is null ? timeline.Position : timeline.Start;
        // A transport-only event stops the current correction. Fold its
        // unpaid fraction into the visible position at the read instant.
        var anchorPosition = _position + (transportChanged ? RemainingLead(tick, delivery) : 0);
        var position = sameTrack ? ReadPosition(anchorPosition, _anchor, delivery, tick) : Math.Max(0, initial.TotalSeconds);
        var observedSeek = sameTrack && native && _acceptedSeek is { } seek && IsNewSeekObservation(previousReport, timeline, seek);
        // A timed lyric often targets a fraction of a second. An integer
        // report containing that target does not revoke the requested phase.
        var confirmation = observedSeek && !transportChanged && !IsSeekEstimate && _acceptedSeek is { } pending &&
            (pending.Target == timeline.Position || apple && wholeSecond &&
                (pending.Target - timeline.Position).TotalSeconds is > 0 and < 1) ? pending : null;
        var confirmingPosition = confirmation is null ? (double?)null :
            ReadPosition(confirmation.AnchorPosition, confirmation.Anchor, at: tick);
        if (!sameTrack || !session.IsActive || !session.CanSeek && (!apple || timeline.HasReportedPosition))
            ClearAcceptedSeek();
        else if (observedSeek) CompleteSeek(timeline, tick);
        else if (_acceptedSeek is { } awaiting && transportChanged)
        {
            var resumed = _session.PlaybackState == MediaPlaybackState.Paused && session.PlaybackState == MediaPlaybackState.Playing;
            _acceptedSeek = awaiting with { AnchorPosition = ReadPosition(awaiting.AnchorPosition, awaiting.Anchor, delivery, tick) + afterRead, Anchor = tick,
                AcceptedAt = resumed ? tick : awaiting.AcceptedAt };
        }
        if (sameTrack && !native && !late && elapsedSinceObservation > MaximumEstimatedObservationGap)
        {
            // An invalid Apple timeline cannot tell us where playback resumed after a lock,
            // sleep, or a long hidden-window interval. Do not jump lyrics by the entire wall
            // clock gap; hold the last trusted estimate until SMTC supplies a real position or
            // the track changes.
            position = lastObservedPosition;
        }
        if (!sameTrack && !native && session.PlaybackState == MediaPlaybackState.Playing && validSessionTimestamp)
            position += Math.Min(AwakeAge(session.LastUpdated, now), 30);
        var continuing = sameTrack && !transportChanged && session.PlaybackState == MediaPlaybackState.Playing &&
            !observedSeek && _acceptedSeek is null;
        var lead = continuing ? RemainingLead(tick) : 0;
        if (!continuing) _delayedWholeSecond = false;
        // The same split ticks occur on other SMTC publishers. Require
        // evidence of repeated, freshly stamped whole seconds on those.
        var quantized = wholeSecond && timeline.PlaybackRate == 1 &&
            (apple || _restampedSecond || _delayedWholeSecond);
        if (!late || !continuing)
            _restampedSecond = continuing && wholeSecond && native && previousNative is not null &&
                previousNative.Position == timeline.Position && (_restampedSecond || timeline.LastUpdated > previousNative.LastUpdated);
        // A new session can sit at zero while Apple buffers audio. Repeated
        // fresh zeros beyond the first whole second bound the initial phase.
        // Slow the displayed clock toward that bound without rewinding it.
        if (apple && continuing && native && !nativeChanged && timeline.PlaybackRate == 1 &&
            timeline.Position == timeline.Start && previousNative is not null && timeline.LastUpdated > previousNative.LastUpdated)
        {
            var excess = position - timeline.Start.TotalSeconds - 1;
            if (excess > .25 && excess + lead <= 2)
            {
                position -= excess;
                lead += excess;
            }
        }
        if (native && (nativeChanged || observedSeek))
        {
            var interpolated = position;
            // A state-only pause/resume event may carry the unchanged native
            // observation. Reusing that old position rewinds the lyric clock.
            var staleStateTransition = previousNative is not null &&
                session.PlaybackState != _session.PlaybackState &&
                timeline.Position == previousNative.Position && timeline.LastUpdated == previousNative.LastUpdated;
            var nativeSeconds = Math.Max(0, (confirmation?.Target ?? timeline.Position).TotalSeconds);
            var appleSeconds = !observedSeek && apple && timeline.PlaybackRate == 1 && wholeSecond;
            var advance = (timeline.Position - (previousNative?.Position ?? TimeSpan.Zero)).TotalSeconds;
            var lag = interpolated - nativeSeconds;
            var trailingAppleTick = appleSeconds && previousNative is not null &&
                advance is >= 0 and <= 2 && lag is >= 0 and < 3;
            position = staleStateTransition ? interpolated : nativeSeconds;
            if (appleSeconds && previousNative is not null && session.PlaybackState is MediaPlaybackState.Paused or MediaPlaybackState.Unknown &&
                advance >= 0 && lag >= 0)
            {
                var confirmingStop = _session.PlaybackState == MediaPlaybackState.Playing ||
                    interpolated >= previousNative.Position.TotalSeconds + 1;
                // State, a final playing tick and the confirmed stop may arrive separately.
                if (lag < 1 || (confirmingStop && trailingAppleTick)) position = interpolated;
            }
            if (session.PlaybackState == MediaPlaybackState.Playing)
            {
                var rate = Rate(timeline);
                var observation = positionChangedWithoutTimestamp ? readAt : timeline.LastUpdated;
                if (sameTrack && _session.PlaybackState != MediaPlaybackState.Playing)
                {
                    // Apple Music can resume with the paused position and its old timestamp,
                    // then publish a fresh position a second later. The age of that timestamp
                    // includes the paused interval and must not be counted as playback.
                    if (observation < readAt) observation = readAt;
                    if (trailingAppleTick) position = interpolated;
                }
                position += Math.Min(AwakeAge(observation, now), 86_400) * rate;
                // There is no evidence of a fixed lag at attach. A whole-second
                // observation is consistent with any phase inside that second,
                // even after sparse updates.
                if (!observedSeek && wholeSecond && previousNative is not null &&
                    !(appleSeconds && lead > 0 && previousNative.Position == previousNative.Start) &&
                    _session.PlaybackState == MediaPlaybackState.Playing && advance >= 0 &&
                    (advance <= 1 || previousNative.Position.Ticks % TimeSpan.TicksPerSecond == 0))
                {
                    if (interpolated >= position && interpolated - position < 1) position = interpolated;
                }

                // A delayed integer tick can be a second or two behind and
                // catch up on the next publication. Wait for a distinct tick
                // to corroborate drift. On confirmation settle the excess
                // using the existing display lead, never by stepping back.
                var delayed = continuing && quantized && previousNative is not null &&
                    advance is > 0 and <= 2 && interpolated - position is >= 1 and < 3;
                var confirmed = delayed && _delayedWholeSecond;
                _delayedWholeSecond = delayed && !confirmed;
                if (_delayedWholeSecond) position = interpolated;

                // Native traces also show a few milliseconds of negative
                // jitter between forward fractional samples and when a split
                // title/timeline pair resolves. Reconcile only a reversal of
                // an already observed frame below the 100 ms long-frame
                // threshold. Even a tiny actual reverse seek stays immediate.
                var correction = interpolated - position;
                var difference = correction + lead;
                var forward = awaitingNewTimeline || previousNative is not null && advance > 0;
                // A precise next sample may arrive while a prior correction
                // is still being paid back. It must not drop the balance.
                var settling = confirmed || lead > 0 && advance > 0 && correction < 1 && (quantized || lead > .25);
                lead = continuing && forward && difference > 0 &&
                    (settling && difference < 3 || difference <= .25 &&
                        (lead > 0 && correction < .1 || lastObservedPosition > position && difference < .1))
                    ? difference : 0;
                // A player can accept a drag, then publish its confirmation
                // after the highlight has already advanced. Settle that small
                // lead within one second of playback. A different target,
                // a late estimate or a transport change cannot take this path.
                if (confirmingPosition is { } shown && shown - position is > 0 and <= .25)
                    lead = shown - position;
            }
        }
        else position += afterRead;
        _displayLead = lead;
        _position = position; _anchor = tick;
        _session = late && apple ? session with { Timeline = previousNative! } : session;
        _hasSnapshot = true;
        _lastObservedPosition = position + lead; _lastObservation = _anchor;
        if (!late) IsEstimated = !native || undatedChange;
        _lastNativeTimeline = native ? timeline : previousNative;
    }
}
