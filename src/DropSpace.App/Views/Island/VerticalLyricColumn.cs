using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Windows.Foundation;

namespace DropSpace.App.Views.Island;

// A single clipped vertical line. Windows ICU supplies the Unicode Vertical_Orientation
// property; WinUI shapes each sideways run as a whole, including ligatures and bidi text.
public sealed partial class VerticalLyricColumn : Canvas
{
    private readonly Canvas _strip = new();
    private readonly RectangleGeometry _clip = new();
    private readonly TranslateTransform _scroll = new();
    internal double Advance { get; private set; }
    private readonly Canvas _highlight = new();
    private readonly RectangleGeometry _highlightClip = new();
    private readonly Dictionary<int, double> _prefixes = [];
    private readonly List<(TextBlock Label, int Start, int End, bool Upright, double Top, double Advance)> _runs = [];
    private double _offset;
    internal double ScrollOffset => _offset;
    private double _renderedY;
    private Rect? _highlightBounds;
    private double _fontSize;
    private bool _reverse;
    private bool _dirty = true;
    internal string Line { get; private set; } = string.Empty;
    internal double CrossSize { get; private set; }
    internal double MinimumAdvance { get; private set; }

    public VerticalLyricColumn()
    {
        Clip = _clip;
        _strip.RenderTransform = _scroll;
        _highlight.Clip = _highlightClip;
        _highlight.IsHitTestVisible = false;
        Children.Add(_strip);
    }

    internal void InvalidateLine() => _dirty = true;

    internal void SetLine(string text, TextBlock style, double fontSize, TextBlock? dimStyle = null)
    {
        if (!_dirty && Line == text && _fontSize == fontSize) return;
        _dirty = false;
        Line = text;
        _fontSize = fontSize;
        _strip.Children.Clear();
        _highlight.Children.Clear();
        _runs.Clear();
        _prefixes.Clear();
        _offset = 0;
        var offset = 0;
        CrossSize = Advance = MinimumAdvance = 0;
        _reverse = false;
        foreach (var (value, upright) in Segment(text))
        {
            var label = MakeLabel(value, dimStyle ?? style, fontSize);
            _strip.Children.Add(label);
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = label.DesiredSize;
            var cross = upright ? size.Width : size.Height;
            var advance = upright ? size.Height : size.Width;
            _runs.Add((label, offset, offset + value.Length, upright, Advance, advance));
            offset += value.Length;
            Advance += advance;
            CrossSize = Math.Max(CrossSize, cross);
            MinimumAdvance = Math.Max(MinimumAdvance, Math.Min(size.Height, advance));
        }
        foreach (var run in _runs)
        {
            var cross = run.Upright ? run.Label.DesiredSize.Width : run.Label.DesiredSize.Height;
            var left = (CrossSize - cross) / 2 + (run.Upright ? 0 : cross);
            void Place(TextBlock label)
            {
                if (!run.Upright) label.RenderTransform = new RotateTransform { Angle = 90 };
                SetLeft(label, left);
                SetTop(label, run.Top);
            }
            Place(run.Label);
            if (dimStyle is not null)
            {
                var overlay = MakeLabel(run.Label.Text, style, fontSize);
                AutomationProperties.SetAccessibilityView(overlay, AccessibilityView.Raw);
                Place(overlay);
                _highlight.Children.Add(overlay);
            }
        }
        if (dimStyle is not null)
        {
            _highlight.Width = CrossSize;
            _highlight.Height = Advance;
            _strip.Children.Add(_highlight);
        }
        if (_runs.Count == 1 && !_runs[0].Upright)
        {
            foreach (var rune in text.EnumerateRunes())
            {
                var direction = u_charDirection(rune.Value);
                if (direction is not (0 or 1 or 13)) continue;
                _reverse = direction != 0;
                break;
            }
        }
    }

    private static TextBlock MakeLabel(string text, TextBlock style, double fontSize) => new()
    {
        Text = text, FontSize = fontSize, FontFamily = style.FontFamily, FontWeight = style.FontWeight,
        FontStyle = style.FontStyle, FontStretch = style.FontStretch, CharacterSpacing = style.CharacterSpacing,
        Foreground = style.Foreground, Language = style.Language, FlowDirection = style.FlowDirection,
        TextWrapping = TextWrapping.NoWrap, TextReadingOrder = TextReadingOrder.DetectFromContent,
        IsTextScaleFactorEnabled = style.IsTextScaleFactorEnabled, UseLayoutRounding = false,
    };

    internal double PrefixAdvance(int end)
    {
        if (end <= 0) return 0;
        if (end >= Line.Length) return Advance;
        if (_prefixes.TryGetValue(end, out var cached)) return cached;
        foreach (var run in _runs)
        {
            if (end > run.End) continue;
            var extent = run.Advance;
            if (end < run.End)
            {
                if (run.Upright) extent = 0; // Keep an upright grapheme intact.
                else
                {
                    var prefix = MakeLabel(run.Label.Text[..(end - run.Start)], run.Label, _fontSize);
                    prefix.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    extent = Math.Min(extent, prefix.DesiredSize.Width);
                }
            }
            return _prefixes[end] = run.Top + extent;
        }
        return Advance;
    }

    internal void Highlight(double advance)
    {
        var length = Math.Clamp(advance, 0, Advance);
        var bounds = new Rect(0, _reverse ? Advance - length : 0, CrossSize, length);
        if (_highlightBounds == bounds) return;
        _highlightClip.Rect = bounds;
        _highlightBounds = bounds;
    }

    internal void SetViewport(double length)
    {
        Width = CrossSize;
        Height = length;
        _clip.Rect = new Rect(0, 0, Width, Height);
        Scroll(_offset);
    }

    internal void Scroll(double offset)
    {
        var height = Height;
        if (!double.IsFinite(height)) return;
        _offset = Math.Clamp(offset, 0, Math.Max(0, Advance - height));
        // The same scroll offset can move the strip after a resize or an RTL change.
        var y = Advance <= height ? (height - Advance) / 2 :
            -(_reverse ? Advance - height - _offset : _offset);
        if (_renderedY == y) return;
        _scroll.Y = y;
        _renderedY = y;
    }

    private static IEnumerable<(string Text, bool Upright)> Segment(string text)
    {
        var sideways = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            var first = Rune.GetRuneAt(element, 0);
            // UCHAR_VERTICAL_ORIENTATION: U and Tu are upright, R and Tr rotate.
            if (u_getIntPropertyValue(first.Value, 0x1018) < 2 && !element.Contains('\uFE0F') && !element.Contains('\u20E3'))
            {
                sideways.Append(element);
                continue;
            }
            if (sideways.Length != 0)
            {
                yield return (sideways.ToString(), false);
                sideways.Clear();
            }
            yield return (element, true);
        }
        if (sideways.Length != 0) yield return (sideways.ToString(), false);
    }

    [DllImport("icu.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int u_getIntPropertyValue(int codepoint, int property);

    [DllImport("icu.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int u_charDirection(int codepoint);
}
