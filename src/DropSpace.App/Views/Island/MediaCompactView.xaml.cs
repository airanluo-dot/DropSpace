using DropSpace.App.Views.Music;
using System.ComponentModel;
using DropSpace.App.ViewModels;
using DropSpace.Core.Island;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace DropSpace.App.Views.Island;

public sealed partial class MediaCompactView : UserControl
{
    private MediaViewModel? _view;
    private bool _subscribed;
    private readonly MediaRenderQueue _renderQueue;
    private bool _refreshContent = true;
    private bool _presentationActive = true;
    internal long RefreshCount { get; private set; }
    private readonly TextBlock _measure = new() { FontSize = 13, TextWrapping = TextWrapping.NoWrap };
    private LyricsLine? _wordRangeLine;
    private string _compactWordText = string.Empty;
    private CompactTextCache _originalText, _secondaryText;
    private (int Start, int End)[] _wordRanges = [];
    private double _textWidth;
    private double _primaryOffset, _secondaryOffset;
    private string _horizontalSecondary = string.Empty;
    private Rect? _highlightBounds;
    private double _secondaryTextWidth;
    private double _secondaryHeight;
    private double _secondaryFontSize;
    private bool _layoutPending;
    private bool _geometrySettled = true;
    private readonly Dictionary<int, double> _prefixWidths = [];
    private long _trackRevision = -1;
    private long _lineStartTicks;
    private readonly LyricsMarqueeSession _secondaryMarquee = new();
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
    private bool _secondaryMeasureInvalid = true;
    private double _primaryHeight = 28;
    private string? _measuredFontFamily;
    private double _measuredFontSize;
    private ushort _measuredFontWeight;
    private double _measuredRasterizationScale = 1;
    private XamlRoot? _xamlRoot;
    public double IdealIslandWidth { get; private set; } = 280;
    public double IdealIslandHeight { get; private set; } = 40;
    private double _availableWidth = 560;
    private double _taskbarHeight;
    private double _taskbarPadding;
    private bool _vertical;
    private bool _floatingVertical;
    private bool _reverseAlong;
    internal void SetTaskbarLayout(double height, double padding, bool vertical = false, bool floatingVertical = false, bool reverseAlong = false)
    {
        if (_taskbarHeight == height && _taskbarPadding == padding && _vertical == vertical &&
            _floatingVertical == floatingVertical && _reverseAlong == reverseAlong) return;
        _floatingVertical = floatingVertical;
        _verticalLayout = null;
        _horizontalLayout = null;
        if (_vertical != vertical || _reverseAlong != reverseAlong)
        {
            _vertical = vertical;
            _reverseAlong = reverseAlong;
            _prefixWidths.Clear();
            _textWidth = 0;
            _secondaryMeasureInvalid = true;
            ResetScroll();
            LyricRows.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
            VerticalLyrics.Visibility = Visibility.Collapsed;
            VerticalInterludeDots.SetShown(false);
            Layout.RowDefinitions[1].Height = vertical ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            Layout.Padding = new Thickness(0);
            Layout.Height = double.NaN;
            // Swap only the end pieces. Song text retains its reading direction.
            Grid.SetRow(ArtworkHost, vertical && reverseAlong ? 2 : 0);
            Grid.SetRow(SpectrumBars, vertical && !reverseAlong ? 2 : 0);
            ArtworkHost.Margin = SpectrumBars.Margin = new Thickness(0);
            Grid.SetColumnSpan(ArtworkHost, vertical ? 3 : 1);
            Grid.SetColumn(ArtworkHost, !vertical && reverseAlong ? 2 : 0);
            Grid.SetColumn(SpectrumBars, vertical || reverseAlong ? 0 : 2);
            Grid.SetColumnSpan(SpectrumBars, vertical ? 3 : 1);
        }
        _taskbarHeight = height;
        _taskbarPadding = padding;
        RequestRefresh();
    }

    public void SetAvailableWidth(double value)
    {
        value = Math.Max(1, value);
        if (Math.Abs(value - _availableWidth) < 0.5) return;
        _availableWidth = value;
        RequestRefresh();
    }
    // The glow asks the rendered text surface, not only whether a translation exists.
    internal bool IsTranslationActuallyVisible => _presentationActive && IsLoaded && Visibility == Visibility.Visible &&
        (_vertical ? VerticalLyrics.Visibility == Visibility.Visible && VerticalSecondary.Visibility == Visibility.Visible &&
            VerticalSecondary.ActualWidth > 0 && VerticalSecondary.ActualHeight > 0 && VerticalSecondary.Line == _secondaryText.Get(_view?.SecondaryLyricText) :
        SecondaryViewport.Visibility == Visibility.Visible && SecondaryViewport.ActualWidth > 0 && SecondaryViewport.ActualHeight > 0 &&
        SecondaryLine.Visibility == Visibility.Visible && SecondaryLine.Opacity > 0.01 &&
        SecondaryLine.ActualWidth > 0 && SecondaryLine.ActualHeight > 0 &&
        !string.IsNullOrWhiteSpace(SecondaryLine.Text) && TranslationIntersects(this) &&
        string.Equals(SecondaryLine.Text, _secondaryText.Get(_view?.SecondaryLyricText), StringComparison.Ordinal));
    internal bool IsTranslationVisibleWithin(FrameworkElement body) =>
        IsTranslationActuallyVisible && (_vertical
            ? VerticalTranslationIntersects(body)
            : TranslationIntersects(body));

