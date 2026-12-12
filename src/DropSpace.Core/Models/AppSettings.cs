using DropSpace.Core.Actions;
using DropSpace.Core.Updates;
using DropSpace.Core.Transfer;

namespace DropSpace.Core.Models;

public enum ThemePreference
{
    System,
    Light,
    Dark,
}

public enum IslandContentPriority
{
    Music,
    TemporarySpace,
}

public enum AppLanguagePreference
{
    // Persisted values 0, 1, and 2 are retained for existing settings.
    System = 0,
    English = 1,
    SimplifiedChinese = 2,
    TraditionalChinese = 3,
    Japanese = 4,
    Korean = 5,
    German = 6,
    French = 7,
    Spanish = 8,
    BrazilianPortuguese = 9,
    Russian = 10,
}

// Lyrics always has exactly these two targets, independently of interface languages.
public enum LyricsTranslationTarget
{
    English = 0,
    SimplifiedChinese = 1,
}

public enum CloseBehavior
{
    HideToTray,
    Exit,
}

public enum OverlayMotionPreference
{
    System,
    Full,
    Reduced,
}

public enum OverlayMonitorPreference
{
    Automatic,
    Primary,
}

public enum FileDragWakeMode
{
    SmartExperimental,
    ClassicTopEdge,
    Disabled,
}

public enum OverlayPlacementMode
{
    Automatic,
    Custom,
}

public sealed record OverlayCustomPlacement(double X, double Y);

public sealed record OverlayMonitorPlacement(
    OverlayPlacementMode Mode,
    double X,
    double Y)
{
    public OverlayCustomPlacement CustomCoordinates => new(X, Y);
}

public sealed record AppSettings
{
    public const int CurrentVersion = SettingsValidationPolicy.CurrentVersion;

    public int Version { get; init; } = CurrentVersion;

    public IslandActivitySettings IslandActivity { get; init; } = new();
    public LyricsSettings Lyrics { get; init; } = new();
    public IslandAppearanceSettings IslandAppearance { get; init; } = new();
    public IslandContentPriority IslandContentPriority { get; init; } = IslandContentPriority.Music;
    public SystemActivitySettings SystemActivities { get; init; } = new();
    public WidgetSettings Widgets { get; init; } = new();
    // Keep the manual value when switching modes. Existing settings without
    // the new field continue using their original connection ceiling.
    public bool AutomaticDownloadConnections { get; init; }
    public int MaxDownloadConnections { get; init; } = 64;
    public int MaxConcurrentDownloads { get; init; } = 2;
    public long DownloadSpeedLimitBytesPerSecond { get; init; }
    // Empty in old configurations: the Windows adapter resolves FOLDERID_Downloads at startup.
    public string DefaultDownloadDirectory { get; init; } = string.Empty;
    public RecentFileSettings RecentFiles { get; init; } = new();

    public bool PrivacyChoicesCompleted { get; init; }
    public bool ClipboardPaused { get; init; }

    public bool CaptureImages { get; init; } = true;

    public bool CaptureFiles { get; init; } = true;

    public bool CaptureFolders { get; init; } = true;

    public bool StartWithWindows { get; init; } = true;

    public int RetentionDays { get; init; } = 30;

    public int RetentionItemCount { get; init; } = 1_000;

    public long MaxImageBytes { get; init; } = 25L * 1024 * 1024;

    public long MaxImagePixels { get; init; } = 50_000_000;

    public long MaxClipboardFileBytes { get; init; } = 2L * 1024 * 1024 * 1024;

    public long MaxClipboardFileTotalBytes { get; init; } = 8L * 1024 * 1024 * 1024;

    public int MaxClipboardFileItems { get; init; } = 100;

    public int MaxTextCharacters { get; init; } = 2 * 1024 * 1024;

    public ThemePreference Theme { get; init; } = ThemePreference.System;

    public AppLanguagePreference Language { get; init; } = AppLanguagePreference.System;

