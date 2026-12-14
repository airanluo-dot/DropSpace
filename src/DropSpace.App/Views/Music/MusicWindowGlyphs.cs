using DropSpace.App.Controls;
using Microsoft.UI.Xaml.Controls;

namespace DropSpace.App.Views.Music;

internal static class MusicWindowGlyphs
{
    // Keep both layers on one 24-unit canvas as the artwork slot changes size.
    internal static Viewbox AlbumPlaceholder()
    {
        var disc = new Grid { Width = 24, Height = 24 };
        disc.Children.Add(new DropSpaceSymbol { SymbolKey = "opticaldisc.fill", IconSize = 24, Opacity = .25 });
        disc.Children.Add(new DropSpaceSymbol { SymbolKey = "disc.grooves", IconSize = 24, Opacity = .4 });
        disc.Children.Add(new DropSpaceSymbol { SymbolKey = "music.note", IconSize = 9 });
        return new Viewbox { Child = disc, Width = 48, Height = 48, IsHitTestVisible = false };
    }
}
