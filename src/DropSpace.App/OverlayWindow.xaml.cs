using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DropSpace.App.Services;
using DropSpace.App.ViewModels;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Actions;
using DropSpace.Core.Island;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using DropSpace.Core.Compatibility;
using DropSpace.Core.DragDrop;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;
using DropSpace.Core.Preview;
using DropSpace.Core.Updates;
using DropSpace.Rendering;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage;
using WinRT.Interop;

namespace DropSpace.App;

public sealed partial class OverlayWindow : Window
{
    private bool _pageReducedMotion;
    private readonly IslandPageTransition _pageTransition = new();
    private readonly PagePresentation[] _pageVisuals = new PagePresentation[Enum.GetValues<IslandPage>().Length];
    private OverlayFrameGeometry? _appliedSurface;
    private (double X, double Y)? _appliedTranslation;

    // The overlay owns these page properties. A geometry tick does not
    // necessarily change a crossfade or the selected hit-test target.
    private struct PagePresentation
    {
        public TranslateTransform? Offset;
        public double? Opacity, OffsetX;
        public Visibility? Visibility;
        public bool? HitTest;
    }

    private double HistoryWidth => Math.Clamp(AvailableContentWidthPixels / _monitor.Scale - 48, 1, 920);
    private double HistoryHeight => Math.Clamp(AvailableContentHeightPixels / _monitor.Scale - 64, 1, 640);
    private bool _historyVisible;
    private bool _historyClosing;
    private bool _reserveHistorySize;
    private const double RetrievalPreviewWidth = 760;
    private const double RetrievalPreviewHeight = 580;
    private double ExpandedNaturalWidth => _historyVisible ? HistoryWidth : _retrievalVisible && RetrievalView.IsPreviewOpen ? RetrievalPreviewWidth : 560;
    private double ExpandedNaturalHeight => _historyVisible ? HistoryHeight : _retrievalVisible && RetrievalView.IsPreviewOpen ? RetrievalPreviewHeight : 340;
    private double ExpandedScale => OverlayPlacementPolicy.FitContentScale(
        AvailableContentWidthPixels, AvailableContentHeightPixels, _monitor.Scale,
        ExpandedNaturalWidth, ExpandedNaturalHeight,
        _historyVisible ? 1 : _mediaViewModel.Settings.IslandAppearance.ExpandedScale);
    private double HostContentScale => Math.Max(1, Math.Max(
        _taskbarAnchor.HasValue ? _mediaViewModel.Settings.IslandAppearance.ExpandedScale : ExpandedScale,
        _mediaViewModel.Settings.IslandAppearance.CompactScale));
    private IslandGeometry _compactSurface = IslandGeometry.EmptyCompact;
    // Reserve the full docked envelope before showing the HWND. Opening history or
    // changing tracks should only animate the region inside this stationary window.
    private double HostWidth
    {
        get
        {
            if (_taskbarAnchor is { } slot)
            {
                var width = Math.Max(Math.Max(RetrievalPreviewWidth * HostContentScale, HistoryWidth),
                    slot.AvailableWidthPixels / _monitor.Scale) * OverlayMotionValues.MaximumDropTargetScale;
                return Math.Min(width, AvailableContentWidthPixels / _monitor.Scale);
            }
            return Math.Max(Math.Max(800 * HostContentScale, _reserveHistorySize ? HistoryWidth + 40 : 0),
                _compactSurface.Width + 40);
        }
    }
    private static readonly TimeSpan AnimationTimerInterval = TimeSpan.FromMilliseconds(16);
    private double HostHeight
    {
        get
        {
            if (_taskbarAnchor is { } slot)
            {
                var height = Math.Max(Math.Max(RetrievalPreviewHeight * HostContentScale, HistoryHeight),
                    slot.CompactHeightPixels / _monitor.Scale) * OverlayMotionValues.MaximumDropTargetScale;
                return Math.Min(height, AvailableContentHeightPixels / _monitor.Scale);
            }
            var floatingHeight = OverlayPlacementPolicy.DynamicIslandTopGapDips +
                Math.Max(620 * HostContentScale, _reserveHistorySize ? HistoryHeight + 24 : 0);
            return FloatingVertical ? Math.Max(floatingHeight, _monitor.EffectiveWorkHeight / _monitor.Scale) : floatingHeight;
        }
    }
    private readonly OverlayViewModel _viewModel;
    private readonly IAppStringLocalizer _strings;
    private readonly MonitorDescriptor _monitor;
    private readonly MonitorLayoutService _monitorLayout;
    private readonly Action _openMainWindow;
    private bool _clipboardPresentationActive;
    private long _clipboardPresentationGeneration;
    private readonly ILogger<OverlayWindow> _logger;
    private readonly DragActivationCallbacks _visualDragCallbacks;
    private readonly OleDragDropService _dragDropService;
    private readonly QuickActionDialogService _quickActionDialog;
    private readonly nint _windowHandle;
    private readonly OverlayTransparentHostController _transparentHost;
    private readonly SystemVisualPreferenceService _visualPreferences;
    private readonly OverlayMaterialController _materialController;
    private readonly OverlayCompositionAnimator _compositionAnimator;
    private readonly OverlayNativeRegionController _nativeRegionController;
    private readonly IslandGlowController _glow;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueHandler _refreshGlowTarget;
    private readonly DispatcherQueueHandler _refreshMediaGeometry;
    private bool _glowRefreshPending;
    private readonly OverlayMotionOrchestrator _motion;
    private OleDropTargetRegistration? _nativeDropTarget;
    private OverlayState _previousState = OverlayState.Hidden;
    private long _lastFrameTimestamp;
    private long _lastAnimationGlowRefresh;
    private bool _isActiveWindow;
    private bool _isVisible;
    private bool _hasFrameSubscription;
    private bool _displayAnimationFrames;
    private bool _applyingAnimationFrame;
    private readonly OverlayFramePacer _framePacer = new();
    private readonly IslandMotionBlurPolicy _motionBlurPolicy = new();
    // Private diagnostic control; no settings or steady-state polling.
    private bool _motionBlurEnabled = true;
    private IslandMotionPhase _motionBlurPhase;
    private bool _hideWhenSettled;
    private long _dismissalGeneration;
    // Explicit local diagnostic sessions only. No lyric, file or account text is recorded.
    private readonly bool _islandTraceEnabled =
        string.Equals(Environment.GetEnvironmentVariable("DROPSPACE_ISLAND_TRACE"), "1", StringComparison.Ordinal);
    private string? _islandTracePresentation;
    private long _islandTraceSequence;
    private bool _islandTraceDismissalActive;
    private long _islandTraceDismissalGeneration;
    private int _islandTraceOpacityQuarter;
    private bool _suppressedForFullscreen;
    private bool _forceFullscreenPresentation;
    private OverlayState _presentedState = OverlayState.Hidden;
    private long _lastTopmostFailureLog;
    private long _regionFailureCount;
    private bool _nativeWindowSafeToShow;
    private readonly bool _supportsModernDwmAttributes;
    private long _lastNativeRecoveryAttempt;
    private readonly string _nativeConfigurationDiagnostics;
    private string _lastNativeFailureDiagnostics = "none";
    private readonly int _operatingSystemBuild;
    private bool _visualDragActive;
    private long _visualDragGeneration;
    private readonly CancellationTokenSource _windowLifetime = new();
    private OverlayResolvedPlacement _resolvedPlacement;
    private OverlayVisualPhase _visualPhase = OverlayVisualPhase.Invisible;
    private readonly OverlayPlacementEditSession _placementEdit = new();
    private readonly DispatcherQueueTimer _animationTimer;
    private readonly TypedEventHandler<DispatcherQueueTimer, object> _animationTimerHandler;
    private bool _placementEditActive;
    private readonly DispatcherQueueTimer _rightHoldTimer;
    private Microsoft.UI.Xaml.Input.Pointer? _rightHoldPointer;
    private long _rightHoldGeneration;
    private long _rightHoldStartedAt;
    private bool _rightHoldRequestPending;
    private bool _suppressedForPlacementEdit;
    private TaskCompletionSource<object?>? _motionSettled;
    private int _positionedHostWidthPixels = -1;
    private int _positionedHostHeightPixels = -1;
    private int _positionedHostLeftPixels = int.MinValue;
    private int _positionedHostTopPixels = int.MinValue;
    private bool? _noActivateApplied;
    private bool _nativeWindowShown;
    private readonly DropSpace.Core.Island.IslandExperienceCoordinator _experience;
    private readonly MediaViewModel _mediaViewModel;
    private readonly WidgetViewModel _widgetViewModel;
    private readonly Services.Dlc.FeatureModuleRuntime? _modules;
    private OverlaySnapshot? _presentationSnapshot;
    private bool _mediaGeometryRefreshPending;
    private bool _preparingMediaGeometry;
    private readonly long? _compactPanelVisibilityToken;
    private readonly long? _expandedPanelVisibilityToken;
    private FrameworkElement? _quickPanelFocusRoot;
    private RoutedEventHandler? _quickPanelFocusLoaded;
    private EventHandler<object>? _quickPanelFocusLayout;
    private MediaSessionSnapshot? _lastGlowSession;
    private IslandGlowTransfer? _glowTransfer;

    internal IslandGlowTransfer? CaptureGlowHandoff()
    {
        if (!_isVisible || !GlowContinuationAllowed() || _lastGlowSession is not { } session ||
            !session.IsSameTrack(_mediaViewModel.Session) || _glow.CaptureVisualState() is not { } state) return null;
        return new(new LyricsGlowHandoff(MonitorId, session with { Artwork = null }, state), Stopwatch.GetTimestamp());
    }

    internal void StageGlowHandoff(IslandGlowTransfer transfer) => _glowTransfer = transfer;

    private bool GlowContinuationAllowed()
    {
        var preferences = _visualPreferences.Current;
        return !_closing && !_suppressedForPlacementEdit && !_placementEditActive && !_suppressedForFullscreen &&
            _mediaViewModel.IsPlaying && _mediaViewModel.Settings.Lyrics.GlowMode is LyricsGlowMode.AiLyrics or LyricsGlowMode.Music &&
            !preferences.HighContrast && preferences.AdvancedEffectsEnabled;
    }