    private bool VerticalTranslationIntersects(FrameworkElement body)
    {
        var bounds = VerticalSecondary.TransformToVisual(body).TransformBounds(
            new Rect(0, 0, VerticalSecondary.ActualWidth, VerticalSecondary.ActualHeight));
        return LyricsDisplayPolicy.IntersectsViewport(bounds.X, bounds.Y, bounds.Width, bounds.Height, body.ActualWidth, body.ActualHeight);
    }

    private bool TranslationIntersects(FrameworkElement viewport)
    {
        var textBounds = SecondaryLine.TransformToVisual(viewport).TransformBounds(
            new Rect(0, 0, SecondaryLine.ActualWidth, SecondaryLine.ActualHeight));
        var clipBounds = SecondaryViewport.TransformToVisual(viewport).TransformBounds(
            new Rect(0, 0, SecondaryViewport.ActualWidth, SecondaryViewport.ActualHeight));
        var left = Math.Max(textBounds.Left, clipBounds.Left);
        var top = Math.Max(textBounds.Top, clipBounds.Top);
        return LyricsDisplayPolicy.IntersectsViewport(left, top,
            Math.Min(textBounds.Right, clipBounds.Right) - left,
            Math.Min(textBounds.Bottom, clipBounds.Bottom) - top, viewport.ActualWidth, viewport.ActualHeight);
    }
    public event EventHandler? IdealWidthChanged;
    public event EventHandler? TranslationVisibilityChanged;
    public MediaCompactView()
    {
        _renderQueue = new(() => CanRender, RefreshPending);
        InitializeComponent();
        MusicWindowGlyphs.AddArtworkFallback(ArtworkHost, 16);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) => InvalidateTextMeasure();
        LayoutUpdated += (_, _) =>
        {
            if (_layoutPending)
            {
                _layoutPending = false;
                RefreshHighlight();
            }
            NotifyTranslationVisibility();
        };
        RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
        foreach (var line in new[] { BaseLine, SecondaryLine })
        foreach (var property in new[] { TextBlock.FontFamilyProperty, TextBlock.FontWeightProperty,
            TextBlock.FontStyleProperty, TextBlock.FontStretchProperty, TextBlock.CharacterSpacingProperty,
            TextBlock.IsTextScaleFactorEnabledProperty, FrameworkElement.LanguageProperty, FrameworkElement.FlowDirectionProperty })
            line.RegisterPropertyChangedCallback(property, (_, _) => InvalidateTextMeasure());
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Subscribe();
        AttachXamlRoot();
        InvalidateTextMeasure();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        DetachXamlRoot();
        Unsubscribe();
        CancelRefresh();
        ResetScroll();
        NotifyTranslationVisibility();
    }
    public MediaViewModel? ViewModel
    {
        get => _view;
        set
        {
            Unsubscribe(); _view = value; Layout.DataContext = value;
            if (IsLoaded) Subscribe();
            RequestRefresh();
        }
    }
    // Playback, layout and visibility checks can read the same multiline
    // lyric many times per frame. Only retain the two current display strings.
    private struct CompactTextCache
    {
        private string? _source, _display;
        internal string Get(string? text)
        {
            if (!ReferenceEquals(text, _source))
            {
                _source = text;
                _display = LyricsDisplayPolicy.CompactText(text);
            }
            return _display ?? string.Empty;
        }
    }

    private readonly record struct CompactLayout(double Width, double Height, double Padding, bool Artwork,
        bool Spectrum, bool Interlude, string Original, string Secondary, double OriginalSize,
        double SecondarySize, bool DynamicLength, double TextLimit, double RasterizationScale);
    private CompactLayout? _verticalLayout;
    private CompactLayout? _horizontalLayout;
    internal double FloatingMusicThickness => _verticalLayout?.Width ?? IslandGeometry.EmptyCompact.Height;
    private CompactMusicMetrics _verticalMetrics;
    private bool _primaryFits, _secondaryFits, _stackLyricsAlongLength;
    private double _columnGap;
    private double _verticalFrameLength = double.NaN;

    private bool CompactLyricsEnabled => _view!.Settings.Lyrics.Enabled && _view.Settings.IslandActivity.ShowLyricsInCompact &&
        (!_vertical || _floatingVertical || _view.Settings.IslandAppearance.ShowVerticalTaskbarLyrics);

    private void RefreshVertical(bool showDots, string original, string secondary)
    {
        var view = _view!;
        var settings = view.Settings;
        _measuredRasterizationScale = XamlRoot?.RasterizationScale ?? 1;
        VerticalOriginal.SetLine(original, HighlightLine, BaseLine.FontSize, BaseLine);
        VerticalSecondary.SetLine(secondary, SecondaryLine, SecondaryLine.FontSize);
        var width = _floatingVertical
            ? CompactMusicMetrics.FloatingThickness(VerticalOriginal.CrossSize, VerticalSecondary.CrossSize, _availableWidth)
            : _availableWidth;
        var layout = new CompactLayout(width, _taskbarHeight, CompactMusicMetrics.SideInset(width),
            settings.IslandActivity.ShowArtwork, settings.IslandActivity.ShowSpectrum && view.HasSpectrumPresentation,
            showDots, original, secondary, BaseLine.FontSize, SecondaryLine.FontSize,
            settings.IslandActivity.CompactDynamicWidth, settings.Lyrics.UnlimitedScrollingWidth ? _taskbarHeight : settings.Lyrics.ScrollingMaxWidth,
            _measuredRasterizationScale * settings.IslandAppearance.CompactScale);
        if (layout != _verticalLayout)
        {
            _verticalLayout = layout;
            MeasureVertical(layout);
        }
        RefreshHighlight();
        if (SpectrumBars.Visibility == Visibility.Visible)
        {
            SpectrumBars.SetArtworkColor(view.IslandSpectrumColor);
            SpectrumBars.Present(view.SpectrumBarLevels);
        }
        InterludeDots.Present(view, false);
        VerticalInterludeDots.Present(view, layout.Interlude && _showVerticalDots);
        NotifyTranslationVisibility();
    }

    private bool _showVerticalDots;

    private void MeasureVertical(CompactLayout layout)
    {
        var innerWidth = layout.Width - 2 * layout.Padding;
        _primaryFits = layout.Original.Length > 0 && VerticalOriginal.CrossSize <= innerWidth;
        _secondaryFits = _primaryFits && layout.Secondary.Length > 0 && VerticalSecondary.CrossSize <= innerWidth;
        var bothWidth = VerticalOriginal.CrossSize + layout.Padding + VerticalSecondary.CrossSize;
        _stackLyricsAlongLength = _secondaryFits && bothWidth > innerWidth;
        _columnGap = _stackLyricsAlongLength ? Math.Min(VerticalOriginal.CrossSize / 3, layout.Height / 30) : layout.Padding;
        VerticalLyrics.Orientation = _stackLyricsAlongLength ? Orientation.Vertical : Orientation.Horizontal;

        // Transpose the normal compact music metrics. Only the text viewport
        // competes for the remaining length; both enabled end slots are reserved.
        var docked = !_floatingVertical;
        var endPadding = docked ? CompactMusicMetrics.DockedPadding(layout.Height, layout.Width) : CompactMusicMetrics.FloatingEndPadding;
        var cross = _secondaryFits ? (_stackLyricsAlongLength ? Math.Max(VerticalOriginal.CrossSize, VerticalSecondary.CrossSize) : bothWidth)
            : _primaryFits ? VerticalOriginal.CrossSize : 0;
        if (docked)
            endPadding = Math.Max(endPadding, CompactStackLayout.EndInset(layout.Width, layout.Padding));
        else if (!layout.Artwork || !layout.Spectrum)
            endPadding = Math.Max(endPadding, CompactStackLayout.EndInset(layout.Width, layout.Padding, cross));
        _verticalMetrics = CompactMusicMetrics.Create(layout.Width, layout.Height, endPadding, docked, layout.Artwork, layout.Spectrum);
        var measured = _stackLyricsAlongLength ? VerticalOriginal.Advance + _columnGap + VerticalSecondary.Advance :
            Math.Max(_primaryFits ? VerticalOriginal.Advance : 0, _secondaryFits ? VerticalSecondary.Advance : 0);
        var length = _verticalMetrics.Length(measured, layout.TextLimit, layout.DynamicLength, layout.Interlude,
            InterludeDots.Width, layout.RasterizationScale);
        length = Math.Min(layout.Height, Math.Ceiling(Math.Max(layout.Width, length) * layout.RasterizationScale) / layout.RasterizationScale);
        ArtworkHost.Visibility = layout.Artwork ? Visibility.Visible : Visibility.Collapsed;
        SpectrumBars.Visibility = layout.Spectrum ? Visibility.Visible : Visibility.Collapsed;
        Layout.ColumnSpacing = 0;
        _verticalFrameLength = double.NaN;
        ArrangeVerticalFrame(length);
        var help = layout.Secondary.Length > 0 ? layout.Original + Environment.NewLine + layout.Secondary : layout.Original;
        if (!Equals(ToolTipService.GetToolTip(this), help))
        {
            ToolTipService.SetToolTip(this, help);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(this, help);
        }
        if (Math.Abs(IdealIslandHeight - length) > 0.01 || IdealIslandWidth != layout.Width)
        {
            IdealIslandHeight = length;
            IdealIslandWidth = layout.Width;
            IdealWidthChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // The spring can be between two lyric lengths. Keep the art and spectrum
    // inside the current rounded body throughout the transition.
    internal void ArrangeVerticalFrame(double length)
    {
        if (!_vertical || _verticalLayout is not { } layout || _verticalFrameLength == length) return;
        _verticalFrameLength = length;
        var frame = _verticalMetrics.Fit(length);
        Layout.Height = length;
        Layout.Padding = new Thickness(0, frame.EndPadding, 0, frame.EndPadding);
        ArtworkHost.Width = ArtworkHost.Height = SpectrumBars.Width = SpectrumBars.Height = frame.Accessory;
        var before = new Thickness(0, 0, 0, frame.Gap);
        var after = new Thickness(0, frame.Gap, 0, 0);
        ArtworkHost.Margin = _reverseAlong ? after : before;
        SpectrumBars.Margin = _reverseAlong ? before : after;
        var showText = _primaryFits && frame.Viewport >= VerticalOriginal.MinimumAdvance;
        var showSecondary = showText && _secondaryFits && frame.Viewport >= VerticalSecondary.MinimumAdvance;
        var originalLength = frame.Viewport;
        var secondaryLength = frame.Viewport;
        if (showSecondary && _stackLyricsAlongLength)
        {
            var remaining = frame.Viewport - _columnGap;
            showSecondary = remaining >= VerticalOriginal.MinimumAdvance + VerticalSecondary.MinimumAdvance;
            if (showSecondary)
            {
                var share = CompactLineShare(VerticalOriginal.Advance, VerticalSecondary.Advance);
                originalLength = Math.Clamp(remaining * share, VerticalOriginal.MinimumAdvance, remaining - VerticalSecondary.MinimumAdvance);
                secondaryLength = remaining - originalLength;
            }
        }
        VerticalLyrics.Spacing = showSecondary ? _columnGap : 0;
        VerticalLyrics.Visibility = showText ? Visibility.Visible : Visibility.Collapsed;
        VerticalSecondary.Visibility = showSecondary ? Visibility.Visible : Visibility.Collapsed;
        if (showText) VerticalOriginal.SetViewport(originalLength);
        if (showSecondary) VerticalSecondary.SetViewport(secondaryLength);
        _showVerticalDots = layout.Interlude && frame.Viewport >= InterludeDots.Width &&
            layout.Width - 2 * layout.Padding >= InterludeDots.Height;
        if (layout.Spectrum && _view is not null) SpectrumBars.Present(_view.SpectrumBarLevels);
    }

    private void Subscribe() { if (!_subscribed && _view is not null) { _view.PropertyChanged += OnChanged; _subscribed = true; } }
    private void Unsubscribe() { if (_subscribed && _view is not null) _view.PropertyChanged -= OnChanged; _subscribed = false; }
    private void AttachXamlRoot()
    {
        var root = XamlRoot;
        if (ReferenceEquals(_xamlRoot, root)) return;
        DetachXamlRoot();
        _xamlRoot = root;
        if (_xamlRoot is not null) _xamlRoot.Changed += OnXamlRootChanged;
    }

    private void DetachXamlRoot()
    {
        if (_xamlRoot is not null) _xamlRoot.Changed -= OnXamlRootChanged;
        _xamlRoot = null;
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        AttachXamlRoot();
        // Size/visibility notifications do not change glyph metrics. In particular,
        // resizing the host must not reset an unchanged line's marquee to zero.
        if (Math.Abs(_measuredRasterizationScale - sender.RasterizationScale) <= 0.001) return;
        InvalidateMeasure();
        Layout.InvalidateMeasure();
        InvalidateTextMeasure();
    }
    private void OnChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MediaViewModel.CurrentLyricIndex) && CanRender)
        {
            CancelRefresh();
            Refresh();
            return;
        }
        if (args.PropertyName is nameof(MediaViewModel.SpectrumBarLevels) or nameof(MediaViewModel.IslandSpectrumColor))
        {
            // Raw PCM does not move the lyrics. The view model publishes bar
            // changes and meter visibility independently, even through recovery.
            _renderQueue.Request();
            return;
        }
        if (args.PropertyName is nameof(MediaViewModel.Lyrics) or nameof(MediaViewModel.LyricsLines)
            or nameof(MediaViewModel.CurrentLyricIndex) or nameof(MediaViewModel.LyricsStatus)
            or nameof(MediaViewModel.HasSpectrumPresentation) or nameof(MediaViewModel.Settings)
            or nameof(MediaViewModel.Session) or nameof(MediaViewModel.IsReducedMotion) or nameof(MediaViewModel.Position))
            RequestRefresh();
    }

    // The owning host supplies ancestor visibility. A collapsed CompactPanel does
    // not unload this control, and its own Visibility may still be Visible.
    internal void SetActive(bool active)
    {
        if (_presentationActive == active) return;
        _presentationActive = active;
        if (CanRender) RequestRefresh();
        else { CancelRefresh(); ResetScroll(); }
        NotifyTranslationVisibility();
    }

    internal void RefreshForPresentation() => _renderQueue.RenderPending();

    private bool CanRender => _presentationActive && IsLoaded && Visibility == Visibility.Visible;

    private void RequestRefresh()
    {
        _refreshContent = true;
        _renderQueue.Request();
    }

    private void RefreshPending()
    {
        if (_refreshContent) Refresh();
        else if (_view is not null && SpectrumBars.Visibility == Visibility.Visible)
        {
            SpectrumBars.SetArtworkColor(_view.IslandSpectrumColor);
            SpectrumBars.Present(_view.SpectrumBarLevels);
        }
    }
    private void CancelRefresh() => _renderQueue.Cancel();

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        if (CanRender) RequestRefresh();
        else { CancelRefresh(); ResetScroll(); }
    }
    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs args)
    {
        ViewportClip.Rect = new Rect(0, 0, Math.Max(0, args.NewSize.Width), Math.Max(0, args.NewSize.Height));
        DeferScrollUntilLayout();
    }
    private void OnSecondaryViewportSizeChanged(object sender, SizeChangedEventArgs args)
    {
        SecondaryViewportClip.Rect = new Rect(0, 0, Math.Max(0, args.NewSize.Width), Math.Max(0, args.NewSize.Height));
        DeferScrollUntilLayout();
        NotifyTranslationVisibility();
    }
    private void Refresh()
    {
        if (_view is null || BaseLine is null) return;
        _refreshContent = false;
        RefreshCount++;
        var presentation = _view.LyricPresentation;
        var trackRevision = _view.TrackRevision;
        var lineStart = presentation.Line?.Start.Ticks ?? 0;
        if (_trackRevision != trackRevision || _lineStartTicks != lineStart)
        {
            _trackRevision = trackRevision;
            _lineStartTicks = lineStart;
            ResetScroll();
            _prefixWidths.Clear();
        }
        var settings = _view.Settings;
        var lyricsEnabled = CompactLyricsEnabled;
        var showDots = lyricsEnabled && presentation.IsInterlude;
        var originalSize = lyricsEnabled ? settings.Lyrics.OriginalFontSize : 13;
        var secondarySize = settings.Lyrics.TranslationFontSize;
        var original = showDots ? string.Empty : lyricsEnabled ? _view.CurrentLyricText : _view.Title;
        var secondary = showDots || !lyricsEnabled ? string.Empty : _view.SecondaryLyricText ?? string.Empty;
        if (_vertical)
        {
            SetFontSizes(originalSize, secondarySize);
            RefreshVertical(showDots, _originalText.Get(original), _secondaryText.Get(secondary));
            return;
        }
        // Clock and spectrum updates drive the highlight, marquee, meter
        // and visibility checks, but cannot change the grid or glyph metrics.
        var spectrum = settings.IslandActivity.ShowSpectrum && _view.HasSpectrumPresentation;
        var layout = new CompactLayout(_availableWidth, _taskbarHeight, _taskbarPadding,
            settings.IslandActivity.ShowArtwork, spectrum, showDots, original, secondary, originalSize, secondarySize,
            settings.IslandActivity.CompactDynamicWidth, settings.Lyrics.UnlimitedScrollingWidth ? _availableWidth : settings.Lyrics.ScrollingMaxWidth,
            XamlRoot?.RasterizationScale ?? 1);
        if (_horizontalLayout != layout || (_textWidth == 0 && original.Length > 0))
        {
            _horizontalLayout = layout;
            MeasureHorizontal(layout);
        }
        if (spectrum)
        {
            SpectrumBars.SetArtworkColor(_view.IslandSpectrumColor);
            SpectrumBars.Present(_view.SpectrumBarLevels);
        }
        RefreshHighlight();
        InterludeDots.Present(_view, showDots);
        NotifyTranslationVisibility();
    }

    private void SetFontSizes(double original, double secondary)
    {
        if (BaseLine.FontSize != original) BaseLine.FontSize = original;
        if (HighlightLine.FontSize != original) HighlightLine.FontSize = original;
        if (SecondaryLine.FontSize != secondary) SecondaryLine.FontSize = secondary;
    }

    private void MeasureHorizontal(CompactLayout layout)
    {
        var previousHeight = IdealIslandHeight;
        var showDots = layout.Interlude;
        SetFontSizes(layout.OriginalSize, layout.SecondarySize);
        var text = _originalText.Get(layout.Original);
        var secondary = _secondaryText.Get(layout.Secondary);
        var fontFamily = BaseLine.FontFamily?.Source;
        var fontSize = BaseLine.FontSize;
        var fontWeight = BaseLine.FontWeight.Weight;
        var rasterizationScale = layout.RasterizationScale;
        var measureChanged = !string.Equals(_measuredFontFamily, fontFamily, StringComparison.Ordinal) ||
            _measuredFontSize != fontSize || _measuredFontWeight != fontWeight ||
            Math.Abs(_measuredRasterizationScale - rasterizationScale) > 0.001;
        if (BaseLine.Text != text || _textWidth == 0 || measureChanged)
        {
            BaseLine.Text = text; HighlightLine.Text = text;
            // Measure the attached text, including its small glyph inset, in the
            // same font/fallback, accessibility and rasterization context as rendering.
            BaseLine.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _textWidth = BaseLine.DesiredSize.Width;
            ScrollHorizontal(LyricTranslation, ref _primaryOffset, 0);
            LyricCanvas.Width = _textWidth;
            _primaryHeight = BaseLine.DesiredSize.Height;
            LyricCanvas.Height = BaseLine.DesiredSize.Height;
            _prefixWidths.Clear();
            DeferScrollUntilLayout();
            _measuredFontFamily = fontFamily;
            _measuredFontSize = fontSize;
            _measuredFontWeight = fontWeight;
            _measuredRasterizationScale = rasterizationScale;
        }
        if (_secondaryMeasureInvalid || SecondaryLine.Text != secondary || measureChanged ||
            _secondaryFontSize != SecondaryLine.FontSize)
        {
            SecondaryLine.Text = _horizontalSecondary = secondary;
            SecondaryLine.Visibility = string.IsNullOrWhiteSpace(secondary) ? Visibility.Collapsed : Visibility.Visible;
            SecondaryViewport.Visibility = SecondaryLine.Visibility;
            SecondaryLine.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            ScrollHorizontal(SecondaryTranslation, ref _secondaryOffset, 0);
            _secondaryMarquee.Reset();
            _secondaryFontSize = SecondaryLine.FontSize;
            _secondaryTextWidth = SecondaryLine.DesiredSize.Width;
            _secondaryHeight = SecondaryLine.DesiredSize.Height;
            SecondaryViewport.Height = _secondaryHeight;
            _secondaryMeasureInvalid = false;
            DeferScrollUntilLayout();
        }
        var secondaryHeight = SecondaryLine.Visibility == Visibility.Visible ? _secondaryHeight : 0;
        var docked = layout.Height > 0;
        var primaryHeight = docked ? _primaryHeight : Math.Max(28, _primaryHeight);
        var sideBySide = docked && secondaryHeight > 0 && primaryHeight + secondaryHeight > layout.Height;
        LyricViewport.MinHeight = docked ? 0 : 28;
        LyricViewport.Height = showDots ? (docked ? layout.Height : 28) : primaryHeight;
        Canvas.SetTop(LyricCanvas, Math.Max(0, (LyricViewport.Height - LyricCanvas.Height) / 2));
        Grid.SetRow(SecondaryViewport, sideBySide ? 0 : 1);
        Grid.SetColumn(SecondaryViewport, sideBySide ? 1 : 0);
        // Use the real glyph advances, leaving each marquee a readable share on a narrow taskbar.
        var primaryShare = sideBySide ? CompactLineShare(_textWidth, _secondaryTextWidth) : 1;
        PrimaryColumn.Width = new GridLength(primaryShare, GridUnitType.Star);
        SecondaryColumn.Width = sideBySide ? new GridLength(1 - primaryShare, GridUnitType.Star) : new GridLength(0);
        LyricRows.ColumnSpacing = sideBySide ? Math.Min(primaryHeight / 3, layout.Width / 30) : 0;
        IdealIslandHeight = docked ? layout.Height : showDots ? 40 : IslandGeometry.MusicCompactHeight(primaryHeight + secondaryHeight + 12);
        var metrics = CompactMusicMetrics.Create(IdealIslandHeight, layout.Width,
            docked ? layout.Padding : CompactMusicMetrics.FloatingEndPadding, docked, layout.Artwork, layout.Spectrum);
        ArtworkHost.Width = ArtworkHost.Height = SpectrumBars.Width = SpectrumBars.Height = metrics.Accessory;
        Layout.ColumnSpacing = metrics.Gap;
        ArtworkHost.Visibility = layout.Artwork ? Visibility.Visible : Visibility.Collapsed;
        SpectrumBars.Visibility = layout.Spectrum ? Visibility.Visible : Visibility.Collapsed;
        var measuredWidth = sideBySide ? _textWidth + _secondaryTextWidth + LyricRows.ColumnSpacing : Math.Max(_textWidth, _secondaryTextWidth);
        var width = metrics.Length(measuredWidth, layout.TextLimit, layout.DynamicLength,
            showDots, InterludeDots.Width, rasterizationScale);
        if (docked)
        {
            var fullText = string.IsNullOrEmpty(secondary) ? text : string.Concat(text, Environment.NewLine, secondary);
            if (!Equals(ToolTipService.GetToolTip(this), fullText))
            {
                ToolTipService.SetToolTip(this, fullText);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(this, fullText);
            }
        }
        else if (ToolTipService.GetToolTip(this) is not null)
        {
            ToolTipService.SetToolTip(this, null);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(this, string.Empty);
        }
        if (Math.Abs(width - IdealIslandWidth) > 0.5 || Math.Abs(previousHeight - IdealIslandHeight) > 0.5)
        { DeferScrollUntilLayout(); IdealIslandWidth = width; IdealWidthChanged?.Invoke(this, EventArgs.Empty); }
    }

    private void InvalidateTextMeasure()
    {
        _verticalLayout = null;
        _horizontalLayout = null;
        VerticalOriginal.InvalidateLine();
        VerticalSecondary.InvalidateLine();
        _textWidth = 0;
        _measuredFontFamily = null;
        _secondaryMeasureInvalid = true;
        _prefixWidths.Clear();
        ResetScroll();
        DeferScrollUntilLayout();
        RequestRefresh();
    }
    // The host signals its existing spring's state; no timer or extra frame loop.
    internal void SetGeometrySettled(bool settled)
    {
        if (_geometrySettled == settled) return;
        _geometrySettled = settled;
        if (settled) DeferScrollUntilLayout();
    }
    private void ResetScroll()
    {
        ScrollHorizontal(LyricTranslation, ref _primaryOffset, 0);
        ScrollHorizontal(SecondaryTranslation, ref _secondaryOffset, 0);
        _secondaryMarquee.Reset();
        VerticalOriginal.Scroll(0);
        VerticalSecondary.Scroll(0);
    }
    private void DeferScrollUntilLayout()
    {
        _layoutPending = true;
        Layout.InvalidateArrange();
    }
    private static double CompactLineShare(double primary, double secondary) =>
        Math.Clamp(primary / Math.Max(1, primary + secondary), 0.3, 0.7);

    private static double ScrollViewport(double textWidth, double actualWidth, double scale)
    {
        // At most half a physical pixel: absorb layout rounding, not true overflow.
        var tolerance = 0.5 / Math.Max(1, scale);
        return textWidth <= actualWidth + tolerance ? Math.Max(textWidth, actualWidth) : actualWidth;
    }
    private void RefreshHighlight()
    {
        if (_view is null) return;
        if (_vertical && VerticalLyrics.Visibility != Visibility.Visible) return;
        var frame = _view.Lyrics;
        var primaryLength = _vertical ? VerticalOriginal.Advance : _textWidth;
        var secondaryLength = _vertical ? VerticalSecondary.Advance : _secondaryTextWidth;
        var highlight = primaryLength;
        var presentation = _view.LyricPresentation;
        var lyricsEnabled = CompactLyricsEnabled;
        if (lyricsEnabled && presentation.BeforeLine) highlight = 0;
        if (lyricsEnabled && _view.Settings.Lyrics.WordSyncedHighlighting && frame.Line is { Words.Count: > 0 } line)
        {
            if (!ReferenceEquals(_wordRangeLine, line)) SetWordRanges(line);
            if (frame.WordIndex < 0) highlight = 0;
            else if (frame.WordIndex < _wordRanges.Length)
            {
                var (start, end) = _wordRanges[frame.WordIndex];
                var before = MeasurePrefix(start);
                var after = MeasurePrefix(end);
                highlight = before + (after - before) * frame.WordProgress;
            }
        }
        if (_vertical) VerticalOriginal.Highlight(highlight);
        else
        {
            var bounds = new Rect(0, 0, Math.Max(0, highlight), Math.Max(28, BaseLine.ActualHeight));
            if (_highlightBounds != bounds)
            {
                HighlightClip.Rect = bounds;
                _highlightBounds = bounds;
            }
        }
        if (presentation.BeforeLine || !CanRender || !lyricsEnabled ||
            !_view.Settings.Lyrics.Scrolling || _view.IsReducedMotion)
        {
            ResetScroll();
            return;
        }
        // Keep an unchanged overflowing row still while its host resizes. A new
        // row has already reset only its own offset; translated updates cannot
        // send the original row back to its beginning.
        if (_layoutPending) return;
        var scale = XamlRoot?.RasterizationScale ?? 1;
        var primaryViewport = ScrollViewport(primaryLength, _vertical ? VerticalOriginal.Height : LyricViewport.ActualWidth, scale);
        var secondaryViewport = ScrollViewport(secondaryLength, _vertical ? VerticalSecondary.Height : SecondaryViewport.ActualWidth, scale);
        // Preserve the current position in a gap or during a resize, but
        // never leave either row beyond its own remaining overflow.
        if (!_geometrySettled || presentation.IsWaiting)
            ScrollPrimary(Math.Clamp(_vertical ? VerticalOriginal.ScrollOffset : _primaryOffset,
                0, Math.Max(0, primaryLength - primaryViewport)));
        if (!_geometrySettled)
        {
            ScrollSecondary(Math.Clamp(_vertical ? VerticalSecondary.ScrollOffset : _secondaryOffset,
                0, Math.Max(0, secondaryLength - secondaryViewport)));
            return;
        }
        if (!presentation.IsWaiting)
            ScrollPrimary(LyricsDisplayPolicy.CompactScrollOffset(frame.Line,
                _view.Position - _view.Session.Timeline.Start, _view.Settings.Lyrics.DelayMilliseconds,
                _view.Settings.Lyrics.WordSyncedHighlighting, highlight, primaryLength, primaryViewport));
        if (!_vertical || VerticalSecondary.Visibility == Visibility.Visible)
            ScrollSecondary(_secondaryMarquee.Update(new(
                _view.Session.TrackIdentity, presentation.Line?.Start.Ticks ?? 0, _vertical ? VerticalSecondary.Line : _horizontalSecondary,
                SecondaryLine.FontSize, scale, secondaryLength, secondaryViewport,
                true, _view.IsReducedMotion), _view.Position));
    }

    private void SetWordRanges(LyricsLine line)
    {
        var previous = _wordRangeLine;
        _wordRangeLine = line;
        if (previous?.Text == line.Text && ReferenceEquals(previous.Words, line.Words)) return;
        if (previous?.Text != line.Text) _prefixWidths.Clear();
        _compactWordText = _originalText.Get(line.Text);
        _wordRanges = LyricsDisplayPolicy.WordTextRanges(line);
        if (_compactWordText.Length == line.Text.Length) return;

        // Only complete CRLF pairs shorten CompactText. Ranges are in text
        // order, so map both orientations once, including a split pair.
        var removed = 0;
        var next = line.Text.IndexOf("\r\n", StringComparison.Ordinal);
        int CompactIndex(int end)
        {
            while (next >= 0 && next + 2 <= end)
            {
                removed++;
                next = line.Text.IndexOf("\r\n", next + 2, StringComparison.Ordinal);
            }
            return end - removed;
        }
        for (var i = 0; i < _wordRanges.Length; i++)
        {
            var (start, end) = _wordRanges[i];
            _wordRanges[i] = (CompactIndex(start), CompactIndex(end));
        }
    }

    private double MeasurePrefix(int end)
    {
        if (_vertical) return VerticalOriginal.PrefixAdvance(end);
        if (_prefixWidths.TryGetValue(end, out var width)) return width;
        return _prefixWidths[end] = Measure(_compactWordText[..end]);
    }

    private void ScrollPrimary(double offset)
    {
        if (_vertical) VerticalOriginal.Scroll(offset);
        else ScrollHorizontal(LyricTranslation, ref _primaryOffset, offset);
    }

    private void ScrollSecondary(double offset)
    {
        if (_vertical) VerticalSecondary.Scroll(offset);
        else ScrollHorizontal(SecondaryTranslation, ref _secondaryOffset, offset);
    }

    private static void ScrollHorizontal(CompositeTransform translation, ref double current, double offset)
    {
        if (current == offset) return;
        translation.TranslateX = -offset;
        current = offset;
    }

    private void NotifyTranslationVisibility()
    {
        if (!ObserveTranslationVisibility || TranslationVisibilityChanged is null) return;
        var visible = IsTranslationActuallyVisible;
        if (!visible && _translationWasVisible == false) return;
        var translation = _vertical ? VerticalSecondary.Line : SecondaryLine.Text;
        var origin = _view?.LyricPresentation.Line?.TranslationOrigin ?? LyricsTranslationOrigin.None;
        if (_translationWasVisible == visible && _displayedTranslation == translation && _displayedOrigin == origin) return;
        _translationWasVisible = visible;
        _displayedTranslation = translation;
        _displayedOrigin = origin;
        TranslationVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }
    private double Measure(string text)
    {
        _measure.Padding = BaseLine.Padding;
        _measure.UseLayoutRounding = BaseLine.UseLayoutRounding;
        _measure.FontStretch = BaseLine.FontStretch;
        _measure.FontFamily = BaseLine.FontFamily; _measure.FontSize = BaseLine.FontSize; _measure.FontWeight = BaseLine.FontWeight;
        _measure.FontStyle = BaseLine.FontStyle; _measure.CharacterSpacing = BaseLine.CharacterSpacing;
        _measure.Language = BaseLine.Language; _measure.FlowDirection = BaseLine.FlowDirection;
        _measure.IsTextScaleFactorEnabled = BaseLine.IsTextScaleFactorEnabled;
        _measure.Text = text; _measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return _measure.DesiredSize.Width;
    }
}
