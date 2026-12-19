using System.Runtime.CompilerServices;

namespace DropSpace.Core.Media;

public enum MediaPlaybackState
{
    Unknown,
    Playing,
    Paused,
    Stopped,
}

public sealed record MediaTimelineSnapshot(
    TimeSpan Position,
    TimeSpan Start,
    TimeSpan End,
    double PlaybackRate,
    DateTimeOffset LastUpdated)
{
    public TimeSpan Duration => End > Start ? End - Start : TimeSpan.Zero;
    public bool BoundsFromPreviousSnapshot { get; init; }
    public bool HasReportedPosition => Position > TimeSpan.Zero || (!BoundsFromPreviousSnapshot && End > Start);

    // Round to the nearest native tick. Truncating the fractional target
    // can leave a paused lyric one tick before the selected cue indefinitely.
    public TimeSpan SeekPosition(double seconds)
    {
        if (!double.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        if (seconds <= 0 || End <= Start) return Start;
        if (seconds >= Duration.TotalSeconds) return End;
        return Start + TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));
    }

    // A position-only event can reuse the verified metadata for ordinary
    // progress. A reset, new bounds, rate change or seek needs a full read.
    public bool IsProgressFrom(MediaTimelineSnapshot previous)
    {
        if (BoundsFromPreviousSnapshot || previous.BoundsFromPreviousSnapshot || End <= Start ||
            Start != previous.Start || End != previous.End || PlaybackRate != previous.PlaybackRate ||
            PlaybackRate is not (> 0 and <= 8) || previous.Position < Start || Position < previous.Position ||
            Position > End || previous.LastUpdated.Year < 2000 || LastUpdated < previous.LastUpdated) return false;
        var elapsed = (LastUpdated - previous.LastUpdated).TotalSeconds;
        return (Position - previous.Position).TotalSeconds <= 1 + elapsed * PlaybackRate;
    }
}

public sealed record MediaSessionSnapshot(
    string SessionId,
    string SourceAppUserModelId,
    string SourceDisplayName,
    string TrackTitle,
    string Artist,
    string AlbumTitle,
    byte[]? Artwork,
    MediaPlaybackState PlaybackState,
    bool CanPlay,
    bool CanPause,
    bool CanSkipNext,
    bool CanSkipPrevious,
    bool CanSeek,
    MediaTimelineSnapshot Timeline,
    DateTimeOffset LastUpdated,
    string AlbumArtist = "",
    int TrackNumber = 0)
{
    public bool IsActive => !string.IsNullOrWhiteSpace(TrackTitle) && PlaybackState is not MediaPlaybackState.Stopped;

    public bool HasSameTransport(MediaSessionSnapshot other) =>
        PlaybackState == other.PlaybackState && CanSeek == other.CanSeek && CanPlay == other.CanPlay &&
        CanPause == other.CanPause && CanSkipNext == other.CanSkipNext && CanSkipPrevious == other.CanSkipPrevious;

    // A key belongs to exactly one immutable snapshot. A weak, reference-keyed
    // cache neither keeps artwork alive nor copies a stale key into a record with
    // changed track metadata. The key is not part of record equality.
    private static readonly ConditionalWeakTable<MediaSessionSnapshot, string> TrackKeys = new();

    /// <summary>Runtime-only key that excludes position and volatile timeline metadata.</summary>
    public string TrackIdentity => TrackKeys.GetValue(this, static session => string.Join('\u001f',
        session.SessionId, session.SourceAppUserModelId, session.TrackTitle, session.Artist,
        session.AlbumArtist, session.AlbumTitle, session.TrackNumber));

    /// <summary>Persistent lyric identity excludes the random runtime session id.</summary>
    public string LyricsCacheIdentity => System.Text.Json.JsonSerializer.Serialize(new
    {
        SourceAppUserModelId, TrackTitle, Artist, AlbumArtist, AlbumTitle, TrackNumber,
        durationTicks = Timeline.Duration.Ticks,
    });

    /// <summary>
    /// Compares track metadata while treating a temporarily missing duration as unknown. Media
    /// sessions can briefly publish a zero timeline while Apple Music refreshes its metadata.
    /// </summary>
    public bool IsSameTrack(MediaSessionSnapshot other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other)) return true;
        if (!string.Equals(TrackIdentity, other.TrackIdentity, StringComparison.Ordinal))
        {
            return false;
        }

        var left = Timeline.Duration;
        var right = other.Timeline.Duration;
        return left <= TimeSpan.Zero || right <= TimeSpan.Zero || DurationsAgree(left.TotalSeconds, right.TotalSeconds);
    }

    public static bool DurationsAgree(double leftSeconds, double rightSeconds) =>
        leftSeconds > 0 && rightSeconds > 0 && Math.Abs(leftSeconds - rightSeconds) <= 2;

    public static MediaSessionSnapshot Empty { get; } = new(
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        null,
        MediaPlaybackState.Unknown,
        false,
        false,
        false,
        false,
        false,
        new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 1, DateTimeOffset.UtcNow),
        DateTimeOffset.UtcNow);
}

public interface IMediaSessionService : IAsyncDisposable
{
    event EventHandler<MediaSessionSnapshot>? Changed;

    MediaSessionSnapshot Current { get; }

    bool IsAvailable { get; }

    string AvailabilityReason { get; }

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    Task PlayPauseAsync(CancellationToken cancellationToken = default);

    Task SkipNextAsync(CancellationToken cancellationToken = default);

    Task SkipPreviousAsync(CancellationToken cancellationToken = default);

    Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default);
    Task SeekAsync(TimeSpan position, MediaSessionSnapshot requestedTrack, CancellationToken cancellationToken = default)
        => Current.IsSameTrack(requestedTrack)
            ? SeekAsync(position, cancellationToken)
            : Task.FromException(new InvalidOperationException("The requested media track has changed."));
}
