using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace DropSpace.App.Controls;

/// <summary>Reserve space for the reading or action first. Captions are optional, never partial.</summary>
internal sealed partial class WidgetFace : Panel
{
    public static CornerRadius Radius => new(12);
    public const double ShortcutIconSize = 20;
    private const double Gap = 2;
    private readonly RectangleGeometry _bounds = new();
    private readonly bool _captionBelow;
    private readonly DropSpaceSymbol? _compactIcon;
    public TextBlock Caption { get; }

    public WidgetFace(TextBlock caption, bool captionBelow = false, string? compactIcon = null)
    {
        _captionBelow = captionBelow;
        Caption = caption;
        caption.TextAlignment = TextAlignment.Center;
        caption.TextWrapping = TextWrapping.NoWrap;
        if (compactIcon is not null)
            _compactIcon = new DropSpaceSymbol { SymbolKey = compactIcon, IconSize = 13, Opacity = 0.8,
                HorizontalAlignment = HorizontalAlignment.Center };
        Children.Add(caption);
        Clip = _bounds;
    }

    public void SetPrimary(UIElement primary)
    {
        Children.Add(primary);
        if (_compactIcon is not null) Children.Add(_compactIcon);
    }

    protected override Size MeasureOverride(Size available)
    {
        var constraint = new Size(available.Width, double.PositiveInfinity);
        Caption.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _compactIcon?.Measure(constraint);
        var primary = Children[1];
        primary.Measure(constraint);
        return new Size(Math.Min(available.Width, Math.Max(primary.DesiredSize.Width, Caption.DesiredSize.Width)),
            Math.Min(available.Height, primary.DesiredSize.Height + Gap + Caption.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size size)
    {
        _bounds.Rect = new Rect(0, 0, size.Width, size.Height);
        var primary = Children[1];
        var height = Math.Min(size.Height, primary.DesiredSize.Height);
        var fits = Caption.DesiredSize.Width <= size.Width;
        var caption = fits ? Caption.DesiredSize.Height : _compactIcon?.DesiredSize.Height ?? 0;
        var show = caption > 0 && height + Gap + caption <= size.Height;
        var y = Math.Floor((size.Height - height - (show ? caption + Gap : 0)) / 2);
        var label = new Rect(0, _captionBelow ? y + height + Gap : y, size.Width, caption);
        Caption.Arrange(show && fits ? label : Hidden(Caption));
        if (_compactIcon is not null) _compactIcon.Arrange(show && !fits ? label : Hidden(_compactIcon));
        primary.Arrange(new Rect(0, show && !_captionBelow ? y + caption + Gap : y, size.Width, height));
        return size;

        // Keep measuring hidden captions for later resize and text-scale changes.
        Rect Hidden(UIElement child) => new(0, -child.DesiredSize.Height - Gap, size.Width, child.DesiredSize.Height);
    }
}
