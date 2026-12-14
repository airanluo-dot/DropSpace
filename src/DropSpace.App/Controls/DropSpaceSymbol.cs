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
    // Geometry belongs to its UI thread. Only immutable outlines are shared, never controls,
    // brushes or size-specific transforms (the taskbar Island can resize every frame).
    [ThreadStatic] private static Dictionary<string, Geometry>? _outlines;
    private readonly ScaleTransform _scale = new();
    private readonly GeometryGroup _drawing = new();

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
        _drawing.Transform = _scale;
        Data = _drawing;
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
        _scale.ScaleX = _scale.ScaleY = size / 24;
    }

    private void Draw(string? key)
    {
        _drawing.Children.Clear();
        if (string.IsNullOrEmpty(key)) return;
        var cache = _outlines ??= new(StringComparer.Ordinal);
        if (!cache.TryGetValue(key, out var outline))
        {
            // Parse Path.Data through the native XAML converter. Only the compiled catalog
            // supplies markup here. Never interpolate a binding or module's key into XAML.
            var path = (Microsoft.UI.Xaml.Shapes.Path)XamlReader.Load(
                $"<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data='{SymbolPaths.For(key)}' />");
            outline = path.Data ?? throw new InvalidOperationException($"Missing outline for {key}.");
            path.Data = null;
            cache.Add(key, outline);
        }
        _drawing.Children.Add(outline);
    }

    internal static string ModuleKey(string? icon) => icon switch
    {
        "Document" => "doc",
        "Tools" => "gearshape",
        _ => "puzzlepiece.extension",
    };
}
