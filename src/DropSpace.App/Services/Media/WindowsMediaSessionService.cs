using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace DropSpace.App.Services.Media;

/// <summary>Owns SMTC subscriptions, a coalescing event consumer, and bounded metadata reads.</summary>
public sealed class WindowsMediaSessionService : IMediaSessionService
{
    private const int MaximumArtworkBytes = 4 * 1024 * 1024;
    private const int MaximumMetadataCharacters = 2_048;
    private const int MaximumRecoverySessions = 8;
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly object _metadataPublicationGate = new();
    // Pools survive disable/re-enable: retiring a waiter must not forget native ownership.
    private readonly ILogger<WindowsMediaSessionService> logger;
    private readonly DropSpace.Core.Abstractions.IAppStringLocalizer? strings;
    private readonly DispatcherQueue? dispatcher;
    private readonly MediaNativeContext _nativeContext = new();
    private readonly BoundedMediaOperation _connections;
    private readonly BoundedMediaOperation _metadataReads;
    private readonly BoundedMediaOperation _artworkReads;
    private readonly BoundedMediaOperation _controls;
    private readonly BoundedMediaOperation _discoveryReads;
    private readonly MediaSubscriptionAdmission _subscriptions;
    private static readonly IEqualityComparer<GlobalSystemMediaTransportControlsSession> SessionReferences = ReferenceEqualityComparer.Instance;
    private readonly HashSet<GlobalSystemMediaTransportControlsSession> _invalidSessions = new(SessionReferences);
    private long _commandSequence;
    private PendingControl? _pendingControl;

    public WindowsMediaSessionService(ILogger<WindowsMediaSessionService> logger,
        DropSpace.Core.Abstractions.IAppStringLocalizer? strings = null, DispatcherQueue? dispatcher = null)
    {
        this.logger = logger;
        this.strings = strings;
        this.dispatcher = dispatcher;
        _connections = new(2, 2, _nativeContext);
        _metadataReads = new(executor: _nativeContext);
        _artworkReads = new(executor: _nativeContext);
        _controls = new(executor: _nativeContext);
        _discoveryReads = new(executor: _nativeContext);
        _subscriptions = new(executor: _nativeContext);
    }
    private readonly MediaSessionOwner<GlobalSystemMediaTransportControlsSession> _primary = new();
    private MediaEventSubscription? _managerSubscription;
    private readonly Dictionary<GlobalSystemMediaTransportControlsSession, MediaEventSubscription> _recoverySubscriptions = new(SessionReferences);
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _preparingSession;
    private GlobalSystemMediaTransportControlsSession? _session => _primary.Session;
    private MediaEventSubscription? _sessionSubscription => _primary.Subscription;
    private GlobalSystemMediaTransportControlsSession[] _recoverySessions = [];
    private CancellationTokenSource? _lifetime;
    private Channel<bool>? _refresh;
    private Task _consumer = Task.CompletedTask;
    private bool _disposed;
    private MediaSessionSnapshot _current = MediaSessionSnapshot.Empty;
    // A null snapshot means unrestricted, an empty one allows no source.
    private HashSet<string>? _allowedSources;
    private string[] _availableSources = [];
    private long _metadataRevision;
    private int _fullRefreshRequested;
    private long _refreshVersion, _readProgressVersion = -1;
    private bool _singleListedPlayer;
    private long _lastDiscovery;
    private long _generation;
    private long _artworkRevision = -1;
    private string _sessionIdentity => _primary.Identity;

    public event EventHandler<MediaSessionSnapshot>? Changed;
    public MediaSessionSnapshot Current => Volatile.Read(ref _current);
    public bool IsAvailable { get; private set; }
    public string AvailabilityReason { get; private set; } = "NotInitialized";
    public IReadOnlyList<string> AvailableSources => Volatile.Read(ref _availableSources);

    private void SetAvailableSources(string[] sources)
    {
        // Keep an immutable ordered snapshot until the displayed IDs actually change.
        if (!_availableSources.AsSpan().SequenceEqual(sources)) Volatile.Write(ref _availableSources, sources);
    }

    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        dispatcher is not null && !dispatcher.HasThreadAccess
            ? dispatcher.EnqueueAsync(() => SetEnabledCoreAsync(enabled, cancellationToken))
            : SetEnabledCoreAsync(enabled, cancellationToken);

    public Task RestartAsync(CancellationToken cancellationToken = default) =>
        dispatcher is not null && !dispatcher.HasThreadAccess
            ? dispatcher.EnqueueAsync(() => SetEnabledCoreAsync(true, cancellationToken, restart: true))
            : SetEnabledCoreAsync(true, cancellationToken, restart: true);