    public OverlayWindow(
        OverlayViewModel viewModel,
        IAppStringLocalizer strings,
        MonitorDescriptor monitor,
        MonitorLayoutService monitorLayout,
        IWindowsCapabilityService capabilities,
        OleDragDropService dragDropService,
        QuickActionDialogService quickActionDialog,
        DragActivationCallbacks dragCallbacks,
        Action openMainWindow,
        ILogger<OverlayWindow> logger,
        SystemVisualPreferenceService visualPreferences,
        DropSpace.Core.Island.IslandExperienceCoordinator experience,
        MediaViewModel mediaViewModel,
        WidgetViewModel widgetViewModel,
        ClipboardIslandViewModel clipboardViewModel,
        SystemActivityViewModel systemActivityViewModel,
        IslandRetrievalViewModel retrievalViewModel,
        Services.Dlc.FeatureModuleRuntime? modules = null)
    {
        _logger = logger;
        try
        {
            _windowHandle = WindowNative.GetWindowHandle(this);
            _transparentHost = new OverlayTransparentHostController(_windowHandle);
            Closed += OnTransparentHostClosed;
            _viewModel = viewModel;
            _widgetViewModel = widgetViewModel;
            _modules = modules;
            _strings = strings;
            _monitor = monitor;
            _monitorLayout = monitorLayout;
            _openMainWindow = openMainWindow;
            _visualDragCallbacks = dragCallbacks;
            _dragDropService = dragDropService;
            _quickActionDialog = quickActionDialog;
            _visualPreferences = visualPreferences;
            _experience = experience; _mediaViewModel = mediaViewModel;
            _operatingSystemBuild = capabilities.Snapshot.OperatingSystem.Build;
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            _refreshGlowTarget = RefreshGlowTarget;
            _refreshMediaGeometry = RefreshMediaGeometry;
            _animationTimerHandler = OnTimerAnimationFrame;
            _animationTimer = _dispatcher.CreateTimer();
            _animationTimer.Interval = TimeSpan.FromMilliseconds(16);
            _animationTimer.IsRepeating = true;
            _animationTimer.Tick += _animationTimerHandler;
            try
            {
                InitializeComponent();
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Overlay-window XAML initialization failed.", exception);
            }

            XamlResourceOverride.Apply(this, "OverlayWindow");
            Root.DataContext = viewModel;
            RetrievalView.Initialize(retrievalViewModel, strings, IsReducedMotion);
            _ = LoadBrandLogoAsync();
            _rightHoldTimer = _dispatcher.CreateTimer();
            _rightHoldTimer.Interval = OverlayPlacementEditSession.HoldDuration;
            _rightHoldTimer.IsRepeating = false;
            _rightHoldTimer.Tick += OnRightHoldTimerTick;
            MusicCompact.SetActive(false);
            _compactPanelVisibilityToken = CompactPanel.RegisterPropertyChangedCallback(
                UIElement.VisibilityProperty, OnCompactPanelVisibilityChanged);
            MusicCompact.ViewModel = mediaViewModel;
            MusicExpanded.SetActive(false);
            _expandedPanelVisibilityToken = ExpandedPanel.RegisterPropertyChangedCallback(
                UIElement.VisibilityProperty, OnExpandedPanelVisibilityChanged);
            MusicExpanded.ViewModel = mediaViewModel;
            WidgetsExpanded.ViewModel = widgetViewModel;
            WidgetsExpanded.SetModuleRuntime(modules, strings);
            WidgetsExpanded.MusicWindowRequested += (_, _) => { if (!_closing) MusicWindowRequested?.Invoke(this, EventArgs.Empty); };
            WidgetsExpanded.PinnedRequested += (_, _) => { if (_closing) return; _openMainWindow(); _experience.Collapse(); _viewModel.Collapse(); };
            ClipboardExpanded.ViewModel = clipboardViewModel;
            ClipboardExpanded.Unloaded += (_, _) => SetClipboardPresentationActive(false);
            ActivityCompact.DataContext = systemActivityViewModel;
            MusicCompact.IdealWidthChanged += OnMediaGeometryChanged;
            _materialController = new OverlayMaterialController(
                AcrylicBackdrop,
                FallbackSurface,
                capabilities,
                _windowHandle,
                Root,
                AdvanceCapturedFrame,
                () => _monitorLayout.GetCachedRefreshRateHz(MonitorId));
            // The stationary glass plane and moving controls fade together.
            _compositionAnimator = new OverlayCompositionAnimator(
                Root,
                CompactPanel,
                DragPanel,
                ExpandedPanel,
                CompactContentScaleHost,
                InteractionTintOverlay);
            _motion = new OverlayMotionOrchestrator(OverlayMotionValues.Hidden, _compositionAnimator);
            // Register pointer feedback only after its animation owner is ready.
            Surface.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnSurfacePointerPressed), true);
            Surface.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnSurfacePointerReleased), true);
            Surface.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, args) =>
            {
                _motion.ApplyPress(false, IsReducedMotion());
                if (_rightHoldPointer?.PointerId == args.Pointer.PointerId) CancelRightHold();
            }), true);
            Surface.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, args) =>
            {
                _motion.ApplyPress(false, IsReducedMotion());
                if (_rightHoldPointer?.PointerId == args.Pointer.PointerId) CancelRightHold();
            }), true);
            Root.ActualThemeChanged += OnIslandThemeChanged;
            ApplyTheme(mediaViewModel.Settings.IslandAppearance.Theme);
            _materialController.Apply(_visualPreferences.Resolve(viewModel.MotionPreference));
            _visualPreferences.Changed += OnSystemVisualPreferencesChanged;

            var presenter = AppWindow.Presenter as OverlappedPresenter
                ?? throw new InvalidOperationException("Overlay window requires its existing overlapped presenter.");
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            AppWindow.IsShownInSwitchers = false;
            SystemBackdrop = new IslandTransparentBackdrop();
            _nativeRegionController = new OverlayNativeRegionController(_windowHandle);
            _glow = new IslandGlowController(_windowHandle, _monitor.Scale, _dispatcher, logger);
            ApplyDockEdge();
            _mediaViewModel.PropertyChanged += OnGlowMediaChanged;
            MusicCompact.TranslationVisibilityChanged += OnGlowTranslationVisibilityChanged;
            MusicExpanded.TranslationVisibilityChanged += OnGlowTranslationVisibilityChanged;
            _supportsModernDwmAttributes = capabilities.IsAvailable(WindowsCapability.ModernDwmAttributes);
            var nativeConfiguration = OverlayWindowInterop.ConfigureVisualWindow(
                _windowHandle,
                capabilities.IsAvailable(WindowsCapability.ModernDwmAttributes));
            foreach (var failure in nativeConfiguration.Failures)
            {
                LogNativeFailure(failure);
            }
            _nativeConfigurationDiagnostics = nativeConfiguration.Failures.Count == 0
                ? "none"
                : string.Join(
                    "|",
                    nativeConfiguration.Failures.Select(failure =>
                        $"{failure.Operation}:critical={failure.Critical},win32={failure.Win32Error},hr=0x{failure.HResult:X8}"));
            _resolvedPlacement = ResolvePlacement(
                FileDragWakeMode.SmartExperimental,
                new OverlayMonitorPlacement(OverlayPlacementMode.Automatic, 0, 0));
            var hostGeometrySafe = PositionFixedHost();
            // A newly-created WinUI HWND can report its pre-layout client size until the first
            // show/layout pass. Keep the native configuration result authoritative here and
            // revalidate the fixed client surface immediately before every visible transition.
            _nativeWindowSafeToShow = nativeConfiguration.IsSafeToShow;
            if (!hostGeometrySafe)
            {
                _logger.LogWarning(
                    "Overlay HWND {WindowHandle} on monitor {MonitorId} did not report its fixed client geometry during initial construction; it will be revalidated before showing.",
                    _windowHandle,
                    _monitor.Id);
            }
            if (!nativeConfiguration.IsSafeToShow)
            {
                _logger.LogError(
                    "Overlay HWND {WindowHandle} on monitor {MonitorId} will remain hidden because its borderless native configuration was not safe to show.",
                    _windowHandle,
                    _monitor.Id);
            }
            if (!_nativeRegionController.ApplyEmpty(out var emptyRegionFailure))
            {
                LogNativeFailure(emptyRegionFailure);
                _nativeWindowSafeToShow = false;
            }
            TraceIslandEvent("native-hide-initial");
            if (!OverlayWindowInterop.Hide(_windowHandle, out var hideFailure))
            {
                LogNativeFailure(hideFailure);
                _nativeWindowSafeToShow = false;
            }
            // The keyboard Quick Panel can receive system close commands. Its ordinary
            // close means dismissing this reusable surface, not destroying its HWND.
            AppWindow.Closing += OnAppWindowClosing;
            _appWindowClosingSubscribed = true;
        }
        catch
        {
            RetireWindowResources();
            try { Closed -= OnTransparentHostClosed; }
            catch (Exception exception) { _logger.LogError(exception, "Overlay close-observer cleanup failed during construction."); }
            try { Close(); }
            catch (Exception exception) { _logger.LogError(exception, "Failed to close an incompletely initialized overlay."); }
            throw;
        }
    }

    private void OnTransparentHostClosed(object sender, WindowEventArgs args)
    {
        _windowClosed = true;
        // Forced/native closure can bypass the cancellable AppWindow closing event.
        // It must still retire every owner, even when CloseForShutdown was not used.
        RetireWindowResources();
        Closed -= OnTransparentHostClosed;
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_shutdownStarted || _closing) return;
        args.Cancel = true;
        CancelRightHold();
        if (_placementEditActive) CancelPlacementEdit();
        // PlacementCancelled first releases the service's editing state and restores
        // other monitor surfaces; this final dismissal then owns their presentation.
        _experience.DismissNow();
    }

    public string MonitorId => _monitor.Id;
    internal MonitorDescriptor SurfaceMonitor => _monitor;

    internal void ApplyTheme(ThemePreference preference)
    {
        if (_closing) return;
        _materialController.SetAppearance(_mediaViewModel.Settings.IslandAppearance);
        // Glass always needs the light foreground/control palette. Keep the saved
        // Acrylic preference intact so switching back restores it. Default retains
        // Windows app appearance; the main settings window keeps its own preference.
        Root.RequestedTheme = _mediaViewModel.Settings.IslandAppearance.MaterialStyle == IslandMaterialStyle.LiquidGlass
            ? ElementTheme.Dark : preference switch
        {
            ThemePreference.Light => ElementTheme.Light,
            ThemePreference.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
    }

    private void OnIslandThemeChanged(FrameworkElement sender, object args)
    {
        if (_closing) return;
        // Retire captured Acrylic motion frames before presenting the new palette.
        ResetMotionBlur();
        _materialController.Apply(_visualPreferences.Resolve(_viewModel.MotionPreference));
    }

    public bool IsPlacementEditing => _placementEditActive;

    internal string NativeVisibilityDiagnostics =>
        $"active={_isActiveWindow},safe={_nativeWindowSafeToShow},visible={_isVisible},phase={_visualPhase}," +
        $"regions={RegionFailureCount},regionSkips={_nativeRegionController.SkippedUpdates}," +
        $"acrylic={_materialController.IsUsingDesktopAcrylic},configuration={_nativeConfigurationDiagnostics}," +
        $"lastFailure={_lastNativeFailureDiagnostics}";

    public event EventHandler<OverlayPlacementEditEventArgs>? PlacementCommitted;
    public event EventHandler<string>? PlacementEditRequested;

    public event EventHandler? PlacementCancelled;
    public event EventHandler? MusicWindowRequested;

    internal bool HasActiveFrameSubscription => _hasFrameSubscription;

    internal long RegionFailureCount => Interlocked.Read(ref _regionFailureCount);

    internal void VerifyLocalizedResources()
    {
        VerifyResourceValue(Title, "OverlayWindow.Title");
        VerifyResourceValue(ExpandedTitleText.Text, "OverlayExpandedTitle.Text");
        VerifyResourceValue(ExpandedSubtitleText.Text, "OverlayExpandedSubtitle.Text");
        VerifyResourceValue(RemoveHintText.Text, "OverlayRemoveHint.Text");
        VerifyResourceValue(OpenMainButton.Content, "OverlayOpenMainButton.Content");
        VerifyResourceValue(DropTargetTitleText.Text, "OverlayDropTargetTitle.Text");
        VerifyResourceValue(PlacementEditHintText.Text, "OverlayPlacementEditHint.Text");
        if (string.IsNullOrWhiteSpace(AutomationProperties.GetName(CompactPanel)))
        {
            throw new InvalidOperationException("Localized overlay accessibility name did not resolve.");
        }
    }

    internal void VerifyTransientNativeRecoveryForSmoke()
    {
        var originalHandle = _windowHandle;
        HideForNativeFailure();
        _lastNativeRecoveryAttempt = Environment.TickCount64;
        EnsureVisualHostShown(false);
        if (_nativeWindowSafeToShow || _isVisible)
            throw new InvalidOperationException("A backoff-protected native failure must remain hidden.");
        _lastNativeRecoveryAttempt = 0;
        EnsureVisualHostShown(false);
        if (!_nativeWindowSafeToShow || !_nativeWindowShown || !_isVisible || _windowHandle != originalHandle)
            throw new InvalidOperationException("A transient native failure did not recover on the same HWND.");
        var wasClosing = _closing;
        try
        {
            _closing = true;
            if (TryRecoverNativeSurface()) throw new InvalidOperationException("Closing windows must not recover.");
        }
        finally { _closing = wasClosing; }
        HideImmediately();
        VerifyGlowHandoffLifecycleForSmoke();
    }

    private void VerifyGlowHandoffLifecycleForSmoke()
    {
        var wasSuppressed = _suppressedForFullscreen;
        var snapshot = new LyricsGlowVisualState(.2, 3, .5, .3, .2, .1, .4, .5, .2);
        IslandGlowTransfer Transfer() => new(new LyricsGlowHandoff(MonitorId, _mediaViewModel.Session, snapshot), Stopwatch.GetTimestamp());
        try
        {
            // Exercise the actual native first-show order, including its initial
            // transparent ApplyMotionFrame before _isVisible becomes true.
            var pending = Transfer();
            StageGlowHandoff(pending);
            EnsureVisualHostShown(false);
            if (!_isVisible || !ReferenceEquals(pending, _glowTransfer))
                throw new InvalidOperationException("Pre-show geometry discarded the staged glow continuation.");
            HideImmediately();
            StageGlowHandoff(Transfer());
            BeginFullscreenSuppression(_viewModel.Snapshot, FileDragWakeMode.Disabled);
            if (_glowTransfer is not null)
                throw new InvalidOperationException("Initial fullscreen suppression retained a stale glow continuation.");
            _glow.VerifyFrameCaptureFenceForSmoke();
        }
        finally
        {
            _suppressedForFullscreen = wasSuppressed;
            HideImmediately();
        }
    }

    internal VisibleWindowProbe ProbeVisibleCenter()
    {
        var region = CurrentSurfaceRegion();
        var x = _resolvedPlacement.HostLeftPixels + region.LeftPixels + region.WidthPixels / 2;
        var y = _resolvedPlacement.HostTopPixels + region.TopPixels + region.HeightPixels / 2;
        var probe = OverlayWindowInterop.ProbeWindowAtPoint(_windowHandle, x, y);
        _logger.LogInformation(
            "Visible Overlay center probe on monitor {MonitorId}: point {X},{Y}, root HWND {RootWindow}, WindowFromPoint {DiscoveredWindow}, class {WindowClassName}, root-or-descendant={Owned}.",
            _monitor.Id,
            x,
            y,
            probe.RootWindow,
            probe.DiscoveredWindow,
            probe.WindowClassName,
            probe.IsRootOrDescendant);
        return probe;
    }

    private void VerifyResourceValue(object? actual, string key)
    {
        if (!string.Equals(actual as string, _strings.Get(key), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Localized Overlay XAML resource '{key}' did not resolve.");
        }
    }

    private void LogNativeFailure(OverlayNativeFailure? failure)
    {
        if (failure is null)
        {
            return;
        }

        _lastNativeFailureDiagnostics =
            $"{failure.Operation}:critical={failure.Critical},win32={failure.Win32Error},hr=0x{failure.HResult:X8}";
        var level = failure.Critical ? LogLevel.Error : LogLevel.Warning;
        _logger.Log(
            level,
            "Overlay native operation {Operation} failed on monitor {MonitorId}, HWND {WindowHandle}, scale {Scale:F2}, OS build {OperatingSystemBuild}; win32Error={Win32Error}, hresult=0x{HResult:X8}.",
            failure.Operation,
            _monitor.Id,
            _windowHandle,
            _monitor.Scale,
            _operatingSystemBuild,
            failure.Win32Error,
            failure.HResult);
    }

    internal Task RunSyntheticCfHDropAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        var region = CurrentSurfaceRegion();
        var point = new NativePoint(
            _resolvedPlacement.HostLeftPixels + region.LeftPixels + region.WidthPixels / 2,
            _resolvedPlacement.HostTopPixels + region.TopPixels + region.HeightPixels / 2);
        var target = _nativeDropTarget
            ?? throw new InvalidOperationException("The visible Overlay OLE target is not currently registered.");
        return target.RunSyntheticCfHDropAsync(paths, point, cancellationToken);
    }

    internal bool TryEnsureNativeDropTargetForSmoke()
    {
        if (!_isVisible || !_nativeWindowSafeToShow ||
            _presentedState is not (OverlayState.Compact or OverlayState.Expanded))
        {
            return false;
        }

        EnsureNativeDropTargetRegistered();
        return _nativeDropTarget is not null;
    }

    internal long RunGeometryStress(int cycles)
    {
        if (cycles is < 1 or > 1_000)
        {
            throw new ArgumentOutOfRangeException(nameof(cycles));
        }

        var failuresBefore = RegionFailureCount;
        var topOffset = OverlayPlacementPolicy.GetTopOffsetDips(
            FileDragWakeMode.SmartExperimental,
            _monitor.Scale);
        var compact = CreateMotionTarget(OverlayState.Compact, topOffset);
        var ready = CreateMotionTarget(OverlayState.DragReady, topOffset);
        var expanded = CreateMotionTarget(OverlayState.Expanded, topOffset);
        var controller = new OverlayMotionController(compact);
        for (var cycle = 0; cycle < cycles; cycle++)
        {
            controller.SetTarget(ready, reducedMotion: false);
            ApplyStressFrames(controller, 2 + cycle % 5);
            controller.SetTarget(compact, reducedMotion: false);
            ApplyStressFrames(controller, 1 + cycle % 4);
            controller.SetTarget(expanded, reducedMotion: false);
            ApplyStressFrames(controller, 1 + cycle % 3);
            controller.SetTarget(compact, reducedMotion: false);
            ApplyStressFrames(controller, 2 + cycle % 6);
        }

        for (var frame = 0; frame < 600 && controller.IsAnimating; frame++)
        {
            ApplyStressFrames(controller, 1);
        }

        if (controller.IsAnimating || !controller.Current.IsApiSafe())
        {
            throw new InvalidOperationException("The real overlay geometry stress did not settle to an API-safe frame.");
        }

        return RegionFailureCount - failuresBefore;
    }

    private void ApplyStressFrames(OverlayMotionController controller, int frames)
    {
        for (var frame = 0; frame < frames; frame++)
        {
            controller.Step(TimeSpan.FromMilliseconds(16));
            if (!controller.Current.IsApiSafe())
            {
                throw new InvalidOperationException($"Unsafe overlay motion frame: {controller.Current}.");
            }

            if (!ApplyMotionFrame(controller.Current))
            {
                throw new InvalidOperationException("The overlay native region could not be applied during geometry stress.");
            }
        }
    }

    public void ApplySnapshot(
        OverlaySnapshot snapshot,
        bool isActiveWindow,
        bool activationEnabled,
        FileDragWakeMode wakeMode,
        OverlayMonitorPlacement placement)
    {
        if (_closing) return;
        var requestTime = Stopwatch.GetTimestamp();
        if (!_mediaViewModel.Settings.IslandAppearance.RightClickHoldToMove) CancelRightHold();
        _presentationSnapshot = snapshot;
        // The gesture owns a frozen compact footprint until confirm/cancel.
        if (_placementEditActive) return;
        var previousAnchor = _taskbarAnchor;
        RefreshTaskbarAnchor();
        // A new monitor has no measured slot yet. Its first visible frame should
        // already be at the dock, including a cold start from a drag or hotkey.
        if (!_isVisible && isActiveWindow && activationEnabled && TaskbarPlacementEnabled &&
            TaskbarLayout is null && snapshot.State is not (OverlayState.Hidden or OverlayState.Dismissing))
            return;
        if (!isActiveWindow || !activationEnabled || snapshot.State == OverlayState.Hidden ||
            (_historyClosing && snapshot.State == OverlayState.Expanded))
            _historyVisible = false;
        _historyClosing = _historyVisible && snapshot.State != OverlayState.Expanded;
        if (!isActiveWindow || !activationEnabled || snapshot.State == OverlayState.Hidden ||
            (_retrievalClosing && snapshot.State == OverlayState.Expanded)) CloseRetrieval();
        // Keep the outgoing search surface during physical collapse. Restoring
        // its parent now would flash the last page behind a successful copy.
        _retrievalClosing = _retrievalVisible && snapshot.State != OverlayState.Expanded;
        var page = _experience.Current.Page;
        _pageReducedMotion = IsReducedMotion();
        var immediate = _pageReducedMotion || snapshot.State != OverlayState.Expanded || _motion.Current.ExpandedContent < 0.01;
        _pageTransition.Select(page, immediate);
        _pageTransition.SelectSearch(_retrievalVisible, immediate || _historyVisible);
        ApplyPageTransition();
        PreviousPageRail.Visibility = page == DropSpace.Core.Island.IslandPage.Widgets ? Visibility.Collapsed : Visibility.Visible;
        NextPageRail.Visibility = page == DropSpace.Core.Island.IslandPage.Clipboard ? Visibility.Collapsed : Visibility.Visible;
        UpdateExpandedContentLayout();
        var mediaCompact = _experience.Current.CompactContent == DropSpace.Core.Island.IslandContentKind.Music;
        var activityCompact = _experience.Current.CompactContent is DropSpace.Core.Island.IslandContentKind.Notification or DropSpace.Core.Island.IslandContentKind.Volume;
        ActivityCompact.Visibility = activityCompact ? Visibility.Visible : Visibility.Collapsed;
        MusicCompact.Visibility = mediaCompact ? Visibility.Visible : Visibility.Collapsed;
        var variant = _experience.Current.Variant;
        // Module text fills only an already-visible idle resident surface. Host content wins.
        (string Id, DropSpace.Core.Dlc.ModuleManifest Manifest, DropSpace.Core.Dlc.ModuleIslandContent Content)? moduleIdle =
            variant == IslandPresentationVariant.Idle && !mediaCompact && !activityCompact &&
            _mediaViewModel.Settings.IslandAppearance.Resident ? _modules?.IslandContents.FirstOrDefault() : null;
        var moduleText = moduleIdle is { Manifest: not null } module
            ? DropSpace.Core.Dlc.ModuleContract.Text(module.Manifest, module.Content.Compact, _strings.Culture.Name)
            : string.Empty;
        var hasModuleText = !string.IsNullOrWhiteSpace(moduleText);
        ModuleCompactText.Text = moduleText;
        ModuleCompactText.Visibility = hasModuleText ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(ModuleCompactText, moduleText);
        FileCompactContent.Visibility = variant is IslandPresentationVariant.SingleFile or IslandPresentationVariant.MultipleFiles ? Visibility.Visible : Visibility.Collapsed;
        var idleDisplay = variant is IslandPresentationVariant.EmptyWake or IslandPresentationVariant.Idle
            ? _mediaViewModel.Settings.IslandAppearance.IdleDisplay : IslandIdleDisplay.None;
        EmptyWakeLogo.Visibility = idleDisplay == IslandIdleDisplay.Logo ? Visibility.Visible : Visibility.Collapsed;
        IdleClock.Visibility = idleDisplay == IslandIdleDisplay.Time ? Visibility.Visible : Visibility.Collapsed;
        if (idleDisplay == IslandIdleDisplay.Time && isActiveWindow && activationEnabled && snapshot.State == OverlayState.Compact)
            UpdateIdleClock();
        PrepareCompactMediaLayout();
        // Hidden islands retain dirty media state without doing presentation work.
        // Resolve it before selecting the first visible compact geometry.
        if (isActiveWindow && activationEnabled && mediaCompact && snapshot.State == OverlayState.Compact)
        {
            var wasPreparingMediaGeometry = _preparingMediaGeometry;
            _preparingMediaGeometry = true;
            try { MusicCompact.RefreshForPresentation(); }
            finally { _preparingMediaGeometry = wasPreparingMediaGeometry; }
        }
        if (isActiveWindow && activationEnabled && snapshot.State == OverlayState.Expanded && !_historyVisible && !_retrievalVisible && page == IslandPage.Music)
            MusicExpanded.RefreshForPresentation();
        ApplyCompactContentLayout(variant, hasModuleText, mediaCompact);
        if (_suppressedForPlacementEdit)
        {
            HideImmediately();
            return;
        }

        if (_visualPhase == OverlayVisualPhase.Exiting && snapshot.State is not (OverlayState.Dismissing or OverlayState.Hidden))
        {
            _visualPhase = OverlayVisualPhase.Reversing;
        }
        else if (snapshot.State is OverlayState.Dismissing or OverlayState.Hidden)
        {
            CancelRightHold();
            _visualPhase = OverlayVisualPhase.Exiting;
        }
        else if (!_isVisible)
        {
            _visualPhase = OverlayVisualPhase.Entering;
        }

        _isActiveWindow = isActiveWindow && activationEnabled;
        if (!_isActiveWindow)
        {
            HideImmediately();
            return;
        }

        var settings = _mediaViewModel.Settings;
        var fullscreen = FullscreenOverlayPolicy.Resolve(snapshot.State,
            settings.IslandAppearance.ForceShowOverFullscreen,
            _monitorLayout.IsForegroundFullscreen(_monitor));
        _forceFullscreenPresentation = fullscreen.KeepTopmost;
        snapshot = snapshot with { State = fullscreen.State };
        _presentedState = fullscreen.State;
        // The coordinator has already applied permission and the unified hide delay.

        if (_suppressedForFullscreen)
        {
            _logger.LogInformation(
                "Full-screen suppression ended on monitor {MonitorId}; restoring the overlay with its current spring state.",
                _monitor.Id);
        }

        _suppressedForFullscreen = false;
        _hideWhenSettled = snapshot.State == OverlayState.Dismissing;
        if (_hideWhenSettled) _dismissalGeneration = _experience.HideGeneration;
        TraceIslandPresentation(snapshot.State);
        var previousPlacement = _resolvedPlacement;
        SetPlacement(ResolvePresentationPlacement(wakeMode, placement));
        if (!PositionFixedHost())
        {
            HideForNativeFailure();
            return;
        }

        if (snapshot.State == OverlayState.Hidden)
        {
            HideImmediately();
            _previousState = snapshot.State;
            return;
        }

        // Publish the new client-space hit region in the same dispatcher turn as
        // the HWND move, even when the spring is settled or motion is reduced.
        if (_isVisible && (previousPlacement.Anchor.HasValue || _resolvedPlacement.Anchor.HasValue) &&
            (previousAnchor != _taskbarAnchor || previousPlacement != _resolvedPlacement) &&
            !ApplyMotionFrame(_motion.Current))
            return;

        var topOffset = _resolvedPlacement.SurfaceTopOffsetDips;
        var target = CreateMotionTarget(snapshot.State, topOffset);

        if (_taskbarAnchor.HasValue && _directDropBounds is { } dropBounds &&
            snapshot.State is OverlayState.DragApproaching or OverlayState.DragReady)
            target = target with
            {
                Width = Math.Max(target.Width, dropBounds.WidthPixels / _monitor.Scale),
                Height = Math.Max(target.Height, dropBounds.HeightPixels / _monitor.Scale),
            };

        // Hidden has TopOffset=0 because it is independent of monitor placement.
        // Anchor it while the body is still transparent; otherwise opacity can lead
        // the top-offset spring and expose a clipped halo during the first frames.
        var anchored = OverlayPlacementPolicy.AnchorInvisibleSurface(_motion.Current, _resolvedPlacement);
        if (anchored != _motion.Current) _motion.SnapTo(anchored);
        EnsureVisualHostShown(fullscreen.AllowActivation);
        MaintainFullscreenVisibility();
        var showingPage = snapshot.State == OverlayState.Expanded && !_historyVisible && !_retrievalVisible;
        _mediaViewModel.SetPresentationVisible(this, _isVisible && (snapshot.State == OverlayState.Compact && mediaCompact ||
            showingPage && page == IslandPage.Music));
        WidgetsExpanded.SetActive(showingPage && page == IslandPage.Widgets);
        SetClipboardPresentationActive(_isVisible && showingPage && page == IslandPage.Clipboard);
        PrepareContentForTarget(target);
        if (_previousState == OverlayState.DragReady && snapshot.State == OverlayState.Compact &&
            snapshot.Transition?.Cause is OverlayTransitionCause.DropCompleted or OverlayTransitionCause.VisibleDropCompleted)
        {
            _motion.PulseDropTarget(OverlayMotionTokens.DropConfirmationScale);
        }

        var reducedMotion = _pageReducedMotion;
        var expandedTransition = (_previousState == OverlayState.Expanded) != (snapshot.State == OverlayState.Expanded);
        if (expandedTransition && !reducedMotion)
        {
            ResetMotionBlur();
            if (_motionBlurEnabled) _materialController.PrepareMotion();
            _motionBlurPhase = snapshot.State == OverlayState.Expanded
                ? IslandMotionPhase.Opening : IslandMotionPhase.Closing;
        }
        else if (reducedMotion) ResetMotionBlur();
        _motion.SetTarget(target, reducedMotion);
        MusicCompact.SetGeometrySettled(!_motion.IsGeometryAnimating);
        StartAnimationFrames(preferDisplayCadence: !reducedMotion, requestTime);
        _previousState = snapshot.State;
        UpdateGlowTarget();
        // All reduced-motion profiles are instantaneous. A stale display
        // deadline or a timer tick must not defer the actual hit region.
        if (reducedMotion && !_hideWhenSettled && !_applyingAnimationFrame)
        {
            if (_displayAnimationFrames) UseTimerAnimationFrames();
            OnAnimationFrame();
        }
    }

    private bool _closing;
    private bool _shutdownStarted;
    private bool _windowClosed;
    private bool _appWindowClosingSubscribed;

    public void CloseForShutdown()
    {
        if (_shutdownStarted) return;
        RetireWindowResources();
        if (!_windowClosed) Close();
    }

    private void RetireWindowResources()
    {
        if (_shutdownStarted) return;
        _shutdownStarted = true;
        _glowTransfer = null;
        // Construction can fail after installing global observers but before every
        // resource exists. Fence callbacks first and retire each initialized owner.
        _closing = true;
        if (_appWindowClosingSubscribed)
        {
            _appWindowClosingSubscribed = false;
            Cleanup("window closing observer", () => AppWindow.Closing -= OnAppWindowClosing);
        }
        Cleanup("Quick Panel focus request", CancelQuickPanelFocus);
        Cleanup("Retrieval projection", () => RetrievalView.Shutdown());
        _presentationSnapshot = null;
        Cleanup("right-hold gesture", CancelRightHold);
        if (_visualPreferences is { } preferences)
            Cleanup("visual preference observer", () => preferences.Changed -= OnSystemVisualPreferencesChanged);
        if (_mediaViewModel is { } media)
            Cleanup("media observer", () => media.PropertyChanged -= OnGlowMediaChanged);
        if (Root is { } root) Cleanup("theme observer", () => root.ActualThemeChanged -= OnIslandThemeChanged);
        if (MusicCompact is { } compact)
        {
            Cleanup("compact translation observer", () => compact.TranslationVisibilityChanged -= OnGlowTranslationVisibilityChanged);
            Cleanup("compact geometry observer", () => compact.IdealWidthChanged -= OnMediaGeometryChanged);
        }
        if (MusicExpanded is { } expanded)
            Cleanup("expanded translation observer", () => expanded.TranslationVisibilityChanged -= OnGlowTranslationVisibilityChanged);
        Cleanup("motion blur", ResetMotionBlur);
        Cleanup("animation timer", () => _animationTimer?.Stop());
        if (_displayAnimationFrames)
            Cleanup("display frame observer", () => CompositionFrames.Tick -= OnDisplayAnimationFrame);
        _displayAnimationFrames = false;
        _hasFrameSubscription = false;
        _framePacer.Reset();
        if (_animationTimer is { } animationTimer) Cleanup("animation timer observer", () => animationTimer.Tick -= _animationTimerHandler);
        Cleanup("window cancellation", _windowLifetime.Cancel);
        Cleanup("content dialogs", () => Views.ContentDialogLifetime.RetireRoot(Root?.XamlRoot));
        if (_rightHoldTimer is { } rightHoldTimer)
            Cleanup("right-hold timer observer", () => rightHoldTimer.Tick -= OnRightHoldTimerTick);
        if (_placementEditActive) Cleanup("placement editing", EndPlacementEditVisuals);
        _suppressedForPlacementEdit = false;
        Cleanup("native drop target", RevokeNativeDropTarget);
        if (_compactPanelVisibilityToken is { } compactToken)
            Cleanup("compact visibility observer", () => CompactPanel.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, compactToken));
        if (_expandedPanelVisibilityToken is { } expandedToken)
            Cleanup("expanded visibility observer", () => ExpandedPanel.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, expandedToken));
        Cleanup("compact media", () => MusicCompact?.SetActive(false));
        Cleanup("expanded media", () => MusicExpanded?.SetActive(false));
        Cleanup("widgets", () => WidgetsExpanded?.SetActive(false));
        Cleanup("clipboard", () => SetClipboardPresentationActive(false));
        Cleanup("media presentation", () => _mediaViewModel?.SetPresentationVisible(this, false));
        Cleanup("media glow", () => _mediaViewModel?.SetIslandGlowActive(this, false));
        Cleanup("glow resources", () => _glow?.Dispose());
        Cleanup("motion resources", () => _motion?.Dispose());
        // Motion construction itself can fail after the compositor was assigned.
        Cleanup("composition resources", () => _compositionAnimator?.Dispose());
        Cleanup("material resources", () => _materialController?.Dispose());
        Cleanup("transparent host hook", () => _transparentHost?.Dispose());
        Cleanup("window cancellation resources", _windowLifetime.Dispose);

        void Cleanup(string stage, Action action)
        {
            try { action(); }
            catch (Exception exception) { _logger.LogError(exception, "Overlay retirement failed at {Stage}; remaining cleanup will continue.", stage); }
        }
    }

    private void OnGlowMediaChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_closing) return;
        if (args.PropertyName == nameof(MediaViewModel.IsIslandGlowActive)) return;
        // Settings, ownership and track changes still run immediately. Pure
        // clock/audio frames cannot light an inactive window or an off target.
        if (_glowTransfer is null && (!_isActiveWindow || !_isVisible ||
            _mediaViewModel.Settings.Lyrics.GlowMode == LyricsGlowMode.Off) &&
            MediaViewModel.IsFrameChange(args.PropertyName)) return;
        if (_lastGlowSession is { } previous && !previous.IsSameTrack(_mediaViewModel.Session))
            _glow.InvalidateFrameCapture();
        // Observe invalidations immediately, so Off→On or A→B→A in one queued
        // dispatcher turn cannot revive an obsolete transfer.
        if (_glowTransfer is { } transfer)
            transfer.State.Evaluate(MonitorId, _mediaViewModel.Session, GlowContinuationAllowed(), false, false,
                Stopwatch.GetElapsedTime(transfer.Timestamp));
        QueueGlowTargetRefresh();
    }

    private void OnGlowTranslationVisibilityChanged(object? sender, EventArgs args) => QueueGlowTargetRefresh();

    private void QueueGlowTargetRefresh()
    {
        if (_closing || _glowRefreshPending) return;
        _glowRefreshPending = true;
        if (!_dispatcher.TryEnqueue(_refreshGlowTarget)) _glowRefreshPending = false;
    }

    private void RefreshGlowTarget()
    {
        _glowRefreshPending = false;
        if (!_closing) UpdateGlowTarget();
    }

    private void UpdateGlowTarget()
    {
        if (_closing) return;
        var preferences = _visualPreferences.Current;
        var visible = _isVisible && _isActiveWindow && _nativeWindowSafeToShow &&
            !_suppressedForPlacementEdit && !_placementEditActive;
        var eligibleSurface = visible && !_suppressedForFullscreen &&
            _presentationSnapshot?.State is OverlayState.Compact or OverlayState.Expanded;
        if (!visible || _experience.Current.Variant == IslandPresentationVariant.Idle || preferences.HighContrast || !preferences.AdvancedEffectsEnabled)
        {
            _glowTransfer = null;
            MusicCompact.ObserveTranslationVisibility = MusicExpanded.ObserveTranslationVisibility = false;
            _mediaViewModel.SetIslandGlowActive(this, false);
            _glow.HideImmediately();
            return;
        }

        var values = _motion.Current.ProjectToSafeRange();
        var settings = _mediaViewModel.Settings;
        var playing = _mediaViewModel.IsPlaying && !string.IsNullOrWhiteSpace(_mediaViewModel.Title);
        var onScreen = eligibleSurface && values.Opacity > 0.01;
        var observeTranslation = false;
        var translationVisible = false;
        var origin = LyricsTranslationOrigin.None;
        string? secondary = null;
        // Only the AI-lyrics mode depends on native text and viewport bounds.
        // Check the inexpensive conditions before crossing into WinUI.
        if (_glow.IsAvailable && playing && onScreen && settings.Lyrics.GlowMode == LyricsGlowMode.AiLyrics &&
            settings.Lyrics.Enabled && settings.Lyrics.SecondaryLyrics)
        {
            origin = _mediaViewModel.LyricPresentation.Line?.TranslationOrigin ?? LyricsTranslationOrigin.None;
            secondary = _mediaViewModel.SecondaryLyricText;
            if (origin == LyricsTranslationOrigin.LocalAi && !string.IsNullOrWhiteSpace(secondary))
            {
                observeTranslation = true;
                // A narrow side taskbar may only show the original. Its simplified
                // light can still follow the same translated line.
                var compact = settings.IslandActivity.ShowLyricsInCompact && values.CompactContent > 0.01 &&
                    CompactPanel.Visibility == Visibility.Visible;
                var sideMusicLight = compact && _taskbarAnchor is { Vertical: true } && settings.Lyrics.SimplifiedGlow &&
                    MusicCompact.Visibility == Visibility.Visible && _experience.Current.CompactContent == IslandContentKind.Music;
                translationVisible = sideMusicLight || (compact && MusicCompact.IsTranslationVisibleWithin(Surface)) ||
                    (!_historyVisible && !_retrievalVisible && values.ExpandedContent > 0.01 && ExpandedPanel.Visibility == Visibility.Visible &&
                     _pageTransition.Progress(IslandPage.Music) > 0.01 && MusicExpanded.IsTranslationActuallyVisible);
            }
        }
        // LayoutUpdated runs for the entire visual tree. Only a displayed AI
        // translation can change the target without a media or host change.
        MusicCompact.ObserveTranslationVisibility = MusicExpanded.ObserveTranslationVisibility = observeTranslation;
        var eligible = _glow.IsAvailable && LyricsGlowPolicy.IsEligible(settings.Lyrics.GlowMode, playing,
            onScreen, translationVisible, origin, secondary);
        if (_glowTransfer is { } pending)
        {
            var layoutReady = eligible || values.Opacity > 0.01 && Surface.ActualHeight > 0 &&
                (values.CompactContent >= 0.99 || values.ExpandedContent >= 0.99);
            if (pending.State.Evaluate(MonitorId, _mediaViewModel.Session, GlowContinuationAllowed(), layoutReady, eligible,
                Stopwatch.GetElapsedTime(pending.Timestamp)) is { } restored)
                _glow.RestoreVisualState(restored);
            if (layoutReady) _glowTransfer = null;
        }
        _mediaViewModel.SetIslandGlowActive(this, eligible);

        // Consume the existing selected-player loopback spectrum, never a microphone
        // or an endpoint meter. Unavailable capture leaves only the quiet baseline.
        var spectrum = _mediaViewModel.Spectrum;
        var energy = 0d;
        if (eligible && spectrum.CaptureMode == AudioCaptureMode.ProcessLoopback && spectrum.ResponseBands.Count > 0)
        {
            var peak = 0d;
            var bands = spectrum.ResponseBands;
            for (var i = 0; i < bands.Count; i++)
            {
                var band = bands[i];
                var level = double.IsFinite(band) ? Math.Clamp(band, 0, 1) : 0;
                energy += level * level;
                peak = Math.Max(peak, level);
            }
            // A vocal or transient in one band must not be divided away by five
            // quiet bands while the adjacent meter visibly moves.
            energy = .55 * Math.Sqrt(energy / spectrum.ResponseBands.Count) + .45 * peak;
        }
        if (_lastGlowSession is null || !_lastGlowSession.IsSameTrack(_mediaViewModel.Session))
            _glow.InvalidateFrameCapture();
        _glow.SetTarget(eligible, energy, _mediaViewModel.IsReducedMotion || preferences.ReducedMotion,
            spectrum.CaptureMode == AudioCaptureMode.ProcessLoopback ? spectrum.ResponseBands : null, settings.Lyrics.SimplifiedGlow);
        _lastGlowSession = _mediaViewModel.Session;
    }

    private void OnMediaGeometryChanged(object? sender, EventArgs args)
    {
        // This synchronous preparation is already followed by fresh geometry reads.
        // Existing queued invalidations still own their callback and remain pending.
        if (_closing || _preparingMediaGeometry || _mediaGeometryRefreshPending || _presentationSnapshot is null) return;
        _mediaGeometryRefreshPending = true;
        if (!_dispatcher.TryEnqueue(_refreshMediaGeometry)) _mediaGeometryRefreshPending = false;
    }

    private void RefreshMediaGeometry()
    {
        _mediaGeometryRefreshPending = false;
        if (_closing || _presentationSnapshot is not { } snapshot) return;
        ApplySnapshot(snapshot, _isActiveWindow, _isActiveWindow, _viewModel.FileDragWakeMode, _viewModel.GetOverlayPlacement(_monitor));
    }

    private void OnCompactPanelVisibilityChanged(DependencyObject sender, DependencyProperty property) =>
        MusicCompact.SetActive(!_closing && CompactPanel.Visibility == Visibility.Visible);

    private void OnExpandedPanelVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        MusicExpanded.SetActive(!_closing && !_historyVisible && !_retrievalVisible && ExpandedPanel.Visibility == Visibility.Visible);
        RetrievalView.SetActive(!_closing && _retrievalVisible && !_retrievalClosing && ExpandedPanel.Visibility == Visibility.Visible);
    }

    private void EnsureVisualHostShown(bool allowActivation)
    {
        if (!_nativeWindowSafeToShow && !TryRecoverNativeSurface())
        {
            _logger.LogError(
                "Skipped showing overlay HWND {WindowHandle} on monitor {MonitorId} because native borderless setup failed.",
                _windowHandle,
                _monitor.Id);
            return;
        }

        if (!PositionFixedHost())
        {
            _logger.LogError(
                "Skipped showing overlay HWND {WindowHandle} on monitor {MonitorId} because its current client geometry is unsafe.",
                _windowHandle,
                _monitor.Id);
            HideForNativeFailure();
            return;
        }

        EnsureNativeDropTargetRegistered();
        var noActivate = !allowActivation;
        if (_noActivateApplied != noActivate &&
            !OverlayWindowInterop.SetNoActivate(_windowHandle, noActivate, out var noActivateFailure))
        {
            LogNativeFailure(noActivateFailure);
            HideForNativeFailure();
            return;
        }
        _noActivateApplied = noActivate;
        // ApplySnapshot maintains stacking once after preparing the host.
        if (_isVisible) return;

        var failuresBeforeFrame = RegionFailureCount;
        // This is pre-show geometry, not a decision to hide the new surface.
        // Keep its staged handoff until real post-show visibility/layout is known.
        if (!ApplyMotionFrame(_motion.Current, updateGlowTarget: false))
        {
            return;
        }
        if (RegionFailureCount != failuresBeforeFrame)
        {
            return;
        }

        if (_nativeWindowShown)
        {
            _isVisible = true;
            _materialController.SetVisible(true);
        }
        else if (OverlayWindowInterop.ShowNoActivateAndTopmost(_windowHandle, out var firstShowFailure))
        {
            _isVisible = true;
            _materialController.SetVisible(true);
            _nativeWindowShown = true;
        }
        else
        {
            LogNativeFailure(firstShowFailure);
            HideForNativeFailure();
        }
    }

    internal bool NeedsFullscreenPresentationRecovery =>
        !_closing && _forceFullscreenPresentation && _isActiveWindow && !_nativeWindowSafeToShow &&
        !_suppressedForPlacementEdit && !_placementEditActive &&
        FullscreenOverlayPolicy.Allows(_mediaViewModel.Settings.IslandAppearance.ForceShowOverFullscreen, true);

    // Called by the low-frequency fullscreen watcher, not by the animation loop.
    // Reassert only a safe, visible surface; never activate or expose an empty host.
    internal void MaintainFullscreenVisibility()
    {
        if (_closing || !_isActiveWindow || !_isVisible ||
            !_nativeWindowSafeToShow || _suppressedForFullscreen || _suppressedForPlacementEdit)
            return;

        // WinUI uses separate popup HWNDs for flyouts and nested menus.
        // Raising their owner from the fullscreen heartbeat can put the body
        // in front of an open menu. Resume normal stacking when it closes.
        if (Root.XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count != 0)
            return;

        OverlayNativeFailure? failure;
        bool maintained;
        if (_forceFullscreenPresentation || !_taskbarAnchor.HasValue || _monitorLayout.ShellPopupVisible)
            maintained = OverlayWindowInterop.MaintainTopmostNoActivate(_windowHandle, out failure);
        else if (_nativeRegionController.LastApplied is { IsEmpty: false })
            maintained = OverlayWindowInterop.RestoreTaskbarStacking(_windowHandle, _monitor, out failure);
        else return;
        if (!maintained)
        {
            // Failure to win the Z order is not a reason to hide the island. The
            // next foreground/timer event can retry within normal Win32 rules.
            var now = Environment.TickCount64;
            if (_lastTopmostFailureLog == 0 || now - _lastTopmostFailureLog >= 10_000)
            {
                _lastTopmostFailureLog = now;
                LogNativeFailure(failure);
            }
        }
    }

    private void HideImmediately()
    {
        CancelRightHold();
        CancelQuickPanelFocus();
        var fileRevision = _presentationSnapshot?.Revision;
        var hideGeneration = _experience.HideGeneration;
        var traceHide = _islandTraceEnabled && (_isVisible || _islandTraceDismissalActive);
        if (traceHide) TraceIslandEvent("hide-immediate-begin");
        StopAnimationFrames();
        _glowTransfer = null;
        _presentedState = OverlayState.Hidden;
        _mediaViewModel.SetIslandGlowActive(this, false);
        _glow.HideImmediately();
        WidgetsExpanded.SetActive(false);
        SetClipboardPresentationActive(false);
        _mediaViewModel.SetPresentationVisible(this, false);
        CompactPanel.Visibility = Visibility.Collapsed;
        DragPanel.Visibility = Visibility.Collapsed;
        ExpandedPanel.Visibility = Visibility.Collapsed;
        if (!_nativeRegionController.ApplyEmpty(out var emptyRegionFailure))
        {
            LogNativeFailure(emptyRegionFailure);
            _nativeWindowSafeToShow = false;
        }
        // Keep the HWND alive with an empty region during normal Hidden transitions. The empty
        // region is zero-pixel and not discoverable by WindowFromPoint, while avoiding repeated
        // native show/hide allocations. A real native failure still uses HideForNativeFailure.
        _motion.SnapTo(OverlayMotionValues.Hidden);
        CompleteMotionWaiters();
        _isVisible = false;
        _materialController.SetVisible(false);
        _hideWhenSettled = false;
        _visualPhase = OverlayVisualPhase.Invisible;
        if (traceHide) TraceIslandEvent("native-region-empty-immediate");
        _islandTraceDismissalActive = false;
        // Safe/direct hiding has already released the visible region. It must
        // also settle file ownership, even when the island projected it to Hidden.
        if (_isActiveWindow) _experience.CompleteDismissal(hideGeneration);
        CompleteFileDismissal(fileRevision);
    }

    private bool TryRecoverNativeSurface()
    {
        if (_closing) return false;
        var now = Environment.TickCount64;
        if (_lastNativeRecoveryAttempt != 0 && now - _lastNativeRecoveryAttempt < 1000) return false;
        _lastNativeRecoveryAttempt = now;
        TraceIslandEvent("native-hide-recovery");
        if (!OverlayWindowInterop.Hide(_windowHandle, out var hideFailure))
        { LogNativeFailure(hideFailure); return false; }
        var configuration = OverlayWindowInterop.ConfigureVisualWindow(_windowHandle, _supportsModernDwmAttributes);
        foreach (var failure in configuration.Failures) LogNativeFailure(failure);
        if (!configuration.IsSafeToShow || !PositionFixedHost()) return false;
        if (!_nativeRegionController.ApplyEmpty(out var regionFailure))
        { LogNativeFailure(regionFailure); return false; }
        _noActivateApplied = null;
        _nativeWindowShown = false;
        _nativeWindowSafeToShow = true;
        return true;
    }

    private void HideForNativeFailure()
    {
        CancelRightHold();
        CancelQuickPanelFocus();
        var fileRevision = _presentationSnapshot?.Revision;
        var hideGeneration = _experience.HideGeneration;
        StopAnimationFrames();
        _glowTransfer = null;
        _presentedState = OverlayState.Hidden;
        _mediaViewModel.SetIslandGlowActive(this, false);
        _glow.HideImmediately();
        WidgetsExpanded.SetActive(false);
        SetClipboardPresentationActive(false);
        _mediaViewModel.SetPresentationVisible(this, false);
        _nativeWindowSafeToShow = false;
        CompactPanel.Visibility = Visibility.Collapsed;
        DragPanel.Visibility = Visibility.Collapsed;
        ExpandedPanel.Visibility = Visibility.Collapsed;
        _motion.SnapTo(OverlayMotionValues.Hidden);
        CompleteMotionWaiters();
        _hideWhenSettled = false;
        if (!_nativeRegionController.ApplyEmpty(out var emptyRegionFailure))
        {
            LogNativeFailure(emptyRegionFailure);
        }
        TraceIslandEvent("native-hide-safety");
        if (!OverlayWindowInterop.Hide(_windowHandle, out var hideFailure))
        {
            LogNativeFailure(hideFailure);
        }

        RevokeNativeDropTarget();
        _nativeWindowShown = false;
        _isVisible = false;
        _materialController.SetVisible(false);
        _visualPhase = OverlayVisualPhase.Invisible;
        _islandTraceDismissalActive = false;
        if (_isActiveWindow) _experience.CompleteDismissal(hideGeneration);
        CompleteFileDismissal(fileRevision);
    }

    private void BeginFullscreenSuppression(OverlaySnapshot snapshot, FileDragWakeMode wakeMode)
    {
        CancelRightHold();
        ResetMotionBlur();
        _glowTransfer = null;
        WidgetsExpanded.SetActive(false);
        SetClipboardPresentationActive(false);
        _mediaViewModel.SetPresentationVisible(this, false);
        if (!_suppressedForFullscreen)
        {
            _logger.LogInformation(
                "A real user full-screen window suppressed the passive overlay on monitor {MonitorId}.",
                _monitor.Id);
        }

        if (!_isVisible)
        {
            _suppressedForFullscreen = true;
            return;
        }

        _suppressedForFullscreen = true;
        _hideWhenSettled = true;
        var hiddenTarget = CreateMotionTarget(
            OverlayState.Hidden,
            _resolvedPlacement.SurfaceTopOffsetDips);
        PrepareContentForTarget(hiddenTarget);
        _motion.SetTarget(hiddenTarget, IsReducedMotion());
        StartAnimationFrames();
    }

    private bool PositionFixedHost()
    {
        var width = ToPixels(HostWidth);
        var height = ToPixels(HostHeight);
        var left = _resolvedPlacement.HostLeftPixels;
        var top = _resolvedPlacement.HostTopPixels;
        if (_positionedHostWidthPixels == width &&
            _positionedHostHeightPixels == height &&
            _positionedHostLeftPixels == left &&
            _positionedHostTopPixels == top &&
            OverlayWindowInterop.TryGetClientSize(_windowHandle, out var cachedWidth, out var cachedHeight) &&
            cachedWidth == width &&
            cachedHeight == height)
        {
            return true;
        }

        // Host/DPI changes invalidate the continuous physical pose history.
        ResetMotionBlur();
        // The animated HRGN is expressed in client coordinates. ResizeClient keeps that
        // coordinate space exact even when Windows reports a presenter-specific outer frame;
        // Move uses independent screen coordinates for the host's origin. During a display/DPI
        // transition either AppWindow call can temporarily reject the stale HWND/monitor
        // geometry; treat that frame as unsafe and let the topology refresh retry it.
        try
        {
            AppWindow.ResizeClient(new SizeInt32(width, height));
            AppWindow.Move(new PointInt32(left, top));
        }
        catch (Exception exception) when (exception is COMException or ArgumentException or InvalidOperationException)
        {
            _logger.LogWarning(
                exception,
                "Overlay HWND geometry update was rejected on monitor {MonitorId}; the frame will remain hidden until the next safe retry.",
                _monitor.Id);
            return false;
        }
        var matches = OverlayWindowInterop.TryGetClientSize(_windowHandle, out var actualWidth, out var actualHeight) &&
                      actualWidth == width && actualHeight == height;
        if (!matches)
        {
            _logger.LogWarning(
                "Overlay HWND/client geometry mismatch on monitor {MonitorId}: expected {ExpectedWidth}x{ExpectedHeight}px, actual {ActualWidth}x{ActualHeight}px, scale {Scale:F2}, OS build {OperatingSystemBuild}.",
                _monitor.Id,
                width,
                height,
                actualWidth,
                actualHeight,
                _monitor.Scale,
                _operatingSystemBuild);
        }

        if (matches)
        {
            var moved = _positionedHostLeftPixels != left || _positionedHostTopPixels != top;
            _positionedHostWidthPixels = width;
            _positionedHostHeightPixels = height;
            _positionedHostLeftPixels = left;
            _positionedHostTopPixels = top;
            _glow.RefreshPosition();
            if (moved) _materialController.OnHostMoved();
        }

        return matches;
    }

    private OverlayResolvedPlacement ResolvePlacement(
        FileDragWakeMode wakeMode,
        OverlayMonitorPlacement placement) =>
        OverlayPlacementPolicy.Resolve(
            new OverlayPlacementRequest(
                _monitor.EffectiveWorkLeft,
                _monitor.EffectiveWorkTop,
                _monitor.EffectiveWorkWidth,
                _monitor.EffectiveWorkHeight,
                _monitor.Scale,
                wakeMode,
                HostContentScale, HostWidth, _compactSurface.Width, _compactSurface.Height,
                HostHeight, ExpandedNaturalWidth * ExpandedScale, ExpandedNaturalHeight * ExpandedScale),
            placement);

    internal void RefreshAnimationRefreshRate()
    {
        _framePacer.SetRefreshRate(_monitorLayout.GetCachedRefreshRateHz(MonitorId));
        _materialController.RefreshDisplayRate();
        if (_displayAnimationFrames)
        {
            // Some WinUI rendering callbacks skip a display period when a
            // window region changes. Give that deadline a second source.
            // Rendering, capture and timer all enter the same frame gate.
            var period = TimeSpan.FromSeconds(1 / _framePacer.RefreshRateHz);
            if (_animationTimer.Interval != period) _animationTimer.Interval = period;
            if (!_animationTimer.IsRunning) _animationTimer.Start();
        }
    }

    private void StartAnimationFrames(bool preferDisplayCadence = false, long requestTime = 0)
    {
        if (_closing) return;
        _motionSettled ??= new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var useDisplayCadence = preferDisplayCadence && (_motion.IsGeometryAnimating || _pageTransition.IsAnimating);
        if (_hasFrameSubscription)
        {
            if (useDisplayCadence && !_displayAnimationFrames) UseDisplayAnimationFrames();
            return;
        }

        // Include work already performed for this input in the first step.
        // A cold layout must not fast-forward past the beginning of the morph.
        var now = Stopwatch.GetTimestamp();
        _lastFrameTimestamp = requestTime == 0 ? now : Math.Max(requestTime,
            now - (long)(Stopwatch.Frequency / _framePacer.RefreshRateHz));
        _hasFrameSubscription = true;
        if (useDisplayCadence)
        {
            UseDisplayAnimationFrames();
            return;
        }
        UseTimerAnimationFrames();
    }

    private void UseDisplayAnimationFrames()
    {
        if (_displayAnimationFrames) return;
        _animationTimer.Stop();
        _displayAnimationFrames = true;
        RefreshAnimationRefreshRate();
        _framePacer.Reset();
        CompositionFrames.Tick += OnDisplayAnimationFrame;
    }

    private void UseTimerAnimationFrames()
    {
        ResetMotionBlur();
        if (_displayAnimationFrames)
        {
            CompositionFrames.Tick -= OnDisplayAnimationFrame;
            _displayAnimationFrames = false;
            _framePacer.Reset();
        }
        _animationTimer.Interval = AnimationTimerInterval;
        if (!_animationTimer.IsRunning)
        {
            _animationTimer.Start();
        }
    }

    private void StopAnimationFrames()
    {
        ResetMotionBlur();
        _animationTimer?.Stop();
        if (_displayAnimationFrames)
        {
            CompositionFrames.Tick -= OnDisplayAnimationFrame;
            _displayAnimationFrames = false;
        }
        _framePacer.Reset();
        _hasFrameSubscription = false;
    }

    internal Task WaitForMotionSettledAsync(CancellationToken cancellationToken = default)
    {
        if (!_hasFrameSubscription && !_motion.IsAnimating && !_pageTransition.IsAnimating)
        {
            return Task.CompletedTask;
        }

        _motionSettled ??= new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _motionSettled.Task.WaitAsync(cancellationToken);
    }

    private void CompleteMotionWaiters()
    {
        var settled = Interlocked.Exchange(ref _motionSettled, null);
        settled?.TrySetResult(null);
    }

    private void OnTimerAnimationFrame(DispatcherQueueTimer sender, object args)
    {
        OnAnimationFrame();
    }

    private void OnDisplayAnimationFrame()
    {
        if (_displayAnimationFrames) OnAnimationFrame();
    }

    private void AdvanceCapturedFrame()
    {
        if (_displayAnimationFrames && _motion.IsGeometryAnimating)
            OnAnimationFrame();
    }

    private void OnAnimationFrame()
    {
        if (_closing || !_hasFrameSubscription || _applyingAnimationFrame) return;
        _applyingAnimationFrame = true;
        try { ApplyAnimationFrame(); }
        catch
        {
            StopAnimationFrames();
            throw;
        }
        finally { _applyingAnimationFrame = false; }
    }

    private void ApplyAnimationFrame()
    {
        var now = Stopwatch.GetTimestamp();
        if (_displayAnimationFrames && !_framePacer.ShouldRender(now)) return;
        var elapsed = Stopwatch.GetElapsedTime(_lastFrameTimestamp, now);
        _lastFrameTimestamp = now;
        var previousBlurGeometry = ProjectMotionBlurGeometry(_motion.Current);
        _motion.Step(elapsed);
        var blurFrame = _motionBlurPolicy.Update(
            previousBlurGeometry, ProjectMotionBlurGeometry(_motion.Current), elapsed, _motionBlurPhase,
            enabled: _motionBlurEnabled && _displayAnimationFrames,
            visible: _isVisible && !_hideWhenSettled,
            animated: _motion.IsGeometryAnimating, reducedMotion: IsReducedMotion());
        if (_pageTransition.IsAnimating)
        {
            var pages = _pageTransition.PagesMoving;
            var search = _pageTransition.SearchMoving;
            _pageTransition.Step(elapsed);
            if (pages) ApplyPageTransition();
            if (search) ApplySearchDepth();
        }

        // A display-rate geometry driver does not raise the cadence of media/glow
        // eligibility polling. Its existing independent glow timer is unchanged.
        var refreshGlowTarget = !_displayAnimationFrames ||
            Stopwatch.GetElapsedTime(_lastAnimationGlowRefresh, now) >= AnimationTimerInterval ||
            (!_motion.IsAnimating && !_pageTransition.IsAnimating);
        if (refreshGlowTarget) _lastAnimationGlowRefresh = now;
        if (!ApplyMotionFrame(_motion.Current, updateGlowTarget: refreshGlowTarget))
        {
            StopAnimationFrames();
            return;
        }
        TraceIslandDismissalFrame();

        // Publish the shutter only after XAML, the AA mask and native region succeeded.
        _materialController.SetMotion(blurFrame);

        if (_motion.IsAnimating || _pageTransition.IsAnimating)
        {
            if (_displayAnimationFrames && ((!_motion.IsGeometryAnimating && !_pageTransition.IsAnimating) || IsReducedMotion()))
                UseTimerAnimationFrames();
            return;
        }

        StopAnimationFrames();
        if (_hideWhenSettled)
        {
            if (_presentedState != OverlayState.Dismissing ||
                _experience.Current.State != OverlayState.Dismissing || _dismissalGeneration != _experience.HideGeneration)
            {
                // A newer display reason owns presentation now. An obsolete frame
                // cannot release its region; retarget from current authority instead.
                _hideWhenSettled = false;
                ApplySnapshot(_viewModel.Snapshot with { State = _experience.Current.State }, _isActiveWindow, true,
                    _viewModel.FileDragWakeMode, _viewModel.GetOverlayPlacement(_monitor));
                return;
            }
            var fileRevision = _presentationSnapshot?.Revision;
            var current = _motion.Current.ProjectToSafeRange();
            var target = _motion.Target.ProjectToSafeRange();
            if (current.Opacity > 0.01 ||
                Math.Abs(current.Width - target.Width) > 4 ||
                Math.Abs(current.Height - target.Height) > 4)
            {
                StartAnimationFrames();
                return;
            }
            TraceIslandEvent("dismiss-settled");
            CancelRightHold();
            _hideWhenSettled = false;
            _motion.CompleteVisualAnimations();
            CollapseInvisibleContent(_motion.Current);
            if (!_nativeRegionController.ApplyEmpty(out var emptyRegionFailure))
            {
                LogNativeFailure(emptyRegionFailure);
                _nativeWindowSafeToShow = false;
            }
            // The empty HRGN keeps this zero-pixel state out of WindowFromPoint while the HWND
            // remains allocated for reuse.
            _isVisible = false;
            _materialController.SetVisible(false);
            _visualPhase = OverlayVisualPhase.Invisible;
            TraceIslandEvent("native-region-empty-settled");
            _islandTraceDismissalActive = false;
            _experience.CompleteDismissal(_dismissalGeneration);
            CompleteFileDismissal(fileRevision);
            CompleteMotionWaiters();
            return;
        }

        _visualPhase = OverlayVisualPhase.Visible;

        if (!_isActiveWindow)
        {
            return;
        }

        // Files finish independently of island visibility. Music, residence or
        // a pending hide can keep this surface Compact after the last file leaves.
        CompleteFileDismissal(_presentationSnapshot?.Revision);
        CompleteMotionWaiters();
        if (_presentedState == OverlayState.Compact)
        {
            if (!_acrylicPrepared && _motionBlurEnabled && _materialController.IsUsingDesktopAcrylic && !IsReducedMotion())
                _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, PrepareIdleAcrylic);
            if (!_filePageMeasured && _experience.Current.Page == IslandPage.Files && _viewModel.RecentItems.Count != 0)
                _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, PrepareFilePage);
        }
    }

    private bool _filePageMeasured;
    private void PrepareFilePage()
    {
        if (_closing || _filePageMeasured || !_isVisible || _hasFrameSubscription ||
            _presentedState != OverlayState.Compact || _experience.Current.Page != IslandPage.Files ||
            FilesExpanded.Visibility != Visibility.Visible || ExpandedPanel.Visibility != Visibility.Collapsed) return;
        // Measure an already bound, fixed-size list on an idle turn. Its parent
        // stays collapsed. Never activate the expanded views or change hit tests.
        ExpandedContentRoot.Measure(new Size(ExpandedNaturalWidth, ExpandedNaturalHeight));
        _filePageMeasured = true;
    }

    private bool _acrylicPrepared;
    private void PrepareIdleAcrylic()
    {
        if (_closing || _acrylicPrepared || !_isVisible || _hasFrameSubscription ||
            !_motionBlurEnabled || !_materialController.IsUsingDesktopAcrylic || IsReducedMotion()) return;
        _materialController.PrepareMotion();
        _acrylicPrepared = true;
    }

    private void CompleteFileDismissal(long? revision)
    {
        if (revision is { } expected && _viewModel.Snapshot.Revision == expected &&
            _experience.CanCompleteFileDismissal(expected))
            _viewModel.CompleteDismissal();
    }

    private void TraceIslandPresentation(OverlayState requestedState)
    {
        if (!_islandTraceEnabled) return;
        var experience = _experience.Current;
        var signature = $"{requestedState}|{_presentedState}|{experience.State}|{experience.Variant}|" +
            $"{_mediaViewModel.Settings.IslandAppearance.IdleDisplay}|{EmptyWakeLogo.Visibility}|" +
            $"{FileCompactContent.Visibility}|{_experience.HideGeneration}|{_viewModel.Snapshot.State}|{_viewModel.Snapshot.Revision}";
        if (_islandTracePresentation != signature)
        {
            _islandTracePresentation = signature;
            TraceIslandEvent("presentation");
        }
        if (_hideWhenSettled)
        {
            if (_islandTraceDismissalActive && _islandTraceDismissalGeneration == _dismissalGeneration) return;
            _islandTraceDismissalActive = true;
            _islandTraceDismissalGeneration = _dismissalGeneration;
            _islandTraceOpacityQuarter = 4;
            TraceIslandEvent("dismiss-start");
        }
        else if (_islandTraceDismissalActive)
        {
            TraceIslandEvent("dismiss-cancelled");
            _islandTraceDismissalActive = false;
        }
    }

    private void TraceIslandDismissalFrame()
    {
        if (!_islandTraceEnabled || !_islandTraceDismissalActive || !_hideWhenSettled) return;
        var opacity = Math.Clamp(_motion.Current.Opacity, 0, 1);
        var quarter = opacity <= 0.01 ? 0 : (int)Math.Ceiling(opacity * 4);
        if (quarter >= _islandTraceOpacityQuarter) return;
        _islandTraceOpacityQuarter = quarter;
        // Only actual successfully applied frames are sampled. Reduced motion can
        // skip quarters; do not invent rendered intermediate frames in the log.
        TraceIslandEvent("dismiss-frame");
    }

    private void TraceIslandEvent(string traceEvent)
    {
        if (!_islandTraceEnabled) return;
        var values = _motion.Current.ProjectToSafeRange();
        var compactVisible = _isVisible && CompactPanel.Visibility == Visibility.Visible &&
            values.Opacity > 0.001 && values.CompactContent > 0.001;
        _logger.LogInformation(
            "IslandTrace event={TraceEvent} sequence={Sequence} ticks={Ticks} monitor={MonitorId} " +
            "generation={Generation} dismissalGeneration={DismissalGeneration} state={State} presented={Presented} " +
            "variant={Variant} phase={Phase} visible={Visible} nativeShown={NativeShown} " +
            "fileState={FileState} fileRevision={FileRevision} fileCount={FileCount} " +
            "idleDisplay={IdleDisplay} idleLogo={IdleLogo} fileLogo={FileLogo} fileContent={FileContent} " +
            "idleLogoVisible={IdleLogoVisible} fileLogoVisible={FileLogoVisible} " +
            "opacity={Opacity:F4} compactOpacity={CompactOpacity:F4} expandedOpacity={ExpandedOpacity:F4} " +
            "quarter={Quarter} reducedMotion={ReducedMotion}",
            traceEvent, ++_islandTraceSequence, Stopwatch.GetTimestamp(), _monitor.Id,
            _experience.HideGeneration, _islandTraceDismissalGeneration, _experience.Current.State, _presentedState,
            _experience.Current.Variant, _visualPhase, _isVisible, _nativeWindowShown,
            _viewModel.Snapshot.State, _viewModel.Snapshot.Revision, _viewModel.Snapshot.TemporaryItemCount,
            _mediaViewModel.Settings.IslandAppearance.IdleDisplay, EmptyWakeLogo.Visibility,
            FileLogo.Visibility, FileCompactContent.Visibility,
            compactVisible && EmptyWakeLogo.Visibility == Visibility.Visible,
            compactVisible && FileCompactContent.Visibility == Visibility.Visible && FileLogo.Visibility == Visibility.Visible,
            values.Opacity, values.CompactContent,
            values.ExpandedContent, _islandTraceOpacityQuarter, IsReducedMotion());
    }

    private void OnSystemVisualPreferencesChanged(object? sender, EventArgs args)
    {
        if (_closing) return;
        ResetMotionBlur();
        _materialController.Apply(_visualPreferences.Resolve(_viewModel.MotionPreference));
        UpdateGlowTarget();
        if (_presentationSnapshot is { State: not OverlayState.Hidden } snapshot)
        {
            ApplySnapshot(
                snapshot,
                _isActiveWindow,
                _isActiveWindow,
                _viewModel.FileDragWakeMode,
                _viewModel.GetOverlayPlacement(_monitor));
        }
    }

    private void ApplyPageTransition()
    {
        ApplyPage(FilesExpanded, IslandPage.Files);
        ApplyPage(MusicExpanded, IslandPage.Music);
        ApplyPage(WidgetsExpanded, IslandPage.Widgets);
        ApplyPage(ClipboardExpanded, IslandPage.Clipboard);
    }

    private void ApplyPage(FrameworkElement element, IslandPage page)
    {
        ref var last = ref _pageVisuals[(int)page];
        var hidden = _historyVisible;
        var progress = _pageTransition.Progress(page);
        var target = !hidden && page == _pageTransition.Target;
        var visibility = !hidden && (progress > 0 || target) ? Visibility.Visible : Visibility.Collapsed;
        var opacity = progress * (.25 + .75 * progress);
        if (!hidden && last.Opacity != opacity)
        {
            element.Opacity = opacity;
            last.Opacity = opacity;
        }
        if (last.Visibility != visibility)
        {
            element.Visibility = visibility;
            last.Visibility = visibility;
        }
        if (last.HitTest != target)
        {
            element.IsHitTestVisible = target;
            last.HitTest = target;
        }
        if (hidden) return;
        if (last.Offset is null)
        {
            var offset = new TranslateTransform();
            element.RenderTransform = offset;
            last.Offset = offset;
        }
        var offsetX = _pageReducedMotion || visibility == Visibility.Collapsed
            ? 0 : 10 * Math.Clamp((int)page - _pageTransition.Position, -1, 1);
        if (last.OffsetX != offsetX)
        {
            last.Offset.X = offsetX;
            last.OffsetX = offsetX;
        }
    }

    private static double GuardRadius(int pixels, double pixelsPerDip)
    {
        // Leave the outer eighth of the curve to the physical coverage
        // mask, with four pixels of clearance on small capsules. A fixed
        // inset alone clips partial coverage near the tangents at 200%.
        var clearance = Math.Max(4, pixels / 8d);
        return Math.Max(0, pixels - clearance) / pixelsPerDip;
    }

    private bool ApplyMotionFrame(OverlayMotionValues values, bool updateGlowTarget = true)
    {
        values = ProjectMotionToHostSurface(values.ProjectToSafeRange());
        _compositionAnimator.ApplyMotion(values);
        var geometry = ProjectFrame(values);
        var signature = geometry.Region;
        var previous = _appliedSurface;
        _appliedSurface = null;
        var widthDips = geometry.WidthDips;
        var heightDips = geometry.HeightDips;
        if (previous?.WidthDips != widthDips) Surface.Width = widthDips;
        if (previous?.HeightDips != heightDips) Surface.Height = heightDips;
        if (previous?.WidthDips != widthDips || previous?.HeightDips != heightDips)
            FitCompactMusicToFrame(geometry);
        if (previous?.TopRadiusDips != geometry.TopRadiusDips ||
            previous?.BottomRadiusDips != geometry.BottomRadiusDips ||
            previous?.DpiScale != geometry.DpiScale || previous?.SurfaceScale != geometry.SurfaceScale)
        {
            var radius = new CornerRadius(geometry.TopRadiusDips,
                geometry.TopRadiusDips, geometry.BottomRadiusDips, geometry.BottomRadiusDips);
            _materialController.SetCornerRadius(radius);
            // Keep the outer contour with the XAML size on both sides of a
            // desktop-compositor handoff. Leave the subpixel edge itself to
            // the coverage mask so antialiasing is never multiplied twice.
            var pixelsPerDip = geometry.DpiScale * geometry.SurfaceScale;
            var upper = GuardRadius(signature.TopRadiusPixels, pixelsPerDip);
            var lower = GuardRadius(signature.BottomRadiusPixels, pixelsPerDip);
            AcrylicBackdrop.CornerRadius = new CornerRadius(upper, upper, lower, lower);
            InteractionTintOverlay.CornerRadius = radius;
        }
        if (previous?.SurfaceScale != geometry.SurfaceScale)
        {
            SurfaceTransform.ScaleX = geometry.SurfaceScale;
            SurfaceTransform.ScaleY = geometry.SurfaceScale;
        }
        _appliedSurface = geometry;
        CollapseInvisibleContent(values);
        MusicCompact.SetGeometrySettled(!_motion.IsGeometryAnimating);

        // During a live morph WinUI arranges the controls for this composition
        // pass. The physical background, native region and glow already share the
        // projected pixel rectangle, so they do not need a second layout pass.
        var rootWidth = Root.ActualWidth;
        if ((!_displayAnimationFrames || !_motion.IsGeometryAnimating) && rootWidth > 0 &&
            (Math.Abs(Surface.ActualWidth - widthDips) > 0.01 ||
             Math.Abs(Surface.ActualHeight - heightDips) > 0.01))
        {
            Surface.UpdateLayout();
            rootWidth = Root.ActualWidth;
        }
        var hostWidth = ToPixels(HostWidth);
        var hostHeight = ToPixels(HostHeight);
        var anchor = _resolvedPlacement.Anchor;
        var x = anchor is { Centered: false } side
            ? (signature.LeftPixels + (side.FromRight ? signature.WidthPixels - hostWidth : 0)) / geometry.DpiScale
            : geometry.TranslationXDips(rootWidth > 0 ? rootWidth : HostWidth);
        var y = anchor is { } pin
            ? (signature.TopPixels + (pin.FromBottom ? signature.HeightPixels - hostHeight : 0)) / geometry.DpiScale
            : geometry.TranslationYDips;
        var lastTranslation = _appliedTranslation;
        _appliedTranslation = null;
        if (lastTranslation?.X != x) SurfaceTransform.TranslateX = x;
        if (lastTranslation?.Y != y) SurfaceTransform.TranslateY = y;
        _appliedTranslation = (x, y);

        var width = signature.WidthPixels;
        var height = signature.HeightPixels;
        var left = signature.LeftPixels;
        var top = signature.TopPixels;
        if (left < 0 || top < 0 || width <= 0 || height <= 0 ||
            left > hostWidth - width || top > hostHeight - height)
        {
            Interlocked.Increment(ref _regionFailureCount);
            var geometryFailure = new OverlayNativeFailure(
                "Validate overlay region against fixed client surface",
                Critical: true,
                Win32Error: 87);
            LogNativeFailure(geometryFailure);
            HideForNativeFailure();
            _logger.LogError(
                "The overlay frame {Width}x{Height}+{Left}+{Top} exceeded the fixed client surface {HostWidth}x{HostHeight} on monitor {MonitorId}; the unsafe frame was hidden.",
                width,
                height,
                left,
                top,
                hostWidth,
                hostHeight,
                _monitor.Id);
            return false;
        }

        _materialController.SetGeometry(geometry, hostWidth, hostHeight, _resolvedPlacement.Anchor, values.ExpandedContent,
            _motion.IsGeometryAnimating);
        if (values.Opacity <= 0.001 &&
            (!_hideWhenSettled || !_motion.IsAnimating && !_pageTransition.IsAnimating))
        {
            if (!_nativeRegionController.ApplyEmpty(out var emptyRegionFailure))
            {
                Interlocked.Increment(ref _regionFailureCount);
                LogNativeFailure(emptyRegionFailure);
                HideForNativeFailure();
                return false;
            }

            _glow.SetGeometry(left, top, width, height,
                signature.TopRadiusPixels, signature.BottomRadiusPixels, 0);
            if (updateGlowTarget) UpdateGlowTarget();
            return true;
        }

        if (!_nativeRegionController.Apply(
                signature,
                out var regionFailure))
        {
            Interlocked.Increment(ref _regionFailureCount);
            LogNativeFailure(regionFailure);
            HideForNativeFailure();
            _logger.LogError(
                "The overlay HRGN could not be applied for monitor {MonitorId}; the unsafe frame was hidden.",
                _monitor.Id);
            return false;
        }

        // Apply the body's region before presenting its underlapping light, so a
        // geometry transition cannot expose the next glow contour above the old body.
        _glow.SetGeometry(left, top, width, height,
            signature.TopRadiusPixels, signature.BottomRadiusPixels, values.Opacity);
        if (updateGlowTarget) UpdateGlowTarget();
        return true;
    }

    private void ResetMotionBlur()
    {
        _motionBlurPhase = IslandMotionPhase.Stable;
        _motionBlurPolicy.Reset();
        _materialController?.SetMotion(IslandMotionBlurFrame.None);
    }

    private IslandMotionGeometry ProjectMotionBlurGeometry(OverlayMotionValues values)
    {
        values = ProjectMotionToHostSurface(values.ProjectToSafeRange());
        var scale = Math.Min(values.DropTargetScale, 1);
        var width = values.Width * scale * _monitor.Scale;
        var height = values.Height * scale * _monitor.Scale;
        if (_resolvedPlacement.Anchor is { } anchor)
        {
            var left = anchor.X - (anchor.Centered ? width / 2 : anchor.FromRight ? width : 0);
            var top = anchor.Y - (anchor.FromBottom ? height : 0);
            return new(Math.Clamp(left, 0, Math.Max(0, anchor.Width - width)),
                Math.Clamp(top, 0, Math.Max(0, anchor.Height - height)), width, height);
        }
        return new IslandMotionGeometry(
            (HostWidth * _monitor.Scale - width) / 2,
            (values.TopOffset + values.Height * (1 - scale) / 2) * _monitor.Scale,
            width, height);
    }

    private OverlayMotionValues ProjectMotionToHostSurface(OverlayMotionValues values)
    {
        // Spring overshoot is expected during reversals, but the native HRGN must remain inside
        // the fixed client surface on every frame. Keep a small physical-pixel safety margin and
        // project the rendered frame before applying WinUI dimensions or Win32 geometry.
        var scale = Math.Min(values.DropTargetScale, 1);
        if (_resolvedPlacement.Anchor is { } anchor)
        {
            var maxWidth = anchor.Width;
            var maxHeight = anchor.Height;
            if (_taskbarAnchor is { InTaskbar: true } slot && _presentedState == OverlayState.Compact &&
                values.DragContent <= 0 && values.ExpandedContent <= 0)
            {
                if (slot.Vertical) maxHeight = Math.Min(maxHeight, slot.CompactHeightPixels);
                else maxWidth = Math.Min(maxWidth, slot.AvailableWidthPixels);
            }
            return (values with
            {
                Width = Math.Min(values.Width, maxWidth / _monitor.Scale / scale),
                Height = Math.Min(values.Height, maxHeight / _monitor.Scale / scale),
                TopOffset = 0,
                DropTargetScale = scale,
            }).ProjectToSafeRange();
        }
        var marginDips = 2d / _monitor.Scale;
        var topOffset = Math.Clamp(
            values.TopOffset,
            0,
            Math.Max(0, HostHeight - marginDips));
        var availableWidth = Math.Min(HostWidth, _monitor.EffectiveWorkWidth / _monitor.Scale);
        var availableHeight = Math.Min(HostHeight,
            (_monitor.EffectiveWorkTop + _monitor.EffectiveWorkHeight - _resolvedPlacement.HostTopPixels) / _monitor.Scale);
        var width = Math.Min(
            values.Width,
            Math.Max(OverlayMotionValues.MinimumDimension, (availableWidth - marginDips * 2) / scale));
        var height = Math.Min(
            values.Height,
            Math.Max(
                OverlayMotionValues.MinimumDimension,
                2 * (availableHeight - topOffset - marginDips) / (1 + scale)));

        return (values with
        {
            Width = width,
            Height = height,
            TopOffset = topOffset,
            DropTargetScale = scale,
        }).ProjectToSafeRange();
    }

    private void PrepareContentForTarget(OverlayMotionValues target)
    {
        if (target.CompactContent > 0)
        {
            CompactPanel.Visibility = Visibility.Visible;
            CompactPanel.IsHitTestVisible = true;
        }
        else
        {
            CompactPanel.IsHitTestVisible = false;
        }
        // The initial XAML panel can already be Visible, so assigning Visible
        // above need not raise a property callback on the first presentation.
        OnCompactPanelVisibilityChanged(CompactPanel, UIElement.VisibilityProperty);

        if (target.DragContent > 0)
        {
            DragPanel.Visibility = Visibility.Visible;
            DragPanel.IsHitTestVisible = true;
        }
        else
        {
            DragPanel.IsHitTestVisible = false;
        }

        if (target.ExpandedContent > 0)
        {
            ExpandedPanel.Visibility = Visibility.Visible;
            ExpandedPanel.IsHitTestVisible = true;
            if (_experience.Current.Page == IslandPage.Files) _filePageMeasured = true;
        }
        else
        {
            ExpandedPanel.IsHitTestVisible = false;
        }
        OnExpandedPanelVisibilityChanged(ExpandedPanel, UIElement.VisibilityProperty);
    }

    private void CollapseInvisibleContent(OverlayMotionValues values)
    {
        if (values.CompactContent <= 0.001 && _motion.Target.CompactContent == 0)
        {
            CompactPanel.Visibility = Visibility.Collapsed;
        }

        if (values.DragContent <= 0.001 && _motion.Target.DragContent == 0)
        {
            DragPanel.Visibility = Visibility.Collapsed;
        }

        if (values.ExpandedContent <= 0.001 && _motion.Target.ExpandedContent == 0)
        {
            ExpandedPanel.Visibility = Visibility.Collapsed;
            if (_retrievalClosing) CloseRetrieval();
            if (_historyClosing)
            {
                _historyClosing = false;
                _historyVisible = false;
                HistoryView.Visibility = Visibility.Collapsed;
            }
        }
    }

    private bool IsReducedMotion() => _visualPreferences.IsReducedMotion(_viewModel.MotionPreference);

    private int ToPixels(double dips) => Math.Max(0, (int)Math.Round(dips * _monitor.Scale));

    private OverlayMotionValues CreateMotionTarget(OverlayState state, double topOffset)
    {
        var geometry = state == OverlayState.Compact ? _compactSurface : IslandGeometry.ForFiles(state);
        if (state == OverlayState.Expanded)
            geometry = geometry with { Width = ExpandedNaturalWidth * ExpandedScale, Height = ExpandedNaturalHeight * ExpandedScale, Radius = geometry.Radius * ExpandedScale };
        return state switch
        {
            OverlayState.DragApproaching or OverlayState.DragReady => VisibleTarget(geometry.Width, geometry.Height, topOffset, geometry.Radius, 0, 1, 0),
            OverlayState.Compact => VisibleTarget(geometry.Width, geometry.Height, topOffset, geometry.Radius, 1, 0, 0),
            OverlayState.Expanded => VisibleTarget(geometry.Width, geometry.Height, topOffset, geometry.Radius, 0, 0, 1),
            OverlayState.Dismissing or OverlayState.Hidden => new OverlayMotionValues(
                geometry.Width,
                geometry.Height,
                topOffset,
                geometry.Radius,
                geometry.Radius,
                0,
                0,
                0,
                0,
                0.92,
                0),
            _ => OverlayMotionValues.Hidden,
        };
    }

    private OverlayMotionValues VisibleTarget(
        double width,
        double height,
        double topOffset,
        double radius,
        double compactContent,
        double dragContent,
        double expandedContent)
    {
        // Aim at the physical resting pose. At 125% an idle width of
        // 131.82 px can round to 132, dip to 131 and return to 132 even
        // when the true spring overshoot was less than half a pixel.
        // Only the destination is aligned. All motion stays continuous.
        var scale = _monitor.Scale;
        var endpoint = OverlayRegionSignature.Create(width, height, radius, radius, scale);
        return new(
            endpoint.WidthPixels / scale,
            endpoint.HeightPixels / scale,
            topOffset,
            endpoint.TopRadiusPixels / scale,
            endpoint.BottomRadiusPixels / scale,
            1,
            compactContent,
            dragContent,
            expandedContent,
            1,
            1);
    }

    private void EnsureNativeDropTargetRegistered()
    {
        _nativeDropTarget ??= _dragDropService.RegisterVisualTarget(
            _windowHandle,
            _monitor.Id,
            _visualDragCallbacks);
    }

    internal bool ProbeIdleTopEdgePassThrough()
    {
        var x = _monitor.Left + _monitor.Width / 2;
        var y = _monitor.Top + 2;
        var probe = OverlayWindowInterop.ProbeWindowAtPoint(_windowHandle, x, y);
        _logger.LogInformation(
            "Idle top-edge pass-through probe on monitor {MonitorId}: WindowFromPoint {DiscoveredWindow}, class {WindowClassName}, ownedByDropSpace={Owned}.",
            _monitor.Id,
            probe.DiscoveredWindow,
            probe.WindowClassName,
            probe.IsRootOrDescendant);
        return !probe.IsRootOrDescendant;
    }

    private void RevokeNativeDropTarget()
    {
        var target = Interlocked.Exchange(ref _nativeDropTarget, null);
        target?.Dispose();
    }

    public OverlayCustomPlacement GetProjectedPlacement(OverlayMonitorPlacement placement)
    {
        if (_taskbarAnchor.HasValue && _isVisible)
        {
            var region = CurrentSurfaceRegion();
            return new((_resolvedPlacement.HostLeftPixels + region.LeftPixels + region.WidthPixels / 2d - _monitor.EffectiveWorkLeft) / _monitor.Scale,
                (_resolvedPlacement.HostTopPixels + region.TopPixels - _monitor.EffectiveWorkTop) / _monitor.Scale);
        }
        var resolved = ResolvePlacement(_viewModel.FileDragWakeMode, placement);
        return OverlayPlacementPolicy.ProjectResolvedPlacement(
            resolved,
            _monitor.EffectiveWorkLeft,
            _monitor.EffectiveWorkTop,
            _monitor.Scale,
            HostContentScale, HostWidth);
    }

    public void SuspendForPlacementEdit()
    {
        _suppressedForPlacementEdit = true;
        _isActiveWindow = false;
        EndPlacementEditVisuals();
        HideImmediately();
    }

    public void ResumeAfterPlacementEdit() => _suppressedForPlacementEdit = false;

    public void BeginPlacementEdit(OverlayCustomPlacement savedOriginal, OverlayCustomPlacement projectedStart,
        Microsoft.UI.Xaml.Input.Pointer? rightHoldPointer = null)
    {
        CancelRightHold();
        if (_closing) return;
        CancelQuickPanelFocus();
        WidgetsExpanded.SetActive(false);
        SetClipboardPresentationActive(false);
        ResetMotionBlur();
        _suppressedForPlacementEdit = false;
        _taskbarAnchor = null;
        _placementEditActive = true;
        _isActiveWindow = true;
        _suppressedForFullscreen = false;
        _hideWhenSettled = false;

        // A docked island becomes a floating one on commit. Resolve the true
        // compact footprint once, including any content scale and orientation.
        var music = _experience.Current.CompactContent == IslandContentKind.Music;
        PrepareCompactMediaLayout();
        if (music) MusicCompact.RefreshForPresentation();
        ApplyCompactContentLayout(_experience.Current.Variant, ModuleCompactText.Visibility == Visibility.Visible, music);
        _placementEdit.Arm(savedOriginal, projectedStart);
        StopAnimationFrames();
        var shape = _compactSurface;
        var editTarget = VisibleTarget(shape.Width, shape.Height, 0, shape.Radius, 1, 0, 0);
        PrepareContentForTarget(editTarget);
        CompactPanel.IsHitTestVisible = false;
        MusicCompact.SetActive(false);
        PlacementEditSurface.CornerRadius = new CornerRadius(editTarget.TopRadius);
        PlacementEditSurface.Visibility = Visibility.Visible;
        PlacementEditSurface.IsHitTestVisible = true;
        PlacementConfirmActions.Visibility = Visibility.Collapsed;
        CancelPlacementButton.Content = _strings.Get("CommonCancel");
        AutomationProperties.SetName(PlacementEditSurface, PlacementEditHintText.Text);
        _motion.SnapTo(editTarget);
        CompleteMotionWaiters();
        RevokeNativeDropTarget();
        if (!PresentPlacementEdit()) return;
        if (rightHoldPointer is { } held && OverlayWindowInterop.TryGetCursorPosition(out var pointerPosition) &&
            PlacementEditSurface.CapturePointer(held))
            _placementEdit.TryBeginDrag(pointerPosition);
        if (!OverlayWindowInterop.SetNoActivate(_windowHandle, true, out var noActivateFailure))
        {
            LogNativeFailure(noActivateFailure);
            HideForNativeFailure();
            CancelPlacementEdit();
            return;
        }
        _noActivateApplied = true;
        if (!_isVisible)
        {
            if (!_nativeWindowShown && !OverlayWindowInterop.ShowNoActivateAndTopmost(_windowHandle, out var failure))
            {
                LogNativeFailure(failure);
                HideForNativeFailure();
                CancelPlacementEdit();
                return;
            }
            _nativeWindowShown = _isVisible = true;
            _materialController.SetVisible(true);
        }
        if (_placementEdit.State == OverlayPlacementEditState.Armed) ShowPlacementTools();
    }

    private bool PresentPlacementEdit()
    {
        var requested = _placementEdit.Preview;
        var resolved = ResolvePlacement(_viewModel.FileDragWakeMode,
            new(OverlayPlacementMode.Custom, requested.X, requested.Y));
        _placementEdit.ApplyProjection(resolved.CompactPosition!);
        SetPlacement(resolved);
        if (PositionFixedHost() && ApplyMotionFrame(_motion.Current)) return true;
        HideForNativeFailure();
        CancelPlacementEdit();
        return false;
    }

    private void ShowPlacementTools()
    {
        if (!_placementEditActive || _resolvedPlacement.Anchor is not { } host) return;
        var body = CurrentSurfaceRegion();
        var scale = _monitor.Scale;
        var width = host.Width / scale;
        var height = host.Height / scale;
        PlacementToolBody.Measure(new Size(width, height));
        var size = PlacementToolBody.DesiredSize;
        var left = body.LeftPixels / scale;
        var top = body.TopPixels / scale;
        var right = (body.LeftPixels + body.WidthPixels) / scale;
        var bottom = (body.TopPixels + body.HeightPixels) / scale;
        const double gap = 8;
        var x = (left + right - size.Width) / 2;
        var y = bottom + gap;
        if (y + size.Height > height)
        {
            y = top - size.Height - gap;
            if (y < 0)
            {
                // Full-height vertical lyrics leave room beside the capsule.
                x = right + gap + size.Width <= width ? right + gap : left - size.Width - gap;
                y = (top + bottom - size.Height) / 2;
            }
        }
        PlacementTools.HorizontalOffset = Math.Clamp(x, 0, Math.Max(0, width - size.Width));
        PlacementTools.VerticalOffset = Math.Clamp(y, 0, Math.Max(0, height - size.Height));
        PlacementTools.IsOpen = true;
    }

    public void CancelPlacementEdit()
    {
        if (!_placementEditActive)
        {
            return;
        }

        _placementEdit.Cancel();
        EndPlacementEditVisuals();
        PlacementCancelled?.Invoke(this, EventArgs.Empty);
    }

    private void OnPlacementEditPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        for (var element = args.OriginalSource as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            if (element is Button) return;
        if (!_placementEditActive || !OverlayWindowInterop.TryGetCursorPosition(out var point) ||
            !_placementEdit.TryBeginDrag(point))
        {
            return;
        }

        if (!PlacementEditSurface.CapturePointer(args.Pointer)) { _placementEdit.EndDrag(); return; }
        PlacementTools.IsOpen = false;
        args.Handled = true;
    }

    private void OnPlacementEditPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_placementEditActive || _placementEdit.State != OverlayPlacementEditState.Dragging ||
            !OverlayWindowInterop.TryGetCursorPosition(out var point))
        {
            return;
        }

        _placementEdit.Move(point, _monitor.Scale);
        PresentPlacementEdit();
        args.Handled = true;
    }

    private void OnPlacementEditPointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_placementEditActive || _placementEdit.State != OverlayPlacementEditState.Dragging)
        {
            return;
        }

        if (OverlayWindowInterop.TryGetCursorPosition(out var point))
        {
            _placementEdit.Move(point, _monitor.Scale);
            if (!PresentPlacementEdit()) return;
        }

        _placementEdit.EndDrag();
        PlacementEditSurface.ReleasePointerCapture(args.Pointer);
        PlacementConfirmActions.Visibility = Visibility.Visible;
        ShowPlacementTools();
        args.Handled = true;
    }

    private void OnConfirmPlacementClicked(object sender, RoutedEventArgs args)
    {
        if (!_placementEditActive) return;
        var committed = _placementEdit.Commit();
        EndPlacementEditVisuals();
        PlacementCommitted?.Invoke(this, new OverlayPlacementEditEventArgs(committed));
    }

    private void OnCancelPlacementClicked(object sender, RoutedEventArgs args) => CancelPlacementEdit();

    private void OnPlacementEditPointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (_placementEditActive && _placementEdit.State == OverlayPlacementEditState.Dragging)
        {
            _placementEdit.Cancel();
            EndPlacementEditVisuals();
            PlacementCancelled?.Invoke(this, EventArgs.Empty);
        }
    }

    private void EndPlacementEditVisuals()
    {
        PlacementTools.IsOpen = false;
        PlacementEditSurface.IsHitTestVisible = false;
        PlacementEditSurface.Visibility = Visibility.Collapsed;
        _placementEditActive = false;
    }

    internal bool TryActivateQuickPanel(bool retrieval = false, nint returnWindow = 0, UpdateChannel? historyChannel = null)
    {
        if (!CanActivateQuickPanel()) return false;
        if (historyChannel is { } channel)
        {
            if (_retrievalVisible) CloseRetrieval();
            _historyVisible = true;
            _historyClosing = false;
            _reserveHistorySize = true;
            HistoryView.Open(_strings, channel);
        }
        else if (retrieval)
        {
            // History has its own layout and no regular page to recede from.
            if (_historyVisible) _pageTransition.SelectSearch(true, true);
            _historyVisible = false;
            OpenRetrieval(returnWindow);
        }
        if ((historyChannel.HasValue || retrieval) && _presentationSnapshot is { } snapshot)
            ApplySnapshot(snapshot, _isActiveWindow, _isActiveWindow, _viewModel.FileDragWakeMode, _viewModel.GetOverlayPlacement(_monitor));
        CancelQuickPanelFocus();
        try
        {
            if (!OverlayWindowInterop.SetNoActivate(_windowHandle, false, out var failure))
            {
                LogNativeFailure(failure);
                return false;
            }
            _noActivateApplied = false;
            var generation = _experience.HideGeneration;
            var page = _experience.Current.Page;
            Activate();
            if (!CanActivateQuickPanel() || generation != _experience.HideGeneration || page != _experience.Current.Page)
                return false;

            FrameworkElement pageRoot = _historyVisible ? HistoryView : _retrievalVisible ? RetrievalView : page switch
            {
                IslandPage.Music => MusicExpanded,
                IslandPage.Widgets => WidgetsExpanded,
                IslandPage.Clipboard => ClipboardExpanded,
                _ => FilesExpanded,
            };
            if (pageRoot.IsLoaded)
            {
                if (!FocusQuickPanelPage(pageRoot, page))
                    QueueQuickPanelLayoutFocus(pageRoot, page, generation);
            }
            else
            {
                // The first native show can precede WinUI Loaded. Complete only
                // this explicit request when its current page joins the visual tree.
                RoutedEventHandler loaded = null!;
                loaded = (_, _) =>
                {
                    if (!ReferenceEquals(_quickPanelFocusLoaded, loaded)) return;
                    CancelQuickPanelFocus();
                    if (CanActivateQuickPanel() && generation == _experience.HideGeneration && page == _experience.Current.Page &&
                        !FocusQuickPanelPage(pageRoot, page))
                        QueueQuickPanelLayoutFocus(pageRoot, page, generation);
                };
                _quickPanelFocusRoot = pageRoot;
                _quickPanelFocusLoaded = loaded;
                pageRoot.Loaded += loaded;
                Activated += OnPendingQuickPanelActivationChanged;
            }
            return true;
        }
        catch (Exception exception)
        {
            CancelQuickPanelFocus();
            _logger.LogWarning(exception, "Quick Panel keyboard activation failed.");
            return false;
        }
    }

    private bool CanActivateQuickPanel() =>
        !_closing && !_placementEditActive && !_suppressedForPlacementEdit && !_suppressedForFullscreen &&
        _isActiveWindow && _isVisible && _nativeWindowShown && _nativeWindowSafeToShow &&
        _presentedState == OverlayState.Expanded && _experience.IsManuallyOpen &&
        _experience.Current.State == OverlayState.Expanded && ExpandedPanel.Visibility == Visibility.Visible &&
        FullscreenOverlayPolicy.Resolve(OverlayState.Expanded,
            _mediaViewModel.Settings.IslandAppearance.ForceShowOverFullscreen,
            _monitorLayout.IsForegroundFullscreen(_monitor)).AllowActivation;

    private bool FocusQuickPanelPage(FrameworkElement pageRoot, IslandPage page)
    {
        try
        {
            if (_historyVisible) return HistoryView.FocusHistory();
            if (_retrievalVisible) return RetrievalView.FocusSearch();
            // An outgoing animated page can remain visible. Search only the page
            // selected for this request, never the whole expanded visual tree.
            if (FocusManager.FindFirstFocusableElement(pageRoot) is Control first && first.Focus(FocusState.Keyboard)) return true;
            if (OtherPageCollapse.Visibility == Visibility.Visible &&
                OtherPageCollapse.IsEnabled && OtherPageCollapse.Focus(FocusState.Keyboard)) return true;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Quick Panel initial keyboard focus failed.");
        }
        return false;
    }

    private void QueueQuickPanelLayoutFocus(FrameworkElement pageRoot, IslandPage page, long generation)
    {
        // A loaded page can still be waiting for its first layout after becoming
        // visible. Allow one layout notification, without retrying every frame.
        CancelQuickPanelFocus();
        if (!CanActivateQuickPanel() || generation != _experience.HideGeneration || page != _experience.Current.Page) return;
        EventHandler<object> layout = null!;
        layout = (_, _) =>
        {
            if (!ReferenceEquals(_quickPanelFocusLayout, layout)) return;
            CancelQuickPanelFocus();
            if (CanActivateQuickPanel() && pageRoot.IsLoaded && generation == _experience.HideGeneration &&
                page == _experience.Current.Page && !FocusQuickPanelPage(pageRoot, page))
                _logger.LogInformation("Quick Panel opened but its initial keyboard focus was unavailable after layout.");
        };
        _quickPanelFocusRoot = pageRoot;
        _quickPanelFocusLayout = layout;
        pageRoot.LayoutUpdated += layout;
        Activated += OnPendingQuickPanelActivationChanged;
    }

    private void OnPendingQuickPanelActivationChanged(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) CancelQuickPanelFocus();
    }

    private void CancelQuickPanelFocus()
    {
        var root = _quickPanelFocusRoot;
        var loaded = _quickPanelFocusLoaded;
        var layout = _quickPanelFocusLayout;
        _quickPanelFocusRoot = null;
        _quickPanelFocusLoaded = null;
        _quickPanelFocusLayout = null;
        if (root is null) return;
        if (loaded is not null) root.Loaded -= loaded;
        if (layout is not null) root.LayoutUpdated -= layout;
        Activated -= OnPendingQuickPanelActivationChanged;
    }

    private async void OnCompactClicked(object sender, RoutedEventArgs args)
    {
        if (_closing) return;
        RememberRetrievalForeground(CaptureRetrievalForeground());
        _hideWhenSettled = false;
        try
        {
            if (_experience.Current.CompactContent == DropSpace.Core.Island.IslandContentKind.Music)
                _experience.Open();
            else
            {
                _hideWhenSettled = false;
                _experience.Open();
                var generation = _experience.HideGeneration;
                await _viewModel.ExpandAsync();
                if (_closing || generation != _experience.HideGeneration || !_experience.IsManuallyOpen) return;
            }
            // The await can span a display rebuild, setting change or shutdown.
            if (_closing) return;
            var settings = _mediaViewModel.Settings;
            var presentation = FullscreenOverlayPolicy.Resolve(OverlayState.Expanded,
                settings.IslandAppearance.ForceShowOverFullscreen,
                _monitorLayout.IsForegroundFullscreen(_monitor));
            if (!presentation.AllowActivation) return;
            if (_noActivateApplied != false && !OverlayWindowInterop.SetNoActivate(_windowHandle, false, out var noActivateFailure))
            {
                LogNativeFailure(noActivateFailure);
                return;
            }
            _noActivateApplied = false;
            Activate();
        }
        catch (Exception exception)
        {
            _logger.LogInformation(exception, "Overlay expansion failed.");
        }
    }

    private async Task LoadBrandLogoAsync()
    {
        try
        {
            using var resource = typeof(OverlayWindow).Assembly.GetManifestResourceStream("DropSpace.Brand.TransparentLogo.png")
                ?? throw new InvalidDataException("Embedded transparent logo is missing.");
            var bytes = new byte[checked((int)resource.Length)];
            resource.ReadExactly(bytes);
            using var stream = await NativeBufferStream.CreateAsync(bytes);
            var image = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await image.SetSourceAsync(stream);
            if (_closing) return;
            FileLogo.Source = image; EmptyWakeLogo.Source = image;
        }
        catch (Exception error) { _logger.LogWarning("Island logo decode failed ({Category}).", error.GetType().Name); }
    }

    private void OnIslandKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Handled || _retrievalVisible || RetrievalView.IsComposing || args.Key != Windows.System.VirtualKey.Escape || _placementEditActive) return;
        _experience.DismissNow(); args.Handled = true;
    }
    private void OnCollapseClicked(object sender, RoutedEventArgs args) { _experience.Collapse(); _viewModel.Collapse(); }

    private void OnPreviousPageClicked(object sender, RoutedEventArgs args)
    {
        if (_experience.Current.Page > DropSpace.Core.Island.IslandPage.Widgets)
            _experience.SelectPage(_experience.Current.Page - 1);
    }

    internal void RefreshReleaseHistoryChannel(UpdateChannel channel)
    {
        if (_historyVisible && HistoryView.Channel != channel) HistoryView.Open(_strings, channel);
    }

    public void RefreshLanguage()
    {
        Root.Language = _strings.Culture.Name;
        XamlResourceOverride.Apply(this, "OverlayWindow");
        XamlResourceOverride.ApplyTree(Root);
        WidgetsExpanded.RefreshLanguage();
        RetrievalView.RefreshLanguage();
        if (_historyVisible) HistoryView.Open(_strings, HistoryView.Channel);
        CancelPlacementButton.Content = _strings.Get("CommonCancel");
    }
    public void RefreshModules() => WidgetsExpanded.RefreshModules();
    private void OnNextPageClicked(object sender, RoutedEventArgs args)
    {
        if (_experience.Current.Page < DropSpace.Core.Island.IslandPage.Clipboard)
            _experience.SelectPage(_experience.Current.Page + 1);
    }
    private async void OnWidgetSettingsRequested(object? sender, EventArgs args)
    {
        try { if (_closing) return; await _widgetViewModel.OpenSettingsAsync(); if (_closing) return; _openMainWindow(); _experience.Collapse(); _viewModel.Collapse(); }
        catch (Exception exception) { _logger.LogWarning("Widget settings navigation failed ({Category}).", exception.GetType().Name); }
    }
    private void SetClipboardPresentationActive(bool active)
    {
        if (_clipboardPresentationActive != active)
        {
            _clipboardPresentationActive = active;
            Interlocked.Increment(ref _clipboardPresentationGeneration);
        }
        ClipboardExpanded?.SetActive(active);
    }

    private async void OnClipboardOpenMainRequested(object? sender, EventArgs args)
    {
        if (_closing || !_isVisible || !_clipboardPresentationActive || !ClipboardExpanded.IsLoaded ||
            ClipboardExpanded.ViewModel is not { } view) return;
        var presentationGeneration = Volatile.Read(ref _clipboardPresentationGeneration);
        var navigationRevision = view.ReserveMainNavigation();
        bool IsCurrent() => !_closing && _isVisible && _clipboardPresentationActive && ClipboardExpanded.IsLoaded &&
            presentationGeneration == Volatile.Read(ref _clipboardPresentationGeneration) &&
            ReferenceEquals(ClipboardExpanded.ViewModel, view) && view.IsMainNavigationCurrent(navigationRevision);
        try
        {
            await view.OpenMainAsync(navigationRevision);
            if (!IsCurrent()) return;
            _openMainWindow();
            _experience.Collapse();
            _viewModel.Collapse();
        }
        catch (Exception exception)
        {
            if (IsCurrent())
                _logger.LogWarning("Clipboard navigation failed ({Category}).", exception.GetType().Name);
            else
                _logger.LogDebug("Retired clipboard navigation failed ({Category}).", exception.GetType().Name);
        }
    }

    private void OnOpenMainWindowClicked(object sender, RoutedEventArgs args)
    {
        _openMainWindow();
        _experience.Collapse();
        _viewModel.Collapse();
    }

    private async void OnOpenItemClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is not { } card)
        {
            return;
        }

        try
        {
            await _viewModel.OpenAsync(card);
        }
        catch (Exception exception)
        {
            _logger.LogInformation(exception, "Overlay open action failed.");
        }
    }

    private async void OnPinItemClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is not { } card)
        {
            return;
        }

        try
        {
            await _viewModel.TogglePinAsync(card);
        }
        catch (Exception exception)
        {
            _logger.LogInformation(exception, "Overlay pin action failed.");
        }
    }

    private async void OnRemoveItemClicked(object sender, RoutedEventArgs args)
    {
        if (GetCard(sender) is not { } card)
        {
            return;
        }

        try
        {
            await _viewModel.RemoveAsync(card);
        }
        catch (Exception exception)
        {
            _logger.LogInformation(exception, "Overlay remove action failed.");
        }
    }

    private async void OnPrimaryQuickActionClicked(object sender, RoutedEventArgs args)
    {
        if (_closing) return;
        if (sender is not FrameworkElement { Tag: QuickActionButtonViewModel quickAction })
        {
            return;
        }

        try
        {
            if (Root.XamlRoot is not { } xamlRoot)
            {
                _logger.LogWarning("Overlay quick action could not open its parameter surface because XamlRoot is unavailable.");
                return;
            }

            var context = await _quickActionDialog.RequestAsync(
                new ItemSelectionSnapshot([DropItemSnapshot.FromItem(quickAction.Card.Item)]),
                quickAction.ActionId,
                xamlRoot,
                _windowHandle, _windowLifetime.Token);
            if (_closing || context is null)
            {
                return;
            }

            var result = await _viewModel.ExecuteQuickActionAsync(quickAction, context);
            if (_closing) return;
            await _quickActionDialog.ShowResultAsync(result, xamlRoot, _windowLifetime.Token);
        }
        catch (Exception exception)
        {
            _logger.LogInformation(exception, "Overlay quick action failed.");
        }
    }

    private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs args)
    {
        var cards = args.Items.OfType<ItemCardViewModel>().ToArray();
        var storageItems = cards
            .Select(card => card.DragStorageItem)
            .Where(item => item is not null)
            .Cast<Windows.Storage.IStorageItem>()
            .ToArray();
        if (storageItems.Length > 0)
        {
            args.Data.SetStorageItems(storageItems, readOnly: true);
        }
        else if (cards.Length == 1 && cards[0].Item.Text?.InlineText is { } text)
        {
            if (cards[0].HasTextPreviewOnly)
                CardTextDrag.SetDeferredText(args.Data, cards[0].Item, _viewModel.ReadDragTextAsync);
            else args.Data.SetText(text);
            if (cards[0].Item.Url is { NormalizedUrl: var url } && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                args.Data.SetWebLink(uri);
            }
        }
        else
        {
            args.Cancel = true;
            return;
        }

        args.Data.RequestedOperation = DataPackageOperation.Copy;
    }

    private void OnSurfacePointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (_presentedState == OverlayState.Compact)
        {
            _motion.ApplyHover(true, IsReducedMotion());
        }
    }

    private void OnSurfacePointerExited(object sender, PointerRoutedEventArgs args)
    {
        _motion.ApplyHover(false, IsReducedMotion());
        // An uncaptured press may be released outside this surface, so no release
        // event is guaranteed to return and undo its feedback.
        _motion.ApplyPress(false, IsReducedMotion());
    }

    private void OnSurfacePointerPressed(object sender, PointerRoutedEventArgs args)
    {
        var properties = args.GetCurrentPoint(Surface).Properties;
        if (properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.RightButtonPressed && CanRequestRightHoldPlacement())
        {
            CancelRightHold();
            if (!Surface.CapturePointer(args.Pointer)) return;
            _rightHoldPointer = args.Pointer;
            _rightHoldStartedAt = Stopwatch.GetTimestamp();
            _rightHoldTimer.Interval = OverlayPlacementEditSession.HoldDuration;
            _rightHoldTimer.Start();
            args.Handled = true;
            return;
        }
        if (!_placementEditActive && _presentedState == OverlayState.Compact && !properties.IsRightButtonPressed)
        {
            _motion.ApplyPress(true, IsReducedMotion());
        }
    }

    private void OnSurfacePointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_rightHoldPointer?.PointerId == args.Pointer.PointerId &&
            !args.GetCurrentPoint(Surface).Properties.IsRightButtonPressed) CancelRightHold();
        _motion.ApplyPress(false, IsReducedMotion());
    }

    private bool CanRequestRightHoldPlacement() =>
        !_closing && !_placementEditActive && !_suppressedForPlacementEdit && !_suppressedForFullscreen &&
        _isActiveWindow && _isVisible && _nativeWindowSafeToShow && !_hideWhenSettled &&
        _presentedState is not (OverlayState.Hidden or OverlayState.Dismissing) &&
        _mediaViewModel.Settings.IslandAppearance.RightClickHoldToMove;

    private void OnRightHoldTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_rightHoldPointer is null || !CanRequestRightHoldPlacement())
        {
            CancelRightHold();
            return;
        }
        if (_rightHoldRequestPending) return;
        // Stop/start can leave an older tick queued. It must not complete a newer hold early.
        var remaining = OverlayPlacementEditSession.HoldDuration - Stopwatch.GetElapsedTime(_rightHoldStartedAt);
        if (remaining > TimeSpan.Zero)
        {
            _rightHoldTimer.Interval = remaining;
            _rightHoldTimer.Start();
            return;
        }
        _rightHoldRequestPending = true;
        PlacementEditRequested?.Invoke(this, MonitorId);
    }

    internal bool TryGetRightHoldRequest(out long generation)
    {
        generation = _rightHoldGeneration;
        return _rightHoldRequestPending && _rightHoldPointer is not null && CanRequestRightHoldPlacement();
    }

    internal bool TryConsumeRightHoldRequest(long generation, out Microsoft.UI.Xaml.Input.Pointer? pointer)
    {
        pointer = null;
        if (generation != _rightHoldGeneration || !TryGetRightHoldRequest(out _)) return false;
        pointer = _rightHoldPointer;
        // The accepted pointer travels separately to the editor. Synchronous drag cancellation
        // can hide this surface before BeginPlacementEdit transfers capture to its own element.
        CancelRightHold();
        return true;
    }

    private void CancelRightHold()
    {
        var pointer = _rightHoldPointer;
        _rightHoldPointer = null;
        _rightHoldRequestPending = false;
        ++_rightHoldGeneration;
        _rightHoldTimer?.Stop();
        if (pointer is not null) Surface.ReleasePointerCapture(pointer);
    }

    private void OnSurfaceDragEnter(object sender, DragEventArgs args)
    {
        var canAccept = CanAcceptData(args.DataView);
        args.AcceptedOperation = canAccept ? DataPackageOperation.Copy : DataPackageOperation.None;
        args.Handled = canAccept;
        if (!canAccept)
        {
            ResetVisualDrag();
            return;
        }

        if (!_visualDragActive)
        {
            _visualDragActive = true;
            ++_visualDragGeneration;
            _visualDragCallbacks.DragApproaching(_monitor.Id);
        }
        _visualDragCallbacks.DragReadyChanged(_monitor.Id, true);
        _logger.LogInformation(
            "WinUI visual-surface DragEnter received on monitor {MonitorId}: StorageItems=true, root HWND {WindowHandle}.",
            _monitor.Id,
            _windowHandle);
    }

    private void OnSurfaceDragOver(object sender, DragEventArgs args)
    {
        // During the morph WinUI can re-hit-test a different child with a
        // transient format projection. Keep this already accepted preview
        // until leave. DragEnter and Drop still validate the actual payload.
        if (_visualDragActive && (args.AllowedOperations & DataPackageOperation.Copy) != 0 &&
            (_viewModel.Snapshot.State == OverlayState.DragReady || _viewModel.IsExpandedDropTargetActive))
        {
            args.AcceptedOperation = DataPackageOperation.Copy;
            args.Handled = true;
            return;
        }
        var canAccept = CanAcceptData(args.DataView);
        args.AcceptedOperation = canAccept ? DataPackageOperation.Copy : DataPackageOperation.None;
        args.Handled = canAccept;
        if (canAccept)
        {
            if (!_visualDragActive)
            {
                _visualDragActive = true;
                ++_visualDragGeneration;
                _visualDragCallbacks.DragApproaching(_monitor.Id);
            }
            _visualDragCallbacks.DragReadyChanged(_monitor.Id, true);
        }
        else
        {
            ResetVisualDrag();
        }
    }

    private void OnSurfaceDragLeave(object sender, DragEventArgs args)
    {
        if (!_visualDragActive)
        {
            return;
        }

        ResetVisualDrag();
        _logger.LogInformation(
            "WinUI visual-surface DragLeave received on monitor {MonitorId}.",
            _monitor.Id);
    }

    private async void OnSurfaceDrop(object sender, DragEventArgs args)
    {
        if (!CanAcceptData(args.DataView))
        {
            args.AcceptedOperation = DataPackageOperation.None;
            ResetVisualDrag();
            return;
        }

        args.Handled = true;
        var generation = _visualDragGeneration;
        var outer = _visualDragCallbacks.CaptureGuard?.Invoke();
        bool Current() => !_closing && generation == _visualDragGeneration && (outer?.Invoke() ?? true);
        // OLE can begin another gesture while this payload provider is still asynchronous.
        _visualDragActive = false;
        void Finish()
        {
            if (!Current()) return;
            _visualDragActive = false;
            _visualDragCallbacks.DragLeft(_monitor.Id);
        }
        var deferral = args.GetDeferral();
        try
        {
            // StorageItems are the authoritative payload when a producer exposes both a
            // display text label and files. Consuming text first made mixed drags silently
            // add the label instead of the files.
            if (args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                var paths = await OleFileDataClassifier.ReadDropPathsAsync(args.DataView,
                    MainViewModel.MaximumManualBatchItems + 1);
                args.AcceptedOperation = paths.Length > 0
                    ? DataPackageOperation.Copy
                    : DataPackageOperation.None;
                _logger.LogInformation(
                    "WinUI visual-surface Drop received on monitor {MonitorId}: unique path count {PathCount}.",
                    _monitor.Id, paths.Length);
                if (paths.Length == 0)
                {
                    Finish();
                    return;
                }

                if (_visualDragCallbacks.GuardedDropped is { } guarded)
                    await guarded(_monitor.Id, paths, Current);
                else await _visualDragCallbacks.Dropped(_monitor.Id, paths);
                // Use the same cleanup path as DragLeave. The drop callback normally clears
                // ownership in OverlayWindowService, but keeping this local state transition
                // explicit also covers direct/test callbacks and guarantees the visual target
                // cannot remain in a drag-ready state after a successful drop.
                Finish();
                return;
            }

            if (args.DataView.Contains(StandardDataFormats.WebLink) ||
                args.DataView.Contains(StandardDataFormats.Text))
            {
                var text = args.DataView.Contains(StandardDataFormats.WebLink)
                    ? (await args.DataView.GetWebLinkAsync()).AbsoluteUri
                    : await args.DataView.GetTextAsync();
                await _viewModel.CompleteVisibleTextDropAsync(_monitor.Id, text, isCurrent: Current);
                args.AcceptedOperation = DataPackageOperation.Copy;
                // Text drops do not go through the file-drop callback's common cleanup path.
                // Reset after completion so the completed drop is not immediately cancelled.
                Finish();
                return;
            }

            args.AcceptedOperation = DataPackageOperation.None;
            Finish();
        }
        catch (Exception exception)
        {
            args.AcceptedOperation = DataPackageOperation.None;
            _logger.LogWarning(exception, "Visible Overlay StorageItems drop failed.");
            Finish();
        }
        finally { deferral.Complete(); }
    }

    private void ResetVisualDrag()
    {
        if (!_visualDragActive)
        {
            return;
        }

        _visualDragActive = false;
        _visualDragCallbacks.DragLeft(_monitor.Id);
    }

    private static bool CanAcceptData(DataPackageView data) =>
        data.Contains(StandardDataFormats.StorageItems) ||
        data.Contains(StandardDataFormats.Text) ||
        data.Contains(StandardDataFormats.WebLink);

    private static ItemCardViewModel? GetCard(object sender) => sender switch
    {
        FrameworkElement { Tag: ItemCardViewModel card } => card,
        FrameworkElement { DataContext: ItemCardViewModel card } => card,
        _ => null,
    };
}

public sealed class OverlayPlacementEditEventArgs(OverlayCustomPlacement placement) : EventArgs
{
    public OverlayCustomPlacement Placement { get; } = placement;
}
