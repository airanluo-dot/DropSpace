using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DropSpace.App.Services;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Actions;
using DropSpace.Core.Collections;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;
using DropSpace.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;

namespace DropSpace.App.ViewModels;

public sealed class OverlayViewModel : ObservableObject, IDisposable, IAsyncDisposable
{
    private long _dragGeneration;
    private readonly MainViewModel _mainViewModel;
    private readonly OverlayStateMachine _stateMachine;
    private readonly DispatcherQueue _dispatcher;
    private readonly IAppStringLocalizer _strings;
    private readonly ILogger<OverlayViewModel> _logger;
    private readonly SerializedProjectionRefreshCoordinator<IReadOnlyList<ItemCardViewModel>> _projectionRefresh;
    private OverlaySnapshot _snapshot;
    private AppSettings? _pendingSettings;
    private string? _activeMonitorId;
    private string? _shellAcknowledgement;
    private CancellationTokenSource? _shellAcknowledgementCancellation;
    private bool _disposed;

    public OverlayViewModel(
        MainViewModel mainViewModel,
        OverlayStateMachine stateMachine,
        DispatcherQueue dispatcher,
        IAppStringLocalizer strings,
        ILogger<OverlayViewModel> logger)
    {
        _mainViewModel = mainViewModel;
        _stateMachine = stateMachine;
        _dispatcher = dispatcher;
        _strings = strings;
        _logger = logger;
        _snapshot = stateMachine.Snapshot;
        _projectionRefresh = new SerializedProjectionRefreshCoordinator<IReadOnlyList<ItemCardViewModel>>(
            cancellationToken => _mainViewModel.GetRecentSpaceItemsAsync(5, cancellationToken),
            ApplyRecentItemsAsync);
        _mainViewModel.UiSettingsPreflightAsync = ApplyUiSettingsAsync;
    }

    public event EventHandler<OverlaySnapshot>? SnapshotChanged;

    public ObservableCollection<ItemCardViewModel> RecentItems { get; } = [];

    // Do not present an empty list before the first successful projection.
    private bool _isSpaceEmpty;
    public bool IsSpaceEmpty
    {
        get => _isSpaceEmpty;
        private set => SetProperty(ref _isSpaceEmpty, value);
    }
    public string EmptySpaceHint => _strings.Get("EmptySpaceTitle");

    private bool _showReadyPrompt;
    public OverlaySnapshot Snapshot
    {
        get => _snapshot;
        private set
        {
            // The drag layer stays visible briefly after a drop or cancellation.
            // Do not replace its outgoing text with the next approach prompt.
            if (value.State is OverlayState.DragApproaching or OverlayState.DragReady)
                _showReadyPrompt = value.State == OverlayState.DragReady;
            if (SetProperty(ref _snapshot, value))
            {
                OnPropertyChanged(nameof(IsDragPromptVisible));
                OnPropertyChanged(nameof(IsCompactVisible));
                OnPropertyChanged(nameof(IsExpandedVisible));
                OnPropertyChanged(nameof(CompactTitle));
                OnPropertyChanged(nameof(CompactFileTitle));
                OnPropertyChanged(nameof(DragTitle));
                OnPropertyChanged(nameof(DragSubtitle));
                OnPropertyChanged(nameof(IsExpandedDropTargetActive));
            }
        }
    }

    public string? ActiveMonitorId
    {
        get => _activeMonitorId;
        private set => SetProperty(ref _activeMonitorId, value);
    }

    public OverlayMonitorPreference MonitorPreference =>
        (_pendingSettings ?? _mainViewModel.Settings).OverlayMonitor;

    public IslandContentPriority ContentPriority =>
        (_pendingSettings ?? _mainViewModel.Settings).IslandContentPriority;

    public OverlayMotionPreference MotionPreference =>
        (_pendingSettings ?? _mainViewModel.Settings).OverlayMotion;

    public FileDragWakeMode FileDragWakeMode =>
        (_pendingSettings ?? _mainViewModel.Settings).FileDragWakeMode;

