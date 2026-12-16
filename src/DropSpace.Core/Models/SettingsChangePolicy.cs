using System.Collections.Generic;

namespace DropSpace.Core.Models;

/// <summary>Applies only the fields edited by a form to the latest persisted snapshot.</summary>
public static class SettingsChangePolicy
{
    /// <summary>Applies update-check metadata to the current snapshot without replacing preferences.</summary>
    public static AppSettings ApplyLastUpdateCheck(AppSettings latest, DateTimeOffset checkedAt)
    {
        ArgumentNullException.ThrowIfNull(latest);
        return latest.LastUpdateCheckUtc is { } previous && previous >= checkedAt
            ? latest
            : latest with { LastUpdateCheckUtc = checkedAt.ToUniversalTime() };
    }

    public static AppSettings Merge(AppSettings baseline, AppSettings requested, AppSettings latest) => latest with
    {
        AutomaticDownloadConnections = Pick(baseline.AutomaticDownloadConnections, requested.AutomaticDownloadConnections, latest.AutomaticDownloadConnections),
        MaxDownloadConnections = Pick(baseline.MaxDownloadConnections, requested.MaxDownloadConnections, latest.MaxDownloadConnections),
        MaxConcurrentDownloads = Pick(baseline.MaxConcurrentDownloads, requested.MaxConcurrentDownloads, latest.MaxConcurrentDownloads),
        DownloadSpeedLimitBytesPerSecond = Pick(baseline.DownloadSpeedLimitBytesPerSecond, requested.DownloadSpeedLimitBytesPerSecond, latest.DownloadSpeedLimitBytesPerSecond),
        DefaultDownloadDirectory = Pick(baseline.DefaultDownloadDirectory, requested.DefaultDownloadDirectory, latest.DefaultDownloadDirectory),
        RecentFiles = Pick(baseline.RecentFiles, requested.RecentFiles, latest.RecentFiles),
        IslandActivity = Pick(baseline.IslandActivity, requested.IslandActivity, latest.IslandActivity),
        Lyrics = MergeLyrics(baseline.Lyrics, requested.Lyrics, latest.Lyrics),
        IslandAppearance = MergeIsland(baseline.IslandAppearance, requested.IslandAppearance, latest.IslandAppearance),
        IslandContentPriority = Pick(baseline.IslandContentPriority, requested.IslandContentPriority, latest.IslandContentPriority),
        SystemActivities = Pick(baseline.SystemActivities, requested.SystemActivities, latest.SystemActivities),
        Widgets = Pick(baseline.Widgets, requested.Widgets, latest.Widgets),
        CaptureImages = Pick(baseline.CaptureImages, requested.CaptureImages, latest.CaptureImages),
        CaptureFiles = Pick(baseline.CaptureFiles, requested.CaptureFiles, latest.CaptureFiles),
        CaptureFolders = Pick(baseline.CaptureFolders, requested.CaptureFolders, latest.CaptureFolders),
        StartWithWindows = Pick(baseline.StartWithWindows, requested.StartWithWindows, latest.StartWithWindows),
        RetentionDays = Pick(baseline.RetentionDays, requested.RetentionDays, latest.RetentionDays),
        RetentionItemCount = Pick(baseline.RetentionItemCount, requested.RetentionItemCount, latest.RetentionItemCount),
        MaxImageBytes = Pick(baseline.MaxImageBytes, requested.MaxImageBytes, latest.MaxImageBytes),
        MaxImagePixels = Pick(baseline.MaxImagePixels, requested.MaxImagePixels, latest.MaxImagePixels),
        MaxClipboardFileBytes = Pick(baseline.MaxClipboardFileBytes, requested.MaxClipboardFileBytes, latest.MaxClipboardFileBytes),
        MaxClipboardFileTotalBytes = Pick(baseline.MaxClipboardFileTotalBytes, requested.MaxClipboardFileTotalBytes, latest.MaxClipboardFileTotalBytes),
        MaxClipboardFileItems = Pick(baseline.MaxClipboardFileItems, requested.MaxClipboardFileItems, latest.MaxClipboardFileItems),
        MaxTextCharacters = Pick(baseline.MaxTextCharacters, requested.MaxTextCharacters, latest.MaxTextCharacters),
        Theme = Pick(baseline.Theme, requested.Theme, latest.Theme),
        Language = Pick(baseline.Language, requested.Language, latest.Language),
        LyricsTranslationTarget = Pick(baseline.LyricsTranslationTarget, requested.LyricsTranslationTarget, latest.LyricsTranslationTarget),
        LyricsTranslationTargetExplicit = baseline.LyricsTranslationTarget != requested.LyricsTranslationTarget ||
            Pick(baseline.LyricsTranslationTargetExplicit, requested.LyricsTranslationTargetExplicit, latest.LyricsTranslationTargetExplicit),
        CloseBehavior = Pick(baseline.CloseBehavior, requested.CloseBehavior, latest.CloseBehavior),
        CloseExplanationShown = Pick(baseline.CloseExplanationShown, requested.CloseExplanationShown, latest.CloseExplanationShown),
        LaunchPage = Pick(baseline.LaunchPage, requested.LaunchPage, latest.LaunchPage),
        OverlayMotion = Pick(baseline.OverlayMotion, requested.OverlayMotion, latest.OverlayMotion),
        OverlayMonitor = Pick(baseline.OverlayMonitor, requested.OverlayMonitor, latest.OverlayMonitor),
        FileDragWakeMode = Pick(baseline.FileDragWakeMode, requested.FileDragWakeMode, latest.FileDragWakeMode),
        OverlayPlacementMode = Pick(baseline.OverlayPlacementMode, requested.OverlayPlacementMode, latest.OverlayPlacementMode),
        CustomOverlayPlacements = Pick(baseline.CustomOverlayPlacements, requested.CustomOverlayPlacements, latest.CustomOverlayPlacements),
        OverlayPlacements = Pick(baseline.OverlayPlacements, requested.OverlayPlacements, latest.OverlayPlacements),
        QuickActionPreferences = Pick(baseline.QuickActionPreferences, requested.QuickActionPreferences, latest.QuickActionPreferences),
        KeyboardShortcuts = Pick(baseline.KeyboardShortcuts, requested.KeyboardShortcuts, latest.KeyboardShortcuts),
        QuickPanelHotkey = Pick(baseline.QuickPanelHotkey, requested.QuickPanelHotkey, latest.QuickPanelHotkey),
        MusicWindowHotkey = Pick(baseline.MusicWindowHotkey, requested.MusicWindowHotkey, latest.MusicWindowHotkey),
        SmartDragExcludedProcesses = Pick(baseline.SmartDragExcludedProcesses, requested.SmartDragExcludedProcesses, latest.SmartDragExcludedProcesses),
        AutoCheckForUpdates = Pick(baseline.AutoCheckForUpdates, requested.AutoCheckForUpdates, latest.AutoCheckForUpdates),
        AutoDownloadUpdates = Pick(baseline.AutoDownloadUpdates, requested.AutoDownloadUpdates, latest.AutoDownloadUpdates),
        AutoInstallUpdates = Pick(baseline.AutoInstallUpdates, requested.AutoInstallUpdates, latest.AutoInstallUpdates),
        UpdateChannel = Pick(baseline.UpdateChannel, requested.UpdateChannel, latest.UpdateChannel),
        ShowFileRelaySettingsPage = Pick(baseline.ShowFileRelaySettingsPage, requested.ShowFileRelaySettingsPage, latest.ShowFileRelaySettingsPage),
        ShowDeviceSharingSettingsPage = Pick(baseline.ShowDeviceSharingSettingsPage, requested.ShowDeviceSharingSettingsPage, latest.ShowDeviceSharingSettingsPage),
        EnableDeviceHandoff = Pick(baseline.EnableDeviceHandoff, requested.EnableDeviceHandoff, latest.EnableDeviceHandoff),
        EnableCrossDeviceClipboard = Pick(baseline.EnableCrossDeviceClipboard, requested.EnableCrossDeviceClipboard, latest.EnableCrossDeviceClipboard),
        EnableNearbySharing = Pick(baseline.EnableNearbySharing, requested.EnableNearbySharing, latest.EnableNearbySharing),
        EnableInternetSharing = Pick(baseline.EnableInternetSharing, requested.EnableInternetSharing, latest.EnableInternetSharing),
        DefaultClipboardSyncMode = Pick(baseline.DefaultClipboardSyncMode, requested.DefaultClipboardSyncMode, latest.DefaultClipboardSyncMode),
    };

