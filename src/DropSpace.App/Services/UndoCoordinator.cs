using System.Collections.Concurrent;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Diagnostics;
using DropSpace.Core.Models;
using DropSpace.Core.Undo;
using DropSpace.Core.Preview;
using Microsoft.Extensions.Logging;

namespace DropSpace.App.Services;

public sealed class UndoCoordinator(
    IItemRepository repository,
    IPayloadStore payloadStore,
    IPreviewCache previews,
    ILogger<UndoCoordinator> logger,
    IPayloadCleanupCoordinator? cleanupCoordinator = null) : IAsyncDisposable
{
    public static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(8);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ActiveUndo? _active;
    private CancellationTokenSource? _expirationCancellation;
    private readonly ConcurrentDictionary<string, Task> _expirationTasks = new(StringComparer.Ordinal);
    private bool _disposed;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;

    public UndoState? State { get; private set; }

    public event EventHandler? StateChanged;

    public async Task<UndoState?> BeginRemovalAsync(
        IReadOnlyCollection<Guid> ids,
        UndoOperationKind kind,
        string messageResourceKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageResourceKey);
        if (ids.Count == 0)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await FinalizeActiveCoreAsync(cancellationToken).ConfigureAwait(false);
            var token = OperationCorrelation.New();
            var (markedCount, expiresAtUtc) = await repository.BeginPendingRemovalAsync(
                    ids,
                    token,
                    UndoWindow,
                    cancellationToken)
                .ConfigureAwait(false);
            if (markedCount == 0)
            {
                return null;
            }

            var state = new UndoState(token, kind, expiresAtUtc, messageResourceKey, markedCount);
            logger.LogInformation("Delete operation {OperationId} entered its undo window for {ItemCount} item(s).", token, markedCount);
            _active = ActiveUndo.ForRemoval(state);
            PublishState(state);
            StartExpiration(_active);
            return state;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BatchPinResult> SetPinnedAsync(
        IReadOnlyCollection<Guid> ids,
        bool isPinned,
        string messageResourceKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageResourceKey);
        var distinctIds = ids.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return new BatchPinResult(new Dictionary<Guid, bool>(), Array.Empty<Guid>());
        }

        // Pin persistence and its Undo ownership are one operation. Releasing this
        // gate between them lets a late pin continuation commit a newer removal.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await FinalizeActiveCoreAsync(cancellationToken).ConfigureAwait(false);
            var result = await repository.SetPinnedManyAsync(distinctIds, isPinned, cancellationToken)
                .ConfigureAwait(false);
            if (result.AffectedCount > 0)
            {
                // The repository has committed. Do not admit cancellation or another
                // await before retaining the exact previous values for Undo.
                RegisterPinChangeCore(result.PreviousStates, messageResourceKey);
            }
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UndoState?> RegisterPinChangeAsync(
        IReadOnlyDictionary<Guid, bool> previousStates,
        string messageResourceKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previousStates);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageResourceKey);
        if (previousStates.Count == 0)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await FinalizeActiveCoreAsync(cancellationToken).ConfigureAwait(false);
            return RegisterPinChangeCore(previousStates, messageResourceKey);
        }
        finally
        {
            _gate.Release();
        }
    }

    private UndoState RegisterPinChangeCore(
        IReadOnlyDictionary<Guid, bool> previousStates,
        string messageResourceKey)
    {
        var state = new UndoState(
            OperationCorrelation.New(),
            UndoOperationKind.PinChange,
            DateTimeOffset.UtcNow.Add(UndoWindow),
            messageResourceKey,
            previousStates.Count);
        _active = ActiveUndo.ForPinChange(state, previousStates);
        PublishState(state);
        StartExpiration(_active);
        return state;
    }

    public async Task<UndoState?> BeginClipboardClearAsync(
        DateTimeOffset? fromUtc,
        bool includePinned,
        string messageResourceKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageResourceKey);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await FinalizeActiveCoreAsync(cancellationToken).ConfigureAwait(false);
            var token = OperationCorrelation.New();
            var (markedCount, expiresAtUtc) = await repository.BeginPendingClipboardClearAsync(
                    fromUtc,
                    includePinned,
                    token,
                    UndoWindow,
                    cancellationToken)
                .ConfigureAwait(false);
            if (markedCount == 0)
            {
                return null;
            }

            var state = new UndoState(token, UndoOperationKind.ClearClipboard, expiresAtUtc, messageResourceKey, markedCount);
            logger.LogInformation("Delete operation {OperationId} entered its clipboard-clear undo window for {ItemCount} item(s).", token, markedCount);
            _active = ActiveUndo.ForRemoval(state);
            PublishState(state);
            StartExpiration(_active);
            return state;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> UndoAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var active = _active;
            if (active is null)
            {
                return false;
            }
            if (DateTimeOffset.UtcNow >= active.State.ExpiresAtUtc)
            {
                await FinalizeActiveCoreAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            var restored = 0;
            if (active.Removal is not null)
            {
                restored = await repository.UndoPendingRemovalAsync(active.State.Token, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Delete operation {OperationId} restored {Count} records.", active.State.Token, restored);
            }
            else if (active.PreviousPinStates is not null)
            {
                restored = await repository.RestorePinnedStatesAsync(active.PreviousPinStates, cancellationToken).ConfigureAwait(false);
            }

            CancelExpiration();
            _active = null;
            PublishState(null);
            return restored > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task FinalizeActiveAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await FinalizeActiveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RetentionResult> ApplyRetentionAsync(
        DateTimeOffset ageCutoffUtc,
        int countLimit,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            // Retention must share the pin/Undo boundary until the database deletion
            // completes. Reading the active IDs outside this gate leaves a commit gap.
            var protectedIds = _active is { PreviousPinStates: { } previousStates } active &&
                DateTimeOffset.UtcNow < active.State.ExpiresAtUtc
                ? previousStates.Keys.ToArray()
                : Array.Empty<Guid>();
            return await repository.ApplyRetentionAsync(
                    ageCutoffUtc, countLimit, protectedIds, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecoverStaleAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            // Startup has no in-memory undo owner. Restore still-undoable records
            // left by a crash; expired deletions retain their normal cleanup semantics.
            // A later recovery call must not undo the current session's active removal.
            var result = await (_active is null
                    ? repository.RecoverPendingRemovalsAsync(DateTimeOffset.UtcNow, cancellationToken)
                    : repository.FinalizeExpiredPendingRemovalsAsync(DateTimeOffset.UtcNow, cancellationToken))
                .ConfigureAwait(false);
            if (cleanupCoordinator is not null)
            {
                await cleanupCoordinator.RecoverAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await DeletePayloadsAsync(result.PayloadRelativePaths, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            try { await FinalizeActiveCoreAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception)
            {
                // Persisted pending-delete tokens remain recoverable on the next startup.
                logger.LogError(exception, "Undo finalization could not finish during shutdown.");
            }
            CancelExpiration();
            try { await Task.WhenAll(_expirationTasks.Values.ToArray()).ConfigureAwait(false); }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Undo expiration task shutdown observed an unexpected failure.");
            }
            _expirationTasks.Clear();
        }
        finally
        {
            // Queued callers still need to acquire/release this managed semaphore to
            // observe the disposed state. It has no native wait handle to release.
            _gate.Release();
        }
    }

    private void StartExpiration(ActiveUndo active)
    {
        var cancellation = new CancellationTokenSource();
        _expirationCancellation = cancellation;
        var task = ExpireAsync(active, cancellation);
        _expirationTasks[active.State.Token] = task;
    }

    private async Task ExpireAsync(ActiveUndo active, CancellationTokenSource cancellation)
    {
        try
        {
            // The write, commit and notification already consumed part of the
            // persisted window. Do not leave a visible but expired Undo action.
            var remaining = active.State.ExpiresAtUtc - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), cancellation.Token)
                    .ConfigureAwait(false);
            await _gate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(_active, active))
                {
                    await FinalizeActiveCoreAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // A replacement, explicit undo, or shutdown cancelled the timer.
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Undo expiration finalization failed; startup recovery will retry it.");
        }
        finally
        {
            // A failed expiration leaves the active operation available for retry.
            // Retire only this timer's field before closing its cancellation source.
            Interlocked.CompareExchange(ref _expirationCancellation, null, cancellation);
            cancellation.Dispose();
            _expirationTasks.TryRemove(active.State.Token, out _);
        }
    }

    private async Task FinalizeActiveCoreAsync(CancellationToken cancellationToken)
    {
        var active = _active;
        if (active is null)
        {
            return;
        }

        if (active.Removal is not null)
        {
            var result = await repository.FinalizePendingRemovalAsync(active.State.Token, cancellationToken).ConfigureAwait(false);
            // The database transaction is the irreversible boundary. Cleanup has its
            // own durable retry outbox and must never leave an undoable phantom record.
            CancelExpiration();
            _active = null;
            PublishState(null);
            logger.LogInformation("Delete operation {OperationId} committed {RemovedCount} item(s); payload cleanup is now retryable.", active.State.Token, result.RemovedCount);
            try { await DeletePayloadsAsync(result.PayloadRelativePaths, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { logger.LogWarning(error, "Committed removal cleanup deferred to the durable outbox."); }
            return;
        }

        CancelExpiration();
        _active = null;
        PublishState(null);
    }

    private async Task DeletePayloadsAsync(
        IReadOnlyList<string> relativePaths,
        CancellationToken cancellationToken)
    {
        if (cleanupCoordinator is not null)
        {
            logger.LogDebug("Delete operation payload cleanup is draining through the durable outbox.");
            await cleanupCoordinator.DrainAsync(cancellationToken).ConfigureAwait(false);
            try { await previews.ClearAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                logger.LogWarning(exception, "Preview cache cleanup will be retried on startup or the next cache write.");
            }

            return;
        }

        try
        {
            foreach (var relativePath in relativePaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    await payloadStore.DeleteAsync(relativePath, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.LogWarning(exception, "Owned payload cleanup failed after a completed removal.");
                }
            }
        }
        finally
        {
            try { await previews.ClearAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                logger.LogWarning(exception, "Preview cache cleanup will be retried on startup or the next cache write.");
            }
        }
    }

    private void CancelExpiration()
    {
        var cancellation = Interlocked.Exchange(ref _expirationCancellation, null);
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { /* Its expiration task already retired the timer. */ }
    }

    private void PublishState(UndoState? state)
    {
        State = state;
        NativeSubscriberNotification.Invoke(StateChanged, this, logger);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed class ActiveUndo
    {
        private ActiveUndo(UndoState state, string? removal, IReadOnlyDictionary<Guid, bool>? previousPinStates)
        {
            State = state;
            Removal = removal;
            PreviousPinStates = previousPinStates;
        }

        public UndoState State { get; }

        public string? Removal { get; }

        public IReadOnlyDictionary<Guid, bool>? PreviousPinStates { get; }

        public static ActiveUndo ForRemoval(UndoState state) => new(state, state.Token, null);

        public static ActiveUndo ForPinChange(UndoState state, IReadOnlyDictionary<Guid, bool> previousPinStates) =>
            new(state, null, new Dictionary<Guid, bool>(previousPinStates));
    }
}
