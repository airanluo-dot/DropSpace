using System.Text.Json;

namespace DropSpace.Core.Models;

/// <summary>Preserves the legacy theme, ink tint and idle logo when an explicit new choice is absent.</summary>
public static class IslandAppearanceMigration
{
    public static AppSettings Apply(AppSettings settings, JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return settings;
        var rawAppearance = Property(raw, nameof(AppSettings.IslandAppearance));
        var appearance = settings.IslandAppearance ?? new();
        if (Property(rawAppearance, nameof(appearance.Theme)).ValueKind == JsonValueKind.Undefined)
            appearance = appearance with { Theme = Enum.IsDefined(settings.Theme) ? settings.Theme : ThemePreference.System };
        if (Property(rawAppearance, nameof(appearance.IdleDisplay)).ValueKind == JsonValueKind.Undefined &&
            Property(rawAppearance, "ShowLogoWhenIdle").ValueKind == JsonValueKind.True)
            appearance = appearance with { IdleDisplay = IslandIdleDisplay.Logo };
        if (Property(rawAppearance, nameof(appearance.GlassTint)).ValueKind == JsonValueKind.Undefined &&
            Property(rawAppearance, "LiquidGlassBlackGradient").ValueKind == JsonValueKind.False)
            appearance = appearance with { GlassTint = IslandGlassTint.Clear };
        return settings with { IslandAppearance = appearance };
    }

    private static JsonElement Property(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return default;
    }
}