    private static IslandAppearanceSettings MergeIsland(IslandAppearanceSettings baseline, IslandAppearanceSettings requested, IslandAppearanceSettings latest) => latest with
    {
        MaterialStyle = Pick(baseline.MaterialStyle, requested.MaterialStyle, latest.MaterialStyle),
        LiquidGlassBlur = Pick(baseline.LiquidGlassBlur, requested.LiquidGlassBlur, latest.LiquidGlassBlur),
        LiquidGlassRefraction = Pick(baseline.LiquidGlassRefraction, requested.LiquidGlassRefraction, latest.LiquidGlassRefraction),
        LiquidGlassRefractionWidth = Pick(baseline.LiquidGlassRefractionWidth, requested.LiquidGlassRefractionWidth, latest.LiquidGlassRefractionWidth),
        LiquidGlassDispersion = Pick(baseline.LiquidGlassDispersion, requested.LiquidGlassDispersion, latest.LiquidGlassDispersion),
        LiquidGlassDarkOverlay = Pick(baseline.LiquidGlassDarkOverlay, requested.LiquidGlassDarkOverlay, latest.LiquidGlassDarkOverlay),
        GlassTint = Pick(baseline.GlassTint, requested.GlassTint, latest.GlassTint),
        LiquidGlassRefreshRate = Pick(baseline.LiquidGlassRefreshRate, requested.LiquidGlassRefreshRate, latest.LiquidGlassRefreshRate),
        Theme = Pick(baseline.Theme, requested.Theme, latest.Theme),
        Resident = Pick(baseline.Resident, requested.Resident, latest.Resident),
        IdleDisplay = Pick(baseline.IdleDisplay, requested.IdleDisplay, latest.IdleDisplay),
        ForceShowOverFullscreen = Pick(baseline.ForceShowOverFullscreen, requested.ForceShowOverFullscreen, latest.ForceShowOverFullscreen),
        HideWhileMusicWindowVisible = Pick(baseline.HideWhileMusicWindowVisible, requested.HideWhileMusicWindowVisible, latest.HideWhileMusicWindowVisible),
        HideDelayMilliseconds = Pick(baseline.HideDelayMilliseconds, requested.HideDelayMilliseconds, latest.HideDelayMilliseconds),
        CompactScale = Pick(baseline.CompactScale, requested.CompactScale, latest.CompactScale),
        ExpandedScale = Pick(baseline.ExpandedScale, requested.ExpandedScale, latest.ExpandedScale),
        FloatingVertical = !Pick(baseline.TaskbarLeft, requested.TaskbarLeft, latest.TaskbarLeft) &&
            Pick(baseline.FloatingVertical, requested.FloatingVertical, latest.FloatingVertical),
        ShowVerticalTaskbarLyrics = Pick(baseline.ShowVerticalTaskbarLyrics, requested.ShowVerticalTaskbarLyrics, latest.ShowVerticalTaskbarLyrics),
        CenterOnLeftAlignedTaskbar = Pick(baseline.CenterOnLeftAlignedTaskbar, requested.CenterOnLeftAlignedTaskbar, latest.CenterOnLeftAlignedTaskbar),
        TaskbarLeft = Pick(baseline.TaskbarLeft, requested.TaskbarLeft, latest.TaskbarLeft),
        RightClickHoldToMove = Pick(baseline.RightClickHoldToMove, requested.RightClickHoldToMove, latest.RightClickHoldToMove),
    };

