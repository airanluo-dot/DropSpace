using DropSpace.Core.Widgets;

namespace DropSpace.Core.Models;

/// <summary>Normalizes only native-island fields; never resets unrelated user preferences.</summary>
public static class NativeIslandSettingsPolicy
{
    public const int MaximumSources = 128;
    public const int MaximumSourceLength = 512;
    public const int MaximumIslandHideDelayMilliseconds = 10_000;
    public static int NormalizeHideDelay(int value) => (int)Math.Clamp(Math.Round(value / 1000d, MidpointRounding.AwayFromZero), 0, 10) * 1000;
    public const int MaximumDelayMilliseconds = 30_000;
    public const int MinimumWidth = 80;
    public const int MaximumWidth = 600;
    public const long MinimumLyricsCacheBytes = 0;
    public const long MaximumLyricsCacheBytes = 10_000_000_000;

    public static AppSettings Normalize(AppSettings settings)
    {
        var activity = settings.IslandActivity ?? new();
        var lyrics = settings.Lyrics ?? new();
        var appearance = settings.IslandAppearance ?? new();
        var widgets = settings.Widgets ?? new();
        var provider = Enum.IsDefined(lyrics.Provider) && lyrics.Provider != LyricsProviderKind.LocalLrc
            ? lyrics.Provider : LyricsProviderKind.NetEase;
        LyricsProviderKind? backupProvider = lyrics.BackupProvider is { } backup && Enum.IsDefined(backup) &&
            backup != LyricsProviderKind.LocalLrc && backup != provider ? backup : null;
        var sources = (activity.AllowedMediaSourceAppIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id) && id.Length <= MaximumSourceLength)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaximumSources).ToArray();
        var modelId = Lyrics.AiLyricsModelCatalog.UpgradeSelection(lyrics.AiModelId);
        var normalized = settings with
        {
            IslandActivity = activity with
            {
                AllowedMediaSourceAppIds = activity.AllowedMediaSourceAppIds is { } existing && existing.SequenceEqual(sources)
                    ? existing : sources,
            },
            Lyrics = lyrics with
            {
                CacheMaximumBytes = Math.Clamp(lyrics.CacheMaximumBytes, MinimumLyricsCacheBytes, MaximumLyricsCacheBytes),
                AiModelId = modelId,
                TranslationSource = Enum.IsDefined(lyrics.TranslationSource) ? lyrics.TranslationSource : LyricsTranslationSource.BuiltIn,
                AiLyricsGpuBackend = Enum.IsDefined(lyrics.AiLyricsGpuBackend) ? lyrics.AiLyricsGpuBackend : LyricsGpuBackend.Automatic,
                AiSelectionModelId = Lyrics.AiLyricsSelectionModelCatalog.Default.Id,
                GlowMode = Enum.IsDefined(lyrics.GlowMode) ? lyrics.GlowMode : Lyrics.LyricsGlowMode.Off,
                FontSize = double.IsFinite(lyrics.FontSize) ? Math.Clamp(lyrics.FontSize, 12, 28) : 16,
                Mode = Enum.IsDefined(lyrics.Mode) ? lyrics.Mode : LyricsMode.Online,
                SelectionMode = LyricsSelectionMode.Rules,
                Provider = provider,
                BackupProvider = backupProvider,
                DelayMilliseconds = Math.Clamp(lyrics.DelayMilliseconds, -MaximumDelayMilliseconds, MaximumDelayMilliseconds),
                ScrollingMaxWidth = Math.Clamp(lyrics.ScrollingMaxWidth, MinimumWidth, MaximumWidth),
                LocalLrcDirectory = lyrics.LocalLrcDirectory is { Length: <= 32767 } ? lyrics.LocalLrcDirectory : string.Empty,
            },
            IslandContentPriority = Enum.IsDefined(settings.IslandContentPriority) ? settings.IslandContentPriority : IslandContentPriority.Music,
            IslandAppearance = appearance with
            {
                FloatingVertical = appearance.FloatingVertical && !appearance.TaskbarLeft,
                IdleDisplay = Enum.IsDefined(appearance.IdleDisplay) ? appearance.IdleDisplay : IslandIdleDisplay.None,
                GlassTint = Enum.IsDefined(appearance.GlassTint) ? appearance.GlassTint : IslandGlassTint.Ink,
                MaterialStyle = Enum.IsDefined(appearance.MaterialStyle) ? appearance.MaterialStyle : IslandMaterialStyle.LiquidGlass,
                LiquidGlassRefreshRate = Enum.IsDefined(appearance.LiquidGlassRefreshRate) ? appearance.LiquidGlassRefreshRate : IslandGlassRefreshRate.Standard,
                LiquidGlassBlur = NormalizeGlass(appearance.LiquidGlassBlur, 30, 2),
                LiquidGlassRefraction = NormalizeGlass(appearance.LiquidGlassRefraction, 400, 100),
                LiquidGlassRefractionWidth = NormalizeGlass(appearance.LiquidGlassRefractionWidth, 300, 200, 50),
                LiquidGlassDispersion = NormalizeGlass(appearance.LiquidGlassDispersion, 100, 75),
                LiquidGlassDarkOverlay = NormalizeGlass(appearance.LiquidGlassDarkOverlay, 200, 0),
                Theme = Enum.IsDefined(appearance.Theme) ? appearance.Theme : ThemePreference.System,
                HideDelayMilliseconds = NormalizeHideDelay(appearance.HideDelayMilliseconds),
                CompactScale = NormalizeScale(appearance.CompactScale),
                ExpandedScale = NormalizeScale(appearance.ExpandedScale),
            },
            SystemActivities = settings.SystemActivities ?? new(),
            Widgets = widgets with { Layout = WidgetLayoutPolicy.Normalize(widgets.Layout) },
        };
        return normalized == settings ? settings : normalized;
    }

    private static double NormalizeScale(double value) => double.IsFinite(value) ? Math.Clamp(value, 0.5, 2) : 1;
    private static double NormalizeGlass(double value, double maximum, double fallback, double minimum = 0) =>
        double.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback;
}
