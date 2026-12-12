using DropSpace.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace DropSpace.App.Views.Island;

// Each surface owns its seek preview. Playback labels are shared by the view model.
internal sealed class MediaTimeline
{
    private string? _elapsed, _remaining;
    private double? _held, _maximum, _playback;
    private double _previewMaximum;
    private bool? _enabled;

    internal void SetRange(Slider slider, bool enabled, double maximum)
    {
        if (_maximum != maximum) { _maximum = maximum; slider.Maximum = maximum; _playback = null; }
        if (_enabled != enabled) { _enabled = enabled; slider.IsEnabled = enabled; }
    }

    // A spectrum frame can arrive without a new clock sample. A drag can
    // temporarily replace the same sample, even if the seek is then cancelled.
    internal void SetPlayback(Slider slider, double seconds)
    {
        if (_playback == seconds) return;
        slider.Value = seconds;
        _playback = seconds;
    }

    internal void InvalidatePlayback() => _playback = null;

    internal void UpdateLabels(TextBlock elapsed, TextBlock remaining, MediaViewModel view, Slider slider,
        double? held, string previewMinus = "-")
    {
        string current, left;
        if (held is { } seconds)
        {
            var maximum = slider.Maximum;
            if (_held == seconds && _previewMaximum == maximum) return;
            _previewMaximum = maximum;
            current = FormatSeconds(seconds);
            left = previewMinus + FormatSeconds(maximum - seconds);
        }
        else
        {
            current = view.ElapsedText;
            left = view.RemainingText;
        }
        _held = held;
        if (_elapsed != current) elapsed.Text = _elapsed = current;
        if (_remaining != left) remaining.Text = _remaining = left;
    }

    private static string FormatSeconds(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }
}
