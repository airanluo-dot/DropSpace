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
        // Wake requests a fresh native read. Sleeping through a disputed
        // startup sample's deadline does not corroborate it.
        _provisional = null;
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

    public void Update(MediaSessionSnapshot session)
    {
        if (!DeferOpeningConflict(ref session, Timestamp)) Apply(session);
    }

    private enum TimelineQuality { Missing, Late, Undated, Dated }

    private readonly record struct TimelineReading(
        MediaSessionSnapshot Session, MediaTimelineSnapshot? Previous, bool Apple, bool SameTrack,
        bool WasWaiting, bool TransportChanged, DateTimeOffset ReadAt, DateTimeOffset PositionAt, TimelineQuality Quality)
    {
        public MediaTimelineSnapshot Timeline => Session.Timeline;
        public bool Native => Quality is TimelineQuality.Dated or TimelineQuality.Undated;
        public bool Late => Quality == TimelineQuality.Late;
        public bool WholeSecond => Timeline.Position.Ticks % TimeSpan.TicksPerSecond == 0;
    }

    private TimelineReading ReadTimeline(MediaSessionSnapshot session, long tick, DateTimeOffset now)
    {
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

        if (apple && samePublisher && !sameTrack &&
            KeepsAppleCounter(outgoing, timeline, titleChanged, awaitingNewTimeline, tick))
        {
            ClearAcceptedSeek();
            sameTrack = true;
            handoff = awaitingNewTimeline;
        }

        var repeated = outgoing is not null && timeline.Position == outgoing.Position &&
            timeline.LastUpdated == outgoing.LastUpdated;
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
            ObserveAppleHandoff(outgoing, timeline, tick, titleChanged, sameTrack, native, awaitingNewTimeline);

        // A repeated read stamp gives no evidence of queue latency. It is
        // common for a state-only event to reuse the previous snapshot.
        var readAt = validSessionTimestamp && (!sameTrack || session.LastUpdated > _session.LastUpdated)
            ? session.LastUpdated : now;
        var transportChanged = sameTrack && (_session.PlaybackState != session.PlaybackState ||
            Rate(_session.Timeline) != Rate(timeline));
        var quality = late ? TimelineQuality.Late : !native ? TimelineQuality.Missing :
            undatedChange ? TimelineQuality.Undated : TimelineQuality.Dated;
        return new(session, previousNative, apple, sameTrack, awaitingNewTimeline, transportChanged,
            readAt, positionChangedWithoutTimestamp ? readAt : timeline.LastUpdated, quality);
    }

    private void Apply(MediaSessionSnapshot session)
    {
        var tick = Timestamp;
        var now = _time.GetUtcNow();
        var sample = ReadTimeline(session, tick, now);
        session = sample.Session;
        var timeline = sample.Timeline;
        var previousNative = sample.Previous;
        var delivery = sample.TransportChanged ? AwakeAge(sample.ReadAt, now) : 0;
        var afterRead = session.PlaybackState == MediaPlaybackState.Playing ? delivery * Rate(timeline) : 0;
        // Apple Music refreshes timestamps several times within the same whole
        // second. Timestamp-only updates are not new position observations and
        // must not repeatedly rewind the interpolated word highlight.
        var nativeChanged = previousNative is null || timeline.Position != previousNative.Position ||
            session.PlaybackState != _session.PlaybackState || (IsEstimated && timeline.LastUpdated != previousNative.LastUpdated &&
                (!sample.Apple || previousNative.LastUpdated.Year < 2000));
        var elapsedSinceObservation = _hasSnapshot ? _time.GetElapsedTime(_lastObservation, tick) : TimeSpan.Zero;
        // Integrate to the read instant at the previous rate. Only delivery
        // after that instant belongs to the new transport state and rate.
        var initial = _retiredTimeline is null ? timeline.Position : timeline.Start;
        // A transport-only event stops the current correction. Fold its
        // unpaid fraction into the visible position at the read instant.
        var anchorPosition = _position + (sample.TransportChanged ? RemainingLead(tick, delivery) : 0);
        var position = sample.SameTrack ? ReadPosition(anchorPosition, _anchor, delivery, tick) : Math.Max(0, initial.TotalSeconds);
        var seek = ObserveSeek(sample, tick, delivery, afterRead);

        if (sample.SameTrack && !sample.Native && !sample.Late && elapsedSinceObservation > MaximumEstimatedObservationGap)
        {
            // An invalid Apple timeline cannot tell us where playback resumed after a lock,
            // sleep, or a long hidden-window interval. Do not jump lyrics by the entire wall
            // clock gap; hold the last trusted estimate until SMTC supplies a real position or
            // the track changes.
            position = _lastObservedPosition;
        }
        if (!sample.SameTrack && !sample.Native && session.PlaybackState == MediaPlaybackState.Playing)
            position += Math.Min(AwakeAge(sample.ReadAt, now), 30);
        var continuing = sample.SameTrack && !sample.TransportChanged && session.PlaybackState == MediaPlaybackState.Playing &&
            !seek.Observed && _acceptedSeek is null;
        var lead = continuing ? RemainingLead(tick) : 0;
        if (!continuing) _delayedWholeSecond = false;
        // The same split ticks occur on other SMTC publishers. Require
        // evidence of repeated, freshly stamped whole seconds on those.
        var quantized = sample.WholeSecond && timeline.PlaybackRate == 1 &&
            (sample.Apple || _restampedSecond || _delayedWholeSecond);
        if (!sample.Late || !continuing)
            _restampedSecond = continuing && sample.WholeSecond && sample.Native && previousNative is not null &&
                previousNative.Position == timeline.Position && (_restampedSecond || timeline.LastUpdated > previousNative.LastUpdated);
        // A new session can sit at zero while Apple buffers audio. Repeated
        // fresh zeros beyond the first whole second bound the initial phase.
        // Slow the displayed clock toward that bound without rewinding it.
        if (sample.Apple && continuing && sample.Native && !nativeChanged && timeline.PlaybackRate == 1 &&
            timeline.Position == timeline.Start && previousNative is not null && timeline.LastUpdated > previousNative.LastUpdated)
        {
            var excess = position - timeline.Start.TotalSeconds - 1;
            if (excess > .25 && excess + lead <= 2)
            {
                position -= excess;
                lead += excess;
            }
        }
        if (sample.Native && (nativeChanged || seek.Observed))
            (position, lead) = NativePosition(sample, seek, now, continuing, quantized, position, lead);
        else position += afterRead;

        _displayLead = lead;
        _position = position;
        _anchor = tick;
        _session = sample.Late && sample.Apple ? session with { Timeline = previousNative! } : session;
        _hasSnapshot = true;
        _lastObservedPosition = position + lead;
        _lastObservation = tick;
        if (!sample.Late) IsEstimated = sample.Quality != TimelineQuality.Dated;
        _lastNativeTimeline = sample.Native ? timeline : previousNative;
    }

    private (double Position, double Lead) NativePosition(in TimelineReading sample, in SeekConfirmation seek,
        DateTimeOffset now, bool continuing, bool quantized, double position, double lead)
    {
        var timeline = sample.Timeline;
        var session = sample.Session;
        var previousNative = sample.Previous;
        var interpolated = position;
        // A state-only pause/resume event may carry the unchanged native
        // observation. Reusing that old position rewinds the lyric clock.
        var staleStateTransition = previousNative is not null &&
            session.PlaybackState != _session.PlaybackState &&
            timeline.Position == previousNative.Position && timeline.LastUpdated == previousNative.LastUpdated;
        var nativeSeconds = Math.Max(0, (seek.Target ?? timeline.Position).TotalSeconds);
        var appleSeconds = !seek.Observed && sample.Apple && timeline.PlaybackRate == 1 && sample.WholeSecond;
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
            var observation = sample.PositionAt;
            if (sample.SameTrack && _session.PlaybackState != MediaPlaybackState.Playing)
            {
                // Apple Music can resume with the paused position and its old timestamp,
                // then publish a fresh position a second later. The age of that timestamp
                // includes the paused interval and must not be counted as playback.
                if (observation < sample.ReadAt) observation = sample.ReadAt;
                if (trailingAppleTick) position = interpolated;
            }
            position += Math.Min(AwakeAge(observation, now), 86_400) * rate;
            // There is no evidence of a fixed lag at attach. A whole-second
            // observation is consistent with any phase inside that second,
            // even after sparse updates.
            if (!seek.Observed && sample.WholeSecond && previousNative is not null &&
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
            var forward = sample.WasWaiting || previousNative is not null && advance > 0;
            // A precise next sample may arrive while a prior correction
            // is still being paid back. It must not drop the balance.
            var settling = confirmed || lead > 0 && advance > 0 && correction < 1 && (quantized || lead > .25);
            lead = continuing && forward && difference > 0 &&
                (settling && difference < 3 || difference <= .25 &&
                    (lead > 0 && correction < .1 || _lastObservedPosition > position && difference < .1))
                ? difference : 0;
            // A player can accept a drag, then publish its confirmation
            // after the highlight has already advanced. Settle that small
            // lead within one second of playback. A different target,
            // a late estimate or a transport change cannot take this path.
            if (seek.Displayed is { } shown && shown - position is > 0 and <= .25)
                lead = shown - position;
        }
        return (position, lead);
    }
}
