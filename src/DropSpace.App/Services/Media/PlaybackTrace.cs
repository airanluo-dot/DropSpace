using System.Diagnostics;
using DropSpace.App.ViewModels;
using DropSpace.Core.Media;
using DropSpace.Infrastructure.Lyrics;

namespace DropSpace.App.Services.Media;

// UI-thread only. Both opt-in traces observe frames prepared for
// display. Keep the payload free of names, paths, IDs and lyric content.
internal sealed class PlaybackTrace
{
    private readonly long _origin = Stopwatch.GetTimestamp();
    private long _lastFrame, _lastSample;
    private int _track, _line = -1;
    private MediaSessionSnapshot? _previous;
    private TimeSpan _position;
    private bool _visible;
    private int _held;
    private double? _heldPositionMs;

    internal void Hold(TimeSpan position)
    {
        _held++;
        _heldPositionMs = position.TotalMilliseconds;
    }

    internal void Observe(MediaViewModel view, TimeSpan position, int line, int word, bool snapshot, bool seek, bool awaiting)
    {
        var session = view.Session;
        var now = Stopwatch.GetTimestamp();
        var changed = _previous is null || !session.IsSameTrack(_previous);
        var visible = view.IsPresentationVisible;
        var frameMs = !changed && visible && _visible && session.PlaybackState == MediaPlaybackState.Playing &&
            _previous?.PlaybackState == MediaPlaybackState.Playing ? Stopwatch.GetElapsedTime(_lastFrame, now).TotalMilliseconds : 0;
        // Compare adjacent prepared frames here. An ordinary 500 ms sample
        // interval can completely conceal a smaller retrograde correction.
        var backwardMs = frameMs > 0 && !seek && position < _position
            ? (_position - position).TotalMilliseconds : 0;
        var rate = session.Timeline.PlaybackRate is > 0 and <= 8 ? session.Timeline.PlaybackRate : 1;
        var forwardMs = frameMs > 0 && !seek
            ? Math.Max(0, (position - _position).TotalMilliseconds - frameMs * rate) : 0;
        var sample = changed || _held > 0 || forwardMs >= 250 ||
            snapshot && !ReferenceEquals(session, _previous) || seek || visible != _visible ||
            _line != line || position < _position || frameMs >= 100 || Stopwatch.GetElapsedTime(_lastSample, now).TotalMilliseconds >= 500;
        _previous = session;
        _visible = visible;
        _position = position;
        _line = line;
        _lastFrame = now;
        if (!sample) return;
        if (changed) _track++;
        _lastSample = now;
        var timeline = session.Timeline;
        LyricsRequestTrace.RecordPlayback(new
        {
            track = _track,
            ms = Stopwatch.GetElapsedTime(_origin, now).TotalMilliseconds,
            state = session.PlaybackState.ToString(), visible, snapshot, seek, awaiting,
            estimated = view.PositionEstimated || view.SeekEstimate,
            positionMs = position.TotalMilliseconds, line, word, frameMs, backwardMs, forwardMs,
            heldReports = _held, heldRawMs = _heldPositionMs,
            canSeek = session.CanSeek,
            delayMs = view.Settings.Lyrics.DelayMilliseconds,
            rawMs = timeline.Position.TotalMilliseconds,
            startMs = timeline.Start.TotalMilliseconds, durationMs = timeline.Duration.TotalMilliseconds,
            rate = double.IsFinite(timeline.PlaybackRate) ? timeline.PlaybackRate : 0,
            reported = timeline.HasReportedPosition,
            ageMs = (session.LastUpdated - timeline.LastUpdated).TotalMilliseconds,
            dispatchMs = (DateTimeOffset.UtcNow - session.LastUpdated).TotalMilliseconds,
        });
        _held = 0;
        _heldPositionMs = null;
    }
}
