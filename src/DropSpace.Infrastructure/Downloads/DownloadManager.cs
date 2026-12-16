// File-only adaptation of NovaClip Beta8 DownloadManager: durable admission, per-run ownership,
// cancellation settlement, reservations and checkpoint persistence. No media resolver or FFmpeg.
using DropSpace.Core.Abstractions;
using DropSpace.Core.Downloads;
using DropSpace.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace DropSpace.Infrastructure.Downloads;

public sealed class DownloadManager : IAsyncDisposable
{
    private readonly HttpRangeDownloader _engine;
    private readonly IDownloadTaskRepository _repository;
    private readonly DownloadPersistenceWorker _persistence;
    private readonly OutputReservationService _reservations = new();
    private readonly Dictionary<Guid, Work> _work = [];
    private readonly List<Work> _order = [];
    private int _historyPrefix;
    private readonly IReadOnlyList<DownloadTaskSnapshot> _taskView;
    private readonly HashSet<Guid> _dirtyProgress = [];
    private readonly Timer _progressNotification;
    private readonly Timer _cleanupRetry;
    private Task _cleanupRun = Task.CompletedTask;
    private bool _notificationScheduled;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _actions = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _lifetimeCallbacks;
    private readonly ILogger<DownloadManager>? _logger;
    private readonly IRecentItemsService? _recent;
    private bool _stopping;
    private bool _restored;
    private bool _disposed;
    public DownloadManager(HttpRangeDownloader engine, IDownloadTaskRepository repository, ILogger<DownloadManager>? logger = null,
        IRecentItemsService? recent = null)
    {
        _engine = engine; _repository = repository; _persistence = new(repository); _logger = logger; _recent = recent;
        _taskView = new TaskView(this);
        _progressNotification = new Timer(_ => PublishProgress(), null, Timeout.Infinite, Timeout.Infinite);
        _cleanupRetry = new Timer(_ => StartCleanupRetry(), null, Timeout.Infinite, Timeout.Infinite);
    }
    public string? RecoveryError { get; private set; }
    public event EventHandler? Changed;
    public event EventHandler<DownloadTaskSnapshot>? TaskChanged;
    public IReadOnlyList<DownloadTaskSnapshot> Tasks => _taskView;
    public DownloadTaskSnapshot? FindTask(Guid id)
    {
        lock (_sync)
            return _work.TryGetValue(id, out var item) && !item.Snapshot.HistoryRemovalPending ? item.Snapshot : null;
    }
    private static bool IsHistory(DownloadTaskState state) =>
        state is DownloadTaskState.Completed or DownloadTaskState.Cancelled;

    public IReadOnlyList<DownloadTaskSnapshot> GetVisibleTasks(int historyLimit) => GetVisibleTasks(historyLimit, out _);

