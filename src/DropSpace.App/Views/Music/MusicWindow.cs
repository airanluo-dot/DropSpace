using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Numerics;
using DropSpace.App.Controls;
using DropSpace.App.Services;
using DropSpace.App.Services.Media;
using DropSpace.App.Services.Volume;
using DropSpace.App.ViewModels;
using DropSpace.App.Views.Island;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using DropSpace.Core.Policies;
using DropSpace.Rendering;
using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;

namespace DropSpace.App.Views.Music;

/// <summary>A session-only presentation of the same media, artwork and lyrics as the island.</summary>
public sealed partial class MusicWindow : Window
{
    private readonly MediaViewModel _media;
    private readonly NativeSettingsEditor _editor;
    private readonly IAppStringLocalizer _strings;
    private readonly WindowsVolumeActivityService _volume;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly Grid _root = new() { RequestedTheme = ElementTheme.Dark, Background = new SolidColorBrush(ColorHelper.FromArgb(255, 24, 25, 30)) };
    private readonly MusicFlowBackground _background = new();
    private readonly Canvas _body = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private readonly ScrollViewer _bodyViewport = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Grid _artworkSlot = new();
    private readonly CapsuleSpectrumView _spectrumBars = new() { Width = 33, Height = 24, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Colors.White) };
    private readonly StackPanel _metadata = new() { Spacing = 3 };
    private readonly Grid _controls = new();
    private readonly Grid _volumeRow = new() { ColumnSpacing = 12 };
    private readonly Grid _playShapes = new();
    private readonly DropSpaceSymbol _playShape = new() { SymbolKey = "play.fill", IconSize = 40 };
    private readonly DropSpaceSymbol _pauseShape = new() { SymbolKey = "pause.fill", IconSize = 40 };
    private Microsoft.UI.Composition.RectangleClip _coverClip = null!;
    private readonly Border _cover = new() { Background = new SolidColorBrush(ColorHelper.FromArgb(24, 255, 255, 255)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Image _artwork = new() { Stretch = Stretch.UniformToFill };
    private readonly StackPanel _noArtwork = new() { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Viewbox _albumPlaceholder = MusicWindowGlyphs.AlbumPlaceholder();
    private readonly TextBlock _noArtworkText = new() { FontSize = 14, Opacity = 0.65 };
    private readonly TextBlock _title = new() { FontSize = 25, FontWeight = FontWeights.SemiBold, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _artist = new() { FontSize = 18, Opacity = 0.66, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, StepFrequency = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _elapsed = new() { FontSize = 12, Opacity = 0.64 };
    private readonly TextBlock _remaining = new() { FontSize = 12, Opacity = 0.64, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly Button _previous = IconButton(new DropSpaceSymbol { SymbolKey = "backward.end.fill", IconSize = 27 });
    private readonly Button _play = IconButton();
    private readonly Button _next = IconButton(new DropSpaceSymbol { SymbolKey = "forward.end.fill", IconSize = 27 });
    private readonly Slider _volumeSlider = new() { Minimum = 0, Maximum = 100, StepFrequency = 1 };
    private readonly DropSpaceSymbol _volumeIcon = new() { SymbolKey = "speaker.fill", IconSize = 15, Opacity = 0.7 };
    private readonly TextBlock _error = new() { Visibility = Visibility.Collapsed, FontSize = 12, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.75 };
    private readonly Grid _lyricsPanel = new();
    private readonly ToggleButton _translation = new() { HorizontalAlignment = HorizontalAlignment.Right, Foreground = new SolidColorBrush(Colors.White), Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(12, 6, 12, 6) };
    private readonly ToggleButton _lyricsToggle = new() { IsChecked = true, Foreground = new SolidColorBrush(Colors.White), Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(12, 8, 12, 8), HorizontalAlignment = HorizontalAlignment.Right };
    private readonly ScrollViewer _lyricsScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden };
    private readonly StackPanel _lyricsEmpty = new() { Spacing = 16, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _lyricsStatus = new() { FontSize = 26, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
    private readonly TextBlock _translationStatus = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Opacity = 0.65 };
    private readonly LyricInterludeDots _interlude = new() { Width = 44, Height = 8, Margin = new Thickness(8, 8, 0, 8), HorizontalAlignment = HorizontalAlignment.Left, Foreground = new SolidColorBrush(Colors.White) };
    private readonly TextBlock _nextLyric = new() { Opacity = .72, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
    private int _interludeIndex = -1;
    private bool _interludeBefore;
    private float _lyricRevealInset;
    private readonly LyricsRowCollection<MusicLyricRow> _rows;
    private Microsoft.UI.Composition.CompositionEffectFactory? _lyricBlurFactory;
    private Microsoft.UI.Composition.Vector3KeyFrameAnimation? _pressMotion, _hoverMotion, _releaseMotion;
    private readonly LyricsGlowAudioResponse _audioResponse = new();
    private long _audioResponseTick;
    private bool _lyricsIdle, _lyricFocusDirty = true;
    private long _controlsInteractionAt = Stopwatch.GetTimestamp(), _lyricInteractionAt = Stopwatch.GetTimestamp();
    private readonly MediaRenderQueue _renderQueue, _lyricsPressQueue;
    private bool _refreshPlayback = true;
    private readonly MediaTimeline _timeline = new();
    private string? _displayedError, _seekHint, _volumeHint;
    private (string? Label, string? Text)? _displayedNext;
    private bool? _volumeEnabled, _showSpectrum;
    private bool _muted;
    private readonly MediaSeekInteraction _seekInteraction = new();
    private readonly DispatcherQueueTimer _seekCommit, _volumeCommit, _manualFollowTimer, _idleTimer;
    private Task _volumeLeaseTask = Task.CompletedTask;
    private byte[]? _backgroundArtwork;
    private long _trackRevision = -1;
    private LyricsRowOptions _lyricsOptions;
    private bool _loaded, _closed, _minimized, _lyricsVisible = true, _updating, _lyricsDirty = true, _metadataDirty = true;
    private bool _volumeDesiredActive, _volumeWriting, _volumeWriteFailed, _keyboardControlsIntent;
    private bool _volumeDirty = true;
    private int _volumeDispatchPending;
    private readonly HashSet<uint> _interactingPointers = [];
    private readonly HashSet<uint> _manualScrollPointers = [];
    private Point? _lastPointerPosition;
    private bool _manualScrollPending, _manualScrollInertia;
    private bool _portrait, _controlsVisible = true, _nativeVisible;
    private bool _transitionRunning, _transitionHooked, _clampingSize;
    private bool _lyricsHitTest, _controlsHitTest;
    private long _transitionGeneration, _transitionStarted;
    private long _sampledAt, _sampleDuration;
    private MusicWindowFrame? _previousSample, _momentumFrom;
    private double _momentumScale;
    private double _transitionProgress = 1;
    private MusicWindowFrame? _presented, _transitionFrom, _transitionTarget;
    private uint? _seekPointer;
    private double? _queuedSeek, _queuedVolume;
    private double _coverScale = 1;
    private int _activeLyric = -1, _lastCentered = -1;
    // Keep the outgoing pane live through its last fade frame.
    private bool PresentsLyrics => _lyricsVisible || _transitionRunning && _transitionFrom is { LyricsOpacity: > 0 };
    private bool CanRender => _loaded && !_closed && !_minimized && AppWindow.IsVisible;
    public bool IsPresentationVisible => !_closed && !_minimized && AppWindow.IsVisible;
    public event EventHandler? PresentationVisibilityChanged;

    public MusicWindow(MediaViewModel media, NativeSettingsEditor editor, IAppStringLocalizer strings,
        WindowsVolumeActivityService volume, ILogger logger)
    {
        _renderQueue = new(() => CanRender, RenderPending);
        // Submit native press feedback before arranging the hidden reader.
        _lyricsPressQueue = new(() => CanRender, () => DispatcherQueue.TryEnqueue(PrepareLyricsForPress));
        _media = media; _editor = editor; _strings = strings; _volume = volume; _logger = logger;
        _rows = new("MusicWindowLyricsRow", 26, PrepareLyricRow, UpdateLyricRow, RecycleLyricRow);
        _rows.View.Margin = new Thickness(0, 80, 12, 100);
        _rows.View.TabFocusNavigation = KeyboardNavigationMode.Once;
        _seekCommit = Timer(120, OnSeekCommit);
        _volumeCommit = Timer(100, (_, _) => { if (!_volumeWriting && _queuedVolume is not null) _ = WriteVolumeAsync(); });
        _manualFollowTimer = Timer(5_000, (_, _) => CompleteManualScroll());
        _idleTimer = Timer(4_000, (_, _) => OnIdle());
        BuildContent();
        Content = _root;
        AppWindow.Resize(new SizeInt32(1180, 820));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.PreferredMinimumWidth = 360;
            presenter.PreferredMinimumHeight = 400;
        }
        NativeApplicationIcon.ApplyToWindow(WindowNative.GetWindowHandle(this), AppWindow);
        _media.PropertyChanged += OnMediaChanged;
        _volume.SnapshotChanged += OnVolumeChanged;
        _background.Faulted += OnBackgroundFaulted;
        AppWindow.Changed += OnAppWindowChanged;
        Closed += OnClosed;
        _root.Loaded += (_, _) => { _loaded = true; UpdateViewport(); UpdateLayoutGeometry(); UpdateOwnership(); RequestRender(); };
        _bodyViewport.SizeChanged += (_, _) => UpdateViewport();
        _body.SizeChanged += (_, _) => { UpdateLayoutGeometry(viewportChanged: true); _lastCentered = -1; };
        foreach (var button in new ButtonBase[] { _previous, _play, _next, _translation, _lyricsToggle }) AddButtonMotion(button);
        _translation.Click += async (_, _) => await SetTranslationEnabledAsync(_translation.IsChecked == true);
        _lyricsToggle.Click += (_, _) => SetLyricsVisible(_lyricsToggle.IsChecked == true);
        _lyricsToggle.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, (_, _) =>
        {
            if (!_lyricsVisible && !_transitionRunning && CanRender)
                _lyricsPressQueue.Request();
        });
        _lyricsScroll.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => OnManualScroll()), true);
        _lyricsScroll.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) => OnManualScroll(args.Pointer.PointerId)), true);
        _lyricsScroll.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (args.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down
                or Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.PageDown
                or Windows.System.VirtualKey.Home or Windows.System.VirtualKey.End) OnManualScroll();
        }), true);
        _lyricsScroll.ViewChanged += OnLyricsViewChanged;
        _interlude.SizeChanged += (_, _) => { _lastCentered = -1; RequestRender(); };
        _lyricsScroll.SizeChanged += (_, _) =>
        {
            var padding = Math.Max(80, _lyricsScroll.ActualHeight / 2);
            _rows.View.Margin = new Thickness(0, padding, 12, padding);
            _lastCentered = -1; _lyricFocusDirty = true; RequestRender();
        };
        _root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerActivity), true);
        _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) => { _lastPointerPosition = args.GetCurrentPoint(_root).Position; _keyboardControlsIntent = false; _interactingPointers.Add(args.Pointer.PointerId); NotifyInteraction(); }), true);
        _root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, args) => { _interactingPointers.Remove(args.Pointer.PointerId); EndManualScrollPointer(args, released: true); NotifyInteraction(); }), true);
        _root.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, args) => { _interactingPointers.Remove(args.Pointer.PointerId); EndManualScrollPointer(args, released: true); NotifyInteraction(); }), true);
        _root.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, args) => { var wasPressed = _interactingPointers.Remove(args.Pointer.PointerId); EndManualScrollPointer(args, released: false); if (wasPressed) NotifyInteraction(); }), true);
        _root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnWindowKeyDown), true);
        _root.GotFocus += (_, _) => NotifyInteraction();
        _root.LostFocus += (_, _) => NotifyInteraction();
        _seek.ValueChanged += OnSeekChanged;
        _seek.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnSeekPressed), true);
        _seek.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnSeekReleased), true);
        _seek.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnSeekCanceled), true);
        _seek.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnSeekCaptureLost), true);
        _volumeSlider.ValueChanged += (_, args) =>
        {
            if (_updating || !CanRender || !_volumeSlider.IsEnabled) return;
            _queuedVolume = args.NewValue / 100;
            _volumeCommit.Stop(); _volumeCommit.Start();
        };
        RefreshLanguage();
    }

    private DispatcherQueueTimer Timer(int milliseconds, TypedEventHandler<DispatcherQueueTimer, object> action)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(milliseconds); timer.IsRepeating = false; timer.Tick += action;
        return timer;
    }

    private static Button IconButton(DropSpaceSymbol? symbol = null) => new()
    {
        Content = symbol, MinWidth = 68, MinHeight = 58,
        Foreground = new SolidColorBrush(Colors.White),
        Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    private void BuildContent()
    {
        _root.Children.Add(_background);
        _root.Children.Add(new Border { Background = new SolidColorBrush(ColorHelper.FromArgb(58, 0, 0, 0)), IsHitTestVisible = false });
        var chrome = new Grid();
        chrome.RowDefinitions.Add(_titleBarRow);
        chrome.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var titleBar = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        chrome.Children.Add(titleBar);
        ExtendsContentIntoTitleBar = true; SetTitleBar(titleBar);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonForegroundColor = Colors.White;
        AppWindow.TitleBar.ButtonInactiveForegroundColor = Colors.Gray;
        var art = new Grid(); art.Children.Add(_artwork);
        _noArtwork.Children.Add(_albumPlaceholder);
        _noArtwork.Children.Add(_noArtworkText); art.Children.Add(_noArtwork); _cover.Child = art;
        _artworkSlot.Children.Add(_cover); _body.Children.Add(_artworkSlot);
        // The clip stays on the same visual through motion and rest. Follow
        // the arranged size, including XAML's physical-pixel rounding.
        var coverVisual = ElementCompositionPreview.GetElementVisual(_cover);
        _coverClip = coverVisual.Compositor.CreateRectangleClip();
        using (var size = coverVisual.Compositor.CreateExpressionAnimation())
        {
            size.SetReferenceParameter("cover", coverVisual);
            size.Expression = "cover.Size.X";
            _coverClip.StartAnimation("Right", size);
            size.Expression = "cover.Size.Y";
            _coverClip.StartAnimation("Bottom", size);
        }
        coverVisual.Clip = _coverClip;
        var titleRow = new Grid { ColumnSpacing = 8 };
        titleRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(_spectrumBars, 1);
        titleRow.Children.Add(_title); titleRow.Children.Add(_spectrumBars);
        _metadata.Children.Add(titleRow); _metadata.Children.Add(_artist); _body.Children.Add(_metadata);
        static RowDefinition Row(double height, GridUnitType unit = GridUnitType.Pixel) => new() { Height = new GridLength(height, unit) };
        _controls.RowDefinitions.Add(Row(MusicWindowLayout.SeekHeight));
        _controls.RowDefinitions.Add(Row(1, GridUnitType.Star));
        _controls.RowDefinitions.Add(Row(MusicWindowLayout.PlaybackHeight));
        _controls.RowDefinitions.Add(Row(1, GridUnitType.Star));
        _controls.RowDefinitions.Add(Row(MusicWindowLayout.VolumeHeight));
        _controls.RowDefinitions.Add(Row(2, GridUnitType.Star));
        _controls.RowDefinitions.Add(Row(MusicWindowLayout.ActionSize));
        _controls.RowDefinitions.Add(Row(MusicWindowLayout.StatusHeight));
        var timeline = new StackPanel { Spacing = 0 }; timeline.Children.Add(_seek);
        var times = new Grid(); times.Children.Add(_elapsed); times.Children.Add(_remaining); timeline.Children.Add(times); _controls.Children.Add(timeline);
        var transport = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 26, HorizontalAlignment = HorizontalAlignment.Center };
        _previous.Command = _media.PreviousCommand; _play.Command = _media.PlayPauseCommand; _next.Command = _media.NextCommand;
        _playShapes.Width = _playShapes.Height = 40; _playShapes.Children.Add(_playShape); _playShapes.Children.Add(_pauseShape); _play.Content = _playShapes;
        transport.Children.Add(_previous); transport.Children.Add(_play); transport.Children.Add(_next); Grid.SetRow(transport, 2); _controls.Children.Add(transport);
        var volume = _volumeRow;
        volume.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); volume.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        volume.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        volume.Children.Add(_volumeIcon); Grid.SetColumn(_volumeSlider, 1); volume.Children.Add(_volumeSlider);
        var loud = new DropSpaceSymbol { SymbolKey = "speaker.wave.3.fill", IconSize = 15, Opacity = 0.7 }; Grid.SetColumn(loud, 2); volume.Children.Add(loud); Grid.SetRow(volume, 4); _controls.Children.Add(volume);
        Grid.SetRow(_error, 7); _controls.Children.Add(_error); _body.Children.Add(_controls);
        _lyricsPanel.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        _lyricsPanel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _lyricsScroll.Content = _rows.View; _lyricsPanel.Children.Add(_lyricsScroll);
        _lyricsEmpty.Children.Add(_lyricsStatus); _lyricsPanel.Children.Add(_lyricsEmpty);
        var lyricFooter = new StackPanel { Spacing = 4 };
        lyricFooter.Children.Add(_nextLyric); lyricFooter.Children.Add(_translationStatus);
        Grid.SetRow(lyricFooter, 1); _lyricsPanel.Children.Add(lyricFooter); _body.Children.Add(_lyricsPanel);
        _translation.Content = new DropSpaceSymbol { SymbolKey = "translate", IconSize = 22 };
        _lyricsToggle.Content = new DropSpaceSymbol { SymbolKey = "quote.bubble", IconSize = 22 };
        MusicWindowVisuals.StyleRoundToggle(_translation); MusicWindowVisuals.StyleRoundToggle(_lyricsToggle);
        MusicWindowVisuals.StyleSlider(_seek); MusicWindowVisuals.StyleSlider(_volumeSlider);
        _body.Children.Add(_translation); _body.Children.Add(_lyricsToggle);
        _bodyViewport.Content = _body; Grid.SetRow(_bodyViewport, 1); chrome.Children.Add(_bodyViewport); _root.Children.Add(chrome);
        AutomationProperties.SetAutomationId(_root, "MusicWindowRoot");
        AutomationProperties.SetAutomationId(_cover, "MusicWindowArtwork");
        AutomationProperties.SetAutomationId(_play, "MusicWindowPlayPause");
        AutomationProperties.SetAutomationId(_previous, "MusicWindowPrevious");
        AutomationProperties.SetAutomationId(_next, "MusicWindowNext");
        AutomationProperties.SetAutomationId(_seek, "MusicWindowSeek");
        AutomationProperties.SetAutomationId(_volumeSlider, "MusicWindowVolume");
        AutomationProperties.SetAutomationId(_lyricsToggle, "MusicWindowLyrics");
        AutomationProperties.SetAutomationId(_translation, "MusicWindowTranslation");
        AutomationProperties.SetAutomationId(_lyricsScroll, "MusicWindowLyricsContent");
    }

    public MusicWindowState GetState() => new(!_closed, _minimized, _lyricsVisible,
        _media.Settings.Lyrics.ShowMusicWindowTranslation, _media.Session.TrackIdentity, _media.IsPlaying,
        _seek.IsEnabled, _coverScale, _background.IsReady, CanRender && !_media.IsReducedMotion,
        _background.FrameCount, _background.PresentedFrameCount, _background.IsRendering, _background.LastFault,
        _portrait, _controlsVisible, _transitionRunning, _transitionGeneration, _transitionProgress,
        _lyricsPanel.Opacity, _controls.Opacity, _media.Spectrum.CaptureMode.ToString(), _audioResponse.Energy,
        _background.AudioPulse, _rows[_activeLyric]?.HighlightedCharacters ?? 0,
        _lyricsIdle);

    public MusicFlowBackground Background => _background;
    internal object LayoutSnapshot
    {
        get
        {
            _root.UpdateLayout();
            FrameworkElement? anchor = _interludeIndex >= 0 ? _interlude : _rows[_activeLyric];
            return new
            {
                RootWidth = _root.ActualWidth, RootHeight = _root.ActualHeight,
                LeftX = ActualBounds(_controls).X, LeftWidth = _controls.ActualWidth, LyricsWidth = _lyricsPanel.ActualWidth,
                LyricsDisplayed = _lyricsPanel.Visibility == Visibility.Visible,
                LyricsHitTestVisible = _lyricsPanel.IsHitTestVisible, LyricsTabStop = _lyricsScroll.IsTabStop,
                ArtworkDisplayed = _artworkSlot.Visibility == Visibility.Visible && _artwork.Source is not null, LyricRows = _rows.Count,
                InterludeDisplayed = _interlude.IsLoaded && _interlude.Visibility == Visibility.Visible,
                LyricAnchor = _activeLyric,
                NextLyric = _nextLyric.Text,
                ActiveTranslationDisplayed = _rows[_activeLyric]?.TranslationVisible == true,
                EmptyLyricStatus = _lyricsEmpty.Visibility == Visibility.Visible ? _lyricsStatus.Text : string.Empty,
                TranslationDisplayed = _rows[0]?.TranslationVisible == true,
                LyricsIdle = _lyricsIdle,
                ActivePointers = _interactingPointers.Count, ManualPointers = _manualScrollPointers.Count,
                IdleTimerRunning = _idleTimer.IsRunning, KeyboardControlsIntent = _keyboardControlsIntent,
                LyricViewportHeight = _lyricsScroll.ViewportHeight, LyricScrollOffset = _lyricsScroll.VerticalOffset,
                LyricScrollableHeight = _lyricsScroll.ScrollableHeight,
                ActiveHighlightedCharacters = _rows[_activeLyric]?.HighlightedCharacters ?? 0,
                RealizedLyricRows = _rows.Realized.Count,
                LyricAnchorCenter = anchor is { IsLoaded: true } ?
                    anchor.TransformToVisual(_lyricsScroll).TransformPoint(new Point(0, anchor.ActualHeight / 2)).Y : -1,
                LyricEffects = _rows.Realized.Where(r => r.Value.EffectReady)
                    .Select(r => new { Index = r.Key, r.Value.BlurAmount }).OrderBy(r => r.Index).ToArray(),
                LyricEffectFailures = _rows.Realized.Values.Select(row => row.EffectFailure).Where(value => value is not null).Distinct().ToArray(),
                VolumeEnabled = _volumeSlider.IsEnabled, VolumeValue = _volumeSlider.Value,
                Portrait = _portrait, ControlsVisible = _controlsVisible, TransitionRunning = _transitionRunning,
                TransitionGeneration = _transitionGeneration, TransitionProgress = _transitionProgress,
                PresentedCover = ActualBounds(_cover), PresentedCoverSlot = ActualBounds(_artworkSlot),
                PresentedLyrics = ActualBounds(_lyricsPanel), PresentedMetadata = ActualBounds(_metadata), PresentedControls = ActualBounds(_controls),
                PresentedFooter = ActualBounds(_lyricsToggle), PresentedTranslation = ActualBounds(_translation),
                PresentedVolume = ActualBounds(_volumeRow),
                ActualLyricsOpacity = _lyricsPanel.Opacity, ActualControlsOpacity = _controls.Opacity,
                ActualTranslationOpacity = _translation.Opacity, ActualFooterOpacity = _lyricsToggle.Opacity,
                ActualLyricsVisibility = _lyricsPanel.Visibility.ToString(),
                CoverIdentity = RuntimeHelpers.GetHashCode(_cover), LyricsIdentity = RuntimeHelpers.GetHashCode(_lyricsPanel),
                MetadataIdentity = RuntimeHelpers.GetHashCode(_metadata), ControlsIdentity = RuntimeHelpers.GetHashCode(_controls),
            };
        }
    }
    internal sealed record PresentedBounds(double X, double Y, double Width, double Height);
    private PresentedBounds ActualBounds(FrameworkElement element)
    {
        var point = element.TransformToVisual(_root).TransformPoint(new Point());
        return new(point.X, point.Y, element.ActualWidth, element.ActualHeight);
    }
    internal void DiagnosticNotifyInteraction() => NotifyInteraction();
    internal void DiagnosticNotifyLyricInteraction() => OnManualScroll();
    internal void DiagnosticFocusTransport() { _keyboardControlsIntent = true; _previous.Focus(FocusState.Keyboard); }

    private void UpdateViewport()
    {
        if (_closed || _bodyViewport.ActualWidth <= 0 || _bodyViewport.ActualHeight <= 0) return;
        var scale = _root.XamlRoot?.RasterizationScale ?? 1;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            var minimumWidth = (int)Math.Ceiling(Math.Min(360 * scale, area?.WorkArea.Width ?? int.MaxValue));
            var minimumHeight = (int)Math.Ceiling(Math.Min(400 * scale, area?.WorkArea.Height ?? int.MaxValue));
            if (presenter.PreferredMinimumWidth != minimumWidth) presenter.PreferredMinimumWidth = minimumWidth;
            if (presenter.PreferredMinimumHeight != minimumHeight) presenter.PreferredMinimumHeight = minimumHeight;
            if (!_clampingSize && presenter.State == OverlappedPresenterState.Restored &&
                (AppWindow.Size.Width < minimumWidth || AppWindow.Size.Height < minimumHeight))
            {
                _clampingSize = true;
                try { AppWindow.Resize(new SizeInt32(Math.Max(minimumWidth, AppWindow.Size.Width), Math.Max(minimumHeight, AppWindow.Size.Height))); }
                finally { _clampingSize = false; }
            }
        }
        // Small work areas retain scrolling access instead of clipping the controls.
        var width = Math.Max(MusicWindowLayout.MinimumBodyWidth, _bodyViewport.ActualWidth);
        var height = Math.Max(MusicWindowLayout.MinimumBodyHeight, _bodyViewport.ActualHeight);
        if (_body.Width != width) _body.Width = width;
        if (_body.Height != height) _body.Height = height;
    }

    public void SetMinimized(bool minimized)
    {
        if (_closed) return;
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            SetFullScreenMinimized(minimized);
            return;
        }
        if (minimized) presenter.Minimize();
        else if (presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
        RefreshWindowVisibility();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange)
            _titleBarRow.Height = new GridLength(sender.Presenter.Kind == AppWindowPresenterKind.FullScreen ? 0 : WindowedTitleBarHeight);
        if (args.DidSizeChange || args.DidPositionChange || args.DidPresenterChange) UpdateViewport();
        RefreshWindowVisibility();
    }
    private void RefreshWindowVisibility()
    {
        var minimized = AppWindow.Presenter is OverlappedPresenter presenter
            ? presenter.State == OverlappedPresenterState.Minimized : IsIconic(WindowNative.GetWindowHandle(this));
        var visible = AppWindow.IsVisible;
        if (_minimized == minimized && _nativeVisible == visible) return;
        _minimized = minimized; _nativeVisible = visible; UpdateOwnership();
        if (!CanRender) { CancelRender(); CancelSeek(); _volumeCommit.Stop(); _queuedVolume = null; }
        else { _metadataDirty = _lyricsDirty = true; NotifyInteraction(); RequestRender(); }
        PresentationVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PrepareLyricsForPress()
    {
        // The native button still owns activation and cancellation. Arrange
        // only a transparent, non-interactive pane during a held press.
        if (_lyricsVisible || _transitionRunning || !CanRender || _presented is not { LyricsOpacity: 0 }) return;
        _lyricsPanel.Visibility = _lyricsToggle.IsPressed ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetLyricsVisible(bool visible)
    {
        if (_closed) return;
        NotifyInteraction();
        if (_lyricsVisible == visible) return;
        _lyricsVisible = visible; _lyricsToggle.IsChecked = visible;
        // A hidden ScrollViewer can lose the final inertia or release event.
        // Its old gesture must not hold the next page away from the playhead.
        if (!visible) ResetManualScroll();
        _lastCentered = -1;
        if (visible) _lyricsDirty = true;
        UpdateLayoutGeometry(); RefreshLyricsToggle(); ResetIdleTimer();
        if (visible && CanRender && !_updating)
        {
            // Consume any track, translation or seek changes before the pane
            // first becomes visible, including the reduced-motion path.
            CancelRender();
            Render();
        }
        else RequestRender();
    }

    public async Task SetTranslationEnabledAsync(bool enabled)
    {
        if (_closed) return;
        if (_translation.IsEnabled && _editor.Settings.Lyrics.ShowMusicWindowTranslation == enabled)
        {
            _translation.IsChecked = enabled;
            return;
        }
        _translation.IsEnabled = false;
        try { await _editor.UpdateAsync(settings => settings with { Lyrics = settings.Lyrics with { ShowMusicWindowTranslation = enabled } }); }
        finally
        {
            if (!_closed)
            {
                _translation.IsEnabled = true; _translation.IsChecked = _editor.Settings.Lyrics.ShowMusicWindowTranslation;
                _lyricsDirty = true; RequestRender();
            }
        }
    }

    private void UpdateLayoutGeometry(bool viewportChanged = false)
    {
        if (_closed) return;
        var width = _body.ActualWidth;
        var height = _body.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var portrait = MusicWindowLayout.IsPortrait(width, height);
        var modeChanged = _portrait != portrait;
        if (modeChanged)
        {
            _portrait = portrait;
            _controlsVisible = true; RefreshLanguage();
        }
        var bounds = new Rect(0, 0, width, height);
        if (_body.Clip is not RectangleGeometry clip) _body.Clip = new RectangleGeometry { Rect = bounds };
        else if (clip.Rect != bounds) clip.Rect = bounds;
        var next = MusicWindowLayout.Create(width, height, _portrait, _lyricsVisible, _controlsVisible, _media.IsPlaying,
            _error.Visibility == Visibility.Visible);
        if (_transitionTarget == next) return;
        if (viewportChanged && !modeChanged && _presented is not null)
        {
            // Within a layout, follow the live drag. An in-flight transition
            // keeps its clock and lands on the new viewport.
            _transitionTarget = next;
            if (!_transitionRunning) ApplyFrame(next);
            return;
        }
        // Retarget from the last frame actually assigned to XAML, without advancing it here.
        var now = Stopwatch.GetTimestamp();
        // Keep the last displayed velocity only while it is fresh. A hidden
        // window, a long stall, or a completed transition has no momentum.
        _momentumFrom = _transitionRunning && _sampleDuration > 0 &&
            Stopwatch.GetElapsedTime(_sampledAt, now).TotalMilliseconds < 75 ? _previousSample : null;
        _momentumScale = _momentumFrom is null ? 0 :
            MusicWindowFrame.TransitionSeconds * Stopwatch.Frequency / _sampleDuration;
        _sampledAt = now;
        _sampleDuration = 0;
        _transitionFrom = _presented ?? next; _transitionTarget = next;
        _transitionGeneration++; _transitionStarted = now; _transitionProgress = 0;
        if (_presented is null || !CanRender || _media.IsReducedMotion)
        {
            _transitionRunning = false; _transitionProgress = 1; FinishTransition();
        }
        else
        {
            _transitionRunning = true;
            // An exiting pane remains alive until its final transparent frame.
            _lyricsPanel.Visibility = _transitionFrom is { LyricsOpacity: > 0 } || next.LyricsOpacity > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!_transitionHooked) { CompositionFrames.Tick += AdvanceTransition; _transitionHooked = true; }
        }
        ResetIdleTimer();
    }
    private void AdvanceTransition()
    {
        if (!_transitionRunning || _transitionFrom is null || _transitionTarget is null) return;
        var now = Stopwatch.GetTimestamp();
        _transitionProgress = Math.Clamp(Stopwatch.GetElapsedTime(_transitionStarted, now).TotalSeconds / MusicWindowFrame.TransitionSeconds, 0, 1);
        if (_transitionProgress >= 1) { _transitionRunning = false; FinishTransition(); return; }
        _previousSample = _presented;
        _sampleDuration = Math.Max(1, now - _sampledAt);
        _sampledAt = now;
        ApplyFrame(MusicWindowFrame.Interpolate(_transitionFrom.Value, _transitionTarget.Value, _transitionProgress,
            _momentumFrom, _momentumScale));
    }
    private void ApplyFrame(in MusicWindowFrame frame)
    {
        // A playback transition can change only scale and the play glyph.
        // Keep the exact interpolated geometry, including live resize and
        // retargeting, without writing unrelated dependency properties.
        var previous = _presented;
        _presented = frame;
        static void Place(FrameworkElement element, Rect rect, Rect? old)
        {
            if (old?.X != rect.X) Canvas.SetLeft(element, rect.X);
            if (old?.Y != rect.Y) Canvas.SetTop(element, rect.Y);
            if (old?.Width != rect.Width) element.Width = Math.Max(1, rect.Width);
            if (old?.Height != rect.Height) element.Height = Math.Max(1, rect.Height);
        }
        Place(_artworkSlot, frame.Cover, previous?.Cover);
        Place(_metadata, frame.Metadata, previous?.Metadata);
        Place(_controls, frame.Controls, previous?.Controls);
        Place(_lyricsPanel, frame.Lyrics, previous?.Lyrics);
        var lyricsClip = frame.LyricsClip;
        if (lyricsClip is { } clip)
        {
            if (_lyricsPanel.Clip is not RectangleGeometry mask)
                _lyricsPanel.Clip = new RectangleGeometry { Rect = clip };
            else if (mask.Rect != clip) mask.Rect = clip;
        }
        else if (_lyricsPanel.Clip is not null) _lyricsPanel.Clip = null;
        var revealInset = (float)(lyricsClip?.Y ?? 0);
        if (_lyricRevealInset != revealInset)
        {
            _lyricRevealInset = revealInset;
            foreach (var row in _rows.Realized.Values) row.SetRevealInset(revealInset);
        }
        Place(_translation, frame.Translation, previous?.Translation);
        Place(_lyricsToggle, frame.Footer, previous?.Footer);

        // Slot geometry and playback scale are independent layers of the same timeline.
        _coverScale = frame.CoverScale;
        if (previous?.CoverScale != frame.CoverScale || previous?.Cover.Width != frame.Cover.Width)
        {
            _cover.Width = frame.Cover.Width * frame.CoverScale;
            var width = _cover.Width;
            _noArtworkText.Visibility = width < 140 ? Visibility.Collapsed : Visibility.Visible;
            _albumPlaceholder.Width = _albumPlaceholder.Height = Math.Min(48, width * .42);
        }
        if (previous?.CoverScale != frame.CoverScale || previous?.Cover.Height != frame.Cover.Height)
            _cover.Height = frame.Cover.Height * frame.CoverScale;
        if (previous?.CoverRadius != frame.CoverRadius)
            _coverClip.TopLeftRadius = _coverClip.TopRightRadius = _coverClip.BottomLeftRadius =
                _coverClip.BottomRightRadius = new Vector2((float)frame.CoverRadius);
        if (previous?.TitleSize != frame.TitleSize) _title.FontSize = frame.TitleSize;
        if (previous?.ArtistSize != frame.ArtistSize) _artist.FontSize = frame.ArtistSize;
        if (previous?.LyricsOpacity != frame.LyricsOpacity) _lyricsPanel.Opacity = frame.LyricsOpacity;
        if (previous?.ControlsOpacity != frame.ControlsOpacity)
        {
            _controls.Opacity = frame.ControlsOpacity;
            _translation.Opacity = frame.ControlsOpacity;
            _lyricsToggle.Opacity = frame.ControlsOpacity;
        }
        // Input ownership can switch before the first opacity change.
        var hitLyrics = _lyricsVisible && frame.LyricsOpacity > .02 &&
            (lyricsClip is null or { Width: > 0, Height: > 0 });
        if (previous is null || _lyricsHitTest != hitLyrics)
        {
            _lyricsPanel.IsHitTestVisible = _lyricsHitTest = hitLyrics;
            if (hitLyrics) _lyricsScroll.ClearValue(Control.IsTabStopProperty);
            else _lyricsScroll.IsTabStop = false;
        }
        if (previous is null || _controlsHitTest != _controlsVisible)
        {
            _controls.IsHitTestVisible = _controlsHitTest = _controlsVisible;
            _translation.IsHitTestVisible = _controlsVisible;
            _lyricsToggle.IsHitTestVisible = _controlsVisible;
        }
        if (previous?.PlaybackMix != frame.PlaybackMix)
        {
            _playShape.Opacity = 1 - frame.PlaybackMix;
            _pauseShape.Opacity = frame.PlaybackMix;
        }
    }
    private void FinishTransition()
    {
        if (_transitionHooked) { CompositionFrames.Tick -= AdvanceTransition; _transitionHooked = false; }
        if (_transitionTarget is { } target) ApplyFrame(target);
        _lyricsPanel.Visibility = _lyricsVisible ? Visibility.Visible : Visibility.Collapsed;
        if (CanRender)
        {
            _lastCentered = -1;
            var generation = _transitionGeneration;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (generation == _transitionGeneration && CanRender && !_transitionRunning) CenterCurrentLyric();
            });
        }
    }
    private void OnPointerActivity(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_root);
        EndManualScrollPointer(args, released: false);
        if (!point.Properties.IsLeftButtonPressed && !point.IsInContact)
            _interactingPointers.Remove(args.Pointer.PointerId);
        // XAML can re-hit-test a stationary pointer as the controls move away.
        // Such layout-generated moves must not immediately undo idle presentation.
        if (_lastPointerPosition is { } previous && Math.Abs(previous.X - point.Position.X) < .1 && Math.Abs(previous.Y - point.Position.Y) < .1)
            return;
        _lastPointerPosition = point.Position;
        _keyboardControlsIntent = false;
        NotifyInteraction();
    }
    private void NotifyInteraction()
    {
        if (!CanRender) return;
        _controlsInteractionAt = Stopwatch.GetTimestamp();
        if (!_controlsVisible) { _controlsVisible = true; UpdateLayoutGeometry(); }
        // Pointer motion can only move the deadline later. Leave an earlier
        // wakeup armed and let OnIdle recompute the remaining time once.
        if (!_idleTimer.IsRunning) ResetIdleTimer();
    }
    private void ResetIdleTimer()
    {
        _idleTimer.Stop();
        if (!CanRender || !_lyricsVisible) return;
        // One existing UI timer serves two independent deadlines. Transport,
        // volume, resize and focus changes never reset the lyric-reading state.
        var due = double.PositiveInfinity;
        if (!_lyricsIdle && _manualScrollPointers.Count == 0 && !_manualScrollInertia)
            due = Math.Min(due, Math.Max(40, 4_000 - Stopwatch.GetElapsedTime(_lyricInteractionAt).TotalMilliseconds));
        if (_portrait && _controlsVisible && !InteractionHoldsControls())
            due = Math.Min(due, Math.Max(40, 4_000 - Stopwatch.GetElapsedTime(_controlsInteractionAt).TotalMilliseconds));
        if (double.IsFinite(due)) { _idleTimer.Interval = TimeSpan.FromMilliseconds(due); _idleTimer.Start(); }
    }
    private bool GestureInProgress() => _interactingPointers.Count > 0 || _manualScrollPointers.Count > 0 || _seekInteraction.IsDragging;
    private bool InteractionHoldsControls()
    {
        if (GestureInProgress()) return true;
        // WinUI automatically focuses the first control when opening a window.
        // Only real keyboard navigation should keep the portrait controls pinned.
        if (!_keyboardControlsIntent) return false;
        if (_root.XamlRoot is null) return false;
        var focused = FocusManager.GetFocusedElement(_root.XamlRoot) as DependencyObject;
        if (focused is not Control { FocusState: FocusState.Keyboard }) return false;
        for (var element = focused; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, _controls) || ReferenceEquals(element, _translation) || ReferenceEquals(element, _lyricsToggle)) return true;
        return false;
    }
    private void OnIdle()
    {
        if (!CanRender || !_lyricsVisible) return;
        if (!_lyricsIdle && _manualScrollPointers.Count == 0 && !_manualScrollInertia &&
            Stopwatch.GetElapsedTime(_lyricInteractionAt).TotalMilliseconds >= 4_000)
        { _lyricsIdle = true; _lyricFocusDirty = true; RequestRender(); }
        // Keyboard focus keeps its controls reachable, but a resting focus ring
        // is not ongoing interaction and must not suppress lyric focus effects.
        if (_portrait && _controlsVisible && !InteractionHoldsControls() &&
            Stopwatch.GetElapsedTime(_controlsInteractionAt).TotalMilliseconds >= 4_000)
        { _controlsVisible = false; UpdateLayoutGeometry(); }
        ResetIdleTimer();
    }
    private void ResetManualScroll()
    {
        _manualFollowTimer.Stop();
        _manualScrollPointers.Clear();
        _manualScrollPending = _manualScrollInertia = false;
    }
    private void OnManualScroll(uint? pointer = null)
    {
        if (!CanRender || !_lyricsVisible) return;
        if (pointer is { } id) _manualScrollPointers.Add(id);
        _lyricInteractionAt = Stopwatch.GetTimestamp();
        if (_lyricsIdle) { _lyricsIdle = false; _lyricFocusDirty = true; RequestRender(); }
        _manualScrollPending = true;
        ScheduleManualReturn();
        NotifyInteraction();
    }
    private void OnLyricsViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        _lyricFocusDirty = true; RequestRender();
        // Only explicit pointer/wheel input starts this state. Our ChangeView follow
        // events can never create another manual-scroll timeout.
        if (!_manualScrollPending) return;
        _lyricInteractionAt = Stopwatch.GetTimestamp();
        _manualScrollInertia = args.IsIntermediate;
        ScheduleManualReturn();
        ResetIdleTimer();
    }
    private void EndManualScrollPointer(PointerRoutedEventArgs args, bool released)
    {
        if (!_manualScrollPointers.Contains(args.Pointer.PointerId)) return;
        var point = args.GetCurrentPoint(_lyricsScroll);
        if (!released && (point.IsInContact || point.Properties.IsLeftButtonPressed)) return;
        _manualScrollPointers.Remove(args.Pointer.PointerId);
        _lyricInteractionAt = Stopwatch.GetTimestamp();
        ScheduleManualReturn();
        ResetIdleTimer();
    }
    private void ScheduleManualReturn()
    {
        _manualFollowTimer.Stop();
        if (_manualScrollPending && _manualScrollPointers.Count == 0 && !_manualScrollInertia && CanRender && _lyricsVisible)
            _manualFollowTimer.Start();
    }
    private void CompleteManualScroll()
    {
        if (!_manualScrollPending || _manualScrollPointers.Count > 0 || _manualScrollInertia || !CanRender) return;
        _manualScrollPending = false;
        _lastCentered = -1; CenterCurrentLyric();
    }

    private void OnMediaChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_closed) return;
        var property = args.PropertyName;
        if (property is nameof(MediaViewModel.Spectrum) or nameof(MediaViewModel.SpectrumBarLevels))
        {
            _renderQueue.Request();
            return;
        }
        // Session also changes for clock samples. Other metadata has its own
        // notification, while raw background artwork can arrive independently.
        if (string.IsNullOrEmpty(property) || property is nameof(MediaViewModel.Settings)
            or nameof(MediaViewModel.Title) or nameof(MediaViewModel.ArtistAlbum) or nameof(MediaViewModel.SourceDisplayName)
            or nameof(MediaViewModel.Artwork) or nameof(MediaViewModel.IsPlaying) or nameof(MediaViewModel.IsReducedMotion)
            || (property == nameof(MediaViewModel.Session) && !ReferenceEquals(_backgroundArtwork, _media.Session.Artwork)))
            _metadataDirty = true;
        if (string.IsNullOrEmpty(property) || property is nameof(MediaViewModel.Settings) or nameof(MediaViewModel.LyricsLines) or nameof(MediaViewModel.LyricsStatusText))
            _lyricsDirty = true;
        if (property == nameof(MediaViewModel.IsReducedMotion)) UpdateOwnership();
        if (property is nameof(MediaViewModel.IsPresentationVisible) or nameof(MediaViewModel.IsSpectrumPresentationVisible) or nameof(MediaViewModel.IsMusicWindowAudioActive) or nameof(MediaViewModel.IsIslandGlowActive)) return;
        if (!PresentsLyrics && property is nameof(MediaViewModel.Lyrics) or nameof(MediaViewModel.LyricsLines)
            or nameof(MediaViewModel.CurrentLyricIndex) or nameof(MediaViewModel.CurrentLyricText)
            or nameof(MediaViewModel.SecondaryLyricText) or nameof(MediaViewModel.NextLyricText)
            or nameof(MediaViewModel.LyricsStatus) or nameof(MediaViewModel.LyricsStatusText)) return;
        if (property == nameof(MediaViewModel.CurrentLyricIndex) && CanRender && !_updating)
        {
            CancelRender();
            Render();
            return;
        }
        RequestRender();
    }

    private void RequestRender()
    {
        _refreshPlayback = true;
        _renderQueue.Request();
    }

    private void RenderPending()
    {
        if (_refreshPlayback) Render();
        else UpdateSpectrum();
    }

    private void UpdateSpectrum()
    {
        var spectrum = _media.Spectrum;
        var showSpectrum = _media.Settings.IslandActivity.ShowSpectrum && _media.HasSpectrumPresentation;
        if (showSpectrum != _showSpectrum)
        {
            _showSpectrum = showSpectrum;
            _spectrumBars.Visibility = showSpectrum ? Visibility.Visible : Visibility.Collapsed;
        }
        if (showSpectrum) _spectrumBars.Present(_media.SpectrumBarLevels);
        var realAudio = _media.IsPlaying && spectrum.CaptureMode == AudioCaptureMode.ProcessLoopback && spectrum.ResponseBands.Count > 0;
        var now = Stopwatch.GetTimestamp();
        var elapsed = _audioResponseTick == 0 ? TimeSpan.FromMilliseconds(33) : Stopwatch.GetElapsedTime(_audioResponseTick, now);
        _audioResponseTick = now;
        if (realAudio)
        {
            var bands = spectrum.ResponseBands;
            var peak = double.NegativeInfinity;
            for (var i = 0; i < bands.Count; i++)
            {
                var band = bands[i];
                if (double.IsFinite(band) && band > peak) peak = band;
            }
            _audioResponse.Advance(double.IsFinite(peak) ? peak : 0, bands, elapsed);
        }
        else _audioResponse.Reset();
        // The background uses measured band energy, independent of capsule spring motion.
        _background.UpdateSpectrum((float)_audioResponse.Energy, realAudio);
    }

    private void CancelRender()
    {
        _renderQueue.Cancel();
        _lyricsPressQueue.Cancel();
    }

    private void Render()
    {
        _refreshPlayback = false;
        _updating = true;
        try
        {
            if (_trackRevision != _media.TrackRevision)
            {
                _rows[_activeLyric]?.Highlight(LyricsHighlightFrame.Empty, false, false);
                _trackRevision = _media.TrackRevision; CancelSeek(); _activeLyric = _lastCentered = -1;
                _audioResponse.Reset(); _audioResponseTick = 0;
                _manualFollowTimer.Stop(); _manualScrollPending = _manualScrollPointers.Count > 0; _manualScrollInertia = false;
                _metadataDirty = _lyricsDirty = true;
            }
            if (_metadataDirty)
            {
                _metadataDirty = false; RefreshLanguage();
                _lyricFocusDirty = true;
                _title.Text = string.IsNullOrWhiteSpace(_media.Title) ? _strings.Get("MediaNoSession.Text") : _media.Title;
                var details = MediaViewModel.JoinMetadata(_media.ArtistAlbum, _media.SourceDisplayName);
                _artist.Text = details;
                ToolTipService.SetToolTip(_artist, details);
                _artwork.Source = _media.Artwork;
                _artworkSlot.Visibility = _media.Settings.IslandActivity.ShowArtwork ? Visibility.Visible : Visibility.Collapsed;
                _seek.Visibility = _media.Settings.IslandActivity.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
                _noArtwork.Visibility = _media.Artwork is null ? Visibility.Visible : Visibility.Collapsed;
                UpdateLayoutGeometry();
                AutomationProperties.SetName(_play, _media.PlayPauseLabel);
                _background.SetPlaybackState(_media.IsPlaying, _media.IsReducedMotion, CanRender);
                if (!ReferenceEquals(_backgroundArtwork, _media.Session.Artwork))
                {
                    _backgroundArtwork = _media.Session.Artwork;
                    _ = UpdateBackgroundAsync(_backgroundArtwork);
                }
            }
            var seekEnabled = _media.CanSeek;
            if (!seekEnabled && (_seekInteraction.IsDragging || _seekInteraction.IsPreviewing)) CancelSeek();
            _timeline.SetRange(_seek, seekEnabled, _media.DurationSeconds);
            if (_seekInteraction.ShouldApplyPlayback(seekEnabled)) _timeline.SetPlayback(_seek, _media.ProgressSliderSeconds);
            var hint = seekEnabled ? null : _strings.Get("MusicWindowSeekUnavailable");
            if (_seekHint != hint) ToolTipService.SetToolTip(_seek, _seekHint = hint);
            UpdateTimeLabels(); RefreshVolume();
            var error = _media.ControlError;
            if (error.Length == 0)
            {
                error = _volumeWriteFailed ? _strings.Get("MusicWindowVolumeUnavailable") : _editor.Error;
                if (string.IsNullOrWhiteSpace(error)) error = _media.TimelineStatus;
            }
            if (_displayedError != error)
            {
                _error.Text = _displayedError = error;
                ToolTipService.SetToolTip(_error, error);
                var statusVisibility = string.IsNullOrWhiteSpace(error) ? Visibility.Collapsed : Visibility.Visible;
                if (_error.Visibility != statusVisibility)
                {
                    _error.Visibility = statusVisibility;
                    UpdateLayoutGeometry();
                }
            }
            UpdateSpectrum();
            if (!PresentsLyrics) return;
            var presentation = _media.LyricPresentation;
            if (_lyricsDirty || _lyricsOptions.SeekDuration != _media.LyricSeekDuration)
            {
                _lyricsDirty = false;
                RefreshLyrics();
            }
            PresentCurrentLyric(presentation);
            CenterCurrentLyric();
            if (_lyricFocusDirty) RefreshLyricFocus();
        }
        finally { _updating = false; }
    }

    private void RefreshLanguage()
    {
        Title = _strings.Get("MusicWindowTitle"); _root.Language = _strings.Culture.Name;
        _noArtworkText.Text = _strings.Get("MusicWindowNoArtwork");
        AutomationProperties.SetName(_translation, _strings.Get("MusicWindowTranslation"));
        ToolTipService.SetToolTip(_translation, _strings.Get("MusicWindowTranslation"));
        _translation.IsChecked = _media.Settings.Lyrics.ShowMusicWindowTranslation;
        RefreshLyricsToggle();
        AutomationProperties.SetName(_previous, _strings.Get("MediaPrevious.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"));
        AutomationProperties.SetName(_next, _strings.Get("MediaNext.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"));
        AutomationProperties.SetName(_seek, _strings.Get("MediaSeek.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"));
        AutomationProperties.SetName(_volumeSlider, _strings.Get("MusicWindowSystemVolume"));
        _volumeDirty = true;
    }

    private void RefreshLyricsToggle()
    {
        var label = _strings.Get(_lyricsVisible ? "MusicWindowHideLyrics" : "MusicWindowShowLyrics");
        AutomationProperties.SetName(_lyricsToggle, label);
        ToolTipService.SetToolTip(_lyricsToggle, label);
    }

    private void AddButtonMotion(ButtonBase button)
    {
        // WinUI owns keyboard press, pointer capture, cancellation and disable.
        // Track the native state instead of racing individual release events.
        void Update(DependencyObject sender, DependencyProperty property)
        {
            var scale = !button.IsEnabled ? 1f : button.IsPressed ? .94f : button.IsPointerOver ? 1.045f : 1f;
            AnimateButton(button, scale);
        }
        button.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, Update);
        button.RegisterPropertyChangedCallback(ButtonBase.IsPointerOverProperty, Update);
        button.RegisterPropertyChangedCallback(Control.IsEnabledProperty, Update);
        if (button is ToggleButton toggle)
        {
            foreach (var suffix in new[] { "Checked", "CheckedPointerOver", "CheckedPressed" })
                toggle.Resources["ToggleButtonBackground" + suffix] = new SolidColorBrush(ColorHelper.FromArgb(36, 255, 255, 255));
            foreach (var suffix in new[] { "", "PointerOver", "Pressed", "Checked", "CheckedPointerOver", "CheckedPressed" })
                toggle.Resources["ToggleButtonForeground" + suffix] = new SolidColorBrush(Colors.White);
        }
    }
    private void AnimateButton(FrameworkElement button, float scale)
    {
        if (_closed || !CanRender) return;
        var visual = ElementCompositionPreview.GetElementVisual(button);
        visual.CenterPoint = new Vector3((float)button.ActualWidth / 2, (float)button.ActualHeight / 2, 0);
        if (_media.IsReducedMotion) { visual.StopAnimation("Scale"); visual.Scale = Vector3.One; return; }
        var animation = scale switch
        {
            < 1 => _pressMotion ??= ButtonFeedback.Press(visual.Compositor, scale),
            > 1 => _hoverMotion ??= ButtonFeedback.Return(visual.Compositor, scale),
            _ => _releaseMotion ??= ButtonFeedback.Return(visual.Compositor),
        };
        visual.StartAnimation("Scale", animation);
    }
    private async Task UpdateBackgroundAsync(byte[]? artwork)
    {
        try { await _background.SetArtworkAsync(artwork, _stop.Token); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { _logger.LogDebug(exception, "Music background artwork could not be refreshed."); }
    }
    private void OnBackgroundFaulted(object? sender, Exception exception) => _logger.LogDebug(exception, "Music background rendering unavailable.");

    private void RefreshLyrics()
    {
        var lines = _media.LyricsLines;
        var hasLyrics = _media.Settings.Lyrics.Enabled && lines.Count > 0;
        _lyricsScroll.Visibility = hasLyrics ? Visibility.Visible : Visibility.Collapsed;
        _lyricsEmpty.Visibility = hasLyrics ? Visibility.Collapsed : Visibility.Visible;
        _lyricsStatus.Text = string.IsNullOrWhiteSpace(_media.Title) ? _strings.Get("MediaNoSession.Text") :
            !_media.Settings.Lyrics.Enabled ? _strings.Get("MusicWindowLyricsDisabled") :
            _media.LyricsStatusText;
        var target = LyricsTranslationTargetPolicy.ToLanguageTag(_media.Settings.LyricsTranslationTarget);
        var options = LyricsRowOptions.From(_media.Settings) with
        {
            SecondaryLyrics = _media.Settings.Lyrics.ShowMusicWindowTranslation,
            SeekDuration = _media.LyricSeekDuration,
            SeekDelay = _media.Settings.Lyrics.DelayMilliseconds,
        };
        if (_lyricsOptions != options) { _lyricsOptions = options; _lastCentered = -1; }
        if (_rows.Update(lines, _media.TrackRevision, options))
            _lastCentered = -1;
        _lyricFocusDirty = true;
        var noTranslation = hasLyrics && _media.Settings.Lyrics.ShowMusicWindowTranslation && _media.CanReportMissingTranslation(target)
            && !lines.Any(line => !string.IsNullOrWhiteSpace(LyricsDisplayPolicy.SecondaryPresentation(line, target, true, _media.Settings.Lyrics.ShowAiLyricsLabel)));
        var timingStatus = _media.LyricsStatus == LyricsQueryStatus.Found ? _media.LyricsStatusText : string.Empty;
        _translationStatus.Text = string.Join(Environment.NewLine, new[] { timingStatus,
            noTranslation ? _strings.Get("MusicWindowNoTranslation") : string.Empty }.Where(text => text.Length > 0));
        _translationStatus.Visibility = hasLyrics && _translationStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PresentCurrentLyric(LyricsPresentation presentation)
    {
        var enabled = _media.Settings.Lyrics.Enabled;
        var row = enabled && presentation.HasLyrics ? presentation.LineIndex : -1;
        if (row != _activeLyric)
        {
            _rows[_activeLyric]?.Highlight(LyricsHighlightFrame.Empty, false, false);
            _activeLyric = row;
            _lyricFocusDirty = true;
        }

        // Dots belong to the adjacent lyric, so the virtual indices always
        // address original lines, even while scrolling through an interlude.
        var owner = enabled && presentation.IsInterlude ? row : -1;
        if (_interludeIndex != owner || owner >= 0 && _interludeBefore != presentation.BeforeLine)
        {
            if (_interlude.Parent is StackPanel previous) previous.Children.Remove(_interlude);
            _interludeIndex = owner;
            _interludeBefore = presentation.BeforeLine;
            if (_rows[owner] is { } anchor) AttachInterlude(anchor);
            _lastCentered = -1;
            _lyricFocusDirty = true;
        }
        _interlude.Present(_media, owner >= 0);
        _rows[row]?.Highlight(_media.Lyrics, !presentation.IsWaiting,
            _media.Settings.Lyrics.WordSyncedHighlighting, presentation.BeforeLine);
        var next = _media.Settings.Lyrics.ShowMusicWindowNextLyric ? _media.NextLyricText : null;
        var label = string.IsNullOrWhiteSpace(next) ? null : _media.NextLyricLabel;
        if (_displayedNext is { } displayed && displayed.Text == next && displayed.Label == label) return;
        _displayedNext = (label, next);
        _nextLyric.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
        _nextLyric.Text = label is null ? string.Empty : $"{label} · {next}";
    }

    // Compile the effect graph once per window. Each visible line still owns
    // its source surface, live blur parameters, and edge mask independently.
    private Microsoft.UI.Composition.CompositionEffectBrush CreateLyricBlur(Microsoft.UI.Composition.Compositor compositor)
    {
        _lyricBlurFactory ??= compositor.CreateEffectFactory(
            new GaussianBlurEffectDescription("Softness", new Microsoft.UI.Composition.CompositionEffectSourceParameter("content")),
            ["Softness.BlurAmount"]);
        return _lyricBlurFactory.CreateBrush();
    }

    private MusicLyricRow PrepareLyricRow(StackPanel slot)
    {
        _lyricFocusDirty = true;
        RequestRender();
        if (slot.Children.Count != 0) return (MusicLyricRow)slot.Children[0];
        var row = new MusicLyricRow(CreateLyricBlur);
        row.SeekRequested += OnLyricSeek;
        row.SizeChanged += (_, _) => { _lastCentered = -1; _lyricFocusDirty = true; RequestRender(); };
        slot.Children.Add(row);
        return row;
    }

    private void RecycleLyricRow(MusicLyricRow row)
    {
        if (_interlude.Parent is StackPanel parent && ReferenceEquals(row.Parent, parent))
            parent.Children.Remove(_interlude);
        row.Recycle();
    }

    private void AttachInterlude(MusicLyricRow row)
    {
        if (_interlude.Parent is null && row.Parent is StackPanel parent)
            parent.Children.Insert(_interludeBefore ? 0 : 1, _interlude);
    }

    private void UpdateLyricRow(int index, MusicLyricRow row, LyricsLine line)
    {
        if (index == _interludeIndex) AttachInterlude(row);
        var secondary = LyricsDisplayPolicy.SecondaryPresentation(line,
            LyricsTranslationTargetPolicy.ToLanguageTag(_media.Settings.LyricsTranslationTarget),
            _media.Settings.Lyrics.Enabled && _media.Settings.Lyrics.ShowMusicWindowTranslation, _media.Settings.Lyrics.ShowAiLyricsLabel);
        row.Update(line, secondary, Math.Clamp(_media.Settings.Lyrics.OriginalFontSize * 1.6, 28, 46),
            Math.Clamp(_media.Settings.Lyrics.TranslationFontSize * 1.4, 18, 30));
        var target = LyricsDisplayPolicy.SeekSeconds(line.Start, _lyricsOptions.SeekDuration, _lyricsOptions.SeekDelay);
        row.SetSeekTarget(index, _media.TrackRevision, target is { } seconds
            ? _strings.Format("MusicWindowSeekLine", MediaViewModel.FormatSeconds((long)seconds)) : null);
    }

    private void OnLyricSeek(MusicLyricRow row)
    {
        if (!CanRender || !_lyricsVisible || !_lyricsHitTest || !_seek.IsEnabled || _seekInteraction.IsDragging ||
            row.Track != _media.TrackRevision || !ReferenceEquals(_rows[row.Index], row)) return;
        var lines = _media.LyricsLines;
        if ((uint)row.Index >= (uint)lines.Count || lines[row.Index].Start != row.Start ||
            LyricsDisplayPolicy.SeekSeconds(row.Start, _media.LyricSeekDuration,
                _media.Settings.Lyrics.DelayMilliseconds) is not { } seconds) return;

        CancelSeek();
        ExecuteSeek(_seekInteraction.Commit(seconds), fromLyric: true);
    }

    private void RefreshLyricFocus()
    {
        _lyricFocusDirty = false;
        if (!_lyricsScroll.IsLoaded || _lyricsScroll.ViewportHeight <= 0) return;
        const double margin = 80;
        var height = _lyricsScroll.ViewportHeight;
        // ActualOffset is the arranged slot, which can differ from the
        // displayed row during resize or inertia. Keep the real transform.
        foreach (var (index, row) in _rows.Realized)
        {
            var top = row.TransformToVisual(_lyricsScroll).TransformPoint(new Point()).Y;
            if (top + row.ActualHeight <= -margin || top >= height + margin)
            {
                row.ReleaseEffect();
                continue;
            }
            row.Focus(_activeLyric < 0 || _interludeIndex >= 0 ? 1 : Math.Abs(index - _activeLyric), _lyricsIdle,
                top, height, _media.IsReducedMotion, _lyricRevealInset);
        }
    }

    private void CenterCurrentLyric()
    {
        var index = _activeLyric;
        var prepareHidden = _transitionRunning && _transitionFrom?.LyricsOpacity == 0 &&
            _presented is { LyricsOpacity: 0 } hidden && hidden.Lyrics == _transitionTarget?.Lyrics;
        if (!CanRender || !_lyricsVisible || (_transitionRunning && !prepareHidden) || _manualScrollPending ||
            _manualScrollPointers.Count > 0 || index < 0 || index >= _rows.Count || index == _lastCentered || !_lyricsScroll.IsLoaded) return;
        try
        {
            if (_lyricsScroll.ViewportHeight <= 0 || _rows.ArrangeAt(index) is not { } active) return;
            FrameworkElement row = _interludeIndex >= 0 ? _interlude : active;
            if (row.ActualHeight <= 0) return;
            var point = row.TransformToVisual(_lyricsScroll).TransformPoint(new Point());
            var offset = Math.Max(0, _lyricsScroll.VerticalOffset + point.Y - Math.Max(0, (_lyricsScroll.ViewportHeight - row.ActualHeight) / 2));
            if (Math.Abs(_lyricsScroll.VerticalOffset - offset) > .25)
                _lyricsScroll.ChangeView(null, offset, null, prepareHidden || _media.IsReducedMotion);
            _lastCentered = index;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException) { _logger.LogDebug("Music lyric layout pending ({Kind}).", exception.GetType().Name); }
    }

    private void UpdateOwnership()
    {
        var active = CanRender;
        _media.SetPresentationVisible(this, active);
        _media.SetMusicWindowAudioActive(this, active && !_media.IsReducedMotion);
        _background.SetPlaybackState(_media.IsPlaying, _media.IsReducedMotion, active);
        if (!active || _media.IsReducedMotion) StopUiMotion();
        if (!active)
        {
            _idleTimer.Stop(); _interactingPointers.Clear(); ResetManualScroll();
        }
        else ResetIdleTimer();
        if (_volumeDesiredActive != active)
        {
            _volumeDesiredActive = active;
            _volumeLeaseTask = SetVolumeLeaseAsync(_volumeLeaseTask, active);
        }
    }
    private void StopUiMotion()
    {
        _transitionRunning = false; _transitionProgress = 1; FinishTransition();
        foreach (var button in new FrameworkElement[] { _previous, _play, _next, _translation, _lyricsToggle })
        {
            var visual = ElementCompositionPreview.GetElementVisual(button);
            visual.StopAnimation("Scale"); visual.Scale = Vector3.One;
        }
    }
    private async Task SetVolumeLeaseAsync(Task previous, bool active)
    {
        try { await previous; await _volume.SetControlActiveAsync(this, active); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { _logger.LogDebug("Music volume observation unavailable ({Kind}).", exception.GetType().Name); }
        if (!_closed) QueueVolumeRefresh();
    }
    private void OnVolumeChanged(object? sender, EventArgs args) => QueueVolumeRefresh();
    private void QueueVolumeRefresh()
    {
        if (Interlocked.Exchange(ref _volumeDispatchPending, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _volumeDispatchPending, 0);
            if (_closed) return;
            _volumeDirty = true;
            RequestRender();
        })) Interlocked.Exchange(ref _volumeDispatchPending, 0);
    }
    private void RefreshVolume()
    {
        if (!_volumeDirty) return;
        _volumeDirty = false;
        var state = _volume.Current;
        var enabled = state is not null;
        if (_volumeEnabled != enabled) { _volumeEnabled = enabled; _volumeSlider.IsEnabled = enabled; }
        var hint = _strings.Get(enabled ? "MusicWindowSystemVolume" : "MusicWindowVolumeUnavailable");
        if (_volumeHint != hint) ToolTipService.SetToolTip(_volumeSlider, _volumeHint = hint);
        if (state is null) return;
        if (_queuedVolume is null && !_volumeWriting && _volumeSlider.Value != state.Percent)
            _volumeSlider.Value = state.Percent;
        if (_muted == state.Muted) return;
        _muted = state.Muted;
        _volumeIcon.SymbolKey = _muted ? "speaker.slash.fill" : "speaker.fill";
    }
    private async Task WriteVolumeAsync()
    {
        _volumeWriting = true;
        try
        {
            while (!_closed && !_minimized && _queuedVolume is { } value)
            {
                _queuedVolume = null;
                try
                {
                    await _volume.SetMasterVolumeAsync(Math.Clamp(value, 0, 1), _stop.Token);
                    _volumeWriteFailed = false;
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // A newer slider change may already have fired its timer
                    // during this write. Consume only that new user input.
                    _volumeWriteFailed = true;
                    _logger.LogDebug("Music system volume update unavailable ({Kind}).", exception.GetType().Name);
                }
            }
        }
        finally
        {
            _volumeWriting = false;
            _volumeDirty = true;
            if (!_closed) RequestRender();
        }
    }

    private void OnSeekChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_updating) return;
        _timeline.InvalidatePlayback();
        if (!CanRender || !_seek.IsEnabled || !double.IsFinite(args.NewValue)) return;
        var value = Math.Clamp(args.NewValue, 0, _seek.Maximum);
        if (_seekInteraction.IsPendingTarget(value)) return;
        _seekInteraction.Preview(value); UpdateTimeLabels();
        if (_seekInteraction.IsDragging) return;
        _queuedSeek = value; _seekCommit.Stop(); _seekCommit.Start();
    }
    private void OnSeekPressed(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_seek);
        if (!CanRender || !_seek.IsEnabled || _seekPointer is not null || (!point.IsInContact && !point.Properties.IsLeftButtonPressed)) return;
        _seekPointer = args.Pointer.PointerId; _seekCommit.Stop(); _queuedSeek = null; _seekInteraction.Begin(_seek.Value);
    }
    private void OnSeekReleased(object sender, PointerRoutedEventArgs args) { if (_seekPointer == args.Pointer.PointerId) FinishSeek(false); }
    private void OnSeekCanceled(object sender, PointerRoutedEventArgs args) { if (_seekPointer == args.Pointer.PointerId) FinishSeek(true); }
    private void OnSeekCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (_seekPointer != args.Pointer.PointerId) return;
        var point = args.GetCurrentPoint(_seek); FinishSeek(point.IsInContact || point.Properties.IsLeftButtonPressed);
    }
    private void FinishSeek(bool canceled)
    {
        _seekPointer = null; _seekCommit.Stop(); _queuedSeek = null; _seekInteraction.Preview(_seek.Value);
        if (_seekInteraction.Complete(canceled || !CanRender || !_seek.IsEnabled) is { } value) ExecuteSeek(value);
        else RequestRender();
    }
    private void OnSeekCommit(DispatcherQueueTimer sender, object args)
    {
        if (!CanRender || _seekInteraction.IsDragging || _queuedSeek is not { } value) return;
        _queuedSeek = null; ExecuteSeek(_seekInteraction.Commit(value));
    }
    private async void ExecuteSeek(double value, bool fromLyric = false)
    {
        var revision = _seekInteraction.Revision;
        // The session may change after input but before the next rendered frame.
        if (CanRender && _trackRevision == _media.TrackRevision && _media.SeekCommand.CanExecute(value))
        {
            await _media.SeekCommand.ExecuteAsync(value);
            if (fromLyric && CanRender && _trackRevision == _media.TrackRevision &&
                revision == _seekInteraction.Revision && _media.ControlError.Length == 0)
            {
                ResetManualScroll();
                _lastCentered = -1;
            }
        }
        _seekInteraction.FinishRequest(revision);
        RequestRender();
    }
    private void CancelSeek()
    {
        _seekCommit.Stop(); _queuedSeek = null; _seekPointer = null; _seekInteraction.Reset();
    }
    private void UpdateTimeLabels() =>
        _timeline.UpdateLabels(_elapsed, _remaining, _media, _seek, _seekInteraction.HeldSeconds, "−");

    private void OnClosed(object sender, WindowEventArgs args)
    {
        if (_closed) return;
        _closed = true; _idleTimer.Stop(); _manualFollowTimer.Stop(); UpdateOwnership(); CancelRender(); CancelSeek(); _volumeCommit.Stop(); _queuedVolume = null;
        _media.PropertyChanged -= OnMediaChanged; _volume.SnapshotChanged -= OnVolumeChanged;
        AppWindow.Changed -= OnAppWindowChanged; _background.Faulted -= OnBackgroundFaulted;
        _stop.Cancel(); _background.Dispose(); _artwork.Source = null; _backgroundArtwork = null;
        _rows.View.ItemsSource = null;
        _coverClip.Dispose();
        _lyricBlurFactory?.Dispose(); _lyricBlurFactory = null;
        _pressMotion?.Dispose(); _hoverMotion?.Dispose(); _releaseMotion?.Dispose();
    }
}