    public OverlayPlacementMode PlacementMode =>
        (_pendingSettings ?? _mainViewModel.Settings).OverlayPlacementMode;

    public string QuickPanelHotkey =>
        (_pendingSettings ?? _mainViewModel.Settings).QuickPanelHotkey;

    public IReadOnlyList<string> SmartDragExcludedProcesses =>
        (_pendingSettings ?? _mainViewModel.Settings).SmartDragExcludedProcesses;

    public OverlayMonitorPlacement GetOverlayPlacement(string monitorId) =>
        _mainViewModel.GetOverlayPlacement(monitorId, _pendingSettings);

    internal OverlayMonitorPlacement GetOverlayPlacement(MonitorDescriptor monitor) =>
        _mainViewModel.GetOverlayPlacement(monitor, _pendingSettings);

    public bool IsDragPromptVisible => Snapshot.State is OverlayState.DragApproaching or OverlayState.DragReady;

    public bool IsCompactVisible => Snapshot.State == OverlayState.Compact;

    public bool IsExpandedVisible => Snapshot.State == OverlayState.Expanded;

    public bool IsExpandedDropTargetActive => Snapshot.ExpandedDropActive;

    public string CompactFileTitle => _shellAcknowledgement ?? (Snapshot.TemporaryItemCount switch
    {
        1 when RecentItems.FirstOrDefault() is { } item => item.Title,
        > 1 => _strings.Format("OverlayItemCount", Snapshot.TemporaryItemCount),
        _ => string.Empty,
    });

    public string CompactTitle => _shellAcknowledgement ?? (Snapshot.TemporaryItemCount switch
    {
        0 => _strings.Get("OverlayTitle"),
        1 when RecentItems.FirstOrDefault() is { } item => item.Title,
        1 => _strings.Format("ItemCountOne", 1),
        _ => _strings.Format("OverlayItemCount", Snapshot.TemporaryItemCount),
    });

    public string DragTitle => _showReadyPrompt
        ? _strings.Get("OverlayDropTitle")
        : FileDragWakeMode == DropSpace.Core.Models.FileDragWakeMode.ClassicTopEdge
            ? _strings.Get("OverlayClassicDragTitle")
            : _strings.Get("OverlaySmartDragTitle");

    public string DragSubtitle => _showReadyPrompt
        ? _strings.Get("OverlayDropSubtitle")
        : _strings.Get("OverlayDragSubtitle");

    public async Task InitializeAsync(string initialMonitorId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(initialMonitorId);
        _appliedSettings = _mainViewModel.Settings;
        ActiveMonitorId = initialMonitorId;
        _mainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        _mainViewModel.SpaceProjectionChanged += OnSpaceProjectionChanged;
        _stateMachine.Changed += OnStateChanged;
        _stateMachine.Restore(_mainViewModel.SpaceItemCount);
        await RefreshRecentItemsAsync(cancellationToken);
    }

    public void BeginDragApproach(string monitorId)
    {
        ++_dragGeneration;
        ActiveMonitorId = monitorId;
        _stateMachine.BeginDragApproach();
    }

    public void BeginVisibleDragApproach(string monitorId)
    {
        ++_dragGeneration;
        ActiveMonitorId = monitorId;
        _stateMachine.BeginVisibleDrag();
    }

    public void SetActiveMonitor(string monitorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(monitorId);
        ActiveMonitorId = monitorId;
    }

    public void SetDragReady(bool ready) => _stateMachine.SetDragReady(ready);

    public void CancelDrag() { ++_dragGeneration; _stateMachine.CancelDrag(); }

    public async Task<int> CompleteDropAsync(
        string monitorId,
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default, Func<bool>? isCurrent = null)
    {
        var generation = _dragGeneration;
        var outer = isCurrent;
        isCurrent = () => !_disposed && generation == _dragGeneration && (outer?.Invoke() ?? true);
        if (isCurrent()) ActiveMonitorId = monitorId;
        var accepted = await _mainViewModel.AddPathsAsync(paths, cancellationToken);
        await RefreshRecentItemsAsync(cancellationToken);
        if (isCurrent?.Invoke() ?? true) _stateMachine.CompleteDrop(_mainViewModel.SpaceItemCount);
        return accepted;
    }

