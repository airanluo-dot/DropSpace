using DropSpace.Core.Models;
using DropSpace.Core.Policies;

namespace DropSpace.Core.Lyrics;

public enum LyricsTranslationDecision
{
    OriginalOnly,
    UseProvider,
    TranslateLocally,
    UnsupportedLanguage,
}

public static class LyricsTranslationPolicy
{
    /// <summary>A usable original can enter AI admission even when supplemental lookup timed out.
    /// Language, existing translation, user settings and model checks remain in AI admission.</summary>
    public static bool CanOfferLocalFallback(LyricsQueryResult result) =>
        result.Status == LyricsQueryStatus.Found && LyricsBodyQualityPolicy.Classify(result.Document) == LyricsBodyQuality.Usable;

    public static string ResolveTarget(AppLanguagePreference preference, IEnumerable<string?> systemLanguages) =>
        LyricsTranslationTargetPolicy.ToLanguageTag(
            LyricsTranslationTargetPolicy.FromLegacyInterface(preference, systemLanguages.FirstOrDefault()));

    /// <summary>Model capabilities are supplied by the verified model catalog, never inferred from the file size.</summary>
    public static LyricsTranslationDecision Decide(bool enabled, bool hasOriginalLyrics,
        string targetLanguage, string? sourceLanguage, string? providerLanguage, bool hasProviderTranslation,
        IReadOnlySet<string> supportedLanguages)
    {
        ArgumentNullException.ThrowIfNull(supportedLanguages);
        var target = NormalizeLanguage(targetLanguage);
        if (!hasOriginalLyrics || target.Length == 0) return LyricsTranslationDecision.OriginalOnly;
        if (hasProviderTranslation && LyricsLanguagePolicy.SameSourceLanguage(providerLanguage, target))
            return LyricsTranslationDecision.UseProvider;
        if (!enabled) return LyricsTranslationDecision.OriginalOnly;
        var source = NormalizeLanguage(sourceLanguage);
        if (LyricsLanguagePolicy.SameSourceLanguage(source, target)) return LyricsTranslationDecision.OriginalOnly;
        if (!supportedLanguages.Any(language => LyricsLanguagePolicy.SameSourceLanguage(language, target)))
            return LyricsTranslationDecision.UnsupportedLanguage;
        return LyricsTranslationDecision.TranslateLocally;
    }

    // Provider selection must not inherit the local model's 500-line admission cap.
    // Long documents can still have usable provider-authored translations.
    public static bool NeedsProviderTranslation(LyricsDocument document, string targetLanguage)
        => NeedsProviderTranslationLookup(document, targetLanguage);

    public static bool HasMatchingProviderTranslation(LyricsDocument document, string targetLanguage)
    {
        ArgumentNullException.ThrowIfNull(document);
        return LyricsLanguagePolicy.HasTrustedTargetProviderTranslation(document, targetLanguage) ||
            LyricsLanguagePolicy.IsAdmissionCurrent(document, targetLanguage) &&
            document.TranslationAdmission!.Decision == LyricsWholeTrackDecision.ProviderTarget;
    }

    /// <summary>Coverage is a source ranking metric; any valid partial native
    /// translation independently closes the AI/native lookup gate.</summary>
    public static bool HasCompleteTargetCoverage(LyricsDocument document, string targetLanguage) =>
        LyricsLanguagePolicy.IsAdmissionCurrent(document, targetLanguage) &&
        document.TranslationAdmission!.Decision == LyricsWholeTrackDecision.OriginalTarget ||
        HasMatchingProviderTranslation(document, targetLanguage) && document.Lines.Where(line =>
            !LyricsLanguagePolicy.IsCredit(line.Text) && !string.IsNullOrWhiteSpace(line.Text))
            .All(line => LyricsLanguagePolicy.ProviderTranslation(line) is { } translation &&
                LyricsLanguagePolicy.SameSourceLanguage(translation.Language, targetLanguage));

    public static bool NeedsProviderTranslationLookup(LyricsDocument document, string targetLanguage)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (LyricsLanguagePolicy.NormalizeTarget(targetLanguage).Length == 0 ||
            LyricsBodyQualityPolicy.Classify(document) != LyricsBodyQuality.Usable ||
            HasMatchingProviderTranslation(document, targetLanguage)) return false;
        return !LyricsLanguagePolicy.IsAdmissionCurrent(document, targetLanguage) ||
            document.TranslationAdmission!.Decision == LyricsWholeTrackDecision.AllowAi;
    }

    public static string NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return string.Empty;
        // These canonical tags come from the two UI targets on every row.
        if (language is "en" or "zh-Hans" or "zh-Hant") return language;
        var tag = language.Trim().Replace('_', '-').ToLowerInvariant();
        var dash = tag.IndexOf('-');
        return tag switch
        {
            "zh" or "zh-cn" or "zh-sg" or "zh-hans" or "zh-hans-cn" => "zh-Hans",
            "zh-tw" or "zh-hk" or "zh-mo" or "zh-hant" or "zh-hant-tw" => "zh-Hant",
            "" => string.Empty,
            _ => dash >= 0 ? tag[..dash] : tag,
        };
    }
}
