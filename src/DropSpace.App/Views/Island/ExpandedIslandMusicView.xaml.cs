using System.ComponentModel;
using DropSpace.App.ViewModels;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace DropSpace.App.Views.Island;

public sealed partial class ExpandedIslandMusicView : UserControl
{
    internal bool IsTranslationActuallyVisible => _presentationActive && IsLoaded && Visibility == Visibility.Visible &&
        LyricsArea.Visibility == Visibility.Visible && TranslatedLyric.Visibility == Visibility.Visible &&
        TranslatedLyric.Opacity > 0.01 && TranslationIntersectsViewport() &&
        !string.IsNullOrWhiteSpace(TranslatedLyric.Text) &&
        string.Equals(TranslatedLyric.Text, _view?.SecondaryLyricText, StringComparison.Ordinal);

    private bool TranslationIntersectsViewport()
    {
        if (TranslatedLyric.ActualWidth <= 0 || TranslatedLyric.ActualHeight <= 0 ||
            CurrentLyricsViewport.ViewportWidth <= 0 || CurrentLyricsViewport.ViewportHeight <= 0) return false;
        var bounds = TranslatedLyric.TransformToVisual(CurrentLyricsViewport).TransformBounds(
            new Windows.Foundation.Rect(0, 0, TranslatedLyric.ActualWidth, TranslatedLyric.ActualHeight));
        return LyricsDisplayPolicy.IntersectsViewport(bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            CurrentLyricsViewport.ViewportWidth, CurrentLyricsViewport.ViewportHeight);
    }

