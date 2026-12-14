using DropSpace.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DropSpace.App;

internal static class SymbolProof
{
    internal static async Task<int> RunAsync(string folder)
    {
        var log = Path.Combine(folder, "result.txt");
        void Trace(string text) => File.AppendAllText(log, text + Environment.NewLine);
        try
        {
            Trace("Building grid");
            try
            {
                var path = (Microsoft.UI.Xaml.Shapes.Path)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                    $"<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data='{SymbolPaths.For("tray")}' />");
                var geometry = path.Data;
                path.Data = null;
                geometry.Transform = new ScaleTransform { ScaleX = .5, ScaleY = .5 };
                var probe = new PathIcon { Data = geometry };
                Trace("XamlReader: " + geometry.GetType() + " " + probe.Data.Bounds);
            }
            catch (Exception ex) { Trace(ex.ToString()); }
            var window = new Window();
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(930, 740));
            window.Activate();
            var keys = new string[] { "arrow.clockwise", "arrow.down.circle", "arrow.up.arrow.down", "arrow.up.forward.square", "arrow.up.left.and.arrow.down.right", "backward.end.fill", "battery.75percent", "bell.fill", "calendar", "calendar.day.timeline.left", "chevron.backward", "chevron.down", "chevron.up", "clipboard", "clipboard.badged", "clipboard.fill", "clock", "cpu", "curlybraces", "desktopcomputer", "disc.grooves", "doc", "doc.on.clipboard", "doc.on.doc", "doc.zipper", "ellipsis.circle", "eraser", "eye", "folder", "forward.end.fill", "gearshape", "gearshape.fill", "globe", "internaldrive", "link", "lock.shield", "magnifyingglass", "minus.circle", "minus.magnifyingglass", "moon", "music.note", "network", "number", "opticaldisc.fill", "paintpalette", "paperplane", "pause", "pause.circle.fill", "pause.fill", "photo", "photo.on.rectangle", "pin", "pin.fill", "play", "play.circle.fill", "play.fill", "plus.forwardslash.minus", "plus.magnifyingglass", "power", "puzzlepiece.extension", "qrcode", "quote.bubble", "speaker.fill", "speaker.slash.fill", "speaker.wave.2.fill", "speaker.wave.3.fill", "square.and.pencil", "stopwatch", "text.alignleft", "timer", "translate", "tray", "tray.and.arrow.down", "tray.fill", "xmark", "xmark.circle" };
            var old = new string[] { "\uE8B7", "\uE77F", "\uE718", "\uE8D6", "\uE713", "\uE8AB",
                    "\uE896", "\uE72C", "\uE74D", "\uE892", "\uE768", "\uE893", "\uE711", "\uE721", "\uE74F", "\uE9D9", "\uE8A5", "\uE916" };
            var fresh = new string[] { "tray", "clipboard", "pin", "music.note", "gearshape", "arrow.up.arrow.down",
                    "arrow.down.circle", "arrow.clockwise", "minus.circle", "backward.end.fill", "play.fill", "forward.end.fill",
                    "xmark", "magnifyingglass", "speaker.slash.fill", "cpu", "text.alignleft", "timer" };
            foreach (var theme in new[]{ ElementTheme.Light, ElementTheme.Dark })
            {
                var grid = new Grid { Width = 800, Height = 600, RequestedTheme = theme,
                    Background = new SolidColorBrush(theme == ElementTheme.Dark ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White) };
                var brush = new SolidColorBrush(theme == ElementTheme.Dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black);
                var canvas = new Canvas();
                grid.Children.Add(canvas);
                void Add(IconElement el, int x, int y, int wh)
                {
                    el.Foreground = brush;
                    var host = new Grid { Width = wh, Height = wh };
                    host.Children.Add(el);
                    Canvas.SetLeft(host, x); Canvas.SetTop(host, y); canvas.Children.Add(host);
                }
                for (int i=0;i<keys.Length;i++)
                {
                    Trace(keys[i]);
                    var el = new DropSpaceSymbol { SymbolKey = keys[i], IconSize = 36 };
                    if (el.Data is null || el.Data.Transform is not ScaleTransform)
                        throw new InvalidOperationException(keys[i]+" is empty");
                    Add(el, i%13*61, i/13*50, 50);
                    Add(new DropSpaceSymbol { SymbolKey = keys[i], IconSize = 16 }, i%13*61+43, i/13*50+14, 20);
                }
                for (int i=0; i<old.Length; i++)
                {
                    int x = (i%9)*86, y = 300+(i/9)*144;
                    Add(new FontIcon { FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"], Glyph = old[i], FontSize = 46 },x,y,70);
                    Add(new DropSpaceSymbol { SymbolKey = fresh[i], IconSize = 46 },x,y+70,70);
                }
                Trace("Render "+theme);
                window.Content = grid;
                await Task.Delay(500);
                grid.UpdateLayout();
                await SnapshotAsync(grid, Path.Combine(folder,theme+".png"));
                var dynamicSymbol = new DropSpaceSymbol { SymbolKey = "tray", IconSize = 20 };
                var item = new NavigationViewItem { Content = "Temporary Space", Icon = dynamicSymbol };
                var nav = new NavigationView { RequestedTheme=theme, PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsPaneOpen = true };
                nav.MenuItems.Add(item);
                nav.MenuItems.Add(new NavigationViewItem { Content="Clipboard", Icon = new DropSpaceSymbol { SymbolKey="clipboard", IconSize=20 } });
                var player = new Views.Island.MediaExpandedView();
                var box = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
                box.Children.Add(new AutoSuggestBox { QueryIcon = new DropSpaceSymbol { SymbolKey = "magnifyingglass" } });
                box.Children.Add(new Button { Content = new DropSpaceSymbol { SymbolKey="pin.fill" } });
                box.Children.Add(Views.Settings.DownloadActionPanel.Create("Download", "arrow.down.circle"));
                box.Children.Add(player);
                nav.Content = box;
                window.Content = nav;
                await Task.Delay(350);
                nav.SelectedItem = item;
                dynamicSymbol.SymbolKey = "tray.fill";
                await Task.Delay(500);
                await SnapshotAsync(nav, Path.Combine(folder,theme+"-controls.png"));
                Trace("navigation: "+dynamicSymbol.ActualWidth+" / "+dynamicSymbol.ActualHeight);
            }
            Trace("Completed both themes");
            return 0;
        }
        catch(Exception ex) { Trace(ex.ToString()); return 1; }
    }

    static async Task SnapshotAsync(FrameworkElement root, string file)
    {
        var image = new RenderTargetBitmap();
        await image.RenderAsync(root);
        var buffer = await image.GetPixelsAsync();
        var pixels = new byte[buffer.Length];
        using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)image.PixelWidth, (uint)image.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var pngReader = new DataReader(stream.GetInputStreamAt(0));
        await pngReader.LoadAsync(checked((uint)stream.Size));
        var png = new byte[checked((int)stream.Size)];
        pngReader.ReadBytes(png);
        await File.WriteAllBytesAsync(file,png);
    }
}