    public async Task<int> CompleteVisibleDropAsync(
        string monitorId,
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default, Func<bool>? isCurrent = null)
    {
        var generation = _dragGeneration;
        var outer = isCurrent;
        isCurrent = () => !_disposed && generation == _dragGeneration && (outer?.Invoke() ?? true);
        if (isCurrent()) ActiveMonitorId = monitorId;
        var accepted = await _mainViewModel.AddPathsAsync(paths, cancellationToken);
        await RefreshRecentItemsAsync(cancellationToken);
        if (isCurrent?.Invoke() ?? true) _stateMachine.CompleteVisibleDrop(_mainViewModel.SpaceItemCount);
        return accepted;
    }

    public async Task<int> CompleteOwnedDropAsync(
        string monitorId,
        IEnumerable<string> paths,
        StagingLease lease,
        bool visibleTarget,
        CancellationToken cancellationToken = default, Func<bool>? isCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var generation = _dragGeneration;
        var outer = isCurrent;
        isCurrent = () => !_disposed && generation == _dragGeneration && (outer?.Invoke() ?? true);
        if (isCurrent()) ActiveMonitorId = monitorId;
        var accepted = await _mainViewModel.AddOwnedPathsBatchAsync(
            paths,
            null,
            "ole-virtual-file-drop",
            2L * 1024 * 1024 * 1024,
            cancellationToken,
            lease);
        await RefreshRecentItemsAsync(cancellationToken);
        if (visibleTarget)
        {
            if (isCurrent?.Invoke() ?? true) _stateMachine.CompleteVisibleDrop(_mainViewModel.SpaceItemCount);
        }
        else
        {
            if (isCurrent?.Invoke() ?? true) _stateMachine.CompleteDrop(_mainViewModel.SpaceItemCount);
        }
        return accepted;
    }

    public async Task CompleteVisibleTextDropAsync(
        string monitorId,
        string text,
        CancellationToken cancellationToken = default, Func<bool>? isCurrent = null)
    {
        var generation = _dragGeneration;
        if (isCurrent?.Invoke() ?? true) ActiveMonitorId = monitorId;
        await _mainViewModel.AddTextToSpaceAsync(text, "overlay-text-url-drop", cancellationToken: cancellationToken);
        await RefreshRecentItemsAsync(cancellationToken);
        if (!_disposed && generation == _dragGeneration && (isCurrent?.Invoke() ?? true)) _stateMachine.CompleteVisibleDrop(_mainViewModel.SpaceItemCount);
    }

    public async Task ExpandAsync(CancellationToken cancellationToken = default)
    {
        _stateMachine.OpenQuickPanel();
        await RefreshRecentItemsAsync(cancellationToken);
    }

    public void Collapse() => _stateMachine.Collapse();

    public void CompleteDismissal() => _stateMachine.CompleteDismissal();

    private AppSettings? _appliedSettings;

    private Task ApplyUiSettingsAsync(AppSettings candidate, CancellationToken cancellationToken)
    {
        candidate.Validate();
        return _dispatcher.HasThreadAccess
            ? ApplyUiSettingsOnDispatcherAsync(candidate, cancellationToken)
            : _dispatcher.EnqueueAsync(() => ApplyUiSettingsOnDispatcherAsync(candidate, cancellationToken));
    }

    private Task ApplyUiSettingsOnDispatcherAsync(
        AppSettings candidate,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previous = _pendingSettings ?? _appliedSettings ?? _mainViewModel.Settings;
        _pendingSettings = candidate;
        _appliedSettings = candidate;
        NotifySettingsChanges(previous, candidate);
        return Task.CompletedTask;
    }