    private static LyricsSettings MergeLyrics(LyricsSettings baseline, LyricsSettings requested, LyricsSettings latest) => latest with
    {
        CacheMaximumBytes = Pick(baseline.CacheMaximumBytes, requested.CacheMaximumBytes, latest.CacheMaximumBytes),
        AiTranslationEnabled = Pick(baseline.AiTranslationEnabled, requested.AiTranslationEnabled, latest.AiTranslationEnabled),
        TranslationSource = Pick(baseline.TranslationSource, requested.TranslationSource, latest.TranslationSource),
        LocalTranslationProfile = Pick(baseline.LocalTranslationProfile, requested.LocalTranslationProfile, latest.LocalTranslationProfile),
        CloudTranslationProfile = Pick(baseline.CloudTranslationProfile, requested.CloudTranslationProfile, latest.CloudTranslationProfile),
        AiLyricsGpuAccelerationEnabled = Pick(baseline.AiLyricsGpuAccelerationEnabled, requested.AiLyricsGpuAccelerationEnabled, latest.AiLyricsGpuAccelerationEnabled),
        AiLyricsGpuBackend = Pick(baseline.AiLyricsGpuBackend, requested.AiLyricsGpuBackend, latest.AiLyricsGpuBackend),
        AiModelId = Pick(baseline.AiModelId, requested.AiModelId, latest.AiModelId),
        GlowMode = Pick(baseline.GlowMode, requested.GlowMode, latest.GlowMode),
        SimplifiedGlow = Pick(baseline.SimplifiedGlow, requested.SimplifiedGlow, latest.SimplifiedGlow),
        FontSize = Pick(baseline.FontSize, requested.FontSize, latest.FontSize),
        Enabled = Pick(baseline.Enabled, requested.Enabled, latest.Enabled),
        Mode = Pick(baseline.Mode, requested.Mode, latest.Mode),
        Provider = Pick(baseline.Provider, requested.Provider, latest.Provider),
        BackupProvider = Pick(baseline.BackupProvider, requested.BackupProvider, latest.BackupProvider),
        SearchRemainingProviders = Pick(baseline.SearchRemainingProviders, requested.SearchRemainingProviders, latest.SearchRemainingProviders),
        ShowMusicWindowNextLyric = Pick(baseline.ShowMusicWindowNextLyric, requested.ShowMusicWindowNextLyric, latest.ShowMusicWindowNextLyric),
        SecondaryLyrics = Pick(baseline.SecondaryLyrics, requested.SecondaryLyrics, latest.SecondaryLyrics),
        ShowMusicWindowTranslation = Pick(baseline.ShowMusicWindowTranslation, requested.ShowMusicWindowTranslation, latest.ShowMusicWindowTranslation),
        ShowAiLyricsLabel = Pick(baseline.ShowAiLyricsLabel, requested.ShowAiLyricsLabel, latest.ShowAiLyricsLabel),
        WordSyncedHighlighting = Pick(baseline.WordSyncedHighlighting, requested.WordSyncedHighlighting, latest.WordSyncedHighlighting),
        DelayMilliseconds = Pick(baseline.DelayMilliseconds, requested.DelayMilliseconds, latest.DelayMilliseconds),
        Scrolling = Pick(baseline.Scrolling, requested.Scrolling, latest.Scrolling),
        ScrollingMaxWidth = Pick(baseline.ScrollingMaxWidth, requested.ScrollingMaxWidth, latest.ScrollingMaxWidth),
        UnlimitedScrollingWidth = Pick(baseline.UnlimitedScrollingWidth, requested.UnlimitedScrollingWidth, latest.UnlimitedScrollingWidth),
        LocalLrcDirectory = Pick(baseline.LocalLrcDirectory, requested.LocalLrcDirectory, latest.LocalLrcDirectory),
    };

    private static T Pick<T>(T baseline, T requested, T latest) =>
        EqualityComparer<T>.Default.Equals(baseline, requested) ? latest : requested;
}
