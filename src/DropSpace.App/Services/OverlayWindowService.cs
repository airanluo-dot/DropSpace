using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DropSpace.App.ViewModels;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Compatibility;
using DropSpace.Core.DragDrop;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;
using DropSpace.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;

namespace DropSpace.App.Services;

public sealed class OverlayWindowService : IDisposable
{
    private readonly OverlayViewModel _viewModel;
    private readonly IAppStringLocalizer _strings;
    private readonly MainViewModel _mainViewModel;
    private readonly QuickActionDialogService _quickActionDialog;
    private readonly MonitorLayoutService _monitorLayout;
    private readonly IWindowsCapabilityService _capabilities;
    private readonly ForegroundWindowMonitor _foregroundWindowMonitor;
    private readonly OverlayStateMachine _stateMachine;
    private readonly DropSpace.Core.Island.IslandExperienceCoordinator _experience;
    private readonly MediaViewModel _mediaViewModel;
    private readonly Media.MusicWindowService _musicWindow;
    private readonly WidgetViewModel _widgetViewModel;
    private readonly ClipboardIslandViewModel _clipboardViewModel;
    private readonly IslandRetrievalViewModel _retrievalViewModel;
    private readonly SystemActivityViewModel _systemActivityViewModel;
    private readonly Dlc.FeatureModuleRuntime? _modules;
    private int _moduleRefreshQueued;
    private readonly OleDragDropService _dragDropService;
    private readonly DragSessionDetector _dragSessionDetector;
    private readonly GlobalQuickPanelHotkeyService _quickPanelHotkey;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _fullscreenRefreshTimer;
    private readonly DispatcherQueueTimer _experienceExpiry;
    private long _expiryGeneration;
    private DateTimeOffset? _expiryDeadline;
    private bool _applyingSnapshot;
    private bool _updatingFiles;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<OverlayWindowService> _logger;
    private readonly CrashDiagnosticsService _crashDiagnostics;
    private readonly SystemVisualPreferenceService _visualPreferences;
    private readonly List<OverlayWindow> _windows = [];
    private readonly List<DragActivationHost> _activationHosts = [];
    private DisplayTopologyWatcher? _displayTopologyWatcher;
    internal DisplayTopologyWatcher? DisplayEvents => _displayTopologyWatcher;
    private MonitorDescriptor? _primaryMonitor;
    private IReadOnlyList<MonitorDescriptor> _surfaceMonitors = [];
    private AppLanguagePreference _displayLanguage;
    private Action? _openMainWindow;
    private DragTargetOwner _activeDragOwner;
    private long _activeSmartSessionId;
    private long _dragGeneration;
    private DragScreenPoint _activeSmartSessionPoint;
    private FileDragWakeMode? _configuredWakeMode;
    private OverlayWindow? _placementEditingWindow;
    private OverlayWindow? _taskbarProbeWindow;
    private bool _taskbarProbePending;
    private bool _lastShellPopup;
    private long _taskbarProbeGeneration;
    private long _nextTaskbarProbe;
    private long _firstTaskbarLayoutDeadline;
    private (OverlayWindow Window, bool ShowHistory, nint ReturnWindow, long Generation)? _pendingTaskbarQuickPanel;
    private bool _topologyRefreshPending;
    private bool _disposed;
    private bool _rebuildingSurfaces;

    public OverlayWindowService(
        OverlayViewModel viewModel,
        IAppStringLocalizer strings,
        MainViewModel mainViewModel,
        QuickActionDialogService quickActionDialog,
        MonitorLayoutService monitorLayout,
        IWindowsCapabilityService capabilities,
        ForegroundWindowMonitor foregroundWindowMonitor,
        OverlayStateMachine stateMachine,
        OleDragDropService dragDropService,
        DragSessionDetector dragSessionDetector,
        GlobalQuickPanelHotkeyService quickPanelHotkey,
        DispatcherQueue dispatcher,
        ILoggerFactory loggerFactory,
        CrashDiagnosticsService crashDiagnostics,
        SystemVisualPreferenceService visualPreferences,
        DropSpace.Core.Island.IslandExperienceCoordinator experience,
        MediaViewModel mediaViewModel,
        WidgetViewModel widgetViewModel,
        ClipboardIslandViewModel clipboardViewModel,
        SystemActivityViewModel systemActivityViewModel,
        IslandRetrievalViewModel retrievalViewModel,
        Media.MusicWindowService musicWindow,
        Dlc.FeatureModuleRuntime? modules = null)
    {
        _viewModel = viewModel;
        _strings = strings;
        _mainViewModel = mainViewModel;
        _systemActivityViewModel = systemActivityViewModel;
        _modules = modules;
        _displayLanguage = mainViewModel.Language;
        _quickActionDialog = quickActionDialog;
        _monitorLayout = monitorLayout;
        _capabilities = capabilities;
        _foregroundWindowMonitor = foregroundWindowMonitor;
        _stateMachine = stateMachine;
        _dragDropService = dragDropService;
        _dragSessionDetector = dragSessionDetector;
        _quickPanelHotkey = quickPanelHotkey;
        _dispatcher = dispatcher;
        _experienceExpiry = dispatcher.CreateTimer(); _experienceExpiry.IsRepeating = false;
        _experienceExpiry.Tick += OnExperienceDeadline;
        _fullscreenRefreshTimer = dispatcher.CreateTimer();
        _fullscreenRefreshTimer.Interval = TimeSpan.FromMilliseconds(500);
        _fullscreenRefreshTimer.IsRepeating = true;
        _fullscreenRefreshTimer.Tick += OnFullscreenRefreshTick;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<OverlayWindowService>();
        _crashDiagnostics = crashDiagnostics;
        _visualPreferences = visualPreferences;
        _experience = experience; _mediaViewModel = mediaViewModel;
        _widgetViewModel = widgetViewModel;
        _clipboardViewModel = clipboardViewModel;
        _retrievalViewModel = retrievalViewModel;
        _musicWindow = musicWindow;
    }

    public async Task InitializeAsync(Action openMainWindow, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(openMainWindow);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_windows.Count > 0)
        {
            return;
        }

        _openMainWindow = openMainWindow;
        _experience.UpdateContentPriority(_viewModel.ContentPriority);
        // MediaExperience initializes after this service. A cold resident island must
        // use its saved layout before the very first file or media snapshot can show it.
        if (_mainViewModel.Settings.IslandAppearance.TaskbarLeft &&
            WindowsCompatibilityPolicy.IsWindows11OrLater(_capabilities.Snapshot.OperatingSystem.Build))
            _mediaViewModel.Settings = _mainViewModel.Settings;
        CreateMonitorSurfaces();
        var primaryMonitor = _primaryMonitor
            ?? throw new InvalidOperationException("No primary monitor was available after creating overlay surfaces.");

