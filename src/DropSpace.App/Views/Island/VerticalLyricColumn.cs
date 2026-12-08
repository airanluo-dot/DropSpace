using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Documents;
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
    private double _progress;
    private double _fontSize;
    private bool _reverse;
    private bool _dirty = true;
    private readonly List<(TextBlock Label, int Start, int End)> _textRuns = [];
    private (int Start, int End)? _activeWord;
    private readonly SolidColorBrush _transparent = new(Microsoft.UI.Colors.Transparent);
    internal string Line { get; private set; } = string.Empty;
    internal double CrossSize { get; private set; }
    internal double MinimumAdvance { get; private set; }

    public VerticalLyricColumn()
    {
        Clip = _clip;
        _strip.RenderTransform = _scroll;
        Children.Add(_strip);
    }

    internal void InvalidateLine() => _dirty = true;

    internal void SetLine(string text, TextBlock style, double fontSize)
    {
        if (!_dirty && Line == text && _fontSize == fontSize) return;
        _dirty = false;
        Line = text;
        _fontSize = fontSize;
        _strip.Children.Clear();
        _textRuns.Clear();
        _activeWord = null;
        var offset = 0;
        CrossSize = Advance = MinimumAdvance = 0;
        _reverse = false;
        var runs = new List<(TextBlock Label, bool Upright, double Advance, double Cross)>();
        foreach (var (value, upright) in Segment(text))
        {
            var label = new TextBlock
            {
                Text = value, FontSize = fontSize, FontFamily = style.FontFamily, FontWeight = style.FontWeight,
                Foreground = style.Foreground, Language = style.Language, TextWrapping = TextWrapping.NoWrap,
                IsTextScaleFactorEnabled = style.IsTextScaleFactorEnabled, UseLayoutRounding = false,
                TextReadingOrder = TextReadingOrder.DetectFromContent,
            };
            _strip.Children.Add(label);
            _textRuns.Add((label, offset, offset + value.Length));
            offset += value.Length;
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = label.DesiredSize;
            var cross = upright ? size.Width : size.Height;
            var advance = upright ? size.Height : size.Width;
            runs.Add((label, upright, advance, cross));
            CrossSize = Math.Max(CrossSize, cross);
            MinimumAdvance = Math.Max(MinimumAdvance, Math.Min(size.Height, advance));
        }
        foreach (var (label, upright, advance, cross) in runs)
        {
            if (!upright) label.RenderTransform = new RotateTransform { Angle = 90 };
            SetLeft(label, (CrossSize - cross) / 2 + (upright ? 0 : cross));
            SetTop(label, Advance);
            Advance += advance;
        }
        if (runs.Count == 1 && !runs[0].Upright)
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

    internal void HighlightWord((int Start, int End)? word, Brush normal, Brush emphasized)
    {
        if (word == _activeWord) return;
        _activeWord = word;
        foreach (var (label, start, end) in _textRuns)
        {
            label.TextHighlighters.Clear();
            label.Foreground = word.HasValue ? normal : emphasized;
            if (word is not { } range) continue;
            var from = Math.Max(range.Start, start);
            var to = Math.Min(range.End, end);
            if (from >= to) continue;
            // Apply a native text range without splitting a joining-script run.
            var highlight = new TextHighlighter { Foreground = emphasized, Background = _transparent };
            highlight.Ranges.Add(new TextRange { StartIndex = from - start, Length = to - from });
            label.TextHighlighters.Add(highlight);
        }
    }

    internal void SetViewport(double length)
    {
        Width = CrossSize;
        Height = length;
        _clip.Rect = new Rect(0, 0, Width, Height);
        Scroll(_progress);
    }

    internal void Scroll(double progress)
    {
        _progress = progress;
        _scroll.Y = Advance <= Height ? (Height - Advance) / 2 :
            -(Math.Max(0, Advance - Height) * (_reverse ? 1 - progress : progress));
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
