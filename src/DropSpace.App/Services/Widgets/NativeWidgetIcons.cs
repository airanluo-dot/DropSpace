using DropSpace.Core.Widgets;

namespace DropSpace.App.Services.Widgets;

/// <summary>Same identities as WidgetID.symbol in macos/App/WidgetViews.swift.</summary>
internal static class NativeWidgetIcons
{
    public static string SymbolKey(NativeWidgetId id) => id switch
    {
        NativeWidgetId.Clock => "clock",
        NativeWidgetId.Calendar => "calendar",
        NativeWidgetId.ResourceUsage => "cpu",
        NativeWidgetId.Settings => "gearshape",
        NativeWidgetId.Battery => "battery.75percent",
        NativeWidgetId.Uptime => "power",
        NativeWidgetId.Stopwatch => "stopwatch",
        NativeWidgetId.ClipboardPause => "doc.on.clipboard",
        NativeWidgetId.UtcClock => "globe",
        NativeWidgetId.FocusTimer => "moon",
        NativeWidgetId.Countdown => "timer",
        NativeWidgetId.DiskSpace => "internaldrive",
        NativeWidgetId.NetworkStatus => "network",
        NativeWidgetId.Calculator => "plus.forwardslash.minus",
        NativeWidgetId.PinnedItems => "pin",
        NativeWidgetId.WeekProgress => "calendar.day.timeline.left",
        NativeWidgetId.MusicWindow => "music.note",
        _ => "gearshape",
    };
}