        _viewModel.SnapshotChanged += OnSnapshotChanged;
        _experience.Changed += OnExperienceChanged;
        if (_modules is not null) _modules.Changed += OnFeatureModulesChanged;
        _mediaViewModel.PropertyChanged += OnMediaSettingsChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _mainViewModel.OverlayPlacementEditRequested += OnOverlayPlacementEditRequested;
        _mainViewModel.ReleaseHistoryRequested += OnReleaseHistoryRequested;
        _mainViewModel.PropertyChanged += OnMainSettingsChanged;
        _foregroundWindowMonitor.ForegroundChanged += OnForegroundChanged;
        _foregroundWindowMonitor.Start();
        await _viewModel.InitializeAsync(primaryMonitor.Id, cancellationToken);
        _displayTopologyWatcher = new DisplayTopologyWatcher(_loggerFactory.CreateLogger<DisplayTopologyWatcher>());
        _displayTopologyWatcher.Changed += OnDisplayTopologyChanged;
        _dragSessionDetector.CandidateStarted += OnSmartDragCandidateStarted;
        _dragSessionDetector.VerifiedFileDragStarted += OnSmartVerifiedFileDragStarted;
        _dragSessionDetector.CandidateEnded += OnSmartDragCandidateEnded;
        _dragSessionDetector.PlacementEditEscapeRequested += OnPlacementEditEscapeRequested;
        _quickPanelHotkey.Invoked += OnQuickPanelHotkeyInvoked;
        await _quickPanelHotkey.StartAsync(_viewModel.QuickPanelHotkey, cancellationToken);
        _dragSessionDetector.SetExcludedProcesses(_viewModel.SmartDragExcludedProcesses);
        ConfigureWakeMode(_viewModel.FileDragWakeMode);
        UpdateFullscreenRefreshTimer();
        ApplySnapshot(_viewModel.Snapshot);
    }

    internal OverlayWindow DiagnosticActiveWindow => GetActiveWindow();
    internal int DiagnosticSurfaceCount => _windows.Count;

    public async Task<OverlayLifecycleMetrics> RunLifecycleSmokeAsync(
        int cycles,
        CancellationToken cancellationToken = default)
    {
        if (cycles is < 1 or > 1_000)
        {
            throw new ArgumentOutOfRangeException(nameof(cycles));
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        var original = _viewModel.Snapshot;
        for (var index = 0; index < 5; index++)
        {
            ExerciseLifecycle();
        }

        _windows[0].VerifyTransientNativeRecoveryForSmoke();

        var geometryStressCycles = 1_000;
        var regionFailures = _windows[0].RunGeometryStress(geometryStressCycles);
        if (regionFailures != 0)
        {
            throw new InvalidOperationException(
                $"Overlay geometry stress encountered {regionFailures} HRGN application failures.");
        }

        _stateMachine.Restore(1);
        await WaitForOverlayMotionSettledAsync(cancellationToken);
        var compactVisualProbe = ProbeActiveVisualCenter();
        _stateMachine.Expand();
        await WaitForOverlayMotionSettledAsync(cancellationToken);
        var expandedVisualProbe = ProbeActiveVisualCenter();
        var compactVisualTargetDiscoverable = compactVisualProbe.IsRootOrDescendant;
        var expandedVisualTargetDiscoverable = expandedVisualProbe.IsRootOrDescendant;
        // Restore clears the file projection. The shared presence owner
        // still retains a compact surface through the configured hide delay.
        // Exercise a real dismissal before probing the idle OLE band.
        _stateMachine.Restore(0);
        _experience.DismissNow();
        await WaitForOverlayMotionSettledAsync(cancellationToken);
        if (_experience.Current.State != OverlayState.Hidden)
            throw new InvalidOperationException("The visual Island did not dismiss before the idle drop-target probe.");
        if (!compactVisualTargetDiscoverable || !expandedVisualTargetDiscoverable)
        {
            throw new InvalidOperationException(
                $"WindowFromPoint did not resolve to the visible Overlay HWND or a WinUI descendant in Compact and Expanded states. " +
                $"Compact: root={compactVisualProbe.RootWindow}, visible={compactVisualProbe.IsRootVisible}, rect={compactVisualProbe.RootLeft},{compactVisualProbe.RootTop},{compactVisualProbe.RootWidth}x{compactVisualProbe.RootHeight}, " +
                $"discovered={compactVisualProbe.DiscoveredWindow}, class={compactVisualProbe.WindowClassName}, owned={compactVisualProbe.IsRootOrDescendant}; " +
                $"Expanded: root={expandedVisualProbe.RootWindow}, visible={expandedVisualProbe.IsRootVisible}, rect={expandedVisualProbe.RootLeft},{expandedVisualProbe.RootTop},{expandedVisualProbe.RootWidth}x{expandedVisualProbe.RootHeight}, " +
                $"discovered={expandedVisualProbe.DiscoveredWindow}, class={expandedVisualProbe.WindowClassName}, owned={expandedVisualProbe.IsRootOrDescendant}. " +
                $"Overlay state: {GetActiveWindow().NativeVisibilityDiagnostics}.");
        }

        var idleTopEdgePassThrough = _windows.All(window => window.ProbeIdleTopEdgePassThrough());
        if (!idleTopEdgePassThrough)
        {
            throw new InvalidOperationException(
                "A hidden visual Overlay still owned a top-edge WindowFromPoint hit.");
        }

        var wakeModeSwitchVerified = VerifyWakeModeSwitchOwnership(_viewModel.FileDragWakeMode);
        if (!wakeModeSwitchVerified)
        {
            throw new InvalidOperationException(
                "Smart, Classic and Disabled drag-wake modes did not transfer native target ownership cleanly.");
        }

        var smartObserverRegistered = VerifySmartObserverRegistration(_viewModel.FileDragWakeMode);
        if (!smartObserverRegistered)
        {
            throw new InvalidOperationException(
                "The Smart detector did not register its observation-only mouse and accessibility drag signal sources: " +
                _dragSessionDetector.ObserverRegistrationDiagnostics);
        }

        var probeMonitor = _primaryMonitor
            ?? throw new InvalidOperationException("The primary monitor was unavailable for Smart probe verification.");
        await _dragDropService.RunVerificationProbeSmokeAsync(
            new DragScreenPoint(
                probeMonitor.Left + probeMonitor.Width / 2,
                probeMonitor.Top + probeMonitor.Height / 2),
            cancellationToken);

        await WaitForOverlayMotionSettledAsync(cancellationToken);
        CollectReleasedResources();
        var before = CaptureResources();
        var resourceSamples = new List<OverlayResourceSample>();
        var sampleCycles = new[] { 100, 250, 500, 750, 1_000 };

        for (var index = 0; index < cycles; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ExerciseLifecycle();
            if (index % 10 == 9)
            {
                await WaitForOverlayMotionSettledAsync(cancellationToken);
            }

            var completedCycles = index + 1;
            if (sampleCycles.Contains(completedCycles))
            {
                CollectReleasedResources();
                var sample = CaptureResources();
                resourceSamples.Add(new OverlayResourceSample(
                    completedCycles,
                    sample.HandleCount,
                    sample.GdiObjects,
                    sample.UserObjects,
                    sample.PrivateBytes));
            }
        }

        _stateMachine.Restore(original.TemporaryItemCount);
        await WaitForOverlayMotionSettledAsync(cancellationToken);
        CollectReleasedResources();
        var after = CaptureResources();
        var longRunPlateauVerified = cycles < 1_000 || VerifyLongRunPlateau(resourceSamples);
        var metrics = new OverlayLifecycleMetrics(
            cycles,
            _windows.Count,
            _activationHosts.Count,
            after.HandleCount - before.HandleCount,
            (long)after.GdiObjects - before.GdiObjects,
            (long)after.UserObjects - before.UserObjects,
            after.PrivateBytes - before.PrivateBytes,
            _windows.All(window => !window.HasActiveFrameSubscription),
            geometryStressCycles,
            regionFailures,
            idleTopEdgePassThrough,
            wakeModeSwitchVerified,
            smartObserverRegistered,
            compactVisualTargetDiscoverable,
            expandedVisualTargetDiscoverable,
            resourceSamples,
            longRunPlateauVerified);

        _logger.LogInformation(
            "Overlay lifecycle resource checkpoints: {ResourceSamples}",
            string.Join(
                "; ",
                resourceSamples.Select(sample =>
                    $"{sample.Cycle}:handles={sample.HandleCount},GDI={sample.GdiObjects},USER={sample.UserObjects},privateBytes={sample.PrivateBytes}")));

        if (metrics.HandleDelta > 96 || metrics.GdiObjectDelta > 48 || metrics.UserObjectDelta > 48 ||
            metrics.PrivateBytesDelta > 192L * 1024 * 1024 || !metrics.NoContinuousFrameSubscription ||
            cycles >= 1_000 && !metrics.LongRunPlateauVerified)
        {
            var checkpoints = string.Join(
                "; ",
                resourceSamples.Select(sample =>
                    $"{sample.Cycle}:handles={sample.HandleCount},GDI={sample.GdiObjects},USER={sample.UserObjects},privateBytes={sample.PrivateBytes}"));
            throw new InvalidOperationException(
                $"Overlay lifecycle smoke exceeded its resource bounds: {metrics}. " +
                $"Checkpoints: {checkpoints}");
        }

        _logger.LogInformation(
            "Overlay lifecycle smoke passed {Cycles} cycles with handle delta {HandleDelta}, GDI delta {GdiDelta}, USER delta {UserDelta}, and private-byte delta {PrivateByteDelta}.",
            metrics.Cycles,
            metrics.HandleDelta,
            metrics.GdiObjectDelta,
            metrics.UserObjectDelta,
            metrics.PrivateBytesDelta);
        return metrics;
    }

    public void VerifyLocalizedResources()
    {
        if (_windows.Count == 0)
        {
            throw new InvalidOperationException("Overlay localization cannot be verified before initialization.");
        }

        foreach (var window in _windows)
        {
            window.VerifyLocalizedResources();
        }
    }

    public async Task<VisibleOverlayDropSmokeMetrics> RunVisibleOverlayDropSmokeAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var testRoot = Path.Combine(Path.GetTempPath(), $"DropSpace-visible-drop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);
        var compactAnchor = Path.Combine(testRoot, "compact-anchor.txt");
        var compactDrop = Path.Combine(testRoot, "compact-drop.txt");
        var expandedDrop = Path.Combine(testRoot, "expanded-drop.txt");
        await File.WriteAllTextAsync(compactAnchor, "anchor", cancellationToken);
        await File.WriteAllTextAsync(compactDrop, "compact", cancellationToken);
        await File.WriteAllTextAsync(expandedDrop, "expanded", cancellationToken);
        var baselineCount = _mainViewModel.SpaceItemCount;
        await _mainViewModel.NavigateAsync("Space", cancellationToken);

        try
        {
            if (await _mainViewModel.AddPathsAsync([compactAnchor], cancellationToken) != 1)
            {
                throw new InvalidOperationException("The visible-drop anchor could not be added.");
            }

            await _viewModel.RefreshRecentItemsAsync(cancellationToken);
            await WaitForOverlayMotionSettledAsync(cancellationToken);
            var activeWindow = GetActiveWindow();
            await EnsureVisibleNativeDropTargetAsync(activeWindow, cancellationToken);
            await activeWindow.RunSyntheticCfHDropAsync([compactDrop], cancellationToken);
            await _viewModel.RefreshRecentItemsAsync(cancellationToken);
            var compactDropAccepted = _mainViewModel.Items.Any(item =>
                string.Equals(item.Item.File?.OriginalPath, compactDrop, StringComparison.OrdinalIgnoreCase));
            if (!compactDropAccepted || _viewModel.Snapshot.State != OverlayState.Compact)
            {
                throw new InvalidOperationException("Compact visible Overlay CF_HDROP did not settle back to Compact.");
            }

            await _viewModel.ExpandAsync(cancellationToken);
            await WaitForOverlayMotionSettledAsync(cancellationToken);
            await EnsureVisibleNativeDropTargetAsync(activeWindow, cancellationToken);
            await activeWindow.RunSyntheticCfHDropAsync([expandedDrop], cancellationToken);
            await _viewModel.RefreshRecentItemsAsync(cancellationToken);
            var expandedDropAccepted = _mainViewModel.Items.Any(item =>
                string.Equals(item.Item.File?.OriginalPath, expandedDrop, StringComparison.OrdinalIgnoreCase));
            var expandedStayedOpen = _viewModel.Snapshot.State == OverlayState.Expanded;
            if (!expandedDropAccepted || !expandedStayedOpen)
            {
                throw new InvalidOperationException("Expanded visible Overlay CF_HDROP failed or collapsed the Expanded view.");
            }

            return new VisibleOverlayDropSmokeMetrics(
                compactDropAccepted,
                expandedDropAccepted,
                expandedStayedOpen,
                _mainViewModel.SpaceItemCount - baselineCount);
        }
        finally
        {
            foreach (var path in new[] { compactAnchor, compactDrop, expandedDrop })
            {
                var card = _mainViewModel.Items.FirstOrDefault(item =>
                    string.Equals(item.Item.File?.OriginalPath, path, StringComparison.OrdinalIgnoreCase));
                if (card is not null)
                {
                    await _mainViewModel.RemoveAsync(card, CancellationToken.None);
                }
            }

            foreach (var path in new[] { compactAnchor, compactDrop, expandedDrop })
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }

            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: false);
            }
        }
    }

    private async Task EnsureVisibleNativeDropTargetAsync(
        OverlayWindow window,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (window.TryEnsureNativeDropTargetForSmoke())
            {
                return;
            }

            // Projection refresh and state publication are serialized through the dispatcher,
            // while this smoke runs on the same UI thread. Re-apply the current snapshot between
            // bounded polls so a just-published Compact/Expanded state can complete its native
            // show/registration transition before the synthetic OLE call.
            ApplySnapshot(_viewModel.Snapshot);
            await window.WaitForMotionSettledAsync(cancellationToken);
            await Task.Yield();
        }

        throw new InvalidOperationException(
            $"The visible Overlay OLE target did not become registered within the bounded smoke wait. " +
            $"{window.NativeVisibilityDiagnostics}.");
    }

    private async Task WaitForOverlayMotionSettledAsync(CancellationToken cancellationToken)
    {
        foreach (var window in _windows)
        {
            await window.WaitForMotionSettledAsync(cancellationToken);
        }
    }

    public async Task<ProjectionDeletionStressMetrics> RunProjectionDeletionStressAsync(
        int cycles,
        CancellationToken cancellationToken = default)
    {
        if (cycles is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(cycles));
        }
        ObjectDisposedException.ThrowIf(_disposed, this);
        var unhandledBefore = _crashDiagnostics.UnhandledCount;
        var unobservedBefore = _crashDiagnostics.UnobservedTaskCount;
        var testRoot = Path.Combine(Path.GetTempPath(), $"DropSpace-projection-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);
        var externalSentinel = Path.Combine(testRoot, "external-user-file.txt");
        await File.WriteAllTextAsync(externalSentinel, "DropSpace projection stress sentinel", cancellationToken);
        var baselineCount = _mainViewModel.SpaceItemCount;
        await _mainViewModel.NavigateAsync("Space", cancellationToken);

        try
        {
            for (var cycle = 0; cycle < cycles; cycle++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var accepted = await _mainViewModel.AddPathsAsync([externalSentinel], cancellationToken);
                if (accepted != 1)
                {
                    throw new InvalidOperationException($"Projection stress add failed at cycle {cycle}.");
                }

                await _viewModel.RefreshRecentItemsAsync(cancellationToken);
                await _viewModel.ExpandAsync(cancellationToken);
                var card = _viewModel.RecentItems.FirstOrDefault(item =>
                    string.Equals(item.Item.File?.OriginalPath, externalSentinel, StringComparison.OrdinalIgnoreCase));
                if (card is null)
                {
                    throw new InvalidOperationException($"Overlay projection did not expose the stress item at cycle {cycle}.");
                }

                if (cycle % 2 == 0)
                {
                    await _viewModel.RemoveAsync(card, cancellationToken);
                }
                else
                {
                    var mainCard = _mainViewModel.Items.FirstOrDefault(item => item.Id == card.Id)
                        ?? throw new InvalidOperationException($"Main projection did not expose the stress item at cycle {cycle}.");
                    await _mainViewModel.RemoveAsync(mainCard, cancellationToken);
                }
                await _viewModel.RefreshRecentItemsAsync(cancellationToken);
                if (_mainViewModel.SpaceItemCount != baselineCount ||
                    _mainViewModel.Items.Any(item => item.Id == card.Id) ||
                    _viewModel.RecentItems.Any(item => item.Id == card.Id))
                {
                    throw new InvalidOperationException($"Temporary Space projections diverged after deletion at cycle {cycle}.");
                }

                if (!File.Exists(externalSentinel))
                {
                    throw new InvalidOperationException("Removing a DropSpace reference deleted the external sentinel file.");
                }

                if (cycle % 10 == 9)
                {
                    await Task.Delay(1, cancellationToken);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
            }

            await Task.Delay(100, cancellationToken);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var metrics = new ProjectionDeletionStressMetrics(
                cycles,
                _mainViewModel.SpaceItemCount,
                _viewModel.RecentItems.Count,
                _crashDiagnostics.UnhandledCount - unhandledBefore,
                _crashDiagnostics.UnobservedTaskCount - unobservedBefore,
                File.Exists(externalSentinel));
            if (metrics.UnhandledExceptionDelta != 0 ||
                metrics.UnobservedTaskExceptionDelta != 0 ||
                !metrics.ExternalSentinelPreserved)
            {
                throw new InvalidOperationException($"Projection deletion stress reported a failure: {metrics}.");
            }

            _logger.LogInformation(
                "Main Window + Expanded Overlay deletion stress passed {Cycles} cycles: authoritative count {Count}, unhandled delta {UnhandledDelta}, unobserved task delta {UnobservedDelta}, external sentinel preserved={SentinelPreserved}.",
                metrics.Cycles,
                metrics.FinalSpaceItemCount,
                metrics.UnhandledExceptionDelta,
                metrics.UnobservedTaskExceptionDelta,
                metrics.ExternalSentinelPreserved);
            return metrics;
        }
        finally
        {
            if (File.Exists(externalSentinel))
            {
                File.Delete(externalSentinel);
            }

            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: false);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        // Retire before cleanup can synchronously publish media/input changes.
        _disposed = true;
        _pendingTaskbarQuickPanel = null;
        SetTaskbarProbeWindow(null);
        _experienceExpiry.Stop(); _experienceExpiry.Tick -= OnExperienceDeadline;
        _fullscreenRefreshTimer.Stop();
        _fullscreenRefreshTimer.Tick -= OnFullscreenRefreshTick;
        _viewModel.SnapshotChanged -= OnSnapshotChanged;
        _experience.Changed -= OnExperienceChanged;
        if (_modules is not null) _modules.Changed -= OnFeatureModulesChanged;
        _mediaViewModel.PropertyChanged -= OnMediaSettingsChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _mainViewModel.OverlayPlacementEditRequested -= OnOverlayPlacementEditRequested;
        _mainViewModel.ReleaseHistoryRequested -= OnReleaseHistoryRequested;
        _mainViewModel.PropertyChanged -= OnMainSettingsChanged;
        _foregroundWindowMonitor.ForegroundChanged -= OnForegroundChanged;
        _dragSessionDetector.CandidateStarted -= OnSmartDragCandidateStarted;
        _dragSessionDetector.VerifiedFileDragStarted -= OnSmartVerifiedFileDragStarted;
        _dragSessionDetector.CandidateEnded -= OnSmartDragCandidateEnded;
        _dragSessionDetector.PlacementEditEscapeRequested -= OnPlacementEditEscapeRequested;
        _dragSessionDetector.SetPlacementEditing(false);
        ResumePlacementSuppressedWindows();
        _dragDropService.CancelVerificationProbe(_activeSmartSessionId);
        _activeSmartSessionId = 0;
        _dragSessionDetector.SetMode(FileDragWakeMode.Disabled);
        _quickPanelHotkey.Invoked -= OnQuickPanelHotkeyInvoked;
        _ = _quickPanelHotkey.StopAsync();
        if (_displayTopologyWatcher is not null)
        {
            _displayTopologyWatcher.Changed -= OnDisplayTopologyChanged;
            _displayTopologyWatcher.Dispose();
            _displayTopologyWatcher = null;
        }
        _foregroundWindowMonitor.Dispose();
        foreach (var window in _windows)
        {
            window.PlacementCommitted -= OnPlacementCommitted;
            window.PlacementEditRequested -= OnOverlayPlacementEditRequested;
            window.PlacementCancelled -= OnPlacementCancelled;
            window.CloseForShutdown();
        }

        _windows.Clear();
        foreach (var host in _activationHosts)
        {
            host.DisplayTopologyChanged -= OnDisplayTopologyChanged;
            host.Dispose();
        }

        _activationHosts.Clear();
        _viewModel.Dispose();
        _disposed = true;
    }

    private void OnSnapshotChanged(object? sender, OverlaySnapshot snapshot)
    {
        // UpdateFiles synchronously raises Changed. Reschedule its deadline
        // there but project the new file/experience pair only once below.
        _updatingFiles = true;
        try { _experience.UpdateFiles(snapshot); }
        finally { _updatingFiles = false; }
        _logger.LogInformation(
            "Overlay state transition: {State}, temporary item count {TemporaryItemCount}, monitor {MonitorId}, revision {Revision}, cause {Cause}, motion {MotionPreference}.",
            snapshot.State,
            snapshot.TemporaryItemCount,
            _viewModel.ActiveMonitorId ?? "unselected",
            snapshot.Revision,
            snapshot.Transition?.Cause,
            snapshot.Transition?.MotionPreference);
        ApplySnapshot(snapshot);
    }

    private void OnFeatureModulesChanged(object? sender, EventArgs args)
    {
        if (_disposed || Interlocked.Exchange(ref _moduleRefreshQueued, 1) != 0) return;
        if (!_dispatcher.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _moduleRefreshQueued, 0);
            if (_disposed) return;
            foreach (var window in _windows) window.RefreshModules();
            ApplySnapshot(_viewModel.Snapshot);
        })) Interlocked.Exchange(ref _moduleRefreshQueued, 0);
    }

    private void OnForegroundChanged(object? sender, EventArgs args) => ApplySnapshot(_viewModel.Snapshot);

    private void OnExperienceChanged(object? sender, DropSpace.Core.Island.IslandExperienceSnapshot snapshot)
    {
        _experienceExpiry.Stop();
        _expiryGeneration = _experience.HideGeneration; _expiryDeadline = snapshot.NextDeadline;
        if (_expiryDeadline is { } deadline)
        { _experienceExpiry.Interval = TimeSpan.FromMilliseconds(Math.Max(1, (deadline - DateTimeOffset.UtcNow).TotalMilliseconds)); _experienceExpiry.Start(); }
        if (!_updatingFiles) ApplySnapshot(_viewModel.Snapshot);
    }
    private void OnExperienceDeadline(DispatcherQueueTimer sender, object args)
    { if (!_disposed && _expiryDeadline is { } deadline) _experience.OnDeadline(_expiryGeneration, deadline); }

    private void OnMainSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainViewModel.UpdateChannel))
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (_disposed) return;
                foreach (var window in _windows) window.RefreshReleaseHistoryChannel(_mainViewModel.UpdateChannel);
            });
        }
        if (args.PropertyName == nameof(MainViewModel.Language) && _displayLanguage != _mainViewModel.Language)
        {
            _displayLanguage = _mainViewModel.Language;
            _dispatcher.TryEnqueue(() =>
            {
                if (_disposed) return;
                foreach (var window in _windows) window.RefreshLanguage();
            });
            return;
        }
    }

    private void OnMediaSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_disposed && args.PropertyName == nameof(MediaViewModel.Settings))
        {
            foreach (var window in _windows) window.ApplyTheme(_mediaViewModel.Settings.IslandAppearance.Theme);
            UpdateFullscreenRefreshTimer();
            ApplySnapshot(_viewModel.Snapshot);
        }
    }

    private void UpdateFullscreenRefreshTimer()
    {
        if (!_disposed)
            _fullscreenRefreshTimer.Start();
        else
            _fullscreenRefreshTimer.Stop();
    }

    private void OnFullscreenRefreshTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _rebuildingSurfaces || _placementEditingWindow is not null) return;
        foreach (var window in _windows) window.RefreshVisibleIdleClock();
        var previous = _monitorLayout.Foreground;
        var current = _monitorLayout.CaptureForeground(_surfaceMonitors);
        if (_lastShellPopup != _monitorLayout.ShellPopupVisible)
        {
            _lastShellPopup = _monitorLayout.ShellPopupVisible;
            ++_taskbarProbeGeneration;
            _nextTaskbarProbe = 0;
        }
        RefreshTaskbarLayoutIfDue();
        // Includes PID/start identity plus F11 changes on the same HWND.
        if (current != previous || _windows.Any(window => window.NeedsFullscreenPresentationRecovery))
            ApplySnapshot(_viewModel.Snapshot, _monitorLayout.Foreground);
        else foreach (var window in _windows) window.MaintainFullscreenVisibility();
    }

    private void SetTaskbarProbeWindow(OverlayWindow? window)
    {
        if (ReferenceEquals(_taskbarProbeWindow, window)) return;
        // Each live monitor window retains its own last measured slot. Hiding,
        // reappearing or moving input to another display is not a shell layout change.
        _taskbarProbeWindow = window;
        ++_taskbarProbeGeneration;
        _nextTaskbarProbe = 0;
        _firstTaskbarLayoutDeadline = Environment.TickCount64 + 1000;
        RefreshTaskbarLayoutIfDue();
    }

    private void RefreshTaskbarLayoutIfDue()
    {
        if (_taskbarProbeWindow is not { } window || _disposed || _placementEditingWindow is not null) return;
        if (_monitorLayout.ShellPopupVisible && window.TaskbarLayout is { ControlsMeasured: true }) return;
        var now = Environment.TickCount64;
        if (window.TaskbarLayout is not null &&
            (_activeDragOwner != DragTargetOwner.None || _experience.Current.State == OverlayState.Hidden)) return;
        if (now < _nextTaskbarProbe) return;

        var monitor = _surfaceMonitors.First(item => item.Id == window.MonitorId);
        // A hung out-of-process provider, even on the previous display, must not
        // indefinitely suppress the first show or a keyboard activation.
        if (window.TaskbarLayout is null && now >= _firstTaskbarLayoutDeadline)
        {
            window.UpdateTaskbarLayout(TaskbarLayoutSnapshot.Fallback(monitor));
            ApplySnapshot(_viewModel.Snapshot);
        }
        if (_taskbarProbePending) return;
        _taskbarProbePending = true;
        _ = CaptureTaskbarLayoutAsync(window, monitor, _taskbarProbeGeneration);
    }

    private async Task CaptureTaskbarLayoutAsync(OverlayWindow window, MonitorDescriptor monitor, long generation)
    {
        // Explorer's accessibility provider runs outside DropSpace. Keep a single query in
        // flight, off the UI thread, even across display rebuilds and setting changes.
        TaskbarLayoutSnapshot layout;
        try
        {
            layout = await Task.Run(() => TaskbarLayoutProbe.Capture(monitor)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Taskbar layout unavailable on monitor {MonitorId}.", monitor.Id);
            layout = TaskbarLayoutSnapshot.Fallback(monitor);
        }

        _dispatcher.TryEnqueue(() =>
        {
            _taskbarProbePending = false;
            if (_disposed || generation != _taskbarProbeGeneration ||
                (_monitorLayout.ShellPopupVisible && window.TaskbarLayout is { ControlsMeasured: true })) return;
            _nextTaskbarProbe = Environment.TickCount64 + 1500;
            // Keep an in-progress OLE target under the pointer until Drop/Leave.
            if (_placementEditingWindow is not null ||
                (_activeDragOwner != DragTargetOwner.None && window.TaskbarLayout is not null) ||
                !window.UpdateTaskbarLayout(layout)) return;
            ApplySnapshot(_viewModel.Snapshot);
        });
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(OverlayViewModel.MonitorPreference) && _primaryMonitor is not null)
        {
            if (_viewModel.MonitorPreference == OverlayMonitorPreference.Primary)
            {
                _viewModel.SetActiveMonitor(_primaryMonitor.Id);
            }

            ApplySnapshot(_viewModel.Snapshot);
        }
        else if (args.PropertyName == nameof(OverlayViewModel.ActiveMonitorId))
        {
            ApplySnapshot(_viewModel.Snapshot);
        }
        else if (args.PropertyName == nameof(OverlayViewModel.ContentPriority))
        {
            _experience.UpdateContentPriority(_viewModel.ContentPriority);
        }
        else if (args.PropertyName == nameof(OverlayViewModel.MotionPreference))
        {
            if (!_stateMachine.SetMotionPreference(_viewModel.MotionPreference))
            {
                ApplySnapshot(_viewModel.Snapshot);
            }
        }
        else if (args.PropertyName == nameof(OverlayViewModel.FileDragWakeMode))
        {
            ConfigureWakeMode(_viewModel.FileDragWakeMode);
            ApplySnapshot(_viewModel.Snapshot);
        }
        else if (args.PropertyName == nameof(OverlayViewModel.PlacementMode))
        {
            ApplySnapshot(_viewModel.Snapshot);
        }
        else if (args.PropertyName == nameof(OverlayViewModel.SmartDragExcludedProcesses))
        {
            _dragSessionDetector.SetExcludedProcesses(_viewModel.SmartDragExcludedProcesses);
        }
    }

    private void OnOverlayPlacementEditRequested(object? sender, string monitorId)
    {
        // Settings requests deliberately open a hidden island. Only pointer-originated requests
        // need a live hold token, captured before this callback is queued on the dispatcher.
        var gestureSource = sender as OverlayWindow;
        var holdGeneration = 0L;
        if (gestureSource is not null && !gestureSource.TryGetRightHoldRequest(out holdGeneration)) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed)
            {
                return;
            }

            var window = _windows.FirstOrDefault(candidate =>
                string.Equals(candidate.MonitorId, monitorId, StringComparison.Ordinal));
            if (window is null)
            {
                _logger.LogWarning("The requested placement monitor {MonitorId} is not currently available.", monitorId);
                return;
            }

            if (_placementEditingWindow == window)
            {
                return;
            }

            if (!_mainViewModel.CanPersistOverlayPlacement(monitorId))
            {
                _logger.LogWarning(
                    "Placement edit rejected on runtime-only monitor {MonitorId}; a persistent display identity is required.",
                    monitorId);
                return;
            }

            Microsoft.UI.Xaml.Input.Pointer? rightHoldPointer = null;
            if (gestureSource is not null &&
                (!ReferenceEquals(gestureSource, window) || !window.TryConsumeRightHoldRequest(holdGeneration, out rightHoldPointer)))
            {
                return;
            }

            if (_placementEditingWindow is not null && _placementEditingWindow != window)
            {
                _placementEditingWindow.CancelPlacementEdit();
            }

            _activeDragOwner = DragTargetOwner.None;
            CompleteSmartDetectorSession();
            _viewModel.CancelDrag();
            foreach (var host in _activationHosts)
            {
                host.SetEnabled(false);
            }

            _placementEditingWindow = window;
            // Reset the serialized drag policy before arming the edit. The edit still needs the
            // Smart observer's global Escape hook, so restart it after the old session is gone.
            _dragSessionDetector.SetMode(FileDragWakeMode.Disabled);
            _dragSessionDetector.SetPlacementEditing(true);
            // The overlay remains no-activate during the edit, so use the observer's global
            // Escape hook even when the user's configured wake mode is Classic or Disabled.
            _dragSessionDetector.SetMode(FileDragWakeMode.SmartExperimental);

            var placement = _viewModel.GetOverlayPlacement(monitorId);
            foreach (var candidate in _windows)
            {
                if (!ReferenceEquals(candidate, window))
                {
                    candidate.SuspendForPlacementEdit();
                }
            }
            var projected = window.GetProjectedPlacement(placement);
            window.BeginPlacementEdit(placement.CustomCoordinates, projected, rightHoldPointer);
            _logger.LogInformation(
                "Dynamic Island placement edit armed on monitor {MonitorId}; Smart Drag candidate creation is suppressed until the edit ends.",
                monitorId);
        });
    }

    private void OnPlacementEditEscapeRequested(object? sender, EventArgs args)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_placementEditingWindow is null || _disposed)
            {
                return;
            }

            _placementEditingWindow.CancelPlacementEdit();
        });
    }

    private async void OnPlacementCommitted(object? sender, OverlayPlacementEditEventArgs args)
    {
        if (sender is not OverlayWindow window || _disposed)
        {
            return;
        }

        _placementEditingWindow = null;
        ResumePlacementSuppressedWindows();
        _dragSessionDetector.SetPlacementEditing(false);
        RestorePlacementInputMode();
        try
        {
            await _mainViewModel.SetCustomOverlayPlacementAsync(
                window.MonitorId,
                args.Placement.X,
                args.Placement.Y);
            ApplySnapshot(_viewModel.Snapshot);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Dynamic Island placement could not be persisted on monitor {MonitorId}; the previous settings remain active.",
                window.MonitorId);
            ApplySnapshot(_viewModel.Snapshot);
        }
    }

    private void OnPlacementCancelled(object? sender, EventArgs args)
    {
        if (sender is not OverlayWindow window)
        {
            return;
        }

        if (_placementEditingWindow == window)
        {
            _placementEditingWindow = null;
        }

        _dragSessionDetector.SetPlacementEditing(false);
        ResumePlacementSuppressedWindows();
        RestorePlacementInputMode();
        ApplySnapshot(_viewModel.Snapshot);
        _logger.LogInformation("Dynamic Island placement edit cancelled on monitor {MonitorId}.", window.MonitorId);
    }

    private void RestorePlacementInputMode()
    {
        // Settings may have changed while the temporary Escape observer was active.
        ConfigureWakeMode(_viewModel.FileDragWakeMode, force: true);
    }

    private void ResumePlacementSuppressedWindows()
    {
        foreach (var window in _windows)
        {
            window.ResumeAfterPlacementEdit();
        }
    }

    public void OpenRetrieval() => OnQuickPanelHotkeyInvoked(this, EventArgs.Empty);

    private void OnQuickPanelHotkeyInvoked(object? sender, EventArgs args) => OpenQuickPanel(showHistory: false);
    private void OnReleaseHistoryRequested(object? sender, EventArgs args) => OpenQuickPanel(showHistory: true);

    private void OpenQuickPanel(bool showHistory)
    {
        var returnWindow = OverlayWindow.CaptureRetrievalForeground();
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed)
            {
                return;
            }
            _pendingTaskbarQuickPanel = null;
            _activeDragOwner = DragTargetOwner.None;
            _dragDropService.CancelVerificationProbe(_activeSmartSessionId);
            _activeSmartSessionId = 0;
            _stateMachine.OpenQuickPanel();
            _experience.Open();
            // Surface routing includes Primary/fullscreen preferences. Let the
            // window actually shown by ApplySnapshot accept the keyboard request.
            foreach (var window in _windows)
                if (window.TryActivateQuickPanel(retrieval: !showHistory, returnWindow, showHistory ? _mainViewModel.UpdateChannel : null)) return;
            if (_taskbarProbeWindow is { TaskbarLayout: null } pendingWindow)
                _pendingTaskbarQuickPanel = (pendingWindow, showHistory, returnWindow, _experience.HideGeneration);
        });
    }

    private void ApplySnapshot(OverlaySnapshot snapshot, ForegroundPresentationSnapshot? observedForeground = null)
    {
        if (_disposed || _rebuildingSurfaces || _applyingSnapshot) return;
        _applyingSnapshot = true;
        try
        {
        var foreground = observedForeground ?? _monitorLayout.CaptureForeground(_surfaceMonitors);
        if (snapshot.State != _experience.Current.State) snapshot = snapshot with { State = _experience.Current.State };
        if (_primaryMonitor is null)
        {
            return;
        }

        // An explicit smart-drag session follows the pointer display even when passive Compact
        // presentation is pinned to Primary. The user's monitor preference resumes after Drop or
        // cancellation; only the temporary interaction is pointer-local.
        var smartPointerDisplay = _viewModel.FileDragWakeMode == FileDragWakeMode.SmartExperimental &&
                                  (snapshot.State is OverlayState.DragApproaching or OverlayState.DragReady);
        var primaryOnly = _viewModel.MonitorPreference == OverlayMonitorPreference.Primary &&
                          !smartPointerDisplay;
        var activeMonitorId = primaryOnly ? _primaryMonitor.Id : _viewModel.ActiveMonitorId;
        var fullscreenMonitorId = foreground.IsFullscreen ? foreground.MonitorId : null;
        var appearance = _mediaViewModel.Settings.IslandAppearance;
        var forceFullscreen = foreground.IsFullscreen && FullscreenOverlayPolicy.Allows(appearance.ForceShowOverFullscreen, true) &&
            (_experience.Current.State is not (OverlayState.Hidden or OverlayState.Dismissing)) && !_experience.Current.PendingHide;
        var isDragging = snapshot.State is OverlayState.DragApproaching or OverlayState.DragReady;
        activeMonitorId = FullscreenOverlayPolicy.ResolveMonitorId(activeMonitorId,
            _viewModel.MonitorPreference, forceFullscreen, fullscreenMonitorId, isDragging);
        var onFullscreenMonitor = foreground.IsFullscreen && activeMonitorId == foreground.MonitorId;
        _experience.UpdateSettings(appearance, FullscreenOverlayPolicy.Allows(appearance.ForceShowOverFullscreen, onFullscreenMonitor));
        if (snapshot.State != _experience.Current.State) snapshot = snapshot with { State = _experience.Current.State };
        var activePresentation = FullscreenOverlayPolicy.Resolve(snapshot.State, appearance.ForceShowOverFullscreen, onFullscreenMonitor);
        var taskbarWindow = appearance.TaskbarLeft && WindowsCompatibilityPolicy.IsWindows11OrLater(_capabilities.Snapshot.OperatingSystem.Build)
            ? _windows.FirstOrDefault(window => window.MonitorId == activeMonitorId) : null;
        SetTaskbarProbeWindow(taskbarWindow);
        foreach (var host in _activationHosts)
        {
            var monitorEnabled = !primaryOnly || host.MonitorId == _primaryMonitor.Id;
            // A docked surface accepts direct drops at the bottom. Classic mode
            // still needs its independent OLE receiver at the top edge.
            var visualSurfaceOwnsStableInput = taskbarWindow is null && host.MonitorId == activeMonitorId &&
                activePresentation.State is OverlayState.Compact or OverlayState.Expanded;
            var activationEnabled = _activeDragOwner == DragTargetOwner.ActivationHost ||
                                    _activeDragOwner == DragTargetOwner.None && !visualSurfaceOwnsStableInput;
            host.SetEnabled(monitorEnabled && activationEnabled);
        }

        foreach (var window in _windows)
        {
            var activationEnabled = !primaryOnly || window.MonitorId == _primaryMonitor.Id;
            var isActiveWindow = string.Equals(window.MonitorId, activeMonitorId, StringComparison.Ordinal);
            window.DirectSurfaceDragActive = isActiveWindow &&
                _activeDragOwner is DragTargetOwner.VisualOverlay or DragTargetOwner.ClassicVisualOverlay;
            window.ApplySnapshot(
                snapshot,
                isActiveWindow,
                activationEnabled,
                _viewModel.FileDragWakeMode,
                _viewModel.GetOverlayPlacement(window.SurfaceMonitor));
        }

        if (_pendingTaskbarQuickPanel is { } pending)
        {
            var stillRequested = pending.Window.MonitorId == activeMonitorId && _windows.Contains(pending.Window) &&
                _experience.IsManuallyOpen && snapshot.State == OverlayState.Expanded &&
                pending.Generation == _experience.HideGeneration;
            if (!stillRequested || taskbarWindow?.TaskbarLayout is not null || taskbarWindow is null)
            {
                _pendingTaskbarQuickPanel = null;
                if (stillRequested && pending.ReturnWindow == OverlayWindow.CaptureRetrievalForeground())
                    pending.Window.TryActivateQuickPanel(!pending.ShowHistory, pending.ReturnWindow,
                        pending.ShowHistory ? _mainViewModel.UpdateChannel : null);
            }
        }
        }
        finally { _applyingSnapshot = false; }
    }

    private void CreateMonitorSurfaces(IReadOnlyList<MonitorDescriptor>? snapshot = null,
        IReadOnlyDictionary<string, IslandGlowTransfer>? glowTransfers = null)
    {
        var monitors = snapshot ?? _monitorLayout.GetMonitors();
        _primaryMonitor = monitors.FirstOrDefault(monitor => monitor.IsPrimary) ?? monitors[0];
        var visualCallbacks = new DragActivationCallbacks(
            OnVisibleDragApproaching,
            OnVisibleDragReadyChanged,
            OnVisibleDragLeft,
            (monitor, paths) => OnVisibleDroppedAsync(monitor, paths),
            (monitor, paths, lease) => OnVisibleOwnedDroppedAsync(monitor, paths, lease),
            CaptureDragCompletionGuard,
            (monitor, paths, current) => OnVisibleDroppedAsync(monitor, paths, current),
            (monitor, paths, lease, current) => OnVisibleOwnedDroppedAsync(monitor, paths, lease, current));
        foreach (var monitor in monitors)
        {
            var window = new OverlayWindow(
                _viewModel,
                _strings,
                monitor,
                _monitorLayout,
                _capabilities,
                _dragDropService,
                _quickActionDialog,
                visualCallbacks,
                _openMainWindow ?? throw new InvalidOperationException("The main-window callback is unavailable."),
                _loggerFactory.CreateLogger<OverlayWindow>(),
                _visualPreferences,
                _experience,
                _mediaViewModel,
                _widgetViewModel,
                _clipboardViewModel,
                _systemActivityViewModel,
                _retrievalViewModel,
                _modules);
            if (glowTransfers is not null && glowTransfers.TryGetValue(monitor.Id, out var transfer))
                window.StageGlowHandoff(transfer);
            window.ApplyTheme(_mediaViewModel.Settings.IslandAppearance.Theme);
            window.MusicWindowRequested += (_, _) => { if (!_disposed) _musicWindow.Open(); };
            window.PlacementCommitted += OnPlacementCommitted;
            window.PlacementEditRequested += OnOverlayPlacementEditRequested;
            window.PlacementCancelled += OnPlacementCancelled;
            _windows.Add(window);
        }
        _surfaceMonitors = monitors.ToArray();
    }

    internal static bool SameMonitorTopology(IReadOnlyList<MonitorDescriptor> left, IReadOnlyList<MonitorDescriptor> right) =>
        left.Count == right.Count && left.OrderBy(monitor => monitor.Id, StringComparer.Ordinal)
            .SequenceEqual(right.OrderBy(monitor => monitor.Id, StringComparer.Ordinal));

    private void ConfigureWakeMode(FileDragWakeMode mode, bool force = false)
    {
        if (!force && _configuredWakeMode == mode)
        {
            return;
        }

        foreach (var host in _activationHosts)
        {
            host.DisplayTopologyChanged -= OnDisplayTopologyChanged;
            host.Dispose();
        }

        _activationHosts.Clear();
        _dragDropService.CancelVerificationProbe(_activeSmartSessionId);
        _activeSmartSessionId = 0;
        // Rebuilt surfaces retire every native target. An ordinary wake-mode
        // change retires the Classic host and Smart session, while a visible
        // target continues owning its OLE drag until Drop/Leave.
        if (force || _activeDragOwner is DragTargetOwner.ActivationHost or DragTargetOwner.SmartDetector)
        {
            _activeDragOwner = DragTargetOwner.None;
            _viewModel.CancelDrag();
        }

        _dragSessionDetector.SetMode(_placementEditingWindow is null ? mode : FileDragWakeMode.SmartExperimental);
        _configuredWakeMode = mode;
        if (_placementEditingWindow is null && mode == FileDragWakeMode.ClassicTopEdge)
        {
            var callbacks = new DragActivationCallbacks(
                OnDragApproaching,
                OnDragReadyChanged,
                OnDragLeft,
                (monitor, paths) => OnDroppedAsync(monitor, paths),
                (monitor, paths, lease) => OnOwnedDroppedAsync(monitor, paths, lease),
                CaptureDragCompletionGuard,
                (monitor, paths, current) => OnDroppedAsync(monitor, paths, current),
                (monitor, paths, lease, current) => OnOwnedDroppedAsync(monitor, paths, lease, current));
            foreach (var monitor in _monitorLayout.GetMonitors())
            {
                var host = _dragDropService.CreateActivationHost(monitor, callbacks);
                _activationHosts.Add(host);
            }
        }

        _logger.LogInformation(
            "File drag wake mode applied: {Mode}; classic idle activation host count {HostCount}; smart observer status: {ObserverStatus}.",
            mode,
            _activationHosts.Count,
            _dragSessionDetector.ObserverRegistrationDiagnostics);
    }

    private void OnSmartDragCandidateStarted(object? sender, DragSessionCandidate candidate)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed || _viewModel.FileDragWakeMode != FileDragWakeMode.SmartExperimental)
            {
                return;
            }

            if (_activeSmartSessionId != 0 && _activeSmartSessionId != candidate.SessionId)
            {
                _dragDropService.CancelVerificationProbe(_activeSmartSessionId);
            }

            if (_activeSmartSessionId != candidate.SessionId) ++_dragGeneration;
            _activeSmartSessionId = candidate.SessionId;
            _activeSmartSessionPoint = candidate.Point;
            _logger.LogInformation(
                "Smart drag candidate {SessionId} is awaiting positive OLE file evidence on monitor {MonitorId}; source={Source}, evidenceLevel={EvidenceLevel}, requiresOleVerification={RequiresOleVerification}; the visual target remains hidden.",
                candidate.SessionId,
                candidate.MonitorId,
                candidate.Source,
                candidate.EvidenceLevel,
                candidate.RequiresOleVerification);
            if (!candidate.RequiresOleVerification)
            {
                _logger.LogError(
                    "Smart drag candidate {SessionId} did not require OLE verification; refusing to reveal the visual target.",
                    candidate.SessionId);
                _dragSessionDetector.NotifyProbeTimedOut(candidate.SessionId, candidate.Point);
                return;
            }

            try
            {
                _dragDropService.StartVerificationProbe(
                    candidate.SessionId,
                    candidate.Point,
                    OnSmartProbeCompleted,
                    () => !_disposed &&
                          _viewModel.FileDragWakeMode == FileDragWakeMode.SmartExperimental &&
                          _activeSmartSessionId == candidate.SessionId &&
                          _dragSessionDetector.IsVerificationPending(candidate.SessionId));
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Smart OLE verification probe could not start for session {SessionId}; the visual target remains hidden.",
                    candidate.SessionId);
                _dragSessionDetector.NotifyProbeTimedOut(candidate.SessionId, candidate.Point);
            }
        });
    }

    private void OnSmartVerifiedFileDragStarted(object? sender, DragSessionCandidate candidate)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed ||
                _viewModel.FileDragWakeMode != FileDragWakeMode.SmartExperimental ||
                _activeSmartSessionId != candidate.SessionId)
            {
                return;
            }

            _activeSmartSessionPoint = candidate.Point;
            _activeDragOwner = DragTargetOwner.SmartDetector;
            _viewModel.BeginDragApproach(candidate.MonitorId);
            _logger.LogInformation(
                "Smart drag candidate {SessionId} passed positive OLE file evidence and revealed the visual target on monitor {MonitorId}: evidenceLevel={EvidenceLevel}, payloadConfidence={PayloadConfidence}.",
                candidate.SessionId,
                candidate.MonitorId,
                candidate.EvidenceLevel,
                candidate.PayloadConfidence);
        });
    }

    private void OnSmartDragCandidateEnded(object? sender, long sessionId)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed || _activeSmartSessionId != sessionId)
            {
                return;
            }

            _dragDropService.CancelVerificationProbe(sessionId);
            _activeSmartSessionId = 0;
            if (_activeDragOwner != DragTargetOwner.SmartDetector)
            {
                return;
            }

            _viewModel.CancelDrag();
            _activeDragOwner = DragTargetOwner.None;
            ApplySnapshot(_viewModel.Snapshot);
            _logger.LogInformation(
                "Smart drag candidate {SessionId} ended after the Smart visual ownership session was active.",
                sessionId);
        });
    }

    private void OnSmartProbeCompleted(OleDragProbeResult result)
    {
        if (_disposed || result.SessionId != _activeSmartSessionId)
        {
            return;
        }

        _logger.LogInformation(
            "Smart OLE probe completed for session {SessionId}: outcome={Outcome}, classification={Classification}, elapsed={ElapsedMilliseconds:F1}ms.",
            result.SessionId,
            result.Outcome,
            result.Classification.Kind,
            result.Elapsed.TotalMilliseconds);
        _dragSessionDetector.RecordProbeLatency(result.Elapsed);
        switch (result.Outcome)
        {
            case OleDragProbeOutcome.VerifiedFile:
                _dragSessionDetector.NotifyProbeVerified(result.SessionId, result.Point);
                break;
            case OleDragProbeOutcome.Rejected:
                _dragSessionDetector.NotifyProbeRejected(result.SessionId, result.Point);
                break;
            case OleDragProbeOutcome.TimedOut:
                _dragSessionDetector.NotifyProbeTimedOut(result.SessionId, result.Point);
                break;
        }
    }

    private void OnDragApproaching(string monitorId)
    {
        ++_dragGeneration;
        _activeDragOwner = DragTargetOwner.ActivationHost;
        _logger.LogInformation(
            "Visual overlay reveal requested by drag activation on monitor {MonitorId}.",
            monitorId);
        _viewModel.BeginDragApproach(monitorId);
    }

    private void OnDragReadyChanged(string monitorId, bool ready)
    {
        if (!string.Equals(_viewModel.ActiveMonitorId, monitorId, StringComparison.Ordinal))
        {
            _viewModel.BeginDragApproach(monitorId);
        }

        _viewModel.SetDragReady(ready);
    }

    private void OnDragLeft(string monitorId)
    {
        // A late DragLeave from the activation host must not cancel a drop that the
        // visible island already owns after a top-edge handoff.
        if (_activeDragOwner != DragTargetOwner.ActivationHost ||
            !string.Equals(_viewModel.ActiveMonitorId, monitorId, StringComparison.Ordinal)) return;
        _viewModel.CancelDrag();
        _activeDragOwner = DragTargetOwner.None;
        CompleteSmartDetectorSession();
        ApplySnapshot(_viewModel.Snapshot);
    }

    private async Task OnDroppedAsync(string monitorId, IReadOnlyList<string> paths, Func<bool>? current = null)
    {
        current ??= CaptureDragCompletionGuard();
        try
        {
            var accepted = await _viewModel.CompleteDropAsync(monitorId, paths, isCurrent: current);
            _logger.LogInformation(
                "Temporary Space activation-host drop completed on monitor {MonitorId}: offered {OfferedCount}, accepted {AcceptedCount}.",
                monitorId,
                paths.Count,
                accepted);
        }
        finally
        {
            if (current())
            {
                _activeDragOwner = DragTargetOwner.None;
                CompleteSmartDetectorSession();
                ApplySnapshot(_viewModel.Snapshot);
            }
        }
    }

    private async Task OnOwnedDroppedAsync(string monitorId, IReadOnlyList<string> paths, StagingLease lease, Func<bool>? current = null)
    {
        current ??= CaptureDragCompletionGuard();
        try
        {
            await _viewModel.CompleteOwnedDropAsync(monitorId, paths, lease, visibleTarget: false, isCurrent: current);
        }
        finally
        {
            if (current())
            {
                _activeDragOwner = DragTargetOwner.None;
                CompleteSmartDetectorSession();
                ApplySnapshot(_viewModel.Snapshot);
            }
        }
    }

    private void OnVisibleDragApproaching(string monitorId)
    {
        ++_dragGeneration;
        if (_activeSmartSessionId != 0)
        {
            _dragDropService.CancelVerificationProbe(_activeSmartSessionId);
            _dragSessionDetector.NotifyProbeVerified(
                _activeSmartSessionId,
                _activeSmartSessionPoint);
        }

        _activeDragOwner = _taskbarProbeWindow is not null &&
            _activeDragOwner is DragTargetOwner.ActivationHost or DragTargetOwner.ClassicVisualOverlay
            ? DragTargetOwner.ClassicVisualOverlay : DragTargetOwner.VisualOverlay;
        _logger.LogInformation(
            "Visible Overlay accepted direct drag ownership on monitor {MonitorId}; passive activation hosts are disabled until Drop/Leave.",
            monitorId);
        _viewModel.BeginVisibleDragApproach(monitorId);
    }

    private void OnVisibleDragReadyChanged(string monitorId, bool ready)
    {
        if (_activeDragOwner is not (DragTargetOwner.VisualOverlay or DragTargetOwner.ClassicVisualOverlay))
        {
            OnVisibleDragApproaching(monitorId);
        }

        _viewModel.SetDragReady(ready);
    }

    private void OnVisibleDragLeft(string monitorId)
    {
        // A late leave from another window must not retire a new owner.
        // The guarded drop may also have released this gesture already.
        if (_activeDragOwner is not (DragTargetOwner.VisualOverlay or DragTargetOwner.ClassicVisualOverlay or DragTargetOwner.SmartDetector) ||
            !string.Equals(_viewModel.ActiveMonitorId, monitorId, StringComparison.Ordinal)) return;
        _viewModel.CancelDrag();
        _activeDragOwner = DragTargetOwner.None;
        CompleteSmartDetectorSession();
        ApplySnapshot(_viewModel.Snapshot);
    }

    private async Task OnVisibleDroppedAsync(string monitorId, IReadOnlyList<string> paths, Func<bool>? current = null)
    {
        current ??= CaptureDragCompletionGuard();
        try
        {
            var accepted = await _viewModel.CompleteVisibleDropAsync(monitorId, paths, isCurrent: current);
            _logger.LogInformation(
                "Visible Overlay direct drop completed on monitor {MonitorId}: offered {OfferedCount}, accepted {AcceptedCount}, resulting state {State}.",
                monitorId,
                paths.Count,
                accepted,
                _viewModel.Snapshot.State);
        }
        finally
        {
            if (current())
            {
                _activeDragOwner = DragTargetOwner.None;
                CompleteSmartDetectorSession();
                ApplySnapshot(_viewModel.Snapshot);
            }
        }
    }

    private async Task OnVisibleOwnedDroppedAsync(string monitorId, IReadOnlyList<string> paths, StagingLease lease, Func<bool>? current = null)
    {
        current ??= CaptureDragCompletionGuard();
        try
        {
            await _viewModel.CompleteOwnedDropAsync(monitorId, paths, lease, visibleTarget: true, isCurrent: current);
        }
        finally
        {
            if (current())
            {
                _activeDragOwner = DragTargetOwner.None;
                CompleteSmartDetectorSession();
                ApplySnapshot(_viewModel.Snapshot);
            }
        }
    }

    private Func<bool> CaptureDragCompletionGuard()
    {
        var generation = _dragGeneration;
        return () => !_disposed && generation == _dragGeneration;
    }

    private void CompleteSmartDetectorSession()
    {
        var sessionId = _activeSmartSessionId;
        if (sessionId == 0)
        {
            return;
        }

        _dragDropService.CancelVerificationProbe(sessionId);
        _activeSmartSessionId = 0;
        _dragSessionDetector.NotifyOleSessionCompleted(sessionId);
    }

    private void OnDisplayTopologyChanged(object? sender, EventArgs args)
    {
        if (_topologyRefreshPending || _disposed)
        {
            return;
        }

        _topologyRefreshPending = true;
        if (!_dispatcher.TryEnqueue(() =>
        {
            _topologyRefreshPending = false;
            if (_disposed)
            {
                return;
            }

            try
            {
                var monitors = _monitorLayout.GetMonitors();
                // WM_SETTINGCHANGE is also broadcast for unrelated settings and theme changes.
                // Preserve existing WinUI input/content sites unless their monitor geometry changed.
                if (_windows.Count == _surfaceMonitors.Count && SameMonitorTopology(_surfaceMonitors, monitors))
                {
                    foreach (var window in _windows) window.RefreshAnimationRefreshRate();
                    // Explorer can move the taskbar without changing the work
                    // area. Discard a pre-broadcast probe for the previous edge.
                    ++_taskbarProbeGeneration;
                    _nextTaskbarProbe = 0;
                    RefreshTaskbarLayoutIfDue();
                    _logger.LogDebug("Display broadcast did not change monitor topology; existing island surfaces retained.");
                    return;
                }
                _rebuildingSurfaces = true;
                SetTaskbarProbeWindow(null);
                _logger.LogInformation("Rebuilding island surfaces for a changed monitor topology; old count {OldCount}, new count {NewCount}.", _surfaceMonitors.Count, monitors.Count);
                if (_placementEditingWindow is not null)
                {
                    _placementEditingWindow.CancelPlacementEdit();
                    _placementEditingWindow = null;
                    _dragSessionDetector.SetPlacementEditing(false);
                }
                ResumePlacementSuppressedWindows();

                var glowTransfers = new Dictionary<string, IslandGlowTransfer>(StringComparer.Ordinal);
                foreach (var window in _windows)
                    if (window.CaptureGlowHandoff() is { } transfer) glowTransfers[window.MonitorId] = transfer;

                foreach (var window in _windows)
                {
                    window.PlacementCommitted -= OnPlacementCommitted;
            window.PlacementEditRequested -= OnOverlayPlacementEditRequested;
                    window.PlacementCancelled -= OnPlacementCancelled;
                    window.CloseForShutdown();
                }

                _windows.Clear();
                foreach (var host in _activationHosts)
                {
                    host.DisplayTopologyChanged -= OnDisplayTopologyChanged;
                    host.Dispose();
                }

                _activationHosts.Clear();
                CreateMonitorSurfaces(monitors, glowTransfers);
                ConfigureWakeMode(_viewModel.FileDragWakeMode, force: true);
                if (_primaryMonitor is not null &&
                    !_windows.Any(window => string.Equals(
                        window.MonitorId,
                        _viewModel.ActiveMonitorId,
                        StringComparison.Ordinal)))
                {
                    _viewModel.SetActiveMonitor(_primaryMonitor.Id);
                }

                _rebuildingSurfaces = false;
                ApplySnapshot(_viewModel.Snapshot);
                _logger.LogInformation(
                    "Overlay surfaces rebuilt after a display-topology change; window count {WindowCount}, classic activation host count {HostCount}.",
                    _windows.Count,
                    _activationHosts.Count);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Display-topology refresh failed.");
            }
            finally
            {
                _rebuildingSurfaces = false;
            }
        }))
        {
            // A failed enqueue must release the gate; otherwise every later display event is
            // permanently suppressed after a dispatcher shutdown race.
            _topologyRefreshPending = false;
            _logger.LogWarning("Display-topology refresh could not be enqueued; the pending gate was released.");
        }
    }

    private void ExerciseLifecycle()
    {
        _stateMachine.Restore(0);
        _stateMachine.BeginDragApproach();
        _stateMachine.SetDragReady(true);
        _stateMachine.CompleteDrop(1);
        _stateMachine.Expand();
        _stateMachine.Collapse();
        _stateMachine.SetTemporaryItemCount(0);
        _stateMachine.CompleteDismissal();
    }

    private VisibleWindowProbe ProbeActiveVisualCenter()
    {
        return GetActiveWindow().ProbeVisibleCenter();
    }

    private bool VerifyWakeModeSwitchOwnership(FileDragWakeMode originalMode)
    {
        try
        {
            ConfigureWakeMode(FileDragWakeMode.ClassicTopEdge, force: true);
            ApplySnapshot(_viewModel.Snapshot);
            var classicTargetOwned = _activationHosts.Count == _windows.Count &&
                                     _activationHosts.All(host => host.IsIdleTargetDiscoverable());

            ConfigureWakeMode(FileDragWakeMode.Disabled, force: true);
            ApplySnapshot(_viewModel.Snapshot);
            var disabledPassThrough = _activationHosts.Count == 0 &&
                                      _windows.All(window => window.ProbeIdleTopEdgePassThrough());
            return classicTargetOwned && disabledPassThrough;
        }
        finally
        {
            ConfigureWakeMode(originalMode, force: true);
            ApplySnapshot(_viewModel.Snapshot);
        }
    }

    private bool VerifySmartObserverRegistration(FileDragWakeMode originalMode)
    {
        try
        {
            ConfigureWakeMode(FileDragWakeMode.SmartExperimental, force: true);
            var registrationCompleted = _dragSessionDetector.WaitForObserverRegistration(
                TimeSpan.FromSeconds(5));
            return registrationCompleted &&
                   _dragSessionDetector.MouseObserverRegistered &&
                   (_dragSessionDetector.ObjectDragEventsRegistered ||
                    _dragSessionDetector.SystemDragEventsRegistered);
        }
        finally
        {
            if (originalMode != FileDragWakeMode.SmartExperimental)
            {
                ConfigureWakeMode(originalMode, force: true);
                ApplySnapshot(_viewModel.Snapshot);
            }
        }
    }

    private OverlayWindow GetActiveWindow()
    {
        var activeMonitorId = _viewModel.ActiveMonitorId ?? _primaryMonitor?.Id;
        return _windows.FirstOrDefault(candidate =>
                   string.Equals(candidate.MonitorId, activeMonitorId, StringComparison.Ordinal))
               ?? throw new InvalidOperationException("No active visual Overlay Window is available.");
    }

    private static void CollectReleasedResources()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static ResourceSnapshot CaptureResources()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return new ResourceSnapshot(
            process.HandleCount,
            GetGuiResources(process.Handle, 0),
            GetGuiResources(process.Handle, 1),
            process.PrivateMemorySize64);
    }

    private sealed record ResourceSnapshot(int HandleCount, uint GdiObjects, uint UserObjects, long PrivateBytes);

    private static bool VerifyLongRunPlateau(IReadOnlyList<OverlayResourceSample> samples)
    {
        if (samples.Count != 5 || !samples.Select(sample => sample.Cycle).SequenceEqual([100, 250, 500, 750, 1_000]))
        {
            return false;
        }

        var plateauStart = samples[2];
        var plateauEnd = samples[^1];
        return plateauEnd.HandleCount - plateauStart.HandleCount <= 64 &&
               (long)plateauEnd.GdiObjects - plateauStart.GdiObjects <= 16 &&
               (long)plateauEnd.UserObjects - plateauStart.UserObjects <= 16 &&
               plateauEnd.PrivateBytes - plateauStart.PrivateBytes <= 64L * 1024 * 1024;
    }

    private enum DragTargetOwner
    {
        None,
        ActivationHost,
        VisualOverlay,
        ClassicVisualOverlay,
        SmartDetector,
    }

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(nint process, uint flags);
}

