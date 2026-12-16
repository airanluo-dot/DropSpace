namespace DropSpace.Core.Models;

public enum LyricsMode { Online, LocalLrc }
public enum LyricsProviderKind { NetEase, QqMusic, Kugou, Lrclib, Amll, LocalLrc }
public enum LyricsGpuBackend { Automatic, Vulkan, Cuda }
public enum LyricsTranslationSource { BuiltIn, LocalService, CloudApi }
public enum LyricsSelectionMode { Rules, AiAssisted, AiRanked }

public sealed record IslandActivitySettings
{
    public bool EnableMediaActivity { get; init; } = true;
    public bool ShowArtwork { get; init; } = true;
    public bool ShowProgress { get; init; } = true;
    public bool ShowSpectrum { get; init; } = true;
    public bool UseArtworkSpectrumColor { get; init; }
    public bool ShowLyricsInCompact { get; init; } = true;
    public bool CompactDynamicWidth { get; init; } = true;
    public string[] AllowedMediaSourceAppIds { get; init; } = [];
    public bool UseMediaSourceAllowList { get; init; }
}

public sealed record LyricsSettings
{
    public long CacheMaximumBytes { get; init; } = 1_000_000_000;
    public bool AiTranslationEnabled { get; init; } = true;
    public LyricsTranslationSource TranslationSource { get; init; } = LyricsTranslationSource.BuiltIn;
    // IDs refer to per-user protected profiles. No addresses, tokens or drafts
    // are serialized into settings, exported preferences or Agent responses.
    public Guid LocalTranslationProfile { get; init; }
    public Guid CloudTranslationProfile { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public Guid ActiveTranslationProfile => TranslationSource switch
    {
        LyricsTranslationSource.LocalService => LocalTranslationProfile,
        LyricsTranslationSource.CloudApi => CloudTranslationProfile,
        _ => Guid.Empty,
    };
    // Built-in translation requires a verified local download. GPU acceleration can fall back to CPU.
    public bool AiLyricsGpuAccelerationEnabled { get; init; } = true;
    public LyricsGpuBackend AiLyricsGpuBackend { get; init; } = LyricsGpuBackend.Automatic;
    public string AiModelId { get; init; } = "hy-mt3-18-q8-plain-beta";
    // Retired diagnostic compatibility slot; never read or written in settings JSON.
    [System.Text.Json.Serialization.JsonIgnore]
    public string AiSelectionModelId { get; init; } = "hy-mt3-18-q8-plain-beta";
    public Lyrics.LyricsGlowMode GlowMode { get; init; }
    // Missing in older settings: keep the full surrounding halo.
    public bool SimplifiedGlow { get; init; }
    public double FontSize { get; init; } = 16;
    [System.Text.Json.Serialization.JsonIgnore]
    public double OriginalFontSize => FontSize;
    [System.Text.Json.Serialization.JsonIgnore]
    public double TranslationFontSize => FontSize * 0.875;
    public bool Enabled { get; init; } = true;
    public LyricsMode Mode { get; init; }
    public LyricsProviderKind Provider { get; init; } = LyricsProviderKind.NetEase;
    public LyricsProviderKind? BackupProvider { get; init; }
    public bool SearchRemainingProviders { get; init; } = true;
    // Retired diagnostic compatibility slot; the application always uses rules.
    [System.Text.Json.Serialization.JsonIgnore]
    public LyricsSelectionMode SelectionMode { get; init; } = LyricsSelectionMode.Rules;
    public bool ShowMusicWindowNextLyric { get; init; }
    public bool SecondaryLyrics { get; init; } = true;
    public bool ShowMusicWindowTranslation { get; init; } = true;
    public bool ShowAiLyricsLabel { get; init; } = true;
    public bool WordSyncedHighlighting { get; init; } = true;
    public int DelayMilliseconds { get; init; }
    public bool Scrolling { get; init; } = true;
    public int ScrollingMaxWidth { get; init; } = 260;
    public bool UnlimitedScrollingWidth { get; init; }
    public string LocalLrcDirectory { get; init; } = string.Empty;
}

public enum IslandMaterialStyle { Acrylic = 0, LiquidGlass = 1 }
public enum IslandGlassTint { Ink, Clear, InkReversed }
public enum IslandIdleDisplay { None, Logo, Time }
public enum IslandGlassRefreshRate { Standard = 0, High = 1, VeryHigh = 2, Ultra = 3 }

public sealed record IslandAppearanceSettings
{
    public IslandMaterialStyle MaterialStyle { get; init; } = IslandMaterialStyle.LiquidGlass;
    public double LiquidGlassBlur { get; init; } = 2;
    public double LiquidGlassRefraction { get; init; } = 100;
    // Persist the original renderer units for compatibility; UI percent is half this value.
    public double LiquidGlassRefractionWidth { get; init; } = 200;
    public double LiquidGlassDispersion { get; init; } = 75;
    public double LiquidGlassDarkOverlay { get; init; }
    public IslandGlassTint GlassTint { get; init; } = IslandGlassTint.Ink;
    public IslandGlassRefreshRate LiquidGlassRefreshRate { get; init; } = IslandGlassRefreshRate.Standard;
    // Independent from the settings window theme. Missing on upgrade keeps Windows app appearance.
    public ThemePreference Theme { get; init; } = ThemePreference.System;
    // Opt-in only. Missing fields in existing settings remain false; the old
    // fullscreen suppression preference is retained and resumes when this is off.
    public bool Resident { get; init; }
    public IslandIdleDisplay IdleDisplay { get; init; }
    public bool ForceShowOverFullscreen { get; init; }
    public bool HideWhileMusicWindowVisible { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AutoHide { get; init; } = true;
    public int HideDelayMilliseconds { get; init; } = 3_000;
    public double CompactScale { get; init; } = 1;
    public double ExpandedScale { get; init; } = 1;
    public bool FloatingVertical { get; init; }
    public bool ShowVerticalTaskbarLyrics { get; init; } = true;
    public bool CenterOnLeftAlignedTaskbar { get; init; }
    public bool TaskbarLeft { get; init; }
    public bool RightClickHoldToMove { get; init; } = true;
}

public sealed record SystemActivitySettings
{
    public bool ShowWindowsNotifications { get; init; }
    public bool ShowVolumeChanges { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SuppressOverFullscreen { get; init; } = true;
}

public sealed record WidgetSettings
{
    public bool Enabled { get; init; } = true;
    public Widgets.WidgetLayout Layout { get; init; } = Widgets.WidgetLayout.Default;
}
