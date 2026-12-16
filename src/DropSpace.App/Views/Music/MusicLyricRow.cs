using System.Numerics;
using DropSpace.App.Services;
using DropSpace.Core.Lyrics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace DropSpace.App.Views.Music;

/// <summary>
/// Presentation only: shared LyricsHighlightFrame drives the native text layout.
/// No lyric lookup, playback clock, audio capture or independent frame timer.
/// </summary>
internal sealed class MusicLyricRow : Grid
{
    private static readonly SolidColorBrush White = new(Colors.White);
    private static readonly SolidColorBrush Waiting = new(ColorHelper.FromArgb(94, 255, 255, 255));
    private readonly Grid _sourceHost = new();
    private readonly Grid _output = new() { IsHitTestVisible = false };
    private readonly StackPanel _content = new() { Spacing = 10, Padding = new Thickness(8) };
    private readonly Grid _text = new();
    private readonly List<(TextBlock Text, RectangleGeometry Clip)> _completedLayers = [];
    private readonly TextBlock _original = Original();
    private TextBlock? _partial;
    private readonly TextBlock _translation = new() { TextWrapping = TextWrapping.Wrap, Opacity = .76, Foreground = White };
    private readonly Run _run = new();
    private RectangleGeometry? _partialClip;
    private Rect? _partialBounds;
    private int _measuredWord = -1, _firstGlyph, _pastGlyph;
    private double _wordWidth;
    private LyricsLine? _line;
    private (int Start, int End)[]? _words;
    private readonly List<(int Start, int End, Rect Bounds, bool RightToLeft)> _glyphs = [];
    private int[][]? _visualRows;
    private List<Rect>? _completedClips;
    private bool _layoutDirty = true, _timed, _beforeLine, _effectFailed;
    private int _completedLength = -1;
    private CompositionVisualSurface? _surface;
    private CompositionSurfaceBrush? _surfaceBrush;
    private readonly Func<Compositor, CompositionEffectBrush> _createBlur;
    private CompositionEffectBrush? _blur;
    private CompositionLinearGradientBrush? _edge;
    private CompositionMaskBrush? _mask;
    private SpriteVisual? _sprite;
    private float _blurAmount = -1, _emphasis = -1;
    private float _edgeStart, _edgeEnd, _rowTop, _rowHeight;
    private bool _reducedMotion;
    internal bool TranslationVisible => _translation.Visibility == Visibility.Visible;
    internal double HighlightedCharacters { get; private set; }
    internal float BlurAmount => Math.Max(0, _blurAmount);
    internal bool EffectReady => _sprite is not null;
    internal string? EffectFailure { get; private set; }

    private LyricSeekButton? _seekButton;
    internal int Index { get; private set; }
    internal long Track { get; private set; }
    internal TimeSpan Start => _line?.Start ?? TimeSpan.MinValue;
    internal event Action<MusicLyricRow>? SeekRequested;

    internal MusicLyricRow(Func<Compositor, CompositionEffectBrush> createBlur)
    {
        _createBlur = createBlur;
        _original.Inlines.Add(_run);
        _text.Children.Add(_original);
        _content.Children.Add(_text); _content.Children.Add(_translation);
        _sourceHost.Children.Add(_content);
        Children.Add(_sourceHost); Children.Add(_output);
        SizeChanged += (_, _) => { _layoutDirty = true; UpdateSurfaceSize(); };
        Unloaded += (_, _) => ReleaseEffect();
    }

    internal void SetSeekTarget(int index, long track, string? hint)
    {
        if (Index != index || Track != track || hint is null) _seekButton?.CancelPress();
        Index = index;
        Track = track;
        if (hint is null)
        {
            if (_seekButton is not null) _seekButton.Visibility = Visibility.Collapsed;
            return;
        }
        if (_seekButton is null)
        {
            // Keep the hit target outside the blurred text surface. It spans
            // both language rows, and never includes the interlude or row gap.
            var button = _seekButton = new LyricSeekButton();
            button.Click += (_, _) =>
            {
                if (!button.SuppressClick && button.IsLoaded && button.Visibility == Visibility.Visible)
                    SeekRequested?.Invoke(this);
            };
            Children.Add(button);
        }
        _seekButton.Visibility = Visibility.Visible;
        AutomationProperties.SetName(_seekButton, hint + " · " + _line?.Text);
        ToolTipService.SetToolTip(_seekButton, hint);
    }