    // Serialize service state on the UI dispatcher; all native calls and event leases
    // share a separate, stable STA. Agile metadata is not evidence of publisher behavior.
    private async Task SetEnabledCoreAsync(bool enabled, CancellationToken cancellationToken, bool restart = false)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (restart) await StopAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (!enabled) { await StopAsync(); return; }
            if (_manager is not null) { RequestRefresh(); return; }
            try
            {
                var manager = await _connections.RunAsync(this,
                    readToken => AwaitOwnedNativeAsync(GlobalSystemMediaTransportControlsSessionManager.RequestAsync(), readToken),
                    OperationTimeout, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                _lifetime = new();
                _refresh = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
                { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
                _manager = manager;
                _managerSubscription = await SubscribeManagerAsync(manager, cancellationToken);
                IsAvailable = true;
                AvailabilityReason = "Available";
                logger.LogInformation("SMTC manager subscribed; initial discovery requested.");
                var firstRefresh = restart ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                if (firstRefresh is not null)
                    _ = firstRefresh.Task.ContinueWith(static failed => { _ = failed.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                _consumer = ConsumeAsync(_refresh.Reader, _lifetime.Token, ReadSnapshotAsync, firstRefresh);
                RequestRefresh();
                // A manual reconnect is successful only after the new consumer has actually
                // read a snapshot. An empty session list is a valid successful result.
                if (firstRefresh is not null) await firstRefresh.Task.WaitAsync(cancellationToken);
            }
            catch (Exception exception) when (IsRecoverable(exception))
            {
                await StopAsync();
                AvailabilityReason = exception.GetType().Name;
                logger.LogWarning("SMTC initialization unavailable ({Category}).", AvailabilityReason);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally { _lifecycle.Release(); }
    }

    public void SetAllowedSources(IEnumerable<string> sourceIds, bool restrictToList = false)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in sourceIds)
            if (!string.IsNullOrWhiteSpace(id) && allowed.Add(id) && allowed.Count == 128) break;
        Volatile.Write(ref _allowedSources, restrictToList || allowed.Count > 0 ? allowed : null);
        RequestRefresh();
    }

    public Task PlayPauseAsync(CancellationToken cancellationToken = default) => ControlAsync("PlayPause", async (session, snapshot, token) =>
        snapshot.PlaybackState == MediaPlaybackState.Playing
            ? snapshot.CanPause && await AwaitOwnedNativeAsync(session.TryPauseAsync(), token)
            : snapshot.CanPlay && await AwaitOwnedNativeAsync(session.TryPlayAsync(), token), cancellationToken);

    public Task SkipNextAsync(CancellationToken cancellationToken = default) => ControlAsync("Next", async (session, snapshot, token) =>
        snapshot.CanSkipNext && await AwaitOwnedNativeAsync(session.TrySkipNextAsync(), token), cancellationToken);

    public Task SkipPreviousAsync(CancellationToken cancellationToken = default) => ControlAsync("Previous", async (session, snapshot, token) =>
        snapshot.CanSkipPrevious && await AwaitOwnedNativeAsync(session.TrySkipPreviousAsync(), token), cancellationToken);

    public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
        => SeekAsync(position, Current, cancellationToken);

    public Task SeekAsync(TimeSpan position, MediaSessionSnapshot requestedTrack, CancellationToken cancellationToken = default)
        => ControlAsync("Seek", async (session, snapshot, token) =>
        {
            // A second drag may queue behind the first native command. Its captured
            // position only belongs to the recording for which it was submitted.
            if (!snapshot.CanSeek || snapshot.Timeline.Duration <= TimeSpan.Zero || !snapshot.IsSameTrack(requestedTrack)) return false;
            var timeline = snapshot.Timeline;
            var ticks = Math.Clamp(position.Ticks, timeline.Start.Ticks, Math.Max(timeline.Start.Ticks, timeline.End.Ticks));
            return await AwaitOwnedNativeAsync(session.TryChangePlaybackPositionAsync(ticks), token);
        }, cancellationToken);

    private Task ControlAsync(string command,
        Func<GlobalSystemMediaTransportControlsSession, MediaSessionSnapshot, CancellationToken, Task<bool>> action, CancellationToken token) =>
        dispatcher is not null && !dispatcher.HasThreadAccess
            ? dispatcher.EnqueueAsync(() => ControlCoreAsync(command, action, token)) : ControlCoreAsync(command, action, token);

    private async Task ControlCoreAsync(string command,
        Func<GlobalSystemMediaTransportControlsSession, MediaSessionSnapshot, CancellationToken, Task<bool>> action, CancellationToken token)
    {
        await _sessionGate.WaitAsync(token);
        var session = _session;
        var snapshot = Current;
        var request = Interlocked.Increment(ref _commandSequence);
        var operation = command == "PlayPause" ? (snapshot.PlaybackState == MediaPlaybackState.Playing ? "Pause" : "Play") : command;
        try
        {
            if (session is null || _lifetime is null || snapshot.SessionId != _sessionIdentity)
                throw new InvalidOperationException("No current media control session is ready.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            timeout.CancelAfter(OperationTimeout);
            var accepted = await _controls.RunAsync(session, async controlToken =>
            {
                logger.LogInformation("SMTC command {Request} {Command} sending; session {Session}.", request, operation, snapshot.SessionId);
                return await action(session, snapshot, controlToken);
            }, OperationTimeout, timeout.Token);
            if (!accepted) throw new InvalidOperationException("The media session rejected the requested control.");
            logger.LogInformation("SMTC command {Request} {Command} accepted; awaiting observed state, session {Session}.", request, operation, snapshot.SessionId);
            _pendingControl = new(request, operation, snapshot);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            logger.LogWarning("SMTC command {Request} {Command} failed; session {Session}, category {Category}, HRESULT 0x{HResult:X8}.",
                request, operation, snapshot.SessionId, exception.GetType().Name, exception.HResult);
            if (session is not null && IsDisconnected(exception))
            {
                RetireDisconnectedSession(session);
                Publish(MediaSessionSnapshot.Empty);
            }
            throw;
        }
        finally
        {
            _sessionGate.Release();
            // Reconcile failures too. Never replay a non-idempotent command: a timed-out
            // publisher might already have skipped, even if its reply never arrived.
            RequestRefresh();
        }
    }

    private sealed record PendingControl(long Request, string Command, MediaSessionSnapshot Before);

    internal async Task ConsumeAsync(ChannelReader<bool> reader, CancellationToken token,
        Func<CancellationToken, Task<MediaSessionSnapshot>> readSnapshot, TaskCompletionSource? firstRefresh = null)
    {
        var consecutiveFailures = 0;
        try
        {
            await foreach (var _ in reader.ReadAllAsync(token))
            {
                var retry = false;
                await _sessionGate.WaitAsync(token);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(OperationTimeout);
                    var snapshot = await readSnapshot(timeout.Token);
                    token.ThrowIfCancellationRequested();
                    var recovered = !IsAvailable;
                    IsAvailable = true;
                    AvailabilityReason = "Available";
                    // Metadata was published before optional artwork. Cached covers
                    // need no second trip through the coordinator. Empty sessions can
                    // still announce a new set of discovered players or a recovery.
                    if (recovered || ReferenceEquals(snapshot, MediaSessionSnapshot.Empty) || !ReferenceEquals(snapshot, Current))
                        Publish(snapshot);
                    firstRefresh?.TrySetResult();
                    consecutiveFailures = 0;
                }
                catch (Exception exception) when (IsRecoverable(exception))
                {
                    if (token.IsCancellationRequested) break;
                    if (consecutiveFailures == 0)
                        logger.LogWarning("SMTC refresh failed ({Category}), HRESULT 0x{HResult:X8}.", exception.GetType().Name, exception.HResult);
                    retry = ++consecutiveFailures <= 3;
                    IsAvailable = false;
                    AvailabilityReason = exception.GetType().Name;
                    // A dead publisher is not evidence that the previous song is still current.
                    // Clear stale UI while keeping bounded recovery and manual refresh usable.
                    Publish(MediaSessionSnapshot.Empty);
                    firstRefresh?.TrySetException(exception);
                }
                finally { _sessionGate.Release(); }
                if (retry)
                {
                    // The last track-change notification may coincide with a transient
                    // native failure. Recover without waiting indefinitely for another event,
                    // but stop after three retries instead of polling a broken publisher.
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * consecutiveFailures), token);
                    RequestRefresh();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { firstRefresh?.TrySetCanceled(token); }
        catch (Exception exception)
        {
            // Unexpected faults remain visible to restart readiness and diagnostics, but
            // a stopped consumer must never leave the previous song looking current.
            IsAvailable = false;
            AvailabilityReason = exception.GetType().Name;
            InvalidateMetadata();
            Publish(MediaSessionSnapshot.Empty);
            logger.LogWarning(exception, "SMTC refresh consumer stopped unexpectedly.");
            firstRefresh?.TrySetException(exception);
            throw;
        }
    }

    private async Task<GlobalSystemMediaTransportControlsSession[]> DiscoverSessionsAsync(
        GlobalSystemMediaTransportControlsSessionManager manager, CancellationToken token)
    {
        var discovery = await _discoveryReads.RunAsync(manager, _ =>
        {
            GlobalSystemMediaTransportControlsSession? current = null;
            try { current = manager.GetCurrentSession(); }
            catch (Exception exception) when (IsRecoverable(exception))
            { logger.LogDebug("The current SMTC session is unavailable ({Category}).", exception.GetType().Name); }
            return Task.FromResult((Current: current, Sessions: manager.GetSessions().ToArray()));
        }, TimeSpan.FromSeconds(2), token);
        if (_invalidSessions.Count != 0)
            _invalidSessions.RemoveWhere(value => !ReferenceEquals(value, discovery.Current) &&
                !discovery.Sessions.Contains(value, SessionReferences));
        var ordered = discovery.Sessions;
        // GetCurrentSession and GetSessions may return two wrappers for
        // the only listed player. Keep real competitors on full discovery.
        _singleListedPlayer = ordered.Length == 1 && _invalidSessions.Count == 0;
        _lastDiscovery = Stopwatch.GetTimestamp();
        if (_invalidSessions.Count != 0 || ordered.Length > 1 ||
            (discovery.Current is not null && (ordered.Length == 0 || !ReferenceEquals(discovery.Current, ordered[0]))))
        {
            ordered = (discovery.Current is null ? ordered : ordered.Prepend(discovery.Current))
                .Distinct(SessionReferences)
                .Where(value => !_invalidSessions.Contains(value))
                .OrderByDescending(value => ReferenceEquals(value, discovery.Current))
                .ThenByDescending(value => ReferenceEquals(value, _session))
                .ThenByDescending(IsRecoverySession).ToArray();
        }
        if (ordered.Length == 0)
        {
            SetAvailableSources([]);
            await ObserveRecoverySessionsAsync([], token);
            return [];
        }
        if (ordered is [var only])
        {
            // No competing renderer to rank. Read the source on its native owner
            // and let the regular metadata read supply the current playback state.
            var source = await _discoveryReads.RunAsync(only, _ => Task.FromResult(TryReadSource(only)),
                TimeSpan.FromMilliseconds(500), token);
            if (source is null) SetAvailableSources([]);
            else if (_availableSources is not [var listed] || listed != source) SetAvailableSources([source]);
            var accepted = source is not null && Volatile.Read(ref _allowedSources)?.Contains(source) != false;
            // Keep a not-yet-ready publisher subscribed until it reports its ID.
            await ObserveRecoverySessionsAsync(accepted || source is null ? ordered : [], token);
            return accepted ? ordered : [];
        }
        var descriptors = await ReadCandidatesAsync(ordered,
            (value, readToken) => _discoveryReads.RunAsync(value, _ =>
                Task.FromResult((Source: TryReadSource(value), Playing: IsPlaying(value))), TimeSpan.FromMilliseconds(500), readToken),
            TimeSpan.FromSeconds(1), token);
        _singleListedPlayer &= descriptors.Count == ordered.Length &&
            descriptors.All(item => item.Value.Source is not null);
        var sources = descriptors.Where(value => value.Value.Source is not null)
            .ToDictionary(value => value.Candidate, value => value.Value.Source!, SessionReferences);
        SetAvailableSources(sources.Values.Distinct(StringComparer.OrdinalIgnoreCase).Take(512).ToArray());
        string? Source(GlobalSystemMediaTransportControlsSession value) => sources.GetValueOrDefault(value);
        var allowed = Volatile.Read(ref _allowedSources);
        var candidates = descriptors.Where(value => value.Value.Source is { } source &&
                (allowed is null || allowed.Contains(source)))
            .OrderByDescending(value => ReferenceEquals(value.Candidate, discovery.Current))
            .ThenByDescending(value => value.Value.Playing).Select(value => value.Candidate).Take(512).ToArray();
        // A discovered session may publish its source only after initialization. Keep
        // those bounded candidates subscribed so their ready event can trigger discovery.
        // An empty successful snapshot must not silently abandon those objects.
        var recovering = SelectRecoverySessions(candidates, Source, MaximumRecoverySessions)
            .Concat(ordered.Where(value => !sources.ContainsKey(value)))
            .Distinct(SessionReferences).Take(MaximumRecoverySessions).ToArray();
        // NetEase can publish a weak native renderer and a richer InfLink renderer whose
        // track changes arrive in either order. Keep the bounded same-source candidate set
        // observed so a temporarily divergent richer renderer can announce that it caught up.
        // Otherwise we can switch to the weak renderer, unsubscribe from InfLink and never
        // regain its controls until the OS happens to raise a manager-level event.
        await ObserveRecoverySessionsAsync(recovering, token);
        if (candidates.Length <= 1) return candidates;
        // Preserve the OS/player priority. Only replace its renderer with a richer
        // renderer from the same application reporting the same track.
        var richer = await SelectRicherSessionAsync(candidates, Source, ReadSelectionAsync, token, _session, TimeSpan.FromMilliseconds(500));
        // A failed preferred candidate must not crowd the still-discovered canonical
        // session out of the bounded fallback list.
        var retained = _session is { } selected && candidates.Any(value => ReferenceEquals(value, selected))
            ? new[] { selected } : [];
        return new[] { richer }.Concat(retained).Concat(candidates).Distinct(SessionReferences).Take(MaximumRecoverySessions).ToArray();
    }

    private async Task<MediaSessionSnapshot?> TryReadProgressAsync(CancellationToken token)
    {
        var previous = Current;
        var revision = Interlocked.Read(ref _metadataRevision);
        if (!_singleListedPlayer || !IsAvailable || _session is not { } owner || _sessionSubscription?.IsActive != true ||
            _availableSources.Length != 1 || previous.SessionId != _sessionIdentity || !previous.IsActive ||
            previous.PlaybackState != MediaPlaybackState.Playing || _artworkRevision != revision ||
            Stopwatch.GetElapsedTime(_lastDiscovery) >= TimeSpan.FromSeconds(1)) return null;
        try
        {
            // The primary and recovery wrappers can signal the same tick.
            // A signal queued before the native read starts is covered by
            // that read. A later signal always gets a fresh observation.
            var observed = Volatile.Read(ref _refreshVersion);
            if (observed == _readProgressVersion) return previous;
            var next = await _metadataReads.RunAsync(owner, readToken =>
            {
                observed = Volatile.Read(ref _refreshVersion);
                return Task.FromResult(ReadTransport(owner, previous, readToken));
            }, TimeSpan.FromMilliseconds(500), token);
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _fullRefreshRequested) != 0 || !next.HasSameTransport(previous) ||
                !next.Timeline.IsProgressFrom(previous.Timeline)) return null;

            _readProgressVersion = observed;
            // Two notifications often describe the exact same native sample.
            // A new native timestamp is meaningful even at the same position.
            if (next.Timeline == previous.Timeline) return previous;
            return TryPublishMetadata(next, revision) ? next : Current;
        }
        catch (Exception exception) when (IsRecoverable(exception) && !token.IsCancellationRequested)
        {
            // Re-discover through the normal bounded path on a failed fast read.
            return null;
        }
    }

    private async Task<MediaSessionSnapshot> ReadSnapshotAsync(CancellationToken token)
    {
        var manager = _manager;
        if (manager is null) return MediaSessionSnapshot.Empty;
        if (Interlocked.Exchange(ref _fullRefreshRequested, 0) == 0 &&
            await TryReadProgressAsync(token) is { } progress) return progress;
        var candidates = await DiscoverSessionsAsync(manager, token);
        if (candidates.Length == 0)
        {
            DetachSession();
            return MediaSessionSnapshot.Empty;
        }
        var previous = Current;
        Exception? lastFailure = null;
        foreach (var candidate in candidates)
        {
            try
            {
                _preparingSession = candidate;
                async Task<StableMetadata<NativeTrack>> ReadMetadataAsync(CancellationToken readToken)
                {
                    var result = await ReadStableMetadataAsync(
                        metadataToken => _metadataReads.RunAsync(candidate,
                            nativeToken => ReadNativeTrackAsync(candidate, nativeToken),
                            TimeSpan.FromSeconds(2), metadataToken),
                        () => Interlocked.Read(ref _metadataRevision), readToken,
                        static (left, right) => left.Snapshot.IsSameTrack(right.Snapshot));
                    if (result.Value is null)
                        throw new InvalidOperationException("The media publisher changed tracks throughout the metadata read.");
                    return result;
                }
                var previousIdentity = _sessionIdentity;
                var metadata = await _primary.PrepareAndCommitAsync(candidate, async readToken =>
                {
                    try { return await SubscribeSessionAsync(candidate, false, readToken); }
                    catch (Exception exception) when (IsRecoverable(exception) && exception is not OperationCanceledException)
                    {
                        logger.LogDebug("SMTC primary subscription unavailable ({Category}).", exception.GetType().Name);
                        return null;
                    }
                }, ReadMetadataAsync, token);
                if (previousIdentity != _sessionIdentity)
                    logger.LogInformation("SMTC session selected {Session}; subscribed {Subscribed}, play {Play}, pause {Pause}, previous {Previous}, next {Next}.",
                        _sessionIdentity, _sessionSubscription?.IsActive == true, metadata.Value!.Snapshot.CanPlay,
                        metadata.Value.Snapshot.CanPause, metadata.Value.Snapshot.CanSkipPrevious, metadata.Value.Snapshot.CanSkipNext);
                var properties = metadata.Value!;
                MediaSessionSnapshot CreateSnapshot(NativeTrack properties, long metadataRevision)
                {
                    var native = properties.Snapshot;
                    var timeline = native.Timeline;
                    var source = native.SourceAppUserModelId;
                    var title = native.TrackTitle;
                    var artist = native.Artist;
                    var albumArtist = native.AlbumArtist;
                    var album = native.AlbumTitle;
                    var trackNumber = native.TrackNumber;
                    var duration = timeline.Duration;
                    var durationConsistent = previous.Timeline.Duration <= TimeSpan.Zero || duration <= TimeSpan.Zero ||
                        Math.Abs((previous.Timeline.Duration - duration).TotalSeconds) <= 2;
                    var sameTrack = previous.SessionId == _sessionIdentity && previous.SourceAppUserModelId == source && previous.TrackTitle == title &&
                        previous.Artist == artist && previous.AlbumArtist == albumArtist && previous.AlbumTitle == album &&
                        previous.TrackNumber == trackNumber && durationConsistent;
                    if (sameTrack && duration <= TimeSpan.Zero && previous.Timeline.Duration > TimeSpan.Zero)
                    {
                        // Retain the song length for the UI and lookup. Borrowed bounds cannot
                        // establish that an otherwise empty native report is a seek to zero.
                        timeline = timeline with { Start = previous.Timeline.Start, End = previous.Timeline.End,
                            BoundsFromPreviousSnapshot = true };
                    }
                    // Publish current metadata before optional artwork. A thumbnail publisher
                    // may ignore cancellation, but must never hold back the title or lyrics.
                    // An equivalent metadata event can still carry a new cover. Retain
                    // the displayed cover during verification, never across tracks or
                    // when a metadata change explicitly removes the thumbnail.
                    var cachedArtwork = sameTrack && (_artworkRevision == metadataRevision || properties.Thumbnail is not null)
                        ? previous.Artwork : null;
                    return native with
                    {
                        SessionId = _sessionIdentity, SourceDisplayName = FriendlyName(source, strings),
                        Artwork = cachedArtwork,
                        Timeline = timeline,
                    };
                }
                Task<byte[]?> ReadCoverAsync(byte[]? displayed, CancellationToken readToken)
                {
                    // Reconfirmation may have replaced the native track and its thumbnail.
                    if (properties.Thumbnail is not { } reference) return Task.FromResult<byte[]?>(null);
                    return ReadOptionalArtworkAsync(artworkToken => ReadArtworkAsync(reference, displayed, artworkToken),
                        readToken, candidate);
                }
                var snapshot = CreateSnapshot(properties, metadata.Revision);
                return await CompleteArtworkAsync(snapshot, metadata.Revision, ReadCoverAsync, token,
                    async readToken =>
                    {
                        // A/A equivalence proves only its read endpoint. A notification
                        // after it may be a real A -> B transition: read fresh metadata
                        // once more, through the same bounded native owner and budget.
                        var confirmed = await ReadMetadataAsync(readToken);
                        properties = confirmed.Value!;
                        return new(CreateSnapshot(properties, confirmed.Revision), confirmed.Revision);
                    });
            }
            catch (Exception exception) when (IsRecoverable(exception) && exception is not OperationCanceledException)
            {
                logger.LogDebug("SMTC candidate session could not be read ({Category}); trying the next session.", exception.GetType().Name);
                if (IsDisconnected(exception)) RetireDisconnectedSession(candidate);
                lastFailure = exception;
            }
            finally { _preparingSession = null; }
        }
        if (lastFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastFailure).Throw();
        return MediaSessionSnapshot.Empty;
    }

    internal static async Task<IReadOnlyList<(T Candidate, TValue Value)>> ReadCandidatesAsync<T, TValue>(IEnumerable<T> candidates,
        Func<T, CancellationToken, Task<TValue>> read, TimeSpan budget, CancellationToken token) where T : class
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(budget);
        var completed = new List<(T Candidate, TValue Value)>();
        Exception? lastFailure = null;
        foreach (var candidate in candidates)
        {
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                completed.Add((candidate, await read(candidate, stop.Token).WaitAsync(stop.Token)));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { lastFailure = new TimeoutException("Optional media discovery exceeded its budget."); break; }
            catch (Exception exception) when (IsRecoverable(exception) && exception is not OperationCanceledException)
            { lastFailure = exception; }
        }
        token.ThrowIfCancellationRequested();
        if (completed.Count == 0 && lastFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastFailure).Throw();
        return completed;
    }

