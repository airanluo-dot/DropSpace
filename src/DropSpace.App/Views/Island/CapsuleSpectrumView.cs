using DropSpace.App.Services.Media;
using DropSpace.Core.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace DropSpace.App.Views.Island;

public sealed partial class CapsuleSpectrumView : UserControl
{
    private Color? _artworkColor;
    private readonly double[] _presented = new double[SpectrumAnalyzer.BandCount];
    private double _presentedWidth = double.NaN;
    private double _presentedHeight = double.NaN;
    private readonly Canvas _canvas = new() { UseLayoutRounding = false };
    internal IReadOnlyList<Rectangle> Bars { get; }

    public CapsuleSpectrumView()
    {
        UseLayoutRounding = false;
        Content = _canvas;
        var bars = new Rectangle[SpectrumAnalyzer.BandCount];
        for (var i = 0; i < bars.Length; i++)
        {
            var bar = new Rectangle { UseLayoutRounding = false };
            bars[i] = bar;
            _canvas.Children.Add(bar);
        }
        Bars = bars;
        RegisterPropertyChangedCallback(ForegroundProperty, (_, _) => UpdateFill());
        ActualThemeChanged += (_, _) => UpdateFill();
        UpdateFill();
    }

    internal void SetArtworkColor(Color? color)
    {
        if (color == _artworkColor) return;
        _artworkColor = color;
        UpdateFill();
    }

    private void UpdateFill()
    {
        var brush = _artworkColor is { } color
            ? new SolidColorBrush(ArtworkSpectrumColor.ForTheme(color, ActualTheme == ElementTheme.Dark))
            : Foreground;
        foreach (var bar in Bars) bar.Fill = brush;
    }

    internal void Present(IReadOnlyList<double> levels)
    {
        // Scale the upstream 4:3 bar/space geometry to the existing accessory slot.
        const double expansion = .145;
        var width = Width;
        var height = Height;
        var resized = width != _presentedWidth || height != _presentedHeight;
        _presentedWidth = width;
        _presentedHeight = height;
        var unit = width / (4 * Bars.Count + 3 * (Bars.Count - 1) + 4 * expansion);
        var minimum = 4 * unit;
        for (var i = 0; i < Bars.Count; i++)
        {
            var value = Math.Clamp(levels[i], 0, 1);
            if (!resized && _presented[i] == value) continue;
            _presented[i] = value;
            var bar = Bars[i];
            var barWidth = minimum * (1 + expansion * value);
            var barHeight = minimum + (.9 * height - minimum) * value;
            bar.Width = barWidth;
            bar.Height = barHeight;
            bar.RadiusX = bar.RadiusY = barWidth / 2;
            Canvas.SetLeft(bar, minimum * expansion / 2 + i * 7 * unit + (minimum - barWidth) / 2);
            Canvas.SetTop(bar, (height - barHeight) / 2);
        }
    }
}