    private static TextBlock Original() => new()
    { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, CharacterSpacing = 12, Foreground = White };

    internal void Update(LyricsLine line, string? secondary, double originalSize, double translationSize)
    {
        var textChanged = _line?.Text != line.Text;
        if (textChanged || _line?.Start != line.Start) _seekButton?.CancelPress();
        if (textChanged || !ReferenceEquals(_line?.Words, line.Words))
        {
            _words = null;
            _measuredWord = -1;
        }
        _line = line;
        var fontChanged = _original.FontSize != originalSize;
        if (textChanged) _run.Text = line.Text;
        if (fontChanged)
        {
            _original.FontSize = originalSize;
            _original.LineHeight = originalSize * 1.3;
        }
        if (textChanged || fontChanged)
        {
            _layoutDirty = true;
            if (_partial is not null) UpdateCompletedLayer(_partial);
            foreach (var layer in _completedLayers) UpdateCompletedLayer(layer.Text);
        }
        _translation.Text = secondary ?? string.Empty;
        _translation.FontSize = translationSize; _translation.LineHeight = translationSize * 1.35;
        _translation.Visibility = string.IsNullOrEmpty(secondary) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EnsurePartialLayer()
    {
        if (_partial is not null) return;
        _partial = Original();
        _partialClip = new RectangleGeometry();
        _partial.Clip = _partialClip;
        _partial.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(_partial, AccessibilityView.Raw);
        UpdateCompletedLayer(_partial);
        _text.Children.Add(_partial);
    }

    internal void Highlight(LyricsHighlightFrame frame, bool active, bool wordHighlighting, bool beforeLine = false)
    {
        // Only the active row needs word offsets or a clipped white layer.
        // Keep the layer after first use for seeks and progressive translations.
        var timed = active && wordHighlighting && _line is { Words.Count: > 0 } &&
            (_words ??= LyricsDisplayPolicy.WordTextRanges(_line)).Length == _line.Words.Count;
        if (_timed != timed || _beforeLine != beforeLine)
        {
            _timed = timed; _beforeLine = beforeLine; _completedLength = -1;
            _original.Foreground = timed || beforeLine ? Waiting : White;
            if (timed) EnsurePartialLayer();
            if (_partial is not null) _partial.Visibility = timed ? Visibility.Visible : Visibility.Collapsed;
            if (!timed) foreach (var layer in _completedLayers) layer.Text.Visibility = Visibility.Collapsed;
        }
        if (!timed) { HighlightedCharacters = 0; return; }
        if (_layoutDirty) MeasureGlyphs();
        var done = 0;
        var clip = new Rect();
        HighlightedCharacters = 0;
        if (frame.WordIndex >= 0 && frame.WordIndex < _words!.Length)
        {
            var word = _words[frame.WordIndex];
            done = word.Start;
            if (_measuredWord != frame.WordIndex) MeasureWord(frame.WordIndex, word.Start, word.End);
            var remaining = _wordWidth * Math.Clamp(frame.WordProgress, 0, 1);
            for (var index = _firstGlyph; index < _pastGlyph; index++)
            {
                var glyph = _glyphs[index];
                if (remaining >= glyph.Bounds.Width)
                { done = glyph.End; remaining -= glyph.Bounds.Width; continue; }
                clip = glyph.Bounds;
                clip.Width = Math.Max(0, remaining);
                if (glyph.RightToLeft) clip.X = glyph.Bounds.Right - clip.Width;
                HighlightedCharacters = done + (glyph.Bounds.Width > 0 ? remaining / glyph.Bounds.Width : 0);
                break;
            }
            if (clip.Width <= 0) HighlightedCharacters = done;
        }
        if (_completedLength != done)
        {
            // Clip a retained white text layer to native glyph geometry. Mutating
            // TextHighlighter.Ranges did not reliably redraw the captured source
            // in WinUI, leaving already sung text dim while only the partial glyph lit.
            var clips = _completedClips ??= [];
            clips.Clear();
            // Visual order is fixed for this layout, including mixed RTL/LTR
            // rows. Only membership in the completed prefix changes over time.
            _visualRows ??= Enumerable.Range(0, _glyphs.Count)
                .Where(index => _glyphs[index].Bounds.Width > 0)
                .GroupBy(index => Math.Round(_glyphs[index].Bounds.Y, 1))
                .Select(group => group.OrderBy(index => _glyphs[index].Bounds.X).ToArray()).ToArray();
            foreach (var row in _visualRows)
            {
                Rect? run = null;
                foreach (var index in row)
                {
                    var glyph = _glyphs[index];
                    if (glyph.End > done) continue;
                    if (run is { } span && glyph.Bounds.X <= span.Right + .5)
                        run = new Rect(span.X, span.Y, Math.Max(span.Right, glyph.Bounds.Right) - span.X, Math.Max(span.Height, glyph.Bounds.Height));
                    else
                    {
                        if (run is { } previous) clips.Add(previous);
                        run = glyph.Bounds;
                    }
                }
                if (run is { } last) clips.Add(last);
            }
            SetCompletedClips(clips);
            _completedLength = done;
        }
        if (_partialBounds != clip)
        {
            _partialClip!.Rect = clip;
            _partialBounds = clip;
        }
    }

    private void MeasureWord(int index, int start, int end)
    {
        // Glyphs are stored in logical text order even on mixed RTL/LTR
        // rows. Preserve the native advance accumulation order exactly.
        var first = 0;
        var past = _glyphs.Count;
        while (first < past)
        {
            var middle = first + (past - first) / 2;
            if (_glyphs[middle].Start < start) first = middle + 1; else past = middle;
        }
        var width = 0d;
        while (past < _glyphs.Count && _glyphs[past].Start < end)
            width += _glyphs[past++].Bounds.Width;
        _measuredWord = index;
        _firstGlyph = first;
        _pastGlyph = past;
        _wordWidth = width;
    }

    private void UpdateCompletedLayer(TextBlock text)
    {
        text.Text = _run.Text;
        text.FontSize = _original.FontSize;
        text.LineHeight = _original.LineHeight;
    }

    private void SetCompletedClips(List<Rect> clips)
    {
        // WinUI UIElement.Clip supports rectangles only. Retain one native white
        // layer per completed visual-row span (normally one or two), rather than
        // reflowing a substring or manufacturing another lyric/timing source.
        while (_completedLayers.Count < clips.Count)
        {
            var text = Original(); var clip = new RectangleGeometry();
            text.Clip = clip; text.IsHitTestVisible = false;
            AutomationProperties.SetAccessibilityView(text, AccessibilityView.Raw);
            UpdateCompletedLayer(text);
            _completedLayers.Add((text, clip)); _text.Children.Add(text);
        }
        for (var i = 0; i < _completedLayers.Count; i++)
        {
            var layer = _completedLayers[i];
            layer.Text.Visibility = i < clips.Count ? Visibility.Visible : Visibility.Collapsed;
            if (i < clips.Count) layer.Clip.Rect = clips[i];
        }
    }

    private void MeasureGlyphs()
    {
        _glyphs.Clear();
        _measuredWord = -1;
        _visualRows = null;
        _completedLength = -1;
        if (_original.ActualWidth <= 0 || _original.ActualHeight <= 0) return;
        var contentStart = _run.ContentStart;
        var text = _run.Text;
        var positions = System.Globalization.StringInfo.ParseCombiningCharacters(text);
        for (var i = 0; i < positions.Length; i++)
        {
            var start = positions[i];
            var end = i + 1 < positions.Length ? positions[i + 1] : text.Length;
            var pointer = contentStart.GetPositionAtOffset(start, LogicalDirection.Forward);
            var endPointer = contentStart.GetPositionAtOffset(end, LogicalDirection.Backward);
            if (pointer is null || endPointer is null) continue;
            var bounds = pointer.GetCharacterRect(LogicalDirection.Forward);
            var trailing = endPointer.GetCharacterRect(LogicalDirection.Backward);
            // WinUI returns caret rectangles (zero width), not glyph advances.
            // Use both insertion positions; Backward keeps the trailing caret
            // on the same wrapped row. Text elements preserve surrogate/mark pairs.
            var rtl = trailing.X < bounds.X;
            if (Math.Abs(trailing.Y - bounds.Y) < 1)
                bounds = new Rect(Math.Min(bounds.X, trailing.X), bounds.Y, Math.Abs(trailing.X - bounds.X), Math.Max(bounds.Height, trailing.Height));
            if (bounds.Height > 0) _glyphs.Add((start, end, bounds, rtl));
        }
        _layoutDirty = _glyphs.Count == 0;
    }

    internal void Focus(int distance, bool idle, double top, double viewportHeight, bool reducedMotion, float revealInset)
    {
        EnsureEffect();
        var amount = !idle || distance == 0 ? 0 : (float)Math.Min(7, .9 + distance * 1.15);
        var opacity = distance == 0 ? 1f : idle ? .50f : .66f;
        // A motion preference change must stop an in-flight animation
        // even when the row is already targeting the requested values.
        var settle = reducedMotion && !_reducedMotion;
        _reducedMotion = reducedMotion;
        if (_blur is not null && (settle || Math.Abs(_blurAmount - amount) > .01f))
        {
            // A newly created clear row can sample the original surface
            // directly. Once it needs softness, keep the brush connected so
            // subsequent in-flight returns remain continuous.
            if (_blurAmount <= 0 && amount > 0) _mask!.Source = _blur;
            if (amount > 0 || _blurAmount > 0 || settle)
                Animate(_blur.Properties, "Softness.BlurAmount", amount, reducedMotion);
        }
        if (settle || Math.Abs(_emphasis - opacity) > .01f)
            Animate(ElementCompositionPreview.GetElementVisual(this), "Opacity", opacity, reducedMotion);
        _blurAmount = amount; _emphasis = opacity;
        if (_edge is not null)
        {
            // The same viewport-relative gradient crosses every row, so the
            // first/last glyph fades continuously rather than one whole row at a time.
            _rowTop = (float)top;
            var end = (float)(viewportHeight - top);
            if (_edgeEnd != end) _edge.EndPoint = new Vector2(0, _edgeEnd = end);
            SetRevealInset(revealInset);
        }
    }

    internal void SetRevealInset(float inset)
    {
        // During the portrait handoff, feather the moving edge with the row's
        // existing mask. Keep its lower endpoint fixed and avoid new surfaces.
        if (_edge is null) return;
        var start = Math.Min(_edgeEnd - 1, inset - _rowTop);
        if (_edgeStart == start) return;
        // A mask change dirties the whole composition surface. The gradient
        // is constant between its white stops and outside its ends. Keep the
        // actual brush coordinates while both poses cover this entire row
        // with the same alpha, allowing one DIP for edge filtering.
        if (_edgeStart < _edgeEnd)
        {
            var smaller = Math.Min(_edgeStart, start);
            var larger = Math.Max(_edgeStart, start);
            if (smaller >= _rowHeight + 1 || _edgeEnd <= -1) return;
            if (larger + .10f * (_edgeEnd - larger) <= -1 &&
                smaller + .88f * (_edgeEnd - smaller) >= _rowHeight + 1) return;
        }
        _edge.StartPoint = new Vector2(0, _edgeStart = start);
    }

    private void EnsureEffect()
    {
        if (_sprite is not null || _effectFailed || !IsLoaded || ActualWidth <= 0 || ActualHeight <= 0) return;
        try
        {
            var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
            _surface = compositor.CreateVisualSurface();
            _surface.SourceVisual = ElementCompositionPreview.GetElementVisual(_content);
            _surfaceBrush = compositor.CreateSurfaceBrush(_surface);
            _surfaceBrush.Stretch = CompositionStretch.None;
            _surfaceBrush.HorizontalAlignmentRatio = _surfaceBrush.VerticalAlignmentRatio = 0;
            _blur = _createBlur(compositor); _blur.SetSourceParameter("content", _surfaceBrush);
            _edge = compositor.CreateLinearGradientBrush();
            _edgeStart = _edgeEnd = float.NaN;
            _edge.MappingMode = CompositionMappingMode.Absolute;
            _edge.ColorStops.Add(compositor.CreateColorGradientStop(0, Colors.Transparent));
            _edge.ColorStops.Add(compositor.CreateColorGradientStop(.10f, Colors.White));
            _edge.ColorStops.Add(compositor.CreateColorGradientStop(.88f, Colors.White));
            _edge.ColorStops.Add(compositor.CreateColorGradientStop(1, Colors.Transparent));
            _mask = compositor.CreateMaskBrush(); _mask.Source = _surfaceBrush; _mask.Mask = _edge;
            _sprite = compositor.CreateSpriteVisual(); _sprite.Brush = _mask;
            ElementCompositionPreview.SetElementChildVisual(_output, _sprite);
            // Hide only the source's ancestor: the captured source subtree remains
            // opaque. It still participates in native layout and accessibility.
            // XAML Opacity=0 culls text drawing before the compositor can sample
            // it. Hide the ancestor visual only, retaining the live source tree.
            ElementCompositionPreview.GetElementVisual(_sourceHost).Opacity = 0;
            _blurAmount = -1;
            UpdateSurfaceSize();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { EffectFailure = error.GetType().Name + ": " + error.Message; _effectFailed = true; ReleaseEffect(); }
    }

    private void UpdateSurfaceSize()
    {
        if (_surface is null || _sprite is null) return;
        var size = new Vector2((float)Math.Max(1, ActualWidth), (float)Math.Max(1, ActualHeight));
        _rowHeight = size.Y;
        _surface.SourceSize = size; _sprite.Size = size;
    }

    private static void Animate(CompositionObject target, string property, float value, bool reducedMotion)
    {
        if (reducedMotion)
        {
            target.StopAnimation(property);
            if (target is Visual visual) visual.Opacity = value;
            else ((CompositionPropertySet)target).InsertScalar(property, value);
            return;
        }
        using var animation = target.Compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(1, value); animation.Duration = TimeSpan.FromMilliseconds(320);
        target.StartAnimation(property, animation);
    }

    internal void Recycle()
    {
        _seekButton?.CancelPress();
        if (_seekButton is not null) _seekButton.Visibility = Visibility.Collapsed;
        Highlight(LyricsHighlightFrame.Empty, false, false);
        ReleaseEffect();
        var visual = ElementCompositionPreview.GetElementVisual(this);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1;
        _emphasis = -1;
        _line = null;
        _words = null;
        _layoutDirty = true;
    }

    internal void ReleaseEffect()
    {
        if (_surface is null && _sprite is null) return;
        ElementCompositionPreview.SetElementChildVisual(_output, null);
        ElementCompositionPreview.GetElementVisual(_sourceHost).Opacity = 1;
        _sprite?.Dispose(); _sprite = null;
        _mask?.Dispose(); _mask = null; _edge?.Dispose(); _edge = null;
        _blur?.Dispose(); _blur = null;
        _surfaceBrush?.Dispose(); _surfaceBrush = null; _surface?.Dispose(); _surface = null;
        _blurAmount = -1;
    }
}

// Native Button can raise Click before a routed PointerReleased handler runs.
// Inspect the release point before calling the base control, even if Windows
// coalesced the last move. Keyboard and UI Automation still use Button.Click.
internal sealed partial class LyricSeekButton : Button
{
    private Point? _origin;
    private bool _canceled;
    internal bool SuppressClick { get; private set; }

    internal LyricSeekButton()
    {
        Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        MinHeight = MinWidth = 0;
        Padding = new Thickness(0);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        AllowFocusOnInteraction = false;
    }

    internal void CancelPress()
    {
        if (_origin.HasValue) _canceled = true;
    }

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        _origin = e.GetCurrentPoint(null).Position;
        _canceled = false;
        base.OnPointerPressed(e);
    }

    private void CheckMovement(PointerRoutedEventArgs e)
    {
        if (_origin is not { } start || _canceled) return;
        var at = e.GetCurrentPoint(null).Position;
        _canceled = Math.Abs(at.X - start.X) > 4 || Math.Abs(at.Y - start.Y) > 4;
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        CheckMovement(e);
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        CheckMovement(e);
        // Scope suppression to this release. A canceled touch must never
        // disable a later keyboard or automation invocation.
        SuppressClick = _canceled;
        _origin = null;
        try { base.OnPointerReleased(e); }
        finally { SuppressClick = false; }
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        CancelPress();
        _origin = null;
        base.OnPointerCaptureLost(e);
    }
}