    internal Task<string?> ReadDragTextAsync(DropItem snapshot) => _mainViewModel.ReadDragTextAsync(snapshot);

    public async Task OpenAsync(ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        await _mainViewModel.OpenAsync(card, cancellationToken);
    }

    public async Task TogglePinAsync(ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        await _mainViewModel.TogglePinAsync(card, cancellationToken);
        await RefreshRecentItemsAsync(cancellationToken);
    }

    public async Task RemoveAsync(ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        await _mainViewModel.RemoveAsync(card, cancellationToken);
        await RefreshRecentItemsAsync(cancellationToken);
    }

    public Task<ItemActionResult> ExecuteQuickActionAsync(
        QuickActionButtonViewModel quickAction,
        CancellationToken cancellationToken = default) =>
        _mainViewModel.ExecuteQuickActionAsync(quickAction.Card, quickAction.ActionId, cancellationToken);

    public Task<ItemActionResult> ExecuteQuickActionAsync(
        QuickActionButtonViewModel quickAction,
        ItemActionContext context,
        CancellationToken cancellationToken = default) =>
        _mainViewModel.ExecuteQuickActionAsync(quickAction.Card, quickAction.ActionId, context, cancellationToken);

    public async Task ShowShellIntakeAcknowledgementAsync(
        int acceptedCount,
        CancellationToken cancellationToken = default)
    {
        if (acceptedCount <= 0)
        {
            return;
        }

        var message = acceptedCount == 1
            ? _strings.Get("ShellIntakeAdded")
            : _strings.Format("ShellIntakeAddedCount", acceptedCount);
        using var acknowledgementCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        async Task DispatchAsync(Func<Task> action)
        {
            if (_dispatcher.HasThreadAccess)
            {
                await action().ConfigureAwait(false);
            }
            else
            {
                await _dispatcher.EnqueueAsync(action).ConfigureAwait(false);
            }
        }

        try
        {
            await DispatchAsync(() =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                _shellAcknowledgementCancellation?.Cancel();
                _shellAcknowledgementCancellation = acknowledgementCancellation;
                _shellAcknowledgement = message;
                OnPropertyChanged(nameof(CompactTitle));
                OnPropertyChanged(nameof(CompactFileTitle));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2), acknowledgementCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A newer shell invocation replaced this acknowledgement.
        }
        finally
        {
            // Clear the owning field before the using scope disposes its cancellation
            // source, including caller cancellation. A replacement owns its own message.
            if (ReferenceEquals(_shellAcknowledgementCancellation, acknowledgementCancellation))
            {
                await DispatchAsync(() =>
                {
                    if (ReferenceEquals(_shellAcknowledgementCancellation, acknowledgementCancellation))
                    {
                        _shellAcknowledgement = null;
                        _shellAcknowledgementCancellation = null;
                        if (!_disposed)
                        {
                            OnPropertyChanged(nameof(CompactTitle));
                            OnPropertyChanged(nameof(CompactFileTitle));
                        }
                    }

                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }
        }
    }

    public async Task RefreshRecentItemsAsync(CancellationToken cancellationToken = default)
    {
        await _projectionRefresh.RequestAsync(_mainViewModel.SpaceRevision, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _projectionRefresh.DisposeAsync();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _mainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
        _mainViewModel.SpaceProjectionChanged -= OnSpaceProjectionChanged;
        _stateMachine.Changed -= OnStateChanged;
        if (_mainViewModel.UiSettingsPreflightAsync == ApplyUiSettingsAsync)
        {
            _mainViewModel.UiSettingsPreflightAsync = null;
        }

        _projectionRefresh.Dispose();
        _shellAcknowledgementCancellation?.Cancel();
        _shellAcknowledgementCancellation = null;
        _disposed = true;
    }

    private Task ApplyRecentItemsAsync(
        IReadOnlyList<ItemCardViewModel> items,
        long revision,
        CancellationToken cancellationToken)
    {
        return _dispatcher.HasThreadAccess
            ? ApplyOnDispatcherAsync()
            : _dispatcher.EnqueueAsync(ApplyOnDispatcherAsync);

        Task ApplyOnDispatcherAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var index = RecentItems.Count - 1; index >= 0; index--)
                if (RecentItems[index].IsPresentationRetired) RecentItems.RemoveAt(index);
            ProjectionCollection.SynchronizeById(
                RecentItems,
                items,
                static item => item.Id,
                (existing, incoming) =>
                {
                    if (existing.TryMergePresentation(incoming))
                        _mainViewModel.RefreshPrimaryQuickActions(existing);
                });
            IsSpaceEmpty = RecentItems.Count == 0;
            _stateMachine.SetTemporaryItemCount(_mainViewModel.SpaceItemCount);
            OnPropertyChanged(nameof(CompactTitle));
            OnPropertyChanged(nameof(CompactFileTitle));
            _logger.LogInformation(
                "Overlay projection applied serialized Temporary Space revision {Revision}, item count {ItemCount}, recent count {RecentCount}.",
                revision,
                _mainViewModel.SpaceItemCount,
                RecentItems.Count);
            return Task.CompletedTask;
        }
    }

    private void OnSpaceProjectionChanged(object? sender, SpaceProjectionChangedEventArgs args)
    {
        _ = ObserveProjectionRefreshAsync(_projectionRefresh.RequestAsync(args.Revision), args.Revision);
    }

    private async Task ObserveProjectionRefreshAsync(Task refresh, long revision)
    {
        try
        {
            await refresh;
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Serialized Overlay projection refresh failed for revision {Revision}.", revision);
        }
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => OnMainViewModelPropertyChanged(sender, args));
            return;
        }

