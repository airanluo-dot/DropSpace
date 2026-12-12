using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace DropSpace.Core.Lyrics;

/// <summary>Strictly validates model output; timestamps and original text never come from the model.</summary>
public static class LyricsTranslationOutput
{
    public const int MaximumOutputBytes = 65_536;

    public static string SourceVersion(LyricsDocument document) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { version = "beta16-source-fingerprint-v1",
            source = LyricsLanguagePolicy.SourceIdentity(document), original = LyricsLanguagePolicy.OriginalRevision(document) })));

    public static string LineIdentity(LyricsDocument document, int index) => LineIdentity(SourceVersion(document), document.Lines[index], index);
    public static string LineIdentity(string sourceVersion, LyricsLine line, int index) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { source = sourceVersion, occurrence = index, line.Start, line.End, line.Text })));

    /// <summary>Reconcile a frozen AI result against the current provider document. Text,
    /// timestamps and repeated occurrence positions must all still refer to the same row.</summary>
    public static LyricsDocument Reconcile(LyricsDocument current, LyricsDocument requestSource,
        LyricsDocument generated, string targetLanguage) =>
        new ProgressReconciler(requestSource, targetLanguage).Apply(current, generated);

    /// <summary>One ordered stream of partial results on the UI dispatcher. A final
    /// publication always uses Reconcile for an independent, complete pass.</summary>
    public sealed class ProgressReconciler(LyricsDocument requestSource, string targetLanguage)
    {
        private readonly string _sourceVersion = SourceVersion(requestSource);
        private sealed record Snapshot(LyricsDocument Source, LyricsDocument Prepared,
            LyricsDocument Generated, LyricsDocument Display);
        private Snapshot? _previous;

        public LyricsDocument Apply(LyricsDocument current, LyricsDocument generated)
        {
            if (generated.Lines.Count != requestSource.Lines.Count ||
                SourceVersion(current) != _sourceVersion || SourceVersion(generated) != _sourceVersion ||
                LyricsLanguagePolicy.TranslationRevision(current) != LyricsLanguagePolicy.TranslationRevision(requestSource))
            {
                _previous = null;
                return LyricsLanguagePolicy.RemoveIneligibleLocalTranslations(current, targetLanguage);
            }

            var previous = ReferenceEquals(_previous?.Source, current) ? _previous : null;
            var prepared = previous?.Prepared ?? LyricsLanguagePolicy.MarkTranslationStates(
                LyricsLanguagePolicy.IdentifyProviderTranslations(current), targetLanguage);
            if (!LyricsLanguagePolicy.CanTranslate(prepared, targetLanguage))
            {
                _previous = null;
                return LyricsLanguagePolicy.RemoveIneligibleLocalTranslations(prepared, targetLanguage);
            }
            var lines = prepared.Lines.ToArray();
            var segments = LyricsLanguagePolicy.EligibleSegments(prepared, targetLanguage);
            for (var id = 0; id < lines.Length; id++)
            {
                // A seek can change the delivery order. Reuse a verified row only at
                // its original occurrence, with the same immutable input and output.
                if (id >= requestSource.Lines.Count) continue;
                if (previous is not null && ReferenceEquals(previous.Generated.Lines[id], generated.Lines[id]))
                {
                    lines[id] = previous.Display.Lines[id];
                    continue;
                }
                var line = lines[id]; var before = requestSource.Lines[id]; var output = generated.Lines[id];
                if (line.Text != before.Text || line.Start != before.Start || line.End != before.End ||
                    line.SourceLanguage != before.SourceLanguage || output.Text != before.Text ||
                    output.Start != before.Start || output.End != before.End) continue;
                if (LyricsLanguagePolicy.HasTargetProviderTranslation(line, targetLanguage)) continue;
                if (segments[id].Length == 0) continue;
                if (output.TranslationOrigin == LyricsTranslationOrigin.LocalAi &&
                    !string.IsNullOrWhiteSpace(output.Secondary) &&
                    LyricsLanguagePolicy.SameSourceLanguage(output.TranslationLanguage, targetLanguage) &&
                    output.LocalAiAdmissionKey == LyricsLanguagePolicy.LocalAiAdmissionKey(prepared, id, targetLanguage, segments[id]))
                    lines[id] = line with { Secondary = output.Secondary, TranslationOrigin = output.TranslationOrigin,
                        TranslationLanguage = output.TranslationLanguage, TranslationLanguageIsExplicit = false,
                        OriginalProviderTranslation = output.OriginalProviderTranslation,
                        LocalAiAdmissionKey = output.LocalAiAdmissionKey, TranslationState = output.TranslationState,
                        TranslationReason = output.TranslationReason };
                else if (output.TranslationState is LyricsLineTranslationState.Failed or LyricsLineTranslationState.Skipped &&
                    line.TranslationOrigin != LyricsTranslationOrigin.LocalAi)
                    lines[id] = line with { TranslationState = output.TranslationState, TranslationReason = output.TranslationReason };
            }
            var display = LyricsLanguagePolicy.WithPresentationLines(prepared, lines);
            _previous = new(current, prepared, generated, display);
            return display;
        }
    }

    // Reject known runtime corruption and leaked prompt fields, not arbitrary lyric punctuation.
    // This is a structural guard; semantic translation quality still requires model evaluation.
    private static bool ContainsProtocolLeak(string text) =>
        text.Contains('\uFFFD') ||
        text.Contains("translateIds:", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("\"translateIds\"", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("[end of text]", StringComparison.Ordinal) ||
        text.Contains("<|im_start|>", StringComparison.Ordinal) ||
        text.Contains("<|im_end|>", StringComparison.Ordinal);

    public static bool IsValidTranslationText(string text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 4096 &&
        !text.Any(character => char.IsControl(character) && character != '\t') && !ContainsProtocolLeak(text);

    public static bool HasUsefulLocalTranslation(LyricsDocument document, string targetLanguage)
    {
        var target = LyricsTranslationPolicy.NormalizeLanguage(targetLanguage);
        return target.Length > 0 && document.Lines.Any(line =>
            line.TranslationOrigin == LyricsTranslationOrigin.LocalAi &&
            !string.IsNullOrWhiteSpace(line.Secondary) &&
            LyricsTranslationPolicy.NormalizeLanguage(line.TranslationLanguage) == target &&
            !string.Equals(line.Text.Trim(), line.Secondary.Trim(), StringComparison.Ordinal));
    }

    public static bool TryApply(string? json, LyricsDocument source, IReadOnlyList<int> lineIndices,
        string targetLanguage, out LyricsDocument result)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(lineIndices);
        source = LyricsLanguagePolicy.IdentifyProviderTranslations(source);
        result = source;
        if (!LyricsLanguagePolicy.CanTranslate(source, targetLanguage)) return false;
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaximumOutputBytes ||
            lineIndices.Count is 0 or > 500 || string.IsNullOrWhiteSpace(targetLanguage)) return false;
        var expected = lineIndices.Count == 1 ? null : new HashSet<int>(lineIndices.Count);
        foreach (var index in lineIndices)
            if (index < 0 || index >= source.Lines.Count || expected?.Add(index) == false) return false;
        if (!TryReadReplacements(json, lineIndices, out var replacements)) return false;
        var lines = source.Lines.ToArray();
        foreach (var replacement in replacements)
        {
            if (LyricsLanguagePolicy.HasTargetProviderTranslation(lines[replacement.Index], targetLanguage)) continue;
            var unchanged = string.Equals(lines[replacement.Index].Text.Trim(), replacement.Text.Trim(), StringComparison.Ordinal);
            if (unchanged && lines[replacement.Index].TranslationOrigin == LyricsTranslationOrigin.Provider) continue;
            lines[replacement.Index] = lines[replacement.Index] with
            {
                OriginalProviderTranslation = lines[replacement.Index].OriginalProviderTranslation ??
                    (lines[replacement.Index].TranslationOrigin == LyricsTranslationOrigin.Provider &&
                        !string.IsNullOrWhiteSpace(lines[replacement.Index].Secondary)
                        ? new LyricsProviderTranslation(lines[replacement.Index].Secondary!,
                            lines[replacement.Index].TranslationLanguage, lines[replacement.Index].TranslationLanguageIsExplicit) : null),
                Secondary = unchanged ? null : replacement.Text,
                TranslationOrigin = unchanged ? LyricsTranslationOrigin.None : LyricsTranslationOrigin.LocalAi,
                TranslationLanguage = unchanged ? null : targetLanguage,
            };
        }
        result = LyricsLanguagePolicy.WithPresentationLines(source, lines);
        return true;
    }

    private static bool TryReadReplacements(string json, IReadOnlyList<int> lineIndices,
        out (int Index, string Text)[] replacements)
    {
        replacements = [];
        try
        {
            using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            if (parsed.RootElement.ValueKind != JsonValueKind.Array || parsed.RootElement.GetArrayLength() != lineIndices.Count) return false;
            replacements = new (int, string)[lineIndices.Count];
            var position = 0;
            foreach (var element in parsed.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) return false;
                int? id = null;
                string? text = null;
                var hasText = false;
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("id") && id is null && property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var value)) id = value;
                    else if (property.NameEquals("text") && !hasText && property.Value.ValueKind == JsonValueKind.String)
                    {
                        text = property.Value.GetString();
                        hasText = true;
                    }
                    else return false;
                }
                if (id != lineIndices[position] || text is null || !IsValidTranslationText(text)) return false;
                replacements[position++] = (id.Value, text);
            }
            return true;
        }
        // JsonDocument defers decoding escaped surrogate pairs in names and
        // values. A malformed cached row must fail validation before any mapping.
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (ArgumentException error) when (error.InnerException is EncoderFallbackException) { return false; }
    }
}
