using DropSpace.Core.Media;
using DropSpace.Core.Models;

namespace DropSpace.Core.Lyrics;

public static class LyricsReloadPolicy
{
    public static bool RequiresReload(AppSettings? previous, AppSettings current)
    {
        if (previous is null || previous.LyricsTranslationTarget != current.LyricsTranslationTarget) return true;
        var left = previous.Lyrics;
        var right = current.Lyrics;
        return left.Enabled != right.Enabled || left.Mode != right.Mode || left.Provider != right.Provider ||
            left.BackupProvider != right.BackupProvider || left.SearchRemainingProviders != right.SearchRemainingProviders ||
            left.LocalLrcDirectory != right.LocalLrcDirectory || InferenceChanged(left, right);
    }

    // A null model denotes a CUDA component change. Previous weights can be
    // the effective selection until their same-tier replacement is installed.
    public static bool UsesNativeResource(LyricsSettings settings, string? modelId) =>
        settings.TranslationSource == LyricsTranslationSource.BuiltIn && settings.Enabled && settings.AiTranslationEnabled &&
        (modelId is null ? settings.AiLyricsGpuAccelerationEnabled && settings.AiLyricsGpuBackend != LyricsGpuBackend.Vulkan :
            modelId == settings.AiModelId || modelId == AiLyricsModelCatalog.PreviousFor(settings.AiModelId)?.Id);

    public static bool InferenceChanged(LyricsSettings left, LyricsSettings right)
    {
        if (left.Enabled != right.Enabled || left.AiTranslationEnabled != right.AiTranslationEnabled ||
            left.TranslationSource != right.TranslationSource) return true;
        if (left.TranslationSource != LyricsTranslationSource.BuiltIn)
            return left.ActiveTranslationProfile != right.ActiveTranslationProfile;
        return left.AiModelId != right.AiModelId ||
            left.AiLyricsGpuAccelerationEnabled != right.AiLyricsGpuAccelerationEnabled ||
            left.AiLyricsGpuBackend != right.AiLyricsGpuBackend;
    }
}

/// <summary>One presentation-only source for the first frame after the last
/// visible window was hidden. Never keeps artwork, AI work or a session alive.</summary>
public sealed class LyricsResumePreview
{
    private (LyricsDocument Source, LyricsSettings Settings, LyricsTranslationTarget Target, long Cache)? _saved;

    public void Capture(MediaSessionSnapshot media, LyricsDocument source, AppSettings settings, long cache)
    {
        _saved = null;
        if (!settings.Lyrics.Enabled || !Eligible(media) || !source.HasSynchronizedTiming ||
            source.Lines.Count == 0 || source.Match?.TrackIdentity != media.LyricsCacheIdentity ||
            source.BodyQuality != LyricsBodyQuality.Usable ||
            source.Lines.Any(line => line.TranslationOrigin == LyricsTranslationOrigin.LocalAi)) return;
        _saved = (source, settings.Lyrics, settings.LyricsTranslationTarget, cache);
    }

    public void Clear() => _saved = null;

    public LyricsDocument? Take(MediaSessionSnapshot current, AppSettings settings, long cache)
    {
        var snapshot = _saved;
        _saved = null;
        if (snapshot is not { } saved || cache != saved.Cache || saved.Settings != settings.Lyrics ||
            saved.Target != settings.LyricsTranslationTarget || !Eligible(current) ||
            saved.Source.Match?.TrackIdentity != current.LyricsCacheIdentity) return null;
        return saved.Source;
    }

    private static bool Eligible(MediaSessionSnapshot media) =>
        media.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Paused &&
        !string.IsNullOrWhiteSpace(media.SourceAppUserModelId) && !string.IsNullOrWhiteSpace(media.TrackTitle) &&
        !string.IsNullOrWhiteSpace(media.Artist) && media.Timeline.Duration > TimeSpan.Zero &&
        !media.Timeline.BoundsFromPreviousSnapshot;
}
