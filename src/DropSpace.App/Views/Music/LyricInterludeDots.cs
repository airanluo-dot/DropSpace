using DropSpace.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Shapes;

namespace DropSpace.App.Views.Music;

public sealed partial class LyricInterludeDots : UserControl
{
    private readonly Ellipse[] _dots = new Ellipse[3];
    private bool _shown, _reducedMotion;
    private double _phase = double.NaN;
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, Spacing = 5 };
    public Orientation DotOrientation { get => _strip.Orientation; set => _strip.Orientation = value; }

    public LyricInterludeDots()
    {
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        for (var i = 0; i < _dots.Length; i++)
        {
            var dot = new Ellipse { Width = 4, Height = 4 };
            dot.SetBinding(Shape.FillProperty, new Binding { Source = this, Path = new PropertyPath(nameof(Foreground)) });
            _dots[i] = dot;
            _strip.Children.Add(dot);
        }
        Content = new Viewbox { Child = _strip };
    }

    internal void SetShown(bool visible)
    {
        if (_shown == visible) return;
        _shown = visible;
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Present(MediaViewModel media, bool visible)
    {
        SetShown(visible);
        if (!visible) return;
        var reduced = media.IsReducedMotion;
        var phase = reduced ? 0 : media.Position.TotalSeconds * Math.PI;
        if (_phase == phase && _reducedMotion == reduced) return;
        _phase = phase;
        _reducedMotion = reduced;
        for (var i = 0; i < _dots.Length; i++)
            _dots[i].Opacity = reduced ? .65 : .55 + .35 * Math.Sin(phase - i * .5);
    }
}
