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
