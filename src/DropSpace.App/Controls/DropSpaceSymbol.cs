using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace DropSpace.App.Controls;

/// <summary>Native, theme-inheriting Windows artwork for the same keys used by the Mac UI.</summary>
public sealed partial class DropSpaceSymbol : PathIcon
{
    // Each control owns its transform. The taskbar Island can resize one icon every
    // frame while another instance of the same symbol remains at a fixed size.
    private readonly ScaleTransform _scale = new();

    public static readonly DependencyProperty SymbolKeyProperty = DependencyProperty.Register(
        nameof(SymbolKey), typeof(string), typeof(DropSpaceSymbol),
        new PropertyMetadata(null, static (sender, args) => ((DropSpaceSymbol)sender).Draw(args.NewValue as string)));

    public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(
        nameof(IconSize), typeof(double), typeof(DropSpaceSymbol),
        new PropertyMetadata(16d, static (sender, args) => ((DropSpaceSymbol)sender).Resize((double)args.NewValue)));

    public DropSpaceSymbol()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Resize(IconSize);
    }

    public string? SymbolKey
    {
        get => (string?)GetValue(SymbolKeyProperty);
        set => SetValue(SymbolKeyProperty, value);
    }

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    private void Resize(double size)
    {
        Width = Height = size;
        // The paths are already in a 24-DIP coordinate space. An attached
        // unit ScaleTransform can leave PathIcon entirely blank in WinUI.
        // Reuse the same transform at other sizes, including after a dock move.
        if (size == 24)
        {
            if (Data is { } native) native.Transform = null;
            return;
        }
        _scale.ScaleX = _scale.ScaleY = size / 24;
        if (Data is { Transform: null } scaled) scaled.Transform = _scale;
    }

    private void Draw(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            Data = null;
            return;
        }

        // WinUI's compact path parser creates a geometry that can be assigned directly
        // to PathIcon.Data. Scaling the geometry keeps the icon's original 24-unit inset.
        var outline = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), SymbolPaths.For(key));
        if (IconSize != 24) outline.Transform = _scale;
        Data = outline;
    }

    internal static string ModuleKey(string? icon) => icon switch
    {
        "Document" => "doc",
        "Tools" => "gearshape",
        _ => "puzzlepiece.extension",
    };
}
