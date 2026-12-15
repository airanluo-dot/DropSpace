using DropSpace.Core.Island;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using Windows.Foundation;
using Windows.Graphics;

namespace DropSpace.App.Services.Diagnostics;

internal static partial class BetaUiDiagnostics
{
    // An intact back buffer does not prove that the SwapChainPanel displayed
    // it at the correct origin and scale. Exercise the real desktop compositor
    // in a separate, explicit clear-glass diagnostic. Never persist screen data.
    internal static async Task<object> CheckGlassProjectionAsync(OverlayWindow overlay, IslandExperienceCoordinator island)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(overlay);
        BetaUiDesktopBounds SampleArea(bool compact)
        {
            if (LifecycleNative.GetWindowRgnBox(hwnd, out var region) < 2)
                throw new InvalidOperationException("Missing glass window region.");
            var origin = new DesktopNative.Point { X = region.Left, Y = region.Top };
            if (!DesktopNative.ClientToScreen(hwnd, ref origin)) throw DesktopError("ClientToScreen");
            var width = region.Right - region.Left;
            var height = region.Bottom - region.Top;
            // Stay inside the flat portion. Avoid the toolbar and empty-state
            // text in the expanded fixture, and the curved rim on the capsule.
            return new(origin.X + width / 5, origin.Y + (compact ? height * 2 / 5 : height / 4),
                width * 3 / 5, compact ? height / 5 : height / 6);
        }

        async Task<(BetaUiDesktopBounds Bounds, byte[] Pixels)> SampleAsync(bool compact)
        {
            await Task.Delay(150);
            await overlay.WaitForMotionSettledAsync().WaitAsync(TimeSpan.FromSeconds(4));
            await Task.Delay(100);
            var bounds = SampleArea(compact);
            ValidateDesktopTarget(ObserveDesktopTarget(hwnd, null, new(), bounds), true);
            var pixels = await Task.Run(() => ReadDesktopPixels(bounds)).WaitAsync(TimeSpan.FromSeconds(5));
            ValidateDesktopTarget(ObserveDesktopTarget(hwnd, null, new(), bounds), true);
            if (bounds != SampleArea(compact)) throw new InvalidOperationException("Glass moved during readback.");
            return (bounds, pixels);
        }

        static object Compare((BetaUiDesktopBounds Bounds, byte[] Pixels) target,
            (BetaUiDesktopBounds Bounds, byte[] Pixels) result)
        {
            if (target.Bounds != result.Bounds) throw new InvalidOperationException("Glass footprint changed.");
            var errors = new int[target.Pixels.Length / 4];
            int min = 255, max = 0;
            for (int i = 0; i < errors.Length; i++)
            {
                var offset = i * 4;
                min = Math.Min(min, target.Pixels[offset]);
                max = Math.Max(max, target.Pixels[offset]);
                for (var channel = offset; channel < offset + 3; channel++)
                    errors[i] = Math.Max(errors[i], Math.Abs(result.Pixels[channel] - target.Pixels[channel]));
            }
            Array.Sort(errors);
            var median = errors[errors.Length / 2];
            var p95 = errors[errors.Length * 95 / 100];
            // Blur and desktop color rounding can move an RGB channel slightly.
            // A flat, missing or covered reference must never pass this check.
            return new { passed = max - min >= 24 && median <= 4 && p95 <= 12,
                target.Bounds.Width, target.Bounds.Height, range = max - min, median, p95 };
        }

        var ramp = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, .31) };
        for (var i = 0; i <= 18; i++)
            ramp.GradientStops.Add(new GradientStop { Offset = i / 18d,
                Color = i % 2 == 0 ? Windows.UI.Color.FromArgb(255, 36, 124, 86) :
                    Windows.UI.Color.FromArgb(255, 122, 83, 216) });
        var content = new Grid { Background = ramp };
        var backdrop = new Window { Content = content, Title = "DropSpace glass registration" };
        try
        {
            backdrop.Activate();
            ((OverlappedPresenter)backdrop.AppWindow.Presenter).SetBorderAndTitleBar(false, false);
            var host = overlay.AppWindow;
            backdrop.AppWindow.MoveAndResize(new RectInt32(host.Position.X, host.Position.Y, host.Size.Width, host.Size.Height));
            // WDA_EXCLUDEFROMCAPTURE reveals the reference underneath the lens.
            var wide = await SampleAsync(false);
            // The settled footprint alone misses a final one-pixel
            // undershoot. Observe the real HRGN throughout contraction.
            var minimum = int.MaxValue;
            var samples = 0;
            void ObserveWidth(object? sender, object args)
            {
                if (LifecycleNative.GetWindowRgnBox(hwnd, out var box) < 2) return;
                minimum = Math.Min(minimum, box.Right - box.Left);
                samples++;
            }
            (BetaUiDesktopBounds Bounds, byte[] Pixels) small;
            CompositionTarget.Rendering += ObserveWidth;
            try
            {
                island.Collapse();
                small = await SampleAsync(true);
            }
            finally { CompositionTarget.Rendering -= ObserveWidth; }
            if (LifecycleNative.GetWindowRgnBox(hwnd, out var final) < 2)
                throw new InvalidOperationException("The compact glass region is missing.");
            var width = final.Right - final.Left;
            var landing = new { passed = samples > 0 && minimum == width, width, minimum, samples };
            overlay.FreezeGlassForDiagnosticCapture();
            // Make a missing/transparent lens independently detectable.
            content.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 42, 48, 59));
            var compact = Compare(small, await SampleAsync(true));
            island.Open(IslandPage.Widgets);
            var expanded = Compare(wide, await SampleAsync(false));
            return new { compact, expanded, landing };
        }
        finally { backdrop.Close(); }
    }
}
