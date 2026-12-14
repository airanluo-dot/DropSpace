using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace DropSpace.App.Views.Settings;

public sealed partial class WidgetEditorView
{
    private readonly UISettings _motionSettings = new();

    // One live position per button. A layout commit changes its grid origin,
    // never the position under the pointer. Only release needs a frame callback.
    private sealed class TileMotion(Button button, UISettings preferences)
    {
        private long _started;
        private double _fromX, _fromY;
        public TranslateTransform Offset { get; } = new();
        public int Revision { get; private set; }
        public bool Held { get; private set; }
        public double AnchorX { get; private set; }
        public double AnchorY { get; private set; }

        public void Begin()
        {
            Stop();
            Revision++;
            Held = true;
            AnchorX = Offset.X;
            AnchorY = Offset.Y;
        }

        public void Move(double dx, double dy)
        {
            Offset.X = AnchorX + dx;
            Offset.Y = AnchorY + dy;
        }

        public void Rebase(double dx, double dy)
        {
            Offset.X += dx;
            Offset.Y += dy;
            if (Held)
            {
                AnchorX += dx;
                AnchorY += dy;
                return;
            }
            Revision++;
            Settle();
        }

        public void Release() => Held = false;

        public void Settle()
        {
            Stop();
            if (!button.IsLoaded || !preferences.AnimationsEnabled ||
                Math.Abs(Offset.X) < .5 && Math.Abs(Offset.Y) < .5)
            {
                Reset();
                return;
            }

            _fromX = Offset.X;
            _fromY = Offset.Y;
            _started = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnFrame;
        }

        private void OnFrame(object? sender, object args)
        {
            if (_started == 0) return;
            var t = Stopwatch.GetElapsedTime(_started).TotalMilliseconds / 168;
            if (t >= 1 || !preferences.AnimationsEnabled) { Reset(); return; }
            var tail = 1 - t;
            var remaining = tail * tail * tail * (1 - 1.5 * t);
            Offset.X = _fromX * remaining;
            Offset.Y = _fromY * remaining;
        }

        private void Stop()
        {
            if (_started == 0) return;
            CompositionTarget.Rendering -= OnFrame;
            _started = 0;
        }

        public void Reset()
        {
            Stop();
            Held = false;
            Revision++;
            Offset.X = Offset.Y = 0;
            Canvas.SetZIndex(button, 0);
        }
    }
}