public sealed record OverlayLifecycleMetrics(
    int Cycles,
    int WindowCount,
    int ActivationHostCount,
    int HandleDelta,
    long GdiObjectDelta,
    long UserObjectDelta,
    long PrivateBytesDelta,
    bool NoContinuousFrameSubscription,
    int GeometryStressCycles,
    long RegionFailureCount,
    bool IdleTopEdgePassThrough,
    bool WakeModeSwitchVerified,
    bool SmartObserverRegistered,
    bool CompactVisualTargetDiscoverable,
    bool ExpandedVisualTargetDiscoverable,
    IReadOnlyList<OverlayResourceSample> ResourceSamples,
    bool LongRunPlateauVerified);

public sealed record OverlayResourceSample(
    int Cycle,
    int HandleCount,
    uint GdiObjects,
    uint UserObjects,
    long PrivateBytes);

public sealed record ProjectionDeletionStressMetrics(
    int Cycles,
    int FinalSpaceItemCount,
    int FinalRecentItemCount,
    long UnhandledExceptionDelta,
    long UnobservedTaskExceptionDelta,
    bool ExternalSentinelPreserved);

public sealed record VisibleOverlayDropSmokeMetrics(
    bool CompactDropAccepted,
    bool ExpandedDropAccepted,
    bool ExpandedStayedOpen,
    int AddedItemCount);
