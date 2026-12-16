namespace DropSpace.Core.Widgets;

public sealed record WidgetSize(int Columns, int Rows);

public static class WidgetCatalog
{
    private static readonly IReadOnlyList<WidgetSize> Shapes = Array.AsReadOnly<WidgetSize>(
        [new(1, 1), new(2, 1), new(2, 2)]);

    public static IReadOnlyList<WidgetSize> Sizes(NativeWidgetId id) => Enum.IsDefined(id) ? Shapes : [];

    public static WidgetSize NormalizeSize(NativeWidgetId id, int columns, int rows) => Sizes(id)
        .MinBy(size => Math.Abs((long)size.Columns - columns) + Math.Abs((long)size.Rows - rows))!;
    public static WidgetPlacement DefaultPlacement(NativeWidgetId id)
    {
        var existing = WidgetLayout.Default.Expanded.FirstOrDefault(item => item.Id == id);
        if (existing is not null) return existing;
        // The remaining library entries retain their wide initial form.
        return new(id, 0, 0, 2, 1);
    }
}