    public LyricsTranslationTarget LyricsTranslationTarget { get; init; } = LyricsTranslationTarget.English;
    // Until a target is explicitly selected, use the effective interface language's default.
    public bool LyricsTranslationTargetExplicit { get; init; }

    public CloseBehavior CloseBehavior { get; init; } = CloseBehavior.HideToTray;

    public bool CloseExplanationShown { get; init; }

    public string LaunchPage { get; init; } = "Space";

    public OverlayMotionPreference OverlayMotion { get; init; } = OverlayMotionPreference.System;

    public OverlayMonitorPreference OverlayMonitor { get; init; } = OverlayMonitorPreference.Automatic;

    public FileDragWakeMode FileDragWakeMode { get; init; } = FileDragWakeMode.SmartExperimental;

    // These two fields remain deserializable for the one-time schema 8 migration. They are
    // cleared after migration and are not used as an active source of truth.
    public OverlayPlacementMode OverlayPlacementMode { get; init; } = OverlayPlacementMode.Automatic;

    public Dictionary<string, OverlayCustomPlacement> CustomOverlayPlacements { get; init; } = [];

    public Dictionary<string, OverlayMonitorPlacement> OverlayPlacements { get; init; } = [];

    public QuickActionPreferenceCollection QuickActionPreferences { get; init; } =
        QuickActionPreferencePolicy.CreateAutomaticPreferences();

    public string QuickPanelHotkey { get; init; } = "Win+Shift+Space";
    // Optional global action. Older settings omit it and preserve an unbound default.
    public string MusicWindowHotkey { get; init; } = string.Empty;

    public Dictionary<string, string> KeyboardShortcuts { get; init; } = [];

    public string[] SmartDragExcludedProcesses { get; init; } = [];

    public bool AutoCheckForUpdates { get; init; } = true;

    public bool AutoDownloadUpdates { get; init; } = true;

    public bool AutoInstallUpdates { get; init; }

    public UpdateChannel UpdateChannel { get; init; } = UpdateChannel.Stable;

    public DateTimeOffset? LastUpdateCheckUtc { get; init; }

    public bool ShowFileRelaySettingsPage { get; init; }

    public bool ShowDeviceSharingSettingsPage { get; init; }

    public bool HasEnabledSharing() =>
        EnableDeviceHandoff || EnableCrossDeviceClipboard || EnableNearbySharing || EnableInternetSharing;

    public bool EnableDeviceHandoff { get; init; }

    public bool EnableCrossDeviceClipboard { get; init; }

    public bool EnableNearbySharing { get; init; }

    public bool EnableInternetSharing { get; init; }

    public ClipboardSyncMode DefaultClipboardSyncMode { get; init; } = ClipboardSyncMode.Off;

    public IReadOnlyDictionary<Guid, ClipboardSyncMode> ClipboardPeerModes { get; init; } = new Dictionary<Guid, ClipboardSyncMode>();

    public AppSettings WithSafeUiPreferences() => this with
    {
        Theme = ThemePreference.System,
        IslandAppearance = (IslandAppearance ?? new()) with { Theme = ThemePreference.System },
        IslandContentPriority = IslandContentPriority.Music,
        Language = AppLanguagePreference.System,
        OverlayMotion = OverlayMotionPreference.System,
        OverlayMonitor = OverlayMonitorPreference.Automatic,
        FileDragWakeMode = FileDragWakeMode.SmartExperimental,
        OverlayPlacementMode = OverlayPlacementMode.Automatic,
        CustomOverlayPlacements = [],
        OverlayPlacements = [],
        QuickActionPreferences = QuickActionPreferencePolicy.CreateAutomaticPreferences(),
    };

