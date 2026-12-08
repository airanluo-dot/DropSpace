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
    private readonly MediaRenderQueue _renderQueue = new();
    private EventHandler<object>? _renderHandler;
    private bool _presentationActive = true;
    internal long RefreshCount { get; private set; }
    private readonly TextBlock _measure = new() { FontSize = 13, TextWrapping = TextWrapping.NoWrap };
    private LyricsLine? _wordRangeLine;
    private (int Start, int End)[] _wordRanges = [];
    private double _textWidth;
    private double _secondaryTextWidth;
    private double _secondaryHeight;
    private double _secondaryFontSize;
    private bool _layoutPending;
    private bool _geometrySettled = true;
    private readonly Dictionary<string, double> _prefixWidths = new(StringComparer.Ordinal);
    private string? _trackIdentity;
    private long _lineStartTicks;
    private readonly LyricsMarqueeSession _secondaryMarquee = new();
    private bool _translationWasVisible;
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
    internal void SetTaskbarLayout(double height, double padding, bool vertical = false, bool floatingVertical = false)
    {
        if (_taskbarHeight == height && _taskbarPadding == padding && _vertical == vertical && _floatingVertical == floatingVertical) return;
        _floatingVertical = floatingVertical;
        _verticalLayout = null;
        if (_vertical != vertical)
        {
            _vertical = vertical;
            _secondaryMeasureInvalid = true;
            ResetScroll();
            LyricRows.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
            VerticalLyrics.Visibility = VerticalTrackTitle.Visibility = Visibility.Collapsed;
            Grid.SetRow(SpectrumBars, vertical ? 1 : 0);
            ArtworkHost.Margin = SpectrumBars.Margin = new Thickness(0);
            Grid.SetColumnSpan(ArtworkHost, vertical ? 3 : 1);
            Grid.SetColumn(SpectrumBars, vertical ? 0 : 2);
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
            VerticalSecondary.ActualWidth > 0 && VerticalSecondary.ActualHeight > 0 && VerticalSecondary.Line == LyricsDisplayPolicy.CompactText(_view?.SecondaryLyricText) :
        SecondaryViewport.Visibility == Visibility.Visible && SecondaryViewport.ActualWidth > 0 && SecondaryViewport.ActualHeight > 0 &&
        SecondaryLine.Visibility == Visibility.Visible && SecondaryLine.Opacity > 0.01 &&
        SecondaryLine.ActualWidth > 0 && SecondaryLine.ActualHeight > 0 &&
        !string.IsNullOrWhiteSpace(SecondaryLine.Text) && TranslationIntersects(this) &&
        string.Equals(SecondaryLine.Text, LyricsDisplayPolicy.CompactText(_view?.SecondaryLyricText), StringComparison.Ordinal));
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
        InitializeComponent();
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
    private readonly record struct VerticalLayout(double Width, double Height, double Padding, bool Artwork,
        bool Spectrum, string Title, string Original, string Secondary, double OriginalSize, double SecondarySize);
    private VerticalLayout? _verticalLayout;

    private void RefreshVertical()
    {
        var view = _view!;
        var settings = view.Settings;
        var cue = view.LyricPresentation;
        var hasLyrics = (_floatingVertical || settings.IslandAppearance.ShowVerticalTaskbarLyrics) && settings.Lyrics.Enabled && settings.IslandActivity.ShowLyricsInCompact &&
            !cue.BeforeLine && !cue.IsInterlude && !string.IsNullOrWhiteSpace(cue.Line?.Text);
        var layout = new VerticalLayout(_availableWidth, _taskbarHeight, _taskbarPadding,
            settings.IslandActivity.ShowArtwork, settings.IslandActivity.ShowSpectrum && view.HasSpectrumPresentation,
            view.Title, hasLyrics ? LyricsDisplayPolicy.CompactText(cue.Line!.Text) : string.Empty,
            hasLyrics ? LyricsDisplayPolicy.CompactText(view.SecondaryLyricText) : string.Empty,
            settings.Lyrics.OriginalFontSize, settings.Lyrics.TranslationFontSize);
        if (layout != _verticalLayout)
        {
            _verticalLayout = layout;
            MeasureVertical(layout);
        }
        if (VerticalLyrics.Visibility == Visibility.Visible && cue.Line is { } line)
        {
            var elapsed = view.Position - view.Session.Timeline.Start + TimeSpan.FromMilliseconds(settings.Lyrics.DelayMilliseconds) - line.Start;
            var progress = settings.Lyrics.Scrolling && !view.IsReducedMotion
                ? Math.Clamp(elapsed.TotalMilliseconds / Math.Max(1, (line.End - line.Start).TotalMilliseconds), 0, 1) : 0;
            (int Start, int End)? activeWord = null;
            var frame = view.Lyrics;
            if (settings.Lyrics.WordSyncedHighlighting && frame.Line == line && frame.WordIndex >= 0)
            {
                if (!ReferenceEquals(_wordRangeLine, line))
                {
                    _wordRanges = LyricsDisplayPolicy.WordTextRanges(line);
                    _wordRangeLine = line;
                }
                if (frame.WordIndex < _wordRanges.Length)
                {
                    activeWord = _wordRanges[frame.WordIndex];
                    if (settings.Lyrics.Scrolling && !view.IsReducedMotion && line.Text.Length == layout.Original.Length)
                    {
                        var (start, end) = activeWord.Value;
                        progress = (start + (end - start) * frame.WordProgress) / Math.Max(1, line.Text.Length);
                    }
                }
            }
            VerticalOriginal.HighlightWord(activeWord, BaseLine.Foreground, HighlightLine.Foreground);
            VerticalOriginal.Scroll(progress);
            if (VerticalSecondary.Visibility == Visibility.Visible) VerticalSecondary.Scroll(progress);
        }
        if (SpectrumBars.Visibility == Visibility.Visible)
        {
            SpectrumBars.SetArtworkColor(view.IslandSpectrumColor);
            SpectrumBars.Present(view.SpectrumBarLevels);
        }
        InterludeDots.Present(view, false);
        NotifyTranslationVisibility();
    }

    private void MeasureVertical(VerticalLayout layout)
    {
        var contentWidth = Math.Max(0, _availableWidth - 2 * _taskbarPadding);
        var size = Math.Min(contentWidth, Math.Min(_availableWidth * 0.6, _taskbarHeight));
        ArtworkHost.Width = ArtworkHost.Height = SpectrumBars.Width = SpectrumBars.Height = size;
        Layout.ColumnSpacing = 0;
        VerticalTrackTitle.Text = layout.Title;
        var stack = new CompactStackLayout(contentWidth, _taskbarHeight - 2 * _taskbarPadding, size / 3);
        stack.Include(ArtworkHost, layout.Artwork);
        stack.Include(SpectrumBars, layout.Spectrum);
        stack.Include(VerticalTrackTitle, !string.IsNullOrWhiteSpace(layout.Title));
        // Only the ordinary accessory stack sizes the Island. A line change, mixed
        // scripts or the arrival of a translation can only affect its inner viewport.
        var minimumHeight = _floatingVertical ? _availableWidth * IslandGeometry.EmptyCompactAspectRatio : _availableWidth;
        var height = Math.Min(_taskbarHeight, Math.Max(minimumHeight, stack.UsedHeight + 2 * _taskbarPadding));
        var inset = CompactStackLayout.EndInset(_availableWidth, _taskbarPadding, size);
        // Preserve the original outer dimensions and fit the two end accessories
        // inside them symmetrically, keeping the same proportions as the horizontal Island.
        var count = (ArtworkHost.Visibility == Visibility.Visible ? 1 : 0) + (SpectrumBars.Visibility == Visibility.Visible ? 1 : 0);
        var fitted = count == 0 ? size : Math.Clamp(size - (2 * inset - (height - stack.UsedHeight)) / count, 0, size);
        ArtworkHost.Width = ArtworkHost.Height = SpectrumBars.Width = SpectrumBars.Height = fitted;
        var text = ArrangeVerticalLyrics(layout, contentWidth, height, size);
        if (Math.Abs(IdealIslandHeight - height) > 0.01 || IdealIslandWidth != _availableWidth)
        {
            IdealIslandHeight = height;
            IdealIslandWidth = _availableWidth;
            IdealWidthChanged?.Invoke(this, EventArgs.Empty);
        }
        if (!Equals(ToolTipService.GetToolTip(this), text))
        {
            ToolTipService.SetToolTip(this, text);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(this, text);
        }
        NotifyTranslationVisibility();
    }

    private string ArrangeVerticalLyrics(VerticalLayout layout, double width, double bodyHeight, double accessorySize)
    {
        VerticalLyrics.Visibility = Visibility.Collapsed;
        Grid.SetRow(SpectrumBars, 1);
        var primary = layout.Original;
        var secondary = layout.Secondary;
        if (primary.Length == 0) return layout.Title;
        VerticalOriginal.SetLine(primary, HighlightLine, layout.OriginalSize);
        var glyph = VerticalOriginal.CrossSize;
        double ReadableHeight(double cross) => bodyHeight - 2 * CompactStackLayout.EndInset(layout.Width, layout.Padding, cross);
        var height = ReadableHeight(glyph);
        if (glyph > width || height < VerticalOriginal.MinimumAdvance) return layout.Title;
        VerticalSecondary.SetLine(secondary, SecondaryLine, layout.SecondarySize);
        var bothWidth = glyph + _taskbarPadding + VerticalSecondary.CrossSize;
        var bothHeight = ReadableHeight(bothWidth);
        var both = secondary.Length > 0 && bothWidth <= width &&
            bothHeight >= Math.Max(VerticalOriginal.MinimumAdvance, VerticalSecondary.MinimumAdvance);
        if (both) height = bothHeight;
        VerticalSecondary.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
        VerticalLyrics.Spacing = both ? _taskbarPadding : 0;
        VerticalTrackTitle.Visibility = Visibility.Collapsed;

        var artwork = ArtworkHost.Visibility == Visibility.Visible;
        var spectrum = SpectrumBars.Visibility == Visibility.Visible;
        var accessories = (artwork ? 1 : 0) + (spectrum ? 1 : 0);
        // At least half the readable length belongs to the lyric. Use the normal
        // end accessories whenever the remaining space can show them clearly.
        var space = Math.Min(height / 2, height - VerticalOriginal.MinimumAdvance);
        var endSize = accessories == 0 ? 0 : Math.Min(accessorySize, space / accessories - _taskbarPadding);
        if (endSize < accessorySize / 2 && artwork && spectrum)
        {
            spectrum = false;
            accessories = 1;
            endSize = Math.Min(accessorySize, space - _taskbarPadding);
        }
        if (endSize < accessorySize / 2) { artwork = spectrum = false; accessories = 0; }
        if (artwork) ArtworkHost.Width = ArtworkHost.Height = endSize;
        if (spectrum) SpectrumBars.Width = SpectrumBars.Height = endSize;
        ArtworkHost.Visibility = artwork ? Visibility.Visible : Visibility.Collapsed;
        SpectrumBars.Visibility = spectrum ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(SpectrumBars, 2);
        ArtworkHost.Margin = new Thickness(0, 0, 0, artwork ? _taskbarPadding : 0);
        SpectrumBars.Margin = new Thickness(0, spectrum ? _taskbarPadding : 0, 0, 0);

        var viewport = height - accessories * (Math.Max(0, endSize) + _taskbarPadding);
        VerticalOriginal.SetViewport(viewport);
        if (both) VerticalSecondary.SetViewport(viewport);
        VerticalLyrics.Visibility = Visibility.Visible;
        return secondary.Length > 0 ? primary + Environment.NewLine + secondary : primary;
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
        if (args.PropertyName is nameof(MediaViewModel.Lyrics) or nameof(MediaViewModel.LyricsLines) or nameof(MediaViewModel.CurrentLyricIndex) or nameof(MediaViewModel.LyricsStatus) or nameof(MediaViewModel.IslandSpectrumColor) or nameof(MediaViewModel.SpectrumBarLevels) or nameof(MediaViewModel.Spectrum) or nameof(MediaViewModel.Settings) or nameof(MediaViewModel.Session) or nameof(MediaViewModel.IsReducedMotion) or nameof(MediaViewModel.Position)) RequestRefresh();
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

    internal void RefreshForPresentation()
    {
        CancelRefresh();
        if (_renderQueue.BeginImmediateRender()) Refresh();
    }

    private bool CanRender => IsLoaded && _presentationActive && Visibility == Visibility.Visible;

    private void RequestRefresh()
    {
        if (!_renderQueue.Request(CanRender, out var generation)) return;
        EventHandler<object>? handler = null;
        handler = (_, _) =>
        {
            CompositionTarget.Rendering -= handler;
            if (ReferenceEquals(_renderHandler, handler)) _renderHandler = null;
            if (_renderQueue.BeginRender(CanRender, generation)) Refresh();
        };
        _renderHandler = handler;
        CompositionTarget.Rendering += handler;
    }

    private void CancelRefresh()
    {
        if (_renderHandler is not null) CompositionTarget.Rendering -= _renderHandler;
        _renderHandler = null;
        _renderQueue.Cancel();
    }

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
        RefreshCount++;
        if (_vertical)
        {
            RefreshVertical();
            return;
        }
        var previousHeight = IdealIslandHeight;
        var lineStart = _view.LyricPresentation.Line?.Start.Ticks ?? 0;
        if (_trackIdentity != _view.Session.TrackIdentity || _lineStartTicks != lineStart)
        {
            _trackIdentity = _view.Session.TrackIdentity;
            _lineStartTicks = lineStart;
            ResetScroll();
            _prefixWidths.Clear();
        }
        var settings = _view.Settings;
        var showDots = settings.Lyrics.Enabled && settings.IslandActivity.ShowLyricsInCompact && _view.LyricPresentation.IsInterlude;
        BaseLine.FontSize = settings.IslandActivity.ShowLyricsInCompact && settings.Lyrics.Enabled ? settings.Lyrics.OriginalFontSize : 13;
        HighlightLine.FontSize = BaseLine.FontSize;
        SecondaryLine.FontSize = settings.Lyrics.TranslationFontSize;
        var text = showDots ? string.Empty : LyricsDisplayPolicy.CompactText(settings.IslandActivity.ShowLyricsInCompact && settings.Lyrics.Enabled
            ? _view.CurrentLyricText : _view.Title);
        var fontFamily = BaseLine.FontFamily?.Source;
        var fontSize = BaseLine.FontSize;
        var fontWeight = BaseLine.FontWeight.Weight;
        var rasterizationScale = XamlRoot?.RasterizationScale ?? 1;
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
            LyricTranslation.TranslateX = 0;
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
        var secondary = showDots ? string.Empty : LyricsDisplayPolicy.CompactText(settings.IslandActivity.ShowLyricsInCompact ? _view.SecondaryLyricText : null);
        if (_secondaryMeasureInvalid || SecondaryLine.Text != secondary || measureChanged ||
            _secondaryFontSize != SecondaryLine.FontSize)
        {
            SecondaryLine.Text = secondary;
            SecondaryLine.Visibility = string.IsNullOrWhiteSpace(secondary) ? Visibility.Collapsed : Visibility.Visible;
            SecondaryViewport.Visibility = SecondaryLine.Visibility;
            SecondaryLine.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            SecondaryTranslation.TranslateX = 0;
            _secondaryMarquee.Reset();
            _secondaryFontSize = SecondaryLine.FontSize;
            _secondaryTextWidth = SecondaryLine.DesiredSize.Width;
            _secondaryHeight = SecondaryLine.DesiredSize.Height;
            SecondaryViewport.Height = _secondaryHeight;
            _secondaryMeasureInvalid = false;
            DeferScrollUntilLayout();
        }
        var secondaryHeight = SecondaryLine.Visibility == Visibility.Visible ? _secondaryHeight : 0;
        var docked = _taskbarHeight > 0;
        var primaryHeight = docked ? _primaryHeight : Math.Max(28, _primaryHeight);
        var sideBySide = docked && secondaryHeight > 0 && primaryHeight + secondaryHeight > _taskbarHeight;
        LyricViewport.MinHeight = docked ? 0 : 28;
        LyricViewport.Height = showDots ? (docked ? _taskbarHeight : 28) : primaryHeight;
        Canvas.SetTop(LyricCanvas, Math.Max(0, (LyricViewport.Height - LyricCanvas.Height) / 2));
        Grid.SetRow(SecondaryViewport, sideBySide ? 0 : 1);
        Grid.SetColumn(SecondaryViewport, sideBySide ? 1 : 0);
        // Use the real glyph advances, leaving each marquee a readable share on a narrow taskbar.
        var primaryShare = sideBySide ? Math.Clamp(_textWidth / Math.Max(1, _textWidth + _secondaryTextWidth), 0.3, 0.7) : 1;
        PrimaryColumn.Width = new GridLength(primaryShare, GridUnitType.Star);
        SecondaryColumn.Width = sideBySide ? new GridLength(1 - primaryShare, GridUnitType.Star) : new GridLength(0);
        LyricRows.ColumnSpacing = sideBySide ? Math.Min(primaryHeight / 3, _availableWidth / 30) : 0;
        IdealIslandHeight = docked ? _taskbarHeight : showDots ? 40 : IslandGeometry.MusicCompactHeight(primaryHeight + secondaryHeight + 12);
        var accessorySize = docked ? Math.Min(_taskbarHeight * 0.6, _availableWidth / 6) : 24;
        ArtworkHost.Width = ArtworkHost.Height = SpectrumBars.Width = SpectrumBars.Height = accessorySize;
        Layout.ColumnSpacing = docked ? accessorySize / 3 : 12;
        ArtworkHost.Visibility = settings.IslandActivity.ShowArtwork ? Visibility.Visible : Visibility.Collapsed;
        var spectrum = settings.IslandActivity.ShowSpectrum && _view.HasSpectrumPresentation;
        SpectrumBars.Visibility = spectrum ? Visibility.Visible : Visibility.Collapsed;
        if (spectrum)
        {
            SpectrumBars.SetArtworkColor(_view.IslandSpectrumColor);
            SpectrumBars.Present(_view.SpectrumBarLevels);
        }
        var maximum = settings.Lyrics.UnlimitedScrollingWidth ? _availableWidth : settings.Lyrics.ScrollingMaxWidth;
        var measuredWidth = sideBySide ? _textWidth + _secondaryTextWidth + LyricRows.ColumnSpacing : Math.Max(_textWidth, _secondaryTextWidth);
        var textWidth = settings.IslandActivity.CompactDynamicWidth ? Math.Min(measuredWidth, maximum) : docked ? maximum : 180;
        if (docked && showDots) textWidth = InterludeDots.Width;
        // Round outward once, rather than losing a fractional pixel at either edge.
        textWidth = Math.Ceiling(textWidth * rasterizationScale) / rasterizationScale;
        var width = (docked ? 2 * _taskbarPadding : 28) + textWidth + 2 * Layout.ColumnSpacing +
            (settings.IslandActivity.ShowArtwork ? ArtworkHost.Width : 0) + (spectrum ? SpectrumBars.Width : 0);
        if (!docked)
            width = showDots ? IdealIslandHeight * IslandGeometry.InterludeAspectRatio : Math.Min(_availableWidth, Math.Max(180, width));
        if (docked)
        {
            width = Math.Min(_availableWidth, width);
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
        RefreshHighlight();
        InterludeDots.Present(_view, showDots);
        NotifyTranslationVisibility();
    }
    private void InvalidateTextMeasure()
    {
        _verticalLayout = null;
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
        LyricTranslation.TranslateX = 0;
        SecondaryTranslation.TranslateX = 0;
        _secondaryMarquee.Reset();
    }
    private void DeferScrollUntilLayout()
    {
        _layoutPending = true;
        Layout.InvalidateArrange();
    }
    private double ScrollViewport(double textWidth, double actualWidth)
    {
        // At most half a physical pixel: absorb layout rounding, not true overflow.
        var tolerance = 0.5 / Math.Max(1, XamlRoot?.RasterizationScale ?? 1);
        return textWidth <= actualWidth + tolerance ? Math.Max(textWidth, actualWidth) : actualWidth;
    }
    private void RefreshHighlight()
    {
        if (_vertical) return;
        if (_view is null) return;
        var frame = _view.Lyrics;
        var highlight = _textWidth;
        var presentation = _view.LyricPresentation;
        if (presentation.BeforeLine) highlight = 0;
        if (_view.Settings.Lyrics.Enabled && _view.Settings.Lyrics.WordSyncedHighlighting && frame.Line is { Words.Count: > 0 } line && _view.Settings.IslandActivity.ShowLyricsInCompact)
        {
            if (!ReferenceEquals(_wordRangeLine, line))
            {
                _wordRanges = LyricsDisplayPolicy.WordTextRanges(line);
                _wordRangeLine = line;
            }
            if (frame.WordIndex < 0) highlight = 0;
            else if (frame.WordIndex < _wordRanges.Length)
            {
                var (start, end) = _wordRanges[frame.WordIndex];
                var before = Measure(LyricsDisplayPolicy.CompactText(line.Text[..start]));
                var after = Measure(LyricsDisplayPolicy.CompactText(line.Text[..end]));
                highlight = before + (after - before) * frame.WordProgress;
            }
        }
        HighlightClip.Rect = new Rect(0, 0, Math.Max(0, highlight), Math.Max(28, BaseLine.ActualHeight));
        if (!CanRender || !_view.Settings.Lyrics.Enabled || !_view.Settings.IslandActivity.ShowLyricsInCompact ||
            !_view.Settings.Lyrics.Scrolling || _view.IsReducedMotion)
        {
            ResetScroll();
            return;
        }
        // Keep an unchanged overflowing row still while its host resizes. A new
        // row has already reset only its own offset; translated updates cannot
        // send the original row back to its beginning.
        if (_layoutPending) return;
        if (!_geometrySettled)
        {
            if (_textWidth <= ScrollViewport(_textWidth, LyricViewport.ActualWidth)) LyricTranslation.TranslateX = 0;
            if (_secondaryTextWidth <= ScrollViewport(_secondaryTextWidth, SecondaryViewport.ActualWidth)) SecondaryTranslation.TranslateX = 0;
            return;
        }
        // Presentation retains the last line during a timed gap. A missing active
        // frame is not a new line: retain its offset instead of jumping right.
        if (!presentation.IsWaiting)
        {
            var scroll = LyricsDisplayPolicy.CompactScrollOffset(frame.Line,
                _view.Position - _view.Session.Timeline.Start, _view.Settings.Lyrics.DelayMilliseconds,
                _view.Settings.Lyrics.WordSyncedHighlighting, highlight, _textWidth, ScrollViewport(_textWidth, LyricViewport.ActualWidth));
            LyricTranslation.TranslateX = -scroll;
        }
        SecondaryTranslation.TranslateX = -_secondaryMarquee.Update(new(
            _view.Session.TrackIdentity, presentation.Line?.Start.Ticks ?? 0, SecondaryLine.Text,
            SecondaryLine.FontSize, XamlRoot?.RasterizationScale ?? 1, _secondaryTextWidth, ScrollViewport(_secondaryTextWidth, SecondaryViewport.ActualWidth),
            _view.Settings.Lyrics.Enabled && _view.Settings.IslandActivity.ShowLyricsInCompact && _view.Settings.Lyrics.Scrolling,
            _view.IsReducedMotion), _view.Position);
    }
    private void NotifyTranslationVisibility()
    {
        var visible = IsTranslationActuallyVisible;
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
        if (_prefixWidths.TryGetValue(text, out var width)) return width;
        _measure.Padding = BaseLine.Padding;
        _measure.UseLayoutRounding = BaseLine.UseLayoutRounding;
        _measure.FontStretch = BaseLine.FontStretch;
        _measure.FontFamily = BaseLine.FontFamily; _measure.FontSize = BaseLine.FontSize; _measure.FontWeight = BaseLine.FontWeight;
        _measure.FontStyle = BaseLine.FontStyle; _measure.CharacterSpacing = BaseLine.CharacterSpacing;
        _measure.Language = BaseLine.Language; _measure.FlowDirection = BaseLine.FlowDirection;
        _measure.IsTextScaleFactorEnabled = BaseLine.IsTextScaleFactorEnabled;
        _measure.Text = text; _measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return _prefixWidths[text] = _measure.DesiredSize.Width;
    }
}