    internal async Task<MediaSessionSnapshot> CompleteArtworkAsync(MediaSessionSnapshot snapshot, long metadataRevision,
        Func<byte[]?, CancellationToken, Task<byte[]?>> read, CancellationToken token,
        Func<CancellationToken, Task<StableMetadata<MediaSessionSnapshot>>>? reconfirm = null)
    {
        token.ThrowIfCancellationRequested();
        // Equivalence authorizes its exact revision endpoint, never a later notification.
        // One bounded reconfirmation keeps equivalent event storms moving without an
        // unbounded read loop or publishing an A/A proof after a real B notification.
        if (!TryPublishMetadata(snapshot, metadataRevision))
        {
            RequestRefresh();
            if (reconfirm is null) return Current;
            var confirmed = await reconfirm(token).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (confirmed.Value is null) return Current;
            snapshot = confirmed.Value;
            metadataRevision = confirmed.Revision;
            if (!TryPublishMetadata(snapshot, metadataRevision))
            {
                RequestRefresh();
                return Current;
            }
        }
        if (metadataRevision != Interlocked.Read(ref _metadataRevision))
        {
            RequestRefresh();
            return Current;
        }
        if (snapshot.Artwork is not null && _artworkRevision == metadataRevision) return snapshot;
        byte[]? artwork;
        try { artwork = await read(snapshot.Artwork, token); }
        catch (OperationCanceledException) when (_lifetime is { IsCancellationRequested: false })
        {
            // The aggregate refresh budget may expire after metadata succeeded. Optional
            // artwork must not erase that successful publication. Shutdown still cancels.
            return snapshot;
        }
        if (metadataRevision != Interlocked.Read(ref _metadataRevision))
        {
            RequestRefresh();
            return Current;
        }
        // Only a completed read can validate a provisional cover. The consumer
        // checks its lifetime separately if the aggregate refresh budget expires.
        if (token.IsCancellationRequested) return snapshot;
        _artworkRevision = metadataRevision;
        if (ReferenceEquals(artwork, snapshot.Artwork)) return snapshot;
        var completed = snapshot with { Artwork = artwork };
        if (TryPublishMetadata(completed, metadataRevision)) return completed;
        RequestRefresh();
        return Current;
    }