    public AppSettings Validate()
    {
        if (MaxDownloadConnections is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(MaxDownloadConnections));
        if (MaxConcurrentDownloads is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(MaxConcurrentDownloads));
        if (DownloadSpeedLimitBytesPerSecond is < 0 or > 1_073_741_824) throw new ArgumentOutOfRangeException(nameof(DownloadSpeedLimitBytesPerSecond));
        if (DefaultDownloadDirectory is null || DefaultDownloadDirectory.Length > 32000 ||
            DefaultDownloadDirectory.Length > 0 && (!Path.IsPathFullyQualified(DefaultDownloadDirectory) || DefaultDownloadDirectory.IndexOfAny(Path.GetInvalidPathChars()) >= 0))
            throw new ArgumentException("Invalid default download directory.");
        if (Version is < SettingsValidationPolicy.MinimumVersion or > CurrentVersion)
        {
            throw new InvalidOperationException($"Unsupported settings version: {Version}.");
        }

        if (RetentionDays is < SettingsValidationPolicy.MinimumRetentionDays or > SettingsValidationPolicy.MaximumRetentionDays)
        {
            throw new ArgumentOutOfRangeException(nameof(RetentionDays));
        }

        if (RetentionItemCount is < SettingsValidationPolicy.MinimumRetentionItemCount or > SettingsValidationPolicy.MaximumRetentionItemCount)
        {
            throw new ArgumentOutOfRangeException(nameof(RetentionItemCount));
        }

        if (MaxImageBytes is < SettingsValidationPolicy.MinimumMaxImageBytes or > SettingsValidationPolicy.MaximumMaxImageBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxImageBytes));
        }

        if (MaxImagePixels is < SettingsValidationPolicy.MinimumMaxImagePixels or > SettingsValidationPolicy.MaximumMaxImagePixels)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxImagePixels));
        }

        if (MaxClipboardFileBytes is < SettingsValidationPolicy.MinimumClipboardFileBytes or > SettingsValidationPolicy.MaximumClipboardFileBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxClipboardFileBytes));
        }

        if (MaxClipboardFileTotalBytes is < SettingsValidationPolicy.MinimumClipboardFileTotalBytes or > SettingsValidationPolicy.MaximumClipboardFileTotalBytes ||
            MaxClipboardFileTotalBytes < MaxClipboardFileBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxClipboardFileTotalBytes));
        }

        if (MaxClipboardFileItems is < SettingsValidationPolicy.MinimumClipboardFileItems or > SettingsValidationPolicy.MaximumClipboardFileItems)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxClipboardFileItems));
        }

        if (MaxTextCharacters is < SettingsValidationPolicy.MinimumTextCharacters or > SettingsValidationPolicy.MaximumTextCharacters)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTextCharacters));
        }

        if (!Enum.IsDefined(Theme))
        {
            throw new ArgumentOutOfRangeException(nameof(Theme));
        }

        if (!Enum.IsDefined(Language))
        {
            throw new ArgumentOutOfRangeException(nameof(Language));
        }

        if (!Enum.IsDefined(LyricsTranslationTarget))
        {
            throw new ArgumentOutOfRangeException(nameof(LyricsTranslationTarget));
        }

        if (!Enum.IsDefined(CloseBehavior))
        {
            throw new ArgumentOutOfRangeException(nameof(CloseBehavior));
        }

        if (!Enum.IsDefined(OverlayMotion))
        {
            throw new ArgumentOutOfRangeException(nameof(OverlayMotion));
        }

        if (!Enum.IsDefined(OverlayMonitor))
        {
            throw new ArgumentOutOfRangeException(nameof(OverlayMonitor));
        }

        if (!Enum.IsDefined(FileDragWakeMode))
        {
            throw new ArgumentOutOfRangeException(nameof(FileDragWakeMode));
        }

        if (ClipboardPeerModes is null || ClipboardPeerModes.Count > 128 ||
            ClipboardPeerModes.Any(entry => entry.Key == Guid.Empty || !Enum.IsDefined(entry.Value)))
            throw new ArgumentOutOfRangeException(nameof(ClipboardPeerModes));

        if (!Enum.IsDefined(DefaultClipboardSyncMode))
        {
            throw new ArgumentOutOfRangeException(nameof(DefaultClipboardSyncMode));
        }

        if (!Enum.IsDefined(OverlayPlacementMode))
        {
            throw new ArgumentOutOfRangeException(nameof(OverlayPlacementMode));
        }

        if (CustomOverlayPlacements is null || CustomOverlayPlacements.Count > SettingsValidationPolicy.MaximumCustomPlacements || CustomOverlayPlacements.Any(entry =>
                string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > SettingsValidationPolicy.MaximumPlacementKeyLength ||
                entry.Value is null ||
                !double.IsFinite(entry.Value.X) || !double.IsFinite(entry.Value.Y) ||
                Math.Abs(entry.Value.X) > SettingsValidationPolicy.MaximumPlacementCoordinate || Math.Abs(entry.Value.Y) > SettingsValidationPolicy.MaximumPlacementCoordinate))
        {
            throw new ArgumentOutOfRangeException(nameof(CustomOverlayPlacements));
        }

        if (OverlayPlacements is null || OverlayPlacements.Count > SettingsValidationPolicy.MaximumCustomPlacements || OverlayPlacements.Any(entry =>
                string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > SettingsValidationPolicy.MaximumPlacementKeyLength ||
                entry.Value is null ||
                !Enum.IsDefined(entry.Value.Mode) ||
                !double.IsFinite(entry.Value.X) || !double.IsFinite(entry.Value.Y) ||
                Math.Abs(entry.Value.X) > SettingsValidationPolicy.MaximumPlacementCoordinate || Math.Abs(entry.Value.Y) > SettingsValidationPolicy.MaximumPlacementCoordinate))
        {
            throw new ArgumentOutOfRangeException(nameof(OverlayPlacements));
        }

        if (QuickActionPreferences is null || QuickActionPreferences.Count > Enum.GetValues<QuickActionProfile>().Length ||
            QuickActionPreferences.Any(entry => !Enum.IsDefined(entry.Key) || entry.Value is null))
        {
            throw new ArgumentOutOfRangeException(nameof(QuickActionPreferences));
        }

        foreach (var preference in QuickActionPreferences.Values)
        {
            preference.Validate();
        }

        var normalizedHotkey = KeyboardShortcutPolicy.ValidateAndGetQuickPanel(this);

        if (SmartDragExcludedProcesses is null || SmartDragExcludedProcesses.Length > SettingsValidationPolicy.MaximumSmartDragExcludedProcesses || SmartDragExcludedProcesses.Any(value =>
                string.IsNullOrWhiteSpace(value) || value.Length > SettingsValidationPolicy.MaximumSmartDragProcessLength ||
                value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            throw new ArgumentOutOfRangeException(nameof(SmartDragExcludedProcesses));
        }

        if (!Enum.IsDefined(UpdateChannel))
        {
            throw new ArgumentOutOfRangeException(nameof(UpdateChannel));
        }

        if (LastUpdateCheckUtc is { } lastCheck && lastCheck.Offset != TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(LastUpdateCheckUtc), "Update timestamps must be stored in UTC.");
        }

        var recentFiles = (RecentFiles ?? new RecentFileSettings()).Validate();
        return NativeIslandSettingsPolicy.Normalize(this with
        {
            QuickPanelHotkey = normalizedHotkey,
            MusicWindowHotkey = string.IsNullOrWhiteSpace(MusicWindowHotkey) ? string.Empty : SettingsValidationPolicy.CanonicalizeHotkey(MusicWindowHotkey)!,
            RecentFiles = recentFiles,
            ShowFileRelaySettingsPage = ShowFileRelaySettingsPage || recentFiles.HasEnabledDirectories(),
            ShowDeviceSharingSettingsPage = ShowDeviceSharingSettingsPage || HasEnabledSharing(),
        });
    }

}
