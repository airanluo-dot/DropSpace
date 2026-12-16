using DropSpace.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

namespace DropSpace.App.Views.Music;

internal static class MusicWindowGlyphs
{
    // Preserve the measured artwork slot while a publisher supplies no
    // thumbnail. Binding to the actual Image also covers a late decoder result
    // without subscribing to the playback clock or retaining the view model.
    internal static void AddArtworkFallback(Border slot, double side)
    {
        var cover = (Image)slot.Child;
        var disc = AlbumPlaceholder();
        disc.Width = disc.Height = side;
        disc.HorizontalAlignment = HorizontalAlignment.Center;
        disc.VerticalAlignment = VerticalAlignment.Center;
        disc.SetBinding(UIElement.VisibilityProperty, new Binding
        {
            Source = cover,
            Path = new PropertyPath(nameof(Image.Source)),
            Mode = BindingMode.OneWay,
            Converter = (IValueConverter)Application.Current.Resources["InverseNullToVisibilityConverter"],
        });
        slot.Child = null;
        slot.Child = new Grid { Children = { disc, cover } };
    }

    // Keep the layers on one 24-unit canvas as the artwork slot changes size.
    internal static Viewbox AlbumPlaceholder()
    {
        var disc = new Grid { Width = 24, Height = 24 };
        disc.Children.Add(new DropSpaceSymbol { SymbolKey = "opticaldisc.fill", IconSize = 24, Opacity = .25 });
        disc.Children.Add(new DropSpaceSymbol { SymbolKey = "disc.grooves", IconSize = 24, Opacity = .4 });
        disc.Children.Add(new DropSpaceSymbol { SymbolKey = "music.note", IconSize = 9 });
        return new Viewbox { Child = disc, Width = 48, Height = 48, IsHitTestVisible = false };
    }
}