    private MediaViewModel? _view;
    private readonly MediaRenderQueue _renderQueue;
    private bool _presentationActive = true;
    private bool _refreshTimeline = true;
    internal long RenderCount { get; private set; }
    internal bool HasPendingSeekWork => _seekCommitTimer.IsRunning ||
        _queuedSeekSeconds is not null || _activePointerId is not null || _seekInteraction.HeldSeconds is not null;
    private readonly MediaSeekInteraction _seekInteraction = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _seekCommitTimer;
    private uint? _activePointerId;
    private double? _queuedSeekSeconds;
    private string _trackIdentity = string.Empty;
    private string _lyricViewportText = string.Empty;
    private readonly MediaTimeline _timeline = new();
    private bool _contentDirty = true;
    private bool _interlude;
    private bool _updating;
    private bool? _translationWasVisible;
    internal bool ObserveTranslationVisibility
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            _translationWasVisible = null;
        }
    } = true;
    private string _displayedTranslation = string.Empty;
    private LyricsTranslationOrigin _displayedOrigin;
    public event EventHandler? TranslationVisibilityChanged;
    public ExpandedIslandMusicView()
    {
        _renderQueue = new(() => CanRender, Render);
        InitializeComponent();
        LayoutRoot.SizeChanged += (_, _) => UpdateAdaptiveLayout();
        OriginalLyric.SizeChanged += (_, _) => UpdateAdaptiveLayout();
        TranslatedLyric.SizeChanged += (_, _) => UpdateAdaptiveLayout();
        NextLyric.SizeChanged += (_, _) => UpdateAdaptiveLayout();
        LyricsStatus.SizeChanged += (_, _) => UpdateAdaptiveLayout();
        PlaybackPanel.SizeChanged += (_, _) => UpdateAdaptiveLayout();
        _seekCommitTimer = DispatcherQueue.CreateTimer();
        _seekCommitTimer.Interval = TimeSpan.FromMilliseconds(120);
        _seekCommitTimer.IsRepeating = false;
        _seekCommitTimer.Tick += OnSeekCommitTimer;
        // Observe the whole slider, including track presses, even when its template
        // handles pointer events. Never depend on finding a Thumb before layout.
        Progress.AddHandler(PointerPressedEvent, new PointerEventHandler(OnSeekPointerPressed), true);
        Progress.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnSeekPointerReleased), true);
        Progress.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnSeekPointerCanceled), true);
        Progress.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnSeekPointerCaptureLost), true);
        Loaded += OnLoaded; Unloaded += OnUnloaded;
        RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
        CurrentLyricsViewport.ViewChanged += (_, _) => NotifyTranslationVisibility();
        LayoutUpdated += (_, _) => NotifyTranslationVisibility();
    }
    public MediaViewModel? ViewModel
    {
        get => _view;
        set
        {
            if (_view is not null) _view.PropertyChanged -= OnChanged;
            if (!ReferenceEquals(value, _view)) CancelSeekInteraction();
            _contentDirty = true;
            _view = value; DataContext = value;
            if (IsLoaded && _view is not null) _view.PropertyChanged += OnChanged;
            RequestRender();
        }
    }
    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _contentDirty = true;
        if (_view is not null)
        {
            _view.PropertyChanged -= OnChanged;
            _view.PropertyChanged += OnChanged;
        }
        RequestRender();
    }
    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (_view is not null) _view.PropertyChanged -= OnChanged;
        CancelRender();
        CancelSeekInteraction();
        NotifyTranslationVisibility();
    }
    private void OnChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MediaViewModel.Spectrum)) return;
        if (args.PropertyName is nameof(MediaViewModel.SpectrumBarLevels) or nameof(MediaViewModel.IslandSpectrumColor))
        {
            _renderQueue.Request();
            return;
        }
        if (!MediaViewModel.IsFrameChange(args.PropertyName)) _contentDirty = true;
        if (args.PropertyName == nameof(MediaViewModel.CurrentLyricIndex) && CanRender)
        {
            CancelRender();
            _refreshTimeline = true;
            Render();
        }
        else RequestRender();
    }
    internal void SetActive(bool active)
    {
        if (_presentationActive == active) return;
        _presentationActive = active;
        if (active) _contentDirty = true;
        if (CanRender) RequestRender();
        else
        {
            CancelRender();
            CancelSeekInteraction();
        }
        NotifyTranslationVisibility();
    }
    internal void RefreshForPresentation()
    {
        _contentDirty = true;
        _renderQueue.RenderPending();
    }
    private bool CanRender => _presentationActive && IsLoaded && Visibility == Visibility.Visible;
    private void RequestRender()
    {
        _refreshTimeline = true;
        _renderQueue.Request();
    }
    private void CancelRender() => _renderQueue.Cancel();

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        _contentDirty = true;
        if (CanRender) RequestRender();
        else
        {
            CancelRender();
            CancelSeekInteraction();
            NotifyTranslationVisibility();
        }
    }
    private void Render()
    {
        if (_view is null) return;
        if (!_refreshTimeline && !_contentDirty)
        {
            RenderSpectrum();
            return;
        }
        _refreshTimeline = false;
        RenderCount++;
        var layoutChanged = false;
        _updating = true;
        try
        {
            var trackIdentity = _view.Session.TrackIdentity;
            if (!string.Equals(_trackIdentity, trackIdentity, StringComparison.Ordinal))
            {
                _trackIdentity = trackIdentity;
                _lyricViewportText = string.Empty;
                CancelSeekInteraction();
            }
            var canSeek = _view.Session.CanSeek && !_view.PositionEstimated;
            if (!canSeek && (_seekInteraction.IsDragging || _seekInteraction.IsPreviewing)) CancelSeekInteraction();
            if (!_seekInteraction.IsDragging && !_seekInteraction.IsPreviewing)
                _timeline.SetRange(Progress, canSeek, _view.DurationSeconds);
            if (_seekInteraction.ShouldApplyPlayback(Progress.IsEnabled))
                _timeline.SetPlayback(Progress, _view.ProgressSliderSeconds);
            UpdateTimelineLabels();
            var interlude = _view.Settings.Lyrics.Enabled && _view.LyricPresentation.IsInterlude;
            InterludeDots.Present(_view, interlude);
            layoutChanged = _contentDirty || _interlude != interlude;
            if (layoutChanged)
            {
                _interlude = interlude;
                _contentDirty = false;
                OriginalLyric.FontSize = _view.Settings.Lyrics.OriginalFontSize;
                TranslatedLyric.FontSize = _view.Settings.Lyrics.TranslationFontSize;
                NextLyric.FontSize = _view.Settings.Lyrics.OriginalFontSize * (13d / 16d);
                Progress.Visibility = _view.Settings.IslandActivity.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
                var empty = string.IsNullOrEmpty(_view.Title);
                EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
                var showArtwork = !empty && _view.Settings.IslandActivity.ShowArtwork;
                ArtworkHost.Visibility = showArtwork ? Visibility.Visible : Visibility.Collapsed;
                TimelineRow.Visibility = ControlsRow.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
                LyricsArea.Visibility = empty || !_view.Settings.Lyrics.Enabled ? Visibility.Collapsed : Visibility.Visible;
                OriginalLyric.Visibility = interlude ? Visibility.Collapsed : Visibility.Visible;
                TranslatedLyric.Visibility = interlude || string.IsNullOrWhiteSpace(_view.SecondaryLyricText) ? Visibility.Collapsed : Visibility.Visible;
                LyricsStatus.Visibility = string.IsNullOrWhiteSpace(_view.LyricsStatusText) ? Visibility.Collapsed : Visibility.Visible;
                var next = _view.NextLyricText;
                NextLyricPreview.Visibility = string.IsNullOrWhiteSpace(next) ? Visibility.Collapsed : Visibility.Visible;
                AutomationProperties.SetName(NextLyric, $"{_view.NextLyricLabel}: {next}");
                if (!string.Equals(_lyricViewportText, _view.CurrentLyricText, StringComparison.Ordinal))
                {
                    _lyricViewportText = _view.CurrentLyricText;
                    CurrentLyricsViewport.ChangeView(null, 0, null, disableAnimation: true);
                }
                TimelineStatus.Visibility = string.IsNullOrWhiteSpace(_view.TimelineStatus) ? Visibility.Collapsed : Visibility.Visible;
                ControlError.Visibility = string.IsNullOrWhiteSpace(_view.ControlError) ? Visibility.Collapsed : Visibility.Visible;
                PlaybackStatus.Visibility = TimelineStatus.Visibility == Visibility.Visible || ControlError.Visibility == Visibility.Visible
                    ? Visibility.Visible : Visibility.Collapsed;
                AutomationProperties.SetName(PlayPause, _view.PlayPauseLabel);
                Spectrum.Visibility = _view.Settings.IslandActivity.ShowSpectrum && _view.HasSpectrumPresentation ? Visibility.Visible : Visibility.Collapsed;
            }
            RenderSpectrum();
        }
        finally { _updating = false; }
        if (layoutChanged) UpdateAdaptiveLayout();
        NotifyTranslationVisibility();
    }
    private void RenderSpectrum()
    {
        if (_view is null || Spectrum.Visibility != Visibility.Visible) return;
        Spectrum.SetArtworkColor(_view.IslandSpectrumColor);
        Spectrum.Present(_view.SpectrumBarLevels);
    }

    private void UpdateAdaptiveLayout()
    {
        if (LayoutRoot.ActualHeight <= 0) return;
        // All four Island pages keep the same outer size. Allocate the fixed
        // interior to reading first, then fit artwork and metadata into the rest.
        // DIPs are subsequently scaled by the existing monitor-aware Viewbox.
        var gap = Math.Clamp(LayoutRoot.ActualHeight * .03, 6, 9);
        if (Math.Abs(LayoutRoot.RowSpacing - gap) > .1) LayoutRoot.RowSpacing = gap;
        double TextHeight(TextBlock text) => Math.Max(text.FontSize * 1.5, text.DesiredSize.Height);
        var lyricHeight = LyricsArea.Visibility == Visibility.Visible
            ? TextHeight(OriginalLyric) + 4
                + (TranslatedLyric.Visibility == Visibility.Visible ? TextHeight(TranslatedLyric) + 2 : 0)
                + (NextLyricPreview.Visibility == Visibility.Visible ? TextHeight(NextLyric) + 15 : 0)
                + (LyricsStatus.Visibility == Visibility.Visible ? TextHeight(LyricsStatus) + 2 : 0)
            : 0;
        var playbackHeight = ControlsRow.Visibility == Visibility.Visible ? Math.Max(84, PlaybackPanel.DesiredSize.Height) : 0;
        var artworkSide = Math.Clamp(LayoutRoot.ActualHeight - LayoutRoot.Padding.Bottom - gap * 2 - playbackHeight - lyricHeight, 56, 100);
        if (Math.Abs(ArtworkHost.Height - artworkSide) > .1) ArtworkHost.Height = artworkSide;
        var artworkWidth = ArtworkHost.Visibility == Visibility.Visible ? artworkSide : 0;
        if (Math.Abs(ArtworkColumn.Width.Value - artworkWidth) > .1) ArtworkColumn.Width = new GridLength(artworkWidth);
        void Font(TextBlock text, double size) { if (Math.Abs(text.FontSize - size) > .1) text.FontSize = size; }
        Font(TrackTitle, Math.Clamp(artworkSide * .22, 18, 22));
        Font(TrackDetails, Math.Clamp(artworkSide * .18, 12, 14));
        Font(TrackSource, Math.Clamp(artworkSide * .15, 11, 12));
        TrackSource.Visibility = artworkSide < 72 ? Visibility.Collapsed : Visibility.Visible;
        var metadataGap = Math.Clamp(artworkSide * .06, 4, 6);
        if (Math.Abs(MetadataPanel.Spacing - metadataGap) > .1) MetadataPanel.Spacing = metadataGap;
    }
    internal object ObserveLayout()
    {
        var translation = TranslatedLyric.TransformToVisual(CurrentLyricsViewport).TransformBounds(
            new Windows.Foundation.Rect(0, 0, TranslatedLyric.ActualWidth, TranslatedLyric.ActualHeight));
        return new { LayoutRoot.ActualWidth, LayoutRoot.ActualHeight, Artwork = ArtworkHost.ActualHeight,
            FontSize = OriginalLyric.FontSize, CurrentLyricsViewport.ViewportHeight,
            TranslationTop = translation.Top, TranslationBottom = translation.Bottom,
            TranslationFullyVisible = translation.Top >= 0 && translation.Bottom <= CurrentLyricsViewport.ViewportHeight + .5 };
    }
    private void NotifyTranslationVisibility()
    {
        if (!ObserveTranslationVisibility || TranslationVisibilityChanged is null) return;
        var visible = IsTranslationActuallyVisible;
        if (!visible && _translationWasVisible == false) return;
        var origin = _view?.LyricPresentation.Line?.TranslationOrigin ?? LyricsTranslationOrigin.None;
        var translation = TranslatedLyric.Text;
        if (_translationWasVisible == visible && _displayedTranslation == translation && _displayedOrigin == origin) return;
        _translationWasVisible = visible;
        _displayedTranslation = translation;
        _displayedOrigin = origin;
        TranslationVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }
    private void UpdateTimelineLabels()
    {
        if (_view is not null)
            _timeline.UpdateLabels(ElapsedLabel, RemainingLabel, _view, Progress, _seekInteraction.HeldSeconds);
    }

    private void OnSeekChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_updating) return;
        _timeline.InvalidatePlayback();
        if (!CanRender || !double.IsFinite(args.NewValue)) return;
        var value = Math.Clamp(args.NewValue, Progress.Minimum, Progress.Maximum);
        if (_seekInteraction.IsPendingTarget(value)) return;
        _seekInteraction.Preview(value);
        UpdateTimelineLabels();
        if (_seekInteraction.IsDragging) return;

        // Track clicks and keyboard adjustments are committed after a short quiet period.
        // If this ValueChanged starts a pointer gesture, PointerPressed cancels the timer before it
        // can send a premature seek.
        _queuedSeekSeconds = value;
        _seekCommitTimer.Stop();
        _seekCommitTimer.Start();
    }

    private void OnSeekPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(Progress);
        if (!CanRender || !Progress.IsEnabled || (!point.IsInContact && !point.Properties.IsLeftButtonPressed)) return;
        if (_activePointerId is not null) return;
        _activePointerId = args.Pointer.PointerId;
        _seekCommitTimer.Stop();
        _queuedSeekSeconds = null;
        _seekInteraction.Begin(Progress.Value);
    }

    private void OnSeekPointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_activePointerId == args.Pointer.PointerId) FinishPointerSeek(canceled: false);
    }

    private void OnSeekPointerCanceled(object sender, PointerRoutedEventArgs args)
    {
        if (_activePointerId == args.Pointer.PointerId) FinishPointerSeek(canceled: true);
    }

    private void OnSeekPointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (_activePointerId != args.Pointer.PointerId) return;
        var point = args.GetCurrentPoint(Progress);
        // Normal release may drop capture before the parent receives PointerReleased.
        // Complete it once; an interruption while still pressed cancels without seeking.
        FinishPointerSeek(point.IsInContact || point.Properties.IsLeftButtonPressed);
    }

    private void FinishPointerSeek(bool canceled)
    {
        _activePointerId = null;
        _seekCommitTimer.Stop();
        _queuedSeekSeconds = null;
        _seekInteraction.Preview(Progress.Value);
        var target = _seekInteraction.Complete(canceled);
        if (target is { } seconds) ExecuteSeek(seconds);
        else RequestRender();
    }

    private void OnSeekCommitTimer(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!CanRender || _queuedSeekSeconds is not { } seconds || _seekInteraction.IsDragging) return;
        _queuedSeekSeconds = null;
        ExecuteSeek(_seekInteraction.Commit(seconds));
    }

    private async void ExecuteSeek(double seconds)
    {
        var revision = _seekInteraction.Revision;
        // The session may change after input but before the next rendered frame.
        if (CanRender && _view is { } view && _trackIdentity == view.Session.TrackIdentity && view.SeekCommand.CanExecute(seconds))
            await view.SeekCommand.ExecuteAsync(seconds);
        _seekInteraction.FinishRequest(revision);
        RequestRender();
    }

    private void CancelSeekInteraction()
    {
        _seekCommitTimer.Stop();
        _queuedSeekSeconds = null;
        _activePointerId = null;
        _seekInteraction.Reset();
    }


}