    // Only metadata notifications invalidate an in-flight metadata read. Continuous
    // playback/timeline events must not starve title and artwork updates.
    // EquivalentDespiteRevisionChange covers notifications through Revision only.
    internal readonly record struct StableMetadata<T>(T? Value, long Revision, bool EquivalentDespiteRevisionChange = false) where T : class
    {
        public void Deconstruct(out T? value, out long revision) { value = Value; revision = Revision; }
    }

    internal static async Task<StableMetadata<T>> ReadStableMetadataAsync<T>(
        Func<CancellationToken, Task<T>> read, Func<long> metadataRevision, CancellationToken token,
        Func<T, T, bool>? equivalent = null) where T : class
    {
        T? previous = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var revision = metadataRevision();
            var value = await read(token).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var latestRevision = metadataRevision();
            var confirmedEquivalent = previous is not null && equivalent?.Invoke(previous, value) == true;
            if (revision == latestRevision || confirmedEquivalent)
                return new(value, latestRevision, confirmedEquivalent);
            previous = value;
        }
        return new(null, metadataRevision());
    }

    internal sealed record SessionSelection(string Title, string Artist, string Album, TimeSpan Duration,
        bool CanSeek, bool HasArtwork, bool IsPlaying = false);

    internal static async Task<T> SelectRicherSessionAsync<T>(IReadOnlyList<T> candidates,
        Func<T, string?> source, Func<T, CancellationToken, Task<SessionSelection?>> read,
        CancellationToken token, T? retained = null, TimeSpan? selectionBudget = null) where T : class
    {
        var preferred = candidates[0];
        var sourceId = source(preferred);
        var siblings = candidates.Skip(1).Where(value => string.Equals(source(value), sourceId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (string.IsNullOrWhiteSpace(sourceId) || siblings.Length == 0) return preferred;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(selectionBudget ?? TimeSpan.FromSeconds(2));
        var selected = preferred;
        var apple = MediaProcessIdentityPolicy.IsAppleMusic(sourceId);
        try
        {
            var baseline = await read(preferred, budget.Token).WaitAsync(budget.Token);
            if (baseline is null || string.IsNullOrWhiteSpace(baseline.Title) || string.IsNullOrWhiteSpace(baseline.Artist))
            {
                // Some publishers clear the preferred renderer between songs. Preserve the
                // still-live selected object during that short transition instead of replacing
                // it with an empty, uncontrollable snapshot. Its recovery events remain watched.
                if (retained is not null && !ReferenceEquals(retained, preferred) &&
                    candidates.Any(value => ReferenceEquals(value, retained)) &&
                    string.Equals(source(retained), sourceId, StringComparison.OrdinalIgnoreCase))
                {
                    var retainedValue = await read(retained, budget.Token).WaitAsync(budget.Token);
                    // Apple can publish the next title before its artist.
                    // Missing credits cannot authorize the previous recording.
                    if (retainedValue is not null && !string.IsNullOrWhiteSpace(retainedValue.Title) &&
                        !string.IsNullOrWhiteSpace(retainedValue.Artist) &&
                        (!apple || string.IsNullOrWhiteSpace(baseline?.Title) ||
                            LyricsMatcher.AreTitlesEquivalent(baseline.Title, retainedValue.Title))) return retained;
                }
                // At startup there may be no retained renderer. An empty OS-selected
                // wrapper must not hide the single playing, readable renderer from the
                // same app. Keep the preferred choice when multiple tracks are ambiguous.
                if (baseline is null || string.IsNullOrWhiteSpace(baseline.Title))
                {
                    T? readable = null;
                    foreach (var sibling in siblings.Take(MaximumRecoverySessions))
                    {
                        var value = await read(sibling, budget.Token).WaitAsync(budget.Token);
                        if (value is null || !value.IsPlaying || string.IsNullOrWhiteSpace(value.Title)) continue;
                        if (readable is not null) return preferred;
                        readable = sibling;
                    }
                    if (readable is not null) return readable;
                }
                return preferred;
            }
            var best = Score(preferred, baseline);
            foreach (var sibling in siblings)
            {
                var value = await read(sibling, budget.Token).WaitAsync(budget.Token);
                if (value is null) continue;
                var score = Score(sibling, value);
                // Most duplicate wrappers have the same capabilities. Only
                // compare recording identities if the candidate could win.
                if (score <= best || !SameTrack(baseline, value)) continue;
                best = score;
                selected = sibling;
            }
        }
        catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
        return selected;

        // Apple can expose more than one wrapper for the same recording.
        // Keep a playing owner across artwork/album updates, but still
        // accept a playing sibling with a usable timeline or seek control.
        int Score(T candidate, SessionSelection value) =>
            (apple && value.IsPlaying ? 32 : 0) +
            (value.CanSeek && value.Duration > TimeSpan.Zero ? 16 : 0) +
            (value.Duration > TimeSpan.Zero ? 8 : 0) +
            (apple && value.IsPlaying && ReferenceEquals(candidate, retained) ? 4 : 0) +
            (!string.IsNullOrWhiteSpace(value.Album) ? 2 : 0) + (value.HasArtwork ? 1 : 0);
        static bool SameTrack(SessionSelection a, SessionSelection b) =>
            LyricsMatcher.AreTitlesEquivalent(a.Title, b.Title) &&
            LyricsMatcher.AreArtistCreditsCompatible(a.Artist, b.Artist) &&
            (string.IsNullOrWhiteSpace(a.Album) || string.IsNullOrWhiteSpace(b.Album) || string.Equals(a.Album.Trim(), b.Album.Trim(), StringComparison.OrdinalIgnoreCase)) &&
            (a.Duration <= TimeSpan.Zero || b.Duration <= TimeSpan.Zero || Math.Abs((a.Duration - b.Duration).TotalSeconds) <= 2);
    }

    internal static IReadOnlyList<T> SelectRecoverySessions<T>(IReadOnlyList<T> candidates,
        Func<T, string?> source, int maximum) where T : class
    {
        if (candidates.Count == 0 || maximum <= 0) return [];
        var sourceId = source(candidates[0]);
        if (string.IsNullOrWhiteSpace(sourceId)) return [];
        var selected = new List<T>(Math.Min(maximum, candidates.Count));
        foreach (var candidate in candidates)
        {
            if (!string.Equals(source(candidate), sourceId, StringComparison.OrdinalIgnoreCase) ||
                selected.Any(value => ReferenceEquals(value, candidate))) continue;
            selected.Add(candidate);
            if (selected.Count == maximum) break;
        }
        return selected;
    }

    internal static Task<T> AwaitNativeAsync<T>(Windows.Foundation.IAsyncOperation<T> operation, CancellationToken token) =>
        NativeAsyncLifetime.AwaitAsync(operation, token);

    internal static Task AwaitNativeAsync(Windows.Foundation.IAsyncAction operation, CancellationToken token) =>
        NativeAsyncLifetime.AwaitAsync(operation, token);

    private Task<T> AwaitOwnedNativeAsync<T>(Windows.Foundation.IAsyncOperation<T> operation, CancellationToken token) =>
        NativeAsyncLifetime.AwaitAsync(operation, token, _nativeContext.RunAsync);

    private sealed record NativeTrack(MediaSessionSnapshot Snapshot, IRandomAccessStreamReference? Thumbnail);

    private async Task<NativeTrack> ReadNativeTrackAsync(GlobalSystemMediaTransportControlsSession session, CancellationToken token)
    {
        var properties = RequireNativeValue(await AwaitOwnedNativeAsync(session.TryGetMediaPropertiesAsync(), token), "media properties");
        token.ThrowIfCancellationRequested();
        var song = MediaSessionSnapshot.Empty with
        {
            SourceAppUserModelId = Bound(session.SourceAppUserModelId),
            TrackTitle = Bound(properties.Title), Artist = Bound(properties.Artist),
            AlbumTitle = Bound(properties.AlbumTitle), AlbumArtist = Bound(properties.AlbumArtist),
            TrackNumber = properties.TrackNumber,
        };
        return new(ReadTransport(session, song, token), properties.Thumbnail);
    }

    private static MediaSessionSnapshot ReadTransport(GlobalSystemMediaTransportControlsSession session,
        MediaSessionSnapshot song, CancellationToken token)
    {
        var playback = RequireNativeValue(session.GetPlaybackInfo(), "playback information");
        token.ThrowIfCancellationRequested();
        var timeline = session.GetTimelineProperties();
        token.ThrowIfCancellationRequested();
        var controls = RequireNativeValue(playback.Controls, "playback controls");
        var rate = playback.PlaybackRate ?? 1;
        return song with
        {
            PlaybackState = playback.PlaybackStatus switch
            {
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => MediaPlaybackState.Playing,
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => MediaPlaybackState.Paused,
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped => MediaPlaybackState.Stopped,
                _ => MediaPlaybackState.Unknown,
            },
            CanPlay = controls.IsPlayEnabled, CanPause = controls.IsPauseEnabled,
            CanSkipNext = controls.IsNextEnabled, CanSkipPrevious = controls.IsPreviousEnabled,
            CanSeek = timeline is not null && controls.IsPlaybackPositionEnabled,
            // Missing progress is not evidence that the publisher disappeared.
            // Keep the metadata, disable seeking and let the clock estimate.
            Timeline = timeline is null
                ? new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, rate, DateTimeOffset.MinValue)
                : new(timeline.Position, timeline.StartTime, timeline.EndTime, rate, timeline.LastUpdatedTime),
            LastUpdated = DateTimeOffset.UtcNow,
        };
    }

    private async Task<SessionSelection?> ReadSelectionAsync(GlobalSystemMediaTransportControlsSession session, CancellationToken token)
    {
        try
        {
            var track = await _metadataReads.RunAsync(session,
                nativeToken => ReadNativeTrackAsync(session, nativeToken), TimeSpan.FromMilliseconds(500), token);
            var value = track.Snapshot;
            return new(value.TrackTitle, value.Artist, value.AlbumTitle, value.Timeline.Duration,
                value.CanSeek, track.Thumbnail is not null, value.PlaybackState == MediaPlaybackState.Playing);
        }
        catch (Exception exception) when (IsRecoverable(exception) && exception is not OperationCanceledException)
        {
            logger.LogDebug("SMTC duplicate candidate could not be read ({Category}).", exception.GetType().Name);
            return null;
        }
    }

    internal async Task<byte[]?> ReadOptionalArtworkAsync(Func<CancellationToken, Task<byte[]?>> read, CancellationToken token, object? owner = null)
    {
        try
        {
            return await _artworkReads.RunAsync(owner ?? this, read, TimeSpan.FromSeconds(1), token);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            token.ThrowIfCancellationRequested();
            logger.LogDebug("SMTC artwork unavailable ({Category}).", exception.GetType().Name);
            return null;
        }
    }

    private async Task<byte[]?> ReadArtworkAsync(IRandomAccessStreamReference reference, byte[]? displayed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = await AwaitOwnedNativeAsync(reference.OpenReadAsync(), token);
        token.ThrowIfCancellationRequested();
        var size = stream.Size;
        if (size is 0 or > MaximumArtworkBytes) return null;
        var length = (uint)size;
        using var reader = new DataReader(stream);
        token.ThrowIfCancellationRequested();
        if (await AwaitOwnedNativeAsync(reader.LoadAsync(length), token) != length) return null;
        token.ThrowIfCancellationRequested();
        if (displayed?.Length == length)
        {
            // Avoid allocating a second large cover just to compare it. Only
            // immutable exact-length arrays leave this native read operation.
            var buffer = reader.DetachBuffer();
            if (buffer.Length != length) return null;
            var scratch = ArrayPool<byte>.Shared.Rent(displayed.Length);
            try
            {
                var content = scratch.AsSpan(0, displayed.Length);
                buffer.CopyTo(content);
                return content.SequenceEqual(displayed) ? displayed : content.ToArray();
            }
            finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
        }
        var bytes = new byte[length];
        reader.ReadBytes(bytes);
        return bytes;
    }

    private async Task StopAsync()
    {
        // Fence callbacks before canceling work; a reused OS object is not a new lease.
        lock (_metadataPublicationGate) _generation++;
        _lifetime?.Cancel();
        _refresh?.Writer.TryComplete();
        try { await _consumer; }
        catch (OperationCanceledException) when (_lifetime?.IsCancellationRequested == true) { }
        catch (Exception exception)
        {
            // Observe the finished consumer's fault without skipping subscription/state
            // cleanup. Native operation pools retain ownership until actual completion.
            logger.LogDebug(exception, "Retiring a faulted SMTC refresh consumer.");
        }
        _consumer = Task.CompletedTask;
        await _sessionGate.WaitAsync();
        try
        {
            RetireRecoverySessions();
            DetachSession();
            _managerSubscription?.Retire();
            _managerSubscription = null;
            _manager = null;
            _invalidSessions.Clear();
            _pendingControl = null;
            _refresh = null;
            _lifetime?.Dispose();
            _lifetime = null;
            InvalidateMetadata();
            IsAvailable = false;
            AvailabilityReason = "Disabled";
            SetAvailableSources([]);
            Publish(MediaSessionSnapshot.Empty);
        }
        finally { _sessionGate.Release(); }
    }

    public ValueTask DisposeAsync() => new(dispatcher is not null && !dispatcher.HasThreadAccess
        ? dispatcher.EnqueueAsync(DisposeCoreAsync) : DisposeCoreAsync());

    private async Task DisposeCoreAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            await StopAsync();
            // Native work may ignore cancellation. Retain its apartment until every
            // lease and cancellation has really completed, without blocking shutdown.
            _ = RetireNativeContextAsync();
        }
        finally { _lifecycle.Release(); }
    }

    private async Task RetireNativeContextAsync()
    {
        try
        {
            await Task.WhenAll(_connections.DrainAsync(), _metadataReads.DrainAsync(), _artworkReads.DrainAsync(),
                _controls.DrainAsync(), _discoveryReads.DrainAsync(), _subscriptions.Manager.DrainAsync(),
                _subscriptions.Primary.DrainAsync(), _subscriptions.Recovery.DrainAsync()).ConfigureAwait(false);
            await _nativeContext.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) { logger.LogWarning("SMTC apartment cleanup failed ({Category}).", exception.GetType().Name); }
    }

    private void RetireDisconnectedSession(GlobalSystemMediaTransportControlsSession session)
    {
        _invalidSessions.Add(session);
        if (_recoverySubscriptions.Remove(session, out var subscription)) subscription.Retire();
        Volatile.Write(ref _recoverySessions, _recoverySessions.Where(value => !ReferenceEquals(value, session)).ToArray());
        if (ReferenceEquals(session, _session)) DetachSession();
        logger.LogInformation("SMTC disconnected session retired; discovery requested.");
        InvalidateMetadata();
    }

    private void DetachSession() => _primary.Clear();

    private async Task ObserveRecoverySessionsAsync(GlobalSystemMediaTransportControlsSession[] nextSessions, CancellationToken token)
    {
        // Discovery owns these immutable arrays. A partially attached set must
        // still try the missing subscriptions on the next refresh.
        if (nextSessions.Length == _recoverySubscriptions.Count &&
            nextSessions.AsSpan().SequenceEqual(_recoverySessions, SessionReferences)) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(500));
        Volatile.Write(ref _recoverySessions, nextSessions);
        foreach (var previous in _recoverySubscriptions.Keys.ToArray())
        {
            if (nextSessions.Contains(previous, SessionReferences)) continue;
            _recoverySubscriptions[previous].Retire();
            _recoverySubscriptions.Remove(previous);
        }
        foreach (var session in nextSessions)
        {
            if (_recoverySubscriptions.ContainsKey(session)) continue;
            try
            {
                _recoverySubscriptions[session] = await SubscribeSessionAsync(session, true, budget.Token);
                // Re-read after first attachment: a source-ready event may have occurred
                // between the initial descriptor read and native event registration.
                RequestRefresh();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { break; }
            catch (Exception exception) when (IsRecoverable(exception) && exception is not OperationCanceledException)
            { logger.LogDebug("SMTC recovery subscription unavailable ({Category}).", exception.GetType().Name); }
        }
    }

    private void RetireRecoverySessions()
    {
        Volatile.Write(ref _recoverySessions, []);
        foreach (var subscription in _recoverySubscriptions.Values) subscription.Retire();
        _recoverySubscriptions.Clear();
    }

    private async Task<MediaEventSubscription> SubscribeManagerAsync(GlobalSystemMediaTransportControlsSessionManager manager, CancellationToken token)
    {
        var subscription = new MediaEventSubscription();
        var generation = Volatile.Read(ref _generation);
        Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, CurrentSessionChangedEventArgs> current =
            (sender, args) => ObserveCallback(subscription, generation, () => OnCurrentSessionChanged(sender, args));
        Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, SessionsChangedEventArgs> sessions =
            (sender, args) => ObserveCallback(subscription, generation, () => OnSessionsChanged(sender, args));
        await subscription.StartAsync(_subscriptions.Manager, manager,
            () => { manager.CurrentSessionChanged += current; manager.SessionsChanged += sessions; },
            () => { Unsubscribe(() => manager.CurrentSessionChanged -= current); Unsubscribe(() => manager.SessionsChanged -= sessions); },
            OperationTimeout, token);
        return subscription;
    }

    private async Task<MediaEventSubscription> SubscribeSessionAsync(GlobalSystemMediaTransportControlsSession session, bool recovery, CancellationToken token)
    {
        var subscription = new MediaEventSubscription();
        var generation = Volatile.Read(ref _generation);
        Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs> media =
            (sender, args) => ObserveCallback(subscription, generation, () =>
            { if (recovery) OnRecoveryMediaPropertiesChanged(sender, args); else OnMediaPropertiesChanged(sender, args); });
        Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> playback =
            (sender, args) => ObserveCallback(subscription, generation, () =>
            { if (recovery) OnRecoveryPlaybackInfoChanged(sender, args); else OnPlaybackInfoChanged(sender, args); });
        Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, TimelinePropertiesChangedEventArgs> timeline =
            (sender, args) => ObserveCallback(subscription, generation, () =>
            { if (recovery) OnRecoveryTimelinePropertiesChanged(sender, args); else OnTimelinePropertiesChanged(sender, args); });
        await subscription.StartAsync(recovery ? _subscriptions.Recovery : _subscriptions.Primary, session,
            () => { session.MediaPropertiesChanged += media; session.PlaybackInfoChanged += playback; session.TimelinePropertiesChanged += timeline; },
            () => { Unsubscribe(() => session.MediaPropertiesChanged -= media); Unsubscribe(() => session.PlaybackInfoChanged -= playback); Unsubscribe(() => session.TimelinePropertiesChanged -= timeline); },
            TimeSpan.FromMilliseconds(500), token);
        return subscription;
    }

    private void ObserveCallback(MediaEventSubscription subscription, long generation, Action signal)
    {
        // Only managed invalidation/queue writes occur here. Linearize them with Stop
        // so an already-entered callback cannot invalidate a replacement lifetime.
        lock (_metadataPublicationGate)
        {
            if (!subscription.IsActive || generation != _generation) return;
            signal();
        }
    }

    private void Unsubscribe(Action remove)
    {
        try { remove(); }
        catch (Exception exception) when (IsRecoverable(exception))
        { logger.LogDebug("SMTC subscription cleanup failed ({Category}).", exception.GetType().Name); }
    }

    private void OnRecoveryMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        if (!IsRecoverySession(sender)) return;
        if (!ReferenceEquals(sender, _session)) RequestRefresh();
        else if (_sessionSubscription?.IsActive != true) InvalidateMetadata();
    }
    private void OnRecoveryPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    { if (IsRecoverySession(sender) && (!ReferenceEquals(sender, _session) || _sessionSubscription?.IsActive != true)) RequestRefresh(); }
    private void OnRecoveryTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    { if (IsRecoverySession(sender) && (!ReferenceEquals(sender, _session) || _sessionSubscription?.IsActive != true)) SignalRefresh(); }

    private bool IsRecoverySession(GlobalSystemMediaTransportControlsSession session)
    {
        foreach (var candidate in Volatile.Read(ref _recoverySessions))
            if (ReferenceEquals(candidate, session)) return true;
        return false;
    }

    private void SignalRefresh()
    {
        Interlocked.Increment(ref _refreshVersion);
        _refresh?.Writer.TryWrite(true);
    }

    internal void RequestRefresh()
    {
        // The coalescing channel drops old signals. Never let a new timeline
        // event downgrade a queued discovery, control or metadata change.
        Interlocked.Exchange(ref _fullRefreshRequested, 1);
        SignalRefresh();
    }
    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args) => OnManagerChanged(sender);
    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args) => OnManagerChanged(sender);
    private void OnManagerChanged(GlobalSystemMediaTransportControlsSessionManager sender)
    {
        if (!ReferenceEquals(sender, _manager)) return;
        InvalidateMetadata();
    }
    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _session) && !ReferenceEquals(sender, _preparingSession)) return;
        InvalidateMetadata();
    }
    internal void InvalidateMetadata()
    {
        lock (_metadataPublicationGate) Interlocked.Increment(ref _metadataRevision);
        RequestRefresh();
    }
    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _session)) return;
        RequestRefresh();
    }
    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _session)) return;
        SignalRefresh();
    }
    private static bool IsPlaying(GlobalSystemMediaTransportControlsSession? value) =>
        IsPlaying(value, static session => session.GetPlaybackInfo()?.PlaybackStatus);

    internal static bool IsPlaying<T>(T? value, Func<T, GlobalSystemMediaTransportControlsSessionPlaybackStatus?> read) where T : class
    {
        if (value is null) return false;
        try { return read(value) == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
        catch (Exception exception) when (IsRecoverable(exception)) { return false; }
    }

    internal static T RequireNativeValue<T>(T? value, string category) where T : class =>
        value ?? throw new InvalidOperationException($"The media session has no {category}.");
    private string? TryReadSource(GlobalSystemMediaTransportControlsSession value)
    {
        try
        {
            var source = Bound(value.SourceAppUserModelId);
            return string.IsNullOrWhiteSpace(source) ? null : source;
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            logger.LogDebug("An SMTC session source could not be read ({Category}); the session was skipped.", exception.GetType().Name);
            return null;
        }
    }

    private static bool IsDisconnected(Exception exception) => exception.HResult is
        unchecked((int)0x80010108) or unchecked((int)0x800401FD) or unchecked((int)0x800706BA);

    private static bool IsRecoverable(Exception exception) => exception is COMException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or TimeoutException or IOException or ArgumentException;
    private static string Bound(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= MaximumMetadataCharacters)
        {
            return text ?? string.Empty;
        }

        var length = MaximumMetadataCharacters;
        // Do not leave a dangling UTF-16 surrogate in a title/artist that is later used as a
        // lyrics key or displayed in XAML.
        if (length < text.Length && char.IsLowSurrogate(text[length]) && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length];
    }
    public static string FriendlyName(string identity, DropSpace.Core.Abstractions.IAppStringLocalizer? strings = null)
    {
        if (identity.Equals("cloudmusic.exe", StringComparison.OrdinalIgnoreCase)) return strings?.Get("LyricsProviderNetEase") ?? "NetEase Cloud Music";
        if (identity.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase)) return "Apple Music";
        if (identity.Contains("QQMusic", StringComparison.OrdinalIgnoreCase)) return "QQ Music";
        var name = identity.AsSpan();
        var delimiter = name.IndexOfAny('!', '_');
        if (delimiter >= 0) name = name[..delimiter];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        name = name[(name.LastIndexOf('.') + 1)..];
        return name.Length == identity.Length ? identity : name.ToString();
    }

    private bool TryPublishMetadata(MediaSessionSnapshot snapshot, long revision)
    {
        // Linearize the endpoint check and current-snapshot write with notifications.
        // Native work and subscriber callbacks must never execute inside this lock.
        lock (_metadataPublicationGate)
        {
            if (revision != Interlocked.Read(ref _metadataRevision)) return false;
            Volatile.Write(ref _current, snapshot);
        }
        NotifyChanged(snapshot);
        return true;
    }

    private void Publish(MediaSessionSnapshot snapshot)
    {
        Volatile.Write(ref _current, snapshot);
        NotifyChanged(snapshot);
    }

    private void NotifyChanged(MediaSessionSnapshot snapshot)
    {
        if (_pendingControl is { } pending)
        {
            var observed = pending.Command switch
            {
                "Play" => snapshot.PlaybackState == MediaPlaybackState.Playing,
                "Pause" => snapshot.PlaybackState == MediaPlaybackState.Paused,
                "Next" or "Previous" => !snapshot.IsSameTrack(pending.Before),
                _ => false,
            };
            if (snapshot.SessionId != pending.Before.SessionId || observed)
            {
                logger.LogInformation("SMTC command {Request} {Command} observation {Outcome}; session {Session}.",
                    pending.Request, pending.Command, snapshot.SessionId == pending.Before.SessionId ? "StateChanged" : "SessionRetired", pending.Before.SessionId);
                _pendingControl = null;
            }
        }
        if (Changed is not { } handlers) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(this, snapshot); }
            catch (Exception exception) { logger.LogWarning("Media subscriber failed ({Category}).", exception.GetType().Name); }
        }
    }
}
