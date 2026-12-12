// Ported from NovaClip Beta8, b798c571dad1cae03c16129e4b4c43b85b428d7a.
using System.Collections.Concurrent;
using System.Diagnostics;
using DropSpace.Core.Downloads;

namespace DropSpace.Infrastructure.Downloads;

public sealed class DownloadPersistenceWorker : IAsyncDisposable
{
    // The range map owns the resume offsets. Keep UI snapshots independent
    // of throughput, with transitions and explicit pauses persisted immediately.
    private static readonly TimeSpan ProgressCheckpointInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProgressRetryInterval = TimeSpan.FromMilliseconds(500);

    private readonly IDownloadTaskRepository _repository;
    private readonly ConcurrentQueue<CriticalWrite> _critical = new();
    // Admission already serializes producers. The worker only holds this gate
    // while selecting snapshots, never during a journal write.
    private readonly Dictionary<Guid, PendingProgress> _progress = [];
    private readonly List<Guid> _due = [];
    private long _sequence;
    private readonly Dictionary<Guid, ProgressCheckpoint> _checkpoints = [];
    private readonly Dictionary<Guid, long> _retryStarted = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stopSource = new();
    private readonly Task _worker;
    private readonly object _admissionGate = new();
    private Task? _disposeTask;
    private int _accepting = 1;

    public DownloadPersistenceWorker(IDownloadTaskRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _worker = Task.Run(WorkerAsync);
    }

    public bool IsAccepting => Volatile.Read(ref _accepting) == 1;
    public Task DeleteAsync(Guid id)
    {
        lock (_admissionGate)
        {
            if (!IsAccepting) throw new ObjectDisposedException(nameof(DownloadPersistenceWorker));
            _progress.Remove(id);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _critical.Enqueue(new CriticalWrite(null, completion, id));
            ReleaseSignal();
            return completion.Task;
        }
    }

    public void EnqueueProgress(DownloadTaskSnapshot snapshot)
    {
        lock (_admissionGate)
        {
            if (!IsAccepting) return;
            var wasEmpty = _progress.Count == 0;
            QueueProgress(new(snapshot, ++_sequence));
            if (wasEmpty) ReleaseSignal();
        }
    }

    private void QueueProgress(PendingProgress incoming)
    {
        var snapshot = incoming.Snapshot;
        if (_progress.TryGetValue(snapshot.Id, out var pending))
        {
            var previous = pending.Snapshot;
            if (IsStale(incoming, previous.RunId, previous.State, pending.Sequence)) return;
        }
        _progress[snapshot.Id] = incoming;
    }

    // Progress is produced serially within a run. A retry keeps its original
    // admission order, even if the wall clock moves backwards or repeats.
    private static bool IsStale(PendingProgress pending, long run, DownloadTaskState state, long sequence)
    {
        var sample = pending.Snapshot;
        if (sample.RunId != run) return sample.RunId < run;
        if (pending.Sequence <= sequence) return true;
        return sample.State == DownloadTaskState.DownloadingFile &&
            state is DownloadTaskState.Paused or DownloadTaskState.Failed or DownloadTaskState.Finalizing or
                DownloadTaskState.Completed or DownloadTaskState.Cancelled;
    }

    public Task EnqueueCriticalAsync(DownloadTaskSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        lock (_admissionGate)
        {
            if (!IsAccepting) return Task.FromException(new ObjectDisposedException(nameof(DownloadPersistenceWorker)));
            cancellationToken.ThrowIfCancellationRequested();
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _critical.Enqueue(new CriticalWrite(snapshot, completion, Sequence: ++_sequence));
            ReleaseSignal();
            return completion.Task;
        }
    }

