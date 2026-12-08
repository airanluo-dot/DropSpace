using DropSpace.Core.Island;

namespace DropSpace.App.Views.Island;

// The same calculation runs along the horizontal or vertical axis in content DIPs.
internal readonly record struct CompactMusicMetrics(double Thickness, double Capacity, double EndPadding,
    double Accessory, double Gap, int AccessoryCount, bool Docked)
{
    public const double FloatingEndPadding = 14;
    private const double SideInsetFraction = 0.1;
    public static double SideInset(double thickness) => thickness * SideInsetFraction;

    public static double FloatingThickness(double primary, double secondary, double available)
    {
        // Leave the usual two side insets and a gap between two lyric columns.
        var insets = secondary > 0 ? 3 : 2;
        var desired = (primary + secondary) / (1 - insets * SideInsetFraction);
        return Math.Min(available, Math.Max(IslandGeometry.EmptyCompact.Height, desired));
    }
    private const double FloatingTextLength = 180;

    public static double DockedPadding(double length, double thickness) => Math.Min(thickness / 4, length / 20);

    public static CompactMusicMetrics Create(double thickness, double capacity, double endPadding, bool docked,
        bool artwork, bool spectrum)
    {
        var accessory = docked ? Math.Min(thickness * 0.6, capacity / 6) : 24;
        return new(thickness, capacity, endPadding, accessory, docked ? accessory / 3 : 12,
            (artwork ? 1 : 0) + (spectrum ? 1 : 0), docked);
    }

    private double Reserved => 2 * EndPadding + AccessoryCount * Accessory + 2 * Gap;

    public double Length(double measuredText, double textLimit, bool dynamicLength, bool interlude,
        double dotsLength, double rasterizationScale)
    {
        if (interlude && !Docked) return Math.Min(Capacity, Thickness * IslandGeometry.InterludeAspectRatio);
        var text = interlude ? dotsLength : dynamicLength ? Math.Min(measuredText, textLimit) : Docked ? textLimit : FloatingTextLength;
        var length = Reserved + Math.Ceiling(text * rasterizationScale) / rasterizationScale;
        return Math.Min(Capacity, Docked ? length : Math.Max(FloatingTextLength, length));
    }

    public (double EndPadding, double Accessory, double Gap, double Viewport) Fit(double length)
    {
        // A genuinely short slot (or an entering spring) scales the end pieces
        // together. On a normal line length the two accessories retain their full size.
        var fit = Math.Min(1, length / Reserved);
        return (EndPadding * fit, Accessory * fit, Gap * fit, Math.Max(0, length - Reserved));
    }
}