        if (args.PropertyName == nameof(MainViewModel.SpaceItemCount))
        {
            // SpaceProjectionChanged owns data refresh and state-count publication. Keeping the
            // property notification passive prevents the old duplicate Clear/Add reentrancy.
            return;
        }
        else if (args.PropertyName == nameof(MainViewModel.Settings))
        {
            var previous = _pendingSettings ?? _appliedSettings;
            _pendingSettings = null;
            _appliedSettings = _mainViewModel.Settings;
            // The preflight already applied this snapshot. Do not repeat native work
            // for every settings notification (including update-check timestamps).
            if (previous is not null) NotifySettingsChanges(previous, _mainViewModel.Settings);
        }
    }

    private void NotifySettingsChanges(AppSettings previous, AppSettings next)
    {
        if (previous.Language != next.Language)
        {
            foreach (var card in RecentItems) card.RefreshLanguage();
            OnPropertyChanged(string.Empty);
        }
        if (previous.IslandContentPriority != next.IslandContentPriority) OnPropertyChanged(nameof(ContentPriority));
        if (previous.OverlayMonitor != next.OverlayMonitor) OnPropertyChanged(nameof(MonitorPreference));
        if (previous.OverlayMotion != next.OverlayMotion) OnPropertyChanged(nameof(MotionPreference));
        if (previous.FileDragWakeMode != next.FileDragWakeMode) OnPropertyChanged(nameof(FileDragWakeMode));
        if (previous.OverlayPlacementMode != next.OverlayPlacementMode ||
            !previous.OverlayPlacements.OrderBy(pair => pair.Key).SequenceEqual(next.OverlayPlacements.OrderBy(pair => pair.Key)))
            OnPropertyChanged(nameof(PlacementMode));
        if (previous.QuickPanelHotkey != next.QuickPanelHotkey) OnPropertyChanged(nameof(QuickPanelHotkey));
        if (!previous.SmartDragExcludedProcesses.SequenceEqual(next.SmartDragExcludedProcesses))
            OnPropertyChanged(nameof(SmartDragExcludedProcesses));
    }

    private void OnStateChanged(object? sender, OverlaySnapshot snapshot)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => OnStateChanged(sender, snapshot));
            return;
        }

        Snapshot = snapshot;
        SnapshotChanged?.Invoke(this, snapshot);
    }
}