    public IReadOnlyList<DownloadTaskSnapshot> GetVisibleTasks(int historyLimit, out bool hasMoreHistory)
    {
        lock (_sync)
        {
            // Completed and cancelled records cannot be resumed. Once the
            // oldest consecutive rows are history, skip them on every refresh.
            while (_historyPrefix < _order.Count && IsHistory(_order[_historyPrefix].Snapshot.State))
                _historyPrefix++;
            var history = Math.Clamp(historyLimit, 0, _order.Count);
            var result = new List<DownloadTaskSnapshot>(history);
            for (var i = _order.Count - 1; i >= 0 && (i >= _historyPrefix || history > 0); i--)
            {
                var item = _order[i].Snapshot;
                if (IsHistory(item.State))
                {
                    if (history == 0) continue;
                    history--;
                }
                result.Add(item);
            }
            hasMoreHistory = result.Count < _order.Count;
            return result;
        }
    }
    public async Task RemoveHistoryAsync(Guid id)
    {
        await _actions.WaitAsync().ConfigureAwait(false);
        try
        {
            Work? item;
            lock (_sync) _work.TryGetValue(id, out item);
            if (item is null || item.Snapshot.State is not (DownloadTaskState.Completed or DownloadTaskState.Cancelled)) return;
            await ObserveRunAsync(item.Run).ConfigureAwait(false);
            // Record the user's removal before hiding the row. If a locked marker cannot
            // be deleted, this small tombstone owns cleanup across process restarts.
            var previous = item.Snapshot;
            lock (_sync) item.Snapshot = item.Snapshot with { HistoryRemovalPending = true, UpdatedAt = DateTimeOffset.UtcNow };
            try { await _persistence.EnqueueCriticalAsync(item.Snapshot).ConfigureAwait(false); }
            catch { lock (_sync) item.Snapshot = previous; throw; }
            lock (_sync) { _order.Remove(item); _historyPrefix = 0; _dirtyProgress.Remove(id); }
            try
            {
                if (await TryCleanupAsync(item).ConfigureAwait(false)) await DeleteHistoryRecordAsync(item).ConfigureAwait(false);
            }
            // The durable removal is already visible, even if auxiliary
            // cleanup or deletion has to retry in the background.
            finally { Changed?.Invoke(this, EventArgs.Empty); }
        }
        finally { _actions.Release(); }
    }
    private void PublishProgress()
    {
        DownloadTaskSnapshot[] changed;
        lock (_sync)
        {
            changed = _dirtyProgress.Where(_work.ContainsKey).Select(id => _work[id].Snapshot).ToArray();
            _dirtyProgress.Clear(); _notificationScheduled = false;
        }
        foreach (var snapshot in changed) NotifyTask(snapshot);
    }
    private void NotifyTask(DownloadTaskSnapshot snapshot)
    {
        foreach (var observer in Delegate.EnumerateInvocationList(TaskChanged))
            try { observer(this, snapshot); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { _logger?.LogWarning("Download observer failed: {Reason}", error.GetType().Name); }
    }
    private static string Staging(DownloadRequest request) => Path.Combine(request.OutputDirectory, ".dropspace-downloads", request.TaskId.ToString("N"), "file.part");

    private void TryHideStaging(string directory)
    {
        try { DownloadStorage.HideStagingDirectory(directory); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { _logger?.LogWarning("Download working-directory visibility could not be updated: {Reason}", error.GetType().Name); }
    }

    public async Task EnqueueAsync(string url, string directory, string? fileName)
    {
        var request = DirectFileRequestFactory.Create(url, directory, fileName);
        await _actions.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            // An uncontended admission can still run on the window thread.
            // Directory probes, collision handling and the durable marker are synchronous.
            var token = _lifetime.Token;
            var reservation = await Task.Run(() => _reservations.ReserveAsync(
                request.TaskId, request.OutputDirectory, request.OutputFileName, token), token).ConfigureAwait(false);
            var item = new Work(new()
            {
                Id = request.TaskId, Request = request, OutputPath = reservation.OutputPath,
                CreatedAt = DateTimeOffset.UtcNow, State = DownloadTaskState.Queued, Stage = DownloadStage.Queued, RunId = 1
            });
            item.Reservation = reservation;
            try { await _persistence.EnqueueCriticalAsync(item.Snapshot).ConfigureAwait(false); }
            catch
            {
                try { await _reservations.ReleaseAsync(reservation).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Admission never started a transfer. Retain a hidden cleanup owner
                    // if both journaling and releasing its marker failed, rather than
                    // leaving a live-process marker with no Work or retry path.
                    item.Snapshot = item.Snapshot with
                    { State = DownloadTaskState.Cancelled, CleanupPending = true, CleanupErrorCode = error.GetType().Name, HistoryRemovalPending = true };
                    lock (_sync) _work.Add(request.TaskId, item);
                    _persistence.EnqueueProgress(item.Snapshot);
                    ScheduleCleanupRetry();
                    _logger?.LogWarning("Download {TaskId} admission cleanup deferred: {Reason}", request.TaskId, error.GetType().Name);
                }
                throw;
            }
            lock (_sync) { _work.Add(request.TaskId, item); _order.Add(item); }
            Start(item, item.Snapshot);
        }
        finally { _actions.Release(); }
        Changed?.Invoke(this, EventArgs.Empty);
    }
    public async Task RestoreAsync(CancellationToken cancellationToken = default, string? defaultOutputDirectory = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        await _actions.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_restored) return;
            var recovered = await _repository.GetAllAsync(token).ConfigureAwait(false);
            RecoveryError = _repository.RecoveryError;
            var directories = new Dictionary<string, bool>(StringComparer.Ordinal);
            bool PrepareDirectory(string root)
            {
                if (directories.TryGetValue(root, out var available)) return available;
                available = Directory.Exists(root);
                directories.Add(root, available);
                if (available) TryHideStaging(root);
                return available;
            }
            if (!string.IsNullOrWhiteSpace(defaultOutputDirectory)) PrepareDirectory(defaultOutputDirectory);
            foreach (var snapshot in recovered)
            {
                token.ThrowIfCancellationRequested();
                var terminal = IsHistory(snapshot.State);
                var settled = snapshot.CreatedAt is not null && snapshot.ActiveConnections == 0 && snapshot.BytesPerSecond == 0 &&
                    snapshot.ErrorCode is null && (terminal || !snapshot.HistoryRemovalPending);
                var item = new Work(settled ? snapshot : snapshot with
                {
                    CreatedAt = snapshot.CreatedAt ?? snapshot.UpdatedAt,
                    ActiveConnections = 0, BytesPerSecond = 0,
                    // Migrate old completed journals that classified cleanup as failure.
                    ErrorCode = terminal ? null : snapshot.ErrorCode,
                    CleanupPending = snapshot.CleanupPending || (terminal && snapshot.ErrorCode is not null),
                    CleanupErrorCode = snapshot.CleanupErrorCode ?? (terminal ? snapshot.ErrorCode : null),
                    HistoryRemovalPending = terminal && snapshot.HistoryRemovalPending,
                });
                lock (_sync)
                {
                    // Admission can finish before background recovery starts. Keep its
                    // run, cancellation and reservation owner, including hidden cleanup
                    // work; a persisted snapshot cannot replace that live ownership.
                    if (_work.ContainsKey(snapshot.Id)) continue;
                    if (!item.Snapshot.HistoryRemovalPending) _order.Add(item);
                    _work.Add(snapshot.Id, item);
                }
                try
                {
                    var available = PrepareDirectory(snapshot.Request.OutputDirectory);
                    if (terminal)
                    {
                        // Do not repeatedly probe two absent paths for every
                        // completed download on a removed or disconnected volume.
                        if (!available && !item.Snapshot.CleanupPending && !item.Snapshot.HistoryRemovalPending)
                        {
                            item.Cleaned = true;
                            continue;
                        }
                        if (await TryCleanupAsync(item).ConfigureAwait(false) && item.Snapshot.HistoryRemovalPending)
                            await DeleteHistoryRecordAsync(item).ConfigureAwait(false);
                        continue;
                    }
                    if (await ReconcileCommittedAsync(item, token).ConfigureAwait(false)) continue;
                    var state = snapshot.State == DownloadTaskState.Failed ? DownloadTaskState.Failed : DownloadTaskState.Paused;
                    // A cold, paused task owns no active connection. Do not
                    // rewrite an already settled journal or move its timestamp.
                    if (state != snapshot.State || snapshot.ActiveConnections != 0 || snapshot.BytesPerSecond != 0 ||
                        snapshot.HistoryRemovalPending)
                        await SetAsync(item, state).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // Reconciliation may be cancelled while hashing a committed file.
                    // This cold item owns no run; remove only its provisional projection
                    // so the next recovery can validate its journal again.
                    lock (_sync)
                    {
                        _work.Remove(snapshot.Id);
                        _order.Remove(item);
                        _historyPrefix = 0;
                        _dirtyProgress.Remove(snapshot.Id);
                    }
                    throw;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    lock (_sync) item.Snapshot = item.Snapshot.State is DownloadTaskState.Completed or DownloadTaskState.Cancelled
                        ? item.Snapshot with { ErrorCode = null, CleanupPending = true, CleanupErrorCode = "Recovery:" + error.GetType().Name }
                        : item.Snapshot with { State = DownloadTaskState.Failed, ErrorCode = "Recovery:" + error.GetType().Name };
                    if (item.Snapshot.CleanupPending) ScheduleCleanupRetry();
                    _logger?.LogWarning("Download {TaskId} recovery deferred: {Reason}", snapshot.Id, error.GetType().Name);
                    // Do not attempt another throwing checkpoint while reporting a failed checkpoint.
                }
            }
            // Directory enumeration order is arbitrary. Include tasks admitted
            // before this recovery pass without replacing their live owners.
            lock (_sync)
            {
                _order.Sort(static (left, right) =>
                {
                    var order = Nullable.Compare(left.Snapshot.CreatedAt, right.Snapshot.CreatedAt);
                    return order != 0 ? order : left.Snapshot.Id.CompareTo(right.Snapshot.Id);
                });
                _historyPrefix = 0;
            }
            // Repository reads can return usable rows together with an enumeration/read
            // error. Preserve those owners, but allow a later restore to recover rows
            // that were temporarily inaccessible instead of treating the read as complete.
            _restored = RecoveryError is null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            RecoveryError = error.GetType().Name;
            _logger?.LogWarning("Download recovery unavailable: {Reason}", RecoveryError);
            _restored = false;
        }
        finally { _actions.Release(); }
        Changed?.Invoke(this, EventArgs.Empty);
    }
    private async Task<bool> ReconcileCommittedAsync(Work item, CancellationToken token)
    {
        var snapshot = item.Snapshot;
        if (snapshot.State is not (DownloadTaskState.Finalizing or DownloadTaskState.Failed) ||
            !File.Exists(snapshot.OutputPath)) return false;
        DownloadStorage.Safe(snapshot.Request.OutputDirectory, snapshot.OutputPath);
        var output = new FileInfo(snapshot.OutputPath);
        if (snapshot.TotalBytes != output.Length) return false;
        if (snapshot.FinalSha256 is { Length: 64 } hash)
        {
            // Only an interrupted publication from an older journal needs a hash.
            await using var file = ReparseSafeFileOpen.OpenRead(snapshot.OutputPath, 1);
            if (!string.Equals(await FileFingerprint.ComputeAsync(file, output.Length, token).ConfigureAwait(false),
                    hash, StringComparison.OrdinalIgnoreCase)) return false;
        }
        else if (snapshot.FinalWriteTimeUtcTicks != output.LastWriteTimeUtc.Ticks ||
                 File.Exists(Staging(snapshot.Request))) return false;
        await SetAsync(item, DownloadTaskState.Completed).ConfigureAwait(false);
        await TryCleanupAsync(item).ConfigureAwait(false);
        return true;
    }
    private async Task<bool> TryCleanupAsync(Work item)
    {
        string? cleanupError = null;
        try
        {
            var snapshot = item.Snapshot;
            // Recovery is a cleanup pass. Do not prepare a new download destination
            // when the user has already removed the output directory.
            var root = snapshot.Request.OutputDirectory;
            var marker = snapshot.OutputPath + ".dropspace-reservation";
            if (item.Reservation is not null || snapshot.CleanupPending || File.Exists(marker))
            {
                marker = ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(root, Path.GetRelativePath(root, marker));
                item.Reservation ??= new(snapshot.Id, snapshot.OutputPath, marker);
                await _reservations.ReleaseAsync(item.Reservation).ConfigureAwait(false);
                item.Reservation = null;
            }
            var staging = Staging(snapshot.Request);
            var directory = Path.GetDirectoryName(staging)!;
            if (Directory.Exists(directory))
            {
                DownloadStorage.Clean(DownloadStorage.Safe(root, staging));
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            cleanupError = error.GetType().Name;
            _logger?.LogWarning("Download {TaskId} cleanup deferred: {Reason}", item.Snapshot.Id, cleanupError);
        }
        DownloadTaskSnapshot next;
        bool changed;
        lock (_sync)
        {
            changed = item.Snapshot.CleanupPending != (cleanupError is not null) || item.Snapshot.CleanupErrorCode != cleanupError || item.Snapshot.ErrorCode is not null;
            if (changed)
                item.Snapshot = item.Snapshot with
                { CleanupPending = cleanupError is not null, CleanupErrorCode = cleanupError, ErrorCode = null, UpdatedAt = DateTimeOffset.UtcNow };
            next = item.Snapshot;
        }
        if (cleanupError is not null) ScheduleCleanupRetry();
        if (changed)
        {
            try { await _persistence.EnqueueCriticalAsync(next).ConfigureAwait(false); }
            catch
            {
                // A failed auxiliary checkpoint is still work to retry, even if all
                // files were cleaned successfully. Do not clear the last retry bit.
                lock (_sync) item.Snapshot = item.Snapshot with
                { CleanupPending = true, CleanupErrorCode = "CleanupCheckpointDeferred", UpdatedAt = DateTimeOffset.UtcNow };
                ScheduleCleanupRetry();
                throw;
            }
            if (!next.HistoryRemovalPending) NotifyTask(next);
        }
        item.Cleaned = cleanupError is null;
        return item.Cleaned;
    }
    private async Task DeleteHistoryRecordAsync(Work item)
    {
        try { await _persistence.DeleteAsync(item.Snapshot.Id).ConfigureAwait(false); }
        catch { ScheduleCleanupRetry(); throw; }
        lock (_sync) { _work.Remove(item.Snapshot.Id); _dirtyProgress.Remove(item.Snapshot.Id); }
    }
    private void ScheduleCleanupRetry()
    {
        if (!_stopping) _cleanupRetry.Change(TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
    }
    private void StartCleanupRetry()
    {
        lock (_sync)
        {
            if (_stopping) return;
            if (!_cleanupRun.IsCompleted) { ScheduleCleanupRetry(); return; }
            _cleanupRun = Task.Run(RetryDeferredCleanupAsync);
        }
    }
    internal async Task RetryDeferredCleanupAsync()
    {
        try
        {
            await _actions.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                if (_stopping) return;
                Work[] pending;
                lock (_sync) pending = _work.Values.Where(item => item.Snapshot.State is DownloadTaskState.Completed or DownloadTaskState.Cancelled &&
                    (item.Snapshot.CleanupPending || item.Snapshot.HistoryRemovalPending)).ToArray();
                foreach (var item in pending)
                {
                    await ObserveRunAsync(item.Run).ConfigureAwait(false);
                    if (await TryCleanupAsync(item).ConfigureAwait(false) && item.Snapshot.HistoryRemovalPending)
                        await DeleteHistoryRecordAsync(item).ConfigureAwait(false);
                }
            }
            finally { _actions.Release(); }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _logger?.LogWarning("Download cleanup retry deferred: {Reason}", error.GetType().Name);
            ScheduleCleanupRetry();
        }
    }
    public async Task PauseAsync(Guid id) => await ControlAsync(id, resume: false, cancel: false).ConfigureAwait(false);
    public async Task ResumeAsync(Guid id) => await ControlAsync(id, resume: true, cancel: false).ConfigureAwait(false);
    public async Task CancelAsync(Guid id) => await ControlAsync(id, resume: false, cancel: true).ConfigureAwait(false);
    private async Task ControlAsync(Guid id, bool resume, bool cancel)
    {
        await _actions.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stopping || !_work.TryGetValue(id, out var item) || item.Snapshot.State is DownloadTaskState.Completed or DownloadTaskState.Cancelled) return;
            if (resume)
            {
                if (item.Snapshot.State is not (DownloadTaskState.Paused or DownloadTaskState.Failed)) return;
                await ObserveRunAsync(item.Run).ConfigureAwait(false);
                if (await ReconcileCommittedAsync(item, _lifetime.Token).ConfigureAwait(false)) return;
                // Do not leave an unstartable Queued row if a full disk or
                // locked journal rejects the new run. Keep Retry available
                // until the same run ID and state can be persisted and started.
                var queued = item.Snapshot with
                {
                    State = DownloadTaskState.Queued, Stage = DownloadStage.Queued, RunId = item.Snapshot.RunId + 1,
                    ErrorCode = null, FinalSha256 = null, ActiveConnections = 0, BytesPerSecond = 0, UpdatedAt = DateTimeOffset.UtcNow,
                };
                await _persistence.EnqueueCriticalAsync(queued).ConfigureAwait(false);
                Start(item, queued);
            }
            else
            {
                await RequestStopAsync(item).ConfigureAwait(false);
                await ObserveRunAsync(item.Run).ConfigureAwait(false);
                if (item.Snapshot.State == DownloadTaskState.Completed) return;
                if (cancel || item.Snapshot.State != DownloadTaskState.Paused)
                    await SetAsync(item, cancel ? DownloadTaskState.Cancelled : DownloadTaskState.Paused).ConfigureAwait(false);
                // Cancellation is terminal once all owned writes stop. Auxiliary deletion
                // failure is retained separately and never starts another transfer.
                if (cancel) await TryCleanupAsync(item).ConfigureAwait(false);
            }
        }
        finally { _actions.Release(); }
    }
    private Task RequestStopAsync(Work item)
    {
        lock (_sync)
        {
            if (item.Stop is not { } stop) return Task.CompletedTask;
            // A second CancelAsync call can return before the first call's callbacks settle.
            return item.StopCallbacks ??= stop.CancelAsync();
        }
    }
    private void Start(Work item, DownloadTaskSnapshot queued)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = stop.Token;
        lock (_sync)
        {
            item.Stop = stop; item.StopCallbacks = null;
            item.Snapshot = queued;
        }
        item.Run = Task.Run(() => RunAsync(item, stop, token));
    }
    private async Task RunAsync(Work item, CancellationTokenSource stop, CancellationToken token)
    {
        try
        {
            // A run waiting for a transfer slot may not publish progress
            // for minutes. Announce it with its cancellation owner in place.
            NotifyTask(item.Snapshot);
            var request = item.Snapshot.Request;
            if (item.Reservation is { } oldReservation && !File.Exists(oldReservation.MarkerPath)) item.Reservation = null;
            item.Reservation ??= await _reservations.ReserveAsync(request.TaskId, request.OutputDirectory, Path.GetFileName(item.Snapshot.OutputPath), token).ConfigureAwait(false);
            // Admission and resume already persisted Queued. Only a collision
            // requiring a new name needs another synchronous journal write.
            if (item.Snapshot.OutputPath != item.Reservation.OutputPath)
            {
                lock (_sync) item.Snapshot = item.Snapshot with { OutputPath = item.Reservation.OutputPath };
                await SetAsync(item, DownloadTaskState.Queued).ConfigureAwait(false);
            }
            var staging = DownloadStorage.Safe(request.OutputDirectory, Staging(request));
            TryHideStaging(request.OutputDirectory);
            var progress = new InlineProgress(value =>
            {
                // Only publication completes a user task. Retain paused progress
                // until the server has confirmed which bytes are reusable.
                var preparing = value.Stage is DownloadStage.Queued or DownloadStage.WaitingConnection or
                    DownloadStage.Probing or DownloadStage.Connecting or DownloadStage.RetryWaiting;
                DownloadTaskSnapshot snapshot;
                lock (_sync)
                {
                    item.Snapshot = snapshot = item.Snapshot with
                    {
                        State = DownloadTaskState.DownloadingFile,
                        DownloadedBytes = preparing ? item.Snapshot.DownloadedBytes : value.DownloadedBytes,
                        TotalBytes = preparing ? item.Snapshot.TotalBytes : value.TotalBytes, BytesPerSecond = value.BytesPerSecond,
                        ActiveConnections = value.ActiveConnections, Stage = value.Stage, UpdatedAt = DateTimeOffset.UtcNow
                    };
                }
                _persistence.EnqueueProgress(snapshot);
                lock (_sync)
                {
                    _dirtyProgress.Add(snapshot.Id);
                    if (!_notificationScheduled)
                    { _notificationScheduled = true; _progressNotification.Change(200, Timeout.Infinite); }
                }
            });
            // A pause or a rename failure after the last write can leave a
            // complete staged file. Retry just publication in that case.
            var file = new FileInfo(staging);
            if (item.Snapshot.FinalWriteTimeUtcTicks is not { } saved || !file.Exists ||
                saved != file.LastWriteTimeUtc.Ticks || file.Length != item.Snapshot.TotalBytes)
            {
                if (item.Snapshot.FinalWriteTimeUtcTicks is not null)
                {
                    // A changed completed file is not a resumable prefix. Its
                    // former validator describes the original bytes only.
                    File.Delete(DownloadStorage.Safe(request.OutputDirectory, staging + ".resume.json"));
                    DownloadStorage.ClearRanges(staging);
                }
                lock (_sync) item.Snapshot = item.Snapshot with { FinalWriteTimeUtcTicks = null };
                var downloaded = await _engine.DownloadUserFileAsync(new Uri(request.Url), staging, progress, token).ConfigureAwait(false);
                file.Refresh();
                if (file.Length != downloaded) throw new InvalidDataException("Download size changed before publication.");
            }
            var length = file.Length;
            // A same-volume rename preserves last-write time and consumes staging.
            // Record both size and timestamp with the actual collision-free name.
            lock (_sync) item.Snapshot = item.Snapshot with
            {
                State = DownloadTaskState.Finalizing, Stage = DownloadStage.Publishing,
                DownloadedBytes = length, TotalBytes = length, FinalWriteTimeUtcTicks = file.LastWriteTimeUtc.Ticks,
                ActiveConnections = 0, BytesPerSecond = 0, UpdatedAt = DateTimeOffset.UtcNow
            };
            item.Reservation = await _reservations.CommitTrackedAsync(item.Reservation, staging, async reservation =>
            {
                lock (_sync)
                {
                    item.Reservation = reservation;
                    item.Snapshot = item.Snapshot with { OutputPath = reservation.OutputPath };
                }
                await _persistence.EnqueueCriticalAsync(item.Snapshot).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                ReparseSafePathPolicy.ResolveExistingContainedPath(request.OutputDirectory, staging);
                file.Refresh();
                if (!file.Exists || file.Length != length || file.LastWriteTimeUtc.Ticks != item.Snapshot.FinalWriteTimeUtcTicks)
                    throw new InvalidDataException("Download changed during publication.");
            }, token).ConfigureAwait(false);
            lock (_sync) item.Snapshot = item.Snapshot with
            { ErrorCode = null, CleanupPending = item.Reservation.CleanupPending,
                CleanupErrorCode = item.Reservation.CleanupPending ? "MarkerCleanupDeferred" : null };
            await SetAsync(item, DownloadTaskState.Completed).ConfigureAwait(false);
            await TryCleanupAsync(item).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { await SetAsync(item, DownloadTaskState.Paused).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (item.Snapshot.State != DownloadTaskState.Completed)
            {
                lock (_sync) item.Snapshot = item.Snapshot with { ErrorCode = error.GetType().Name };
                await SetAsync(item, DownloadTaskState.Failed).ConfigureAwait(false);
            }
            else
            {
                lock (_sync) item.Snapshot = item.Snapshot with
                { ErrorCode = null, CleanupPending = true, CleanupErrorCode = error.GetType().Name, UpdatedAt = DateTimeOffset.UtcNow };
                ScheduleCleanupRetry();
                _persistence.EnqueueProgress(item.Snapshot);
                _logger?.LogWarning("Completed download {TaskId} checkpoint or cleanup deferred: {Reason}", item.Snapshot.Id, error.GetType().Name);
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            Task callbacks, parentCallbacks;
            lock (_sync)
            {
                // History owns snapshots; only this run owns its cancellation source.
                item.Stop = null;
                callbacks = item.StopCallbacks ?? Task.CompletedTask;
                item.StopCallbacks = null;
                parentCallbacks = _lifetimeCallbacks ?? Task.CompletedTask;
            }
            try
            {
                // ControlAsync and ShutdownAsync own and surface cancellation errors.
                // Retirement waits for the same callbacks without poisoning a later Retry.
                await callbacks.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await parentCallbacks.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                // If parent cancellation began after the snapshot, linked disposal
                // waits for its registration. Never do this under the progress lock.
                stop.Dispose();
            }
        }
    }
    private async Task SetAsync(Work item, DownloadTaskState state)
    {
        DownloadTaskSnapshot snapshot;
        lock (_sync) item.Snapshot = snapshot = item.Snapshot with { State = state, ActiveConnections = 0, BytesPerSecond = 0,
            Stage = state == DownloadTaskState.Completed ? DownloadStage.Completed : item.Snapshot.Stage,
            ErrorCode = state is DownloadTaskState.Completed or DownloadTaskState.Cancelled ? null : item.Snapshot.ErrorCode, UpdatedAt = DateTimeOffset.UtcNow };
        try
        {
            await _persistence.EnqueueCriticalAsync(snapshot).ConfigureAwait(false);
        }
        finally
        {
            // The file is already available. A slow recent-items database
            // must not hold the progress panel at the previous sample.
            NotifyTask(snapshot);
            if (state == DownloadTaskState.Completed && _recent is not null)
            {
                // This manager is exclusively ordinary user file downloads. Models, updates,
                // runtimes and module packages use the shared transfer engine directly.
                try { await _recent.RegisterOutputAsync(snapshot.OutputPath, "Download").ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { _logger?.LogWarning(error, "Completed download could not enter recent materials."); }
            }
        }
    }
    private static async Task ObserveRunAsync(Task run)
    {
        // A failed checkpoint (for example a full disk) must not permanently poison Retry.
        // RunAsync already projects failure; observation still waits for all owned writes.
        try { await run.ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    public async Task ShutdownAsync()
    {
        Task callbacks;
        // Publish the first cancellation task before any callback can retire a run.
        lock (_sync) callbacks = _lifetimeCallbacks ??= _lifetime.CancelAsync();
        try { await callbacks.ConfigureAwait(false); }
        finally { await ShutdownCoreAsync().ConfigureAwait(false); }
    }
    private async Task ShutdownCoreAsync()
    {
        await _actions.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stopping) return;
            _stopping = true;
            _cleanupRetry.Change(Timeout.Infinite, Timeout.Infinite);
            // A successful cleanup already released the marker and staging
            // directory. Keep unfinished runs and deferred deletions in the drain.
            var pending = _work.Values.Where(item => !item.Run.IsCompletedSuccessfully || item.Reservation is not null ||
                item.Snapshot.HistoryRemovalPending || item.Snapshot.CleanupPending ||
                !item.Cleaned && IsHistory(item.Snapshot.State)).ToArray();
            try
            {
                foreach (var item in pending) await RequestStopAsync(item).ConfigureAwait(false);
            }
            finally
            {
                await Task.WhenAll(pending.Select(w => ObserveRunAsync(w.Run))).ConfigureAwait(false);
                foreach (var item in pending)
                {
                    try
                    {
                        if (item.Snapshot.State is DownloadTaskState.Completed or DownloadTaskState.Cancelled)
                        {
                            if (await TryCleanupAsync(item).ConfigureAwait(false) && item.Snapshot.HistoryRemovalPending)
                                await DeleteHistoryRecordAsync(item).ConfigureAwait(false);
                        }
                        else if (item.Reservation is { } reservation)
                        {
                            // Unfinished transfers keep their parts; only release their marker.
                            await _reservations.ReleaseAsync(reservation).ConfigureAwait(false);
                            item.Reservation = null;
                        }
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                    { _logger?.LogWarning("Download {TaskId} shutdown cleanup deferred: {Reason}", item.Snapshot.Id, error.GetType().Name); }
                }
                // Cleanup checkpoints and hidden removal records must settle before closing
                // the journal writer. Marker failures must not prevent network shutdown.
                await _persistence.DrainAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
        }
        finally { _actions.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        try { await ShutdownAsync().ConfigureAwait(false); }
        finally
        {
            _disposed = true;
            await _cleanupRetry.DisposeAsync().ConfigureAwait(false);
            await _cleanupRun.ConfigureAwait(false);
            await _progressNotification.DisposeAsync().ConfigureAwait(false);
            await _persistence.DisposeAsync().ConfigureAwait(false); _reservations.Dispose(); _lifetime.Dispose();
        }
    }
    private sealed class TaskView(DownloadManager owner) : IReadOnlyList<DownloadTaskSnapshot>
    {
        public int Count { get { lock (owner._sync) return owner._order.Count; } }
        public DownloadTaskSnapshot this[int index] { get { lock (owner._sync) return owner._order[index].Snapshot; } }
        public IEnumerator<DownloadTaskSnapshot> GetEnumerator()
        {
            for (var index = 0; ; index++)
            {
                DownloadTaskSnapshot snapshot;
                lock (owner._sync)
                { if (index >= owner._order.Count) yield break; snapshot = owner._order[index].Snapshot; }
                yield return snapshot;
            }
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    private sealed class Work(DownloadTaskSnapshot snapshot)
    {
        public DownloadTaskSnapshot Snapshot = snapshot;
        public bool Cleaned;
        public OutputReservation? Reservation;
        public CancellationTokenSource? Stop;
        public Task? StopCallbacks;
        public Task Run = Task.CompletedTask;
    }
    internal sealed class InlineProgress(Action<TrackProgress> report) : IProgress<TrackProgress>
    { public void Report(TrackProgress value) => report(value); }
}
