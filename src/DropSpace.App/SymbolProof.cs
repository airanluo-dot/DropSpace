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
            var window = new Window();
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(930, 740));
            window.Activate();
            var old = new string[] { "\uE8B7", "\uE77F", "\uE718", "\uE8D6", "\uE713", "\uE8AB",
                    "\uE896", "\uE72C", "\uE74D", "\uE892", "\uE768", "\uE893", "\uE711", "\uE721", "\uE74F", "\uE9D9", "\uE8A5", "\uE916" };
            var fresh = new string[] { "tray", "clipboard", "pin", "music.note", "gearshape", "arrow.up.arrow.down",
                    "arrow.down.circle", "arrow.clockwise", "trash", "backward.end.fill", "play.fill", "forward.end.fill",
                    "xmark", "magnifyingglass", "speaker.slash.fill", "cpu", "text.alignleft", "timer" };
            var action = typeof(Views.Settings.DownloadPanel).GetMethod("ActionSymbol", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            string Action(string key) => (string)action.Invoke(null, new object[] { key })!;
            if (Action("DownloadRemoveHistory") != fresh[8] || Action("DownloadCancel") != "xmark.circle")
                throw new InvalidOperationException("Download history symbol does not match.");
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
                // A native 92 DIP control yields an original 2x image. Do not upscale a
                // 46 DIP framebuffer, which can soften fine detail on a dense display.
                for (int i=0; i<12; i++)
                {
                    int x = (i%6)*132, y = (i/6)*288;
                    var legacy = new FontIcon { FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"], Glyph = old[i], FontSize = 92 };
                    var symbol = new DropSpaceSymbol { SymbolKey = fresh[i], IconSize = 92 };
                    Add(legacy,x,y,132);
                    Add(symbol,x,y+144,132);
                    Trace($"{i} {old[i]} to {fresh[i]}");
                }
                Trace("Render "+theme);
                window.Content = grid;
                await Task.Delay(500);
                grid.UpdateLayout();
                await SnapshotAsync(grid, Path.Combine(folder,theme+"-native.png"));
                var panel = new Grid { Width=340, Height=74, RequestedTheme=theme, Background=grid.Background };
                var row = new StackPanel { Orientation=Orientation.Horizontal, Spacing=12, VerticalAlignment=VerticalAlignment.Center, HorizontalAlignment=HorizontalAlignment.Center };
                var cancel = Views.Settings.DownloadActionPanel.Create("Cancel", Action("DownloadCancel"));
                var completed = Views.Settings.DownloadActionPanel.Create("Cancel", Action("DownloadCancel"), "Remove history");
                row.Children.Add(cancel);
                row.Children.Add(completed);
                panel.Children.Add(row);
                window.Content = panel;
                await Task.Delay(250);
                Views.Settings.DownloadActionPanel.SetContent(completed,"Remove history",Action("DownloadRemoveHistory"));
                await Task.Delay(400);
                var replacement = (DropSpaceSymbol)((Grid)completed.Content).Children[0];
                if (replacement.SymbolKey!="trash" || replacement.ActualWidth!=16 || replacement.Data==null)
                    throw new InvalidOperationException("Missing 16 DIP replacement");
                Trace(theme+" 16 DIP cancel to history passed");
                await SnapshotAsync(panel,Path.Combine(folder,theme+"-action.png"));
            }
            Trace("Completed both themes");
            return 0;
        }
        catch(Exception ex) { Trace(ex.ToString()); return 1; }
    }

    static async Task SnapshotAsync(FrameworkElement root, string file, int factor=1)
    {
        var image = new RenderTargetBitmap();
        await image.RenderAsync(root,(int)root.ActualWidth*factor,(int)root.ActualHeight*factor);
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