    public async Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        // Publication and closing admission are one boundary: every accepted
        // critical write must be visible before the worker can decide to exit.
        lock (_admissionGate)
        {
            Volatile.Write(ref _accepting, 0);
            ReleaseSignal();
        }
        await _worker.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task WorkerAsync()
    {
        try
        {
            while (Volatile.Read(ref _accepting) == 1 || HasPending())
            {
                TimeSpan? wait;
                lock (_admissionGate)
                {
                    // A producer may coalesce without signalling when progress was
                    // already queued. Do not choose an idle wait between that
                    // producer's emptiness check and its replacement publication.
                    wait = GetProgressWait();
                }
                if (wait is null)
                {
                    await _signal.WaitAsync(_stopSource.Token).ConfigureAwait(false);
                }
                else
                {
                    _ = await _signal.WaitAsync(wait.Value, _stopSource.Token).ConfigureAwait(false);
                }

                while (_critical.TryDequeue(out var critical))
                {
                    try
                    {
                        if (critical.Snapshot is { } snapshot)
                        {
                            await _repository.UpsertAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                            // A clock correction can make an older progress sample look
                            // newer than the completion. Retire it only after a successful
                            // critical write, keeping samples admitted after this request.
                            lock (_admissionGate)
                            {
                                if (_progress.TryGetValue(snapshot.Id, out var pending) &&
                                    pending.Sequence < critical.Sequence && pending.Snapshot.RunId <= snapshot.RunId)
                                    _progress.Remove(snapshot.Id);
                            }
                            RecordCheckpoint(snapshot, critical.Sequence);
                            _retryStarted.Remove(snapshot.Id);
                        }
                        else
                        {
                            await _repository.DeleteAsync(critical.DeleteId, CancellationToken.None).ConfigureAwait(false);
                            // An in-flight progress write can fail and requeue itself after
                            // DeleteAsync's admission-time purge. Retire that retry at the
                            // serialized deletion boundary so it cannot recreate history.
                            lock (_admissionGate) _progress.Remove(critical.DeleteId);
                            _checkpoints.Remove(critical.DeleteId);
                            _retryStarted.Remove(critical.DeleteId);
                        }
                        critical.Completion.TrySetResult();
                    }
                    catch (Exception exception)
                    {
                        critical.Completion.TrySetException(exception);
                    }
                }

                await FlushDueProgressAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stopSource.IsCancellationRequested)
        {
            while (_critical.TryDequeue(out var critical)) critical.Completion.TrySetCanceled();
        }
    }

    private async Task FlushDueProgressAsync()
    {
        var now = Stopwatch.GetTimestamp();
        _due.Clear();
        lock (_admissionGate)
        {
            foreach (var pair in _progress)
            {
                if (RetryWait(pair.Key, now) > TimeSpan.Zero) continue;
                if (ShouldPersist(pair.Value.Snapshot, now)) _due.Add(pair.Key);
            }
        }
        foreach (var id in _due)
        {
            PendingProgress pending;
            lock (_admissionGate)
            {
                if (!_progress.Remove(id, out pending)) continue;
            }
            var snapshot = pending.Snapshot;
            if (_checkpoints.TryGetValue(snapshot.Id, out var latest) &&
                IsStale(pending, latest.RunId, latest.State, latest.Sequence)) continue;

            try
            {
                await _repository.UpsertAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                RecordCheckpoint(snapshot, pending.Sequence);
                _retryStarted.Remove(snapshot.Id);
            }
            catch
            {
                // A locked or unavailable database must not become a zero-delay
                // retry loop that pins a CPU core while the UI appears frozen.
                _retryStarted[snapshot.Id] = Stopwatch.GetTimestamp();
                lock (_admissionGate) QueueProgress(pending);
            }
        }
    }

    // Only journal metadata uses civil time. Clock changes must not extend a
    // retry or checkpoint delay into a wait of minutes or hours.
    private TimeSpan RetryWait(Guid id, long now) =>
        _retryStarted.TryGetValue(id, out var started)
            ? ProgressRetryInterval - Stopwatch.GetElapsedTime(started, now)
            : TimeSpan.Zero;

    private TimeSpan? GetProgressWait()
    {
        if (_progress.Count == 0) return null;

        var now = Stopwatch.GetTimestamp();
        TimeSpan? shortest = null;
        foreach (var pair in _progress)
        {
            var retryWait = RetryWait(pair.Key, now);
            if (retryWait > TimeSpan.Zero)
            {
                if (shortest is null || retryWait < shortest.Value) shortest = retryWait;
                continue;
            }
            if (ShouldPersist(pair.Value.Snapshot, now)) return TimeSpan.Zero;
            if (!_checkpoints.TryGetValue(pair.Key, out var checkpoint)) return TimeSpan.Zero;

            var remaining = ProgressCheckpointInterval - Stopwatch.GetElapsedTime(checkpoint.PersistedAt, now);
            if (shortest is null || remaining < shortest.Value) shortest = remaining;
        }

        return shortest is null || shortest.Value < TimeSpan.Zero ? TimeSpan.Zero : shortest;
    }

    private bool ShouldPersist(DownloadTaskSnapshot snapshot, long now)
    {
        // Once admission closes, no newer sample can coalesce with this
        // one. Flush it now, still respecting failed-write retry delays.
        if (!IsAccepting || !_checkpoints.TryGetValue(snapshot.Id, out var checkpoint)) return true;
        if (snapshot.RunId != checkpoint.RunId ||
            snapshot.State != checkpoint.State ||
            snapshot.OperationState != checkpoint.OperationState)
        {
            return true;
        }

        return Stopwatch.GetElapsedTime(checkpoint.PersistedAt, now) >= ProgressCheckpointInterval;
    }

    private void RecordCheckpoint(DownloadTaskSnapshot snapshot, long sequence)
    {
        _checkpoints[snapshot.Id] = new ProgressCheckpoint(
            snapshot.RunId,
            snapshot.State,
            snapshot.OperationState,
            sequence,
            Stopwatch.GetTimestamp());
    }

    private bool HasPending()
    {
        lock (_admissionGate) return !_critical.IsEmpty || _progress.Count != 0;
    }

    private void ReleaseSignal()
    {
        try { if (_signal.CurrentCount == 0) _signal.Release(); } catch (ObjectDisposedException) { }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? completion = null;
        Task disposal;
        lock (_admissionGate)
        {
            if (_disposeTask is null)
            {
                Volatile.Write(ref _accepting, 0);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeTask = completion.Task;
            }
            disposal = _disposeTask;
        }
        // Cancellation and repository retirement never run under admission ownership.
        if (completion is not null) _ = DisposeCoreAsync(completion);
        return new ValueTask(disposal);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            _stopSource.Cancel();
            try { await _worker.ConfigureAwait(false); } catch (OperationCanceledException) { }
            _stopSource.Dispose();
            _signal.Dispose();
            GC.SuppressFinalize(this);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private readonly record struct PendingProgress(DownloadTaskSnapshot Snapshot, long Sequence);

    private sealed record CriticalWrite(DownloadTaskSnapshot? Snapshot, TaskCompletionSource Completion,
        Guid DeleteId = default, long Sequence = 0);

    private sealed record ProgressCheckpoint(
        long RunId,
        DownloadTaskState State,
        DurableOperationState OperationState,
        long Sequence,
        long PersistedAt);
}
