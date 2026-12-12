using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DropSpace.Core.Models;

namespace DropSpace.Core.Lyrics;

public enum TtmlTimingMode { Automatic, Absolute, ParentRelative }

public static class LyricsParser
{
    public const int MaximumCharacters = 2 * 1024 * 1024;
    public const int CurrentTimingRevision = 2;
    private const int MaximumLines = 10_000;
    private static readonly Regex LineStamp = new(@"\[((?:\d{1,3}:)?\d{1,3}:\d{1,2}(?:[.,]\d{1,3})?)\]", RegexOptions.None, TimeSpan.FromMilliseconds(200));
    private static readonly Regex MetadataStamp = new(@"^\[(?:ti|ar|al|by|offset|re|ve|length|id|la|lr|km|us|au):", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
    private static readonly Regex WordStamp = new(@"<((?:\d{1,3}:)?\d{1,3}:\d{1,2}(?:[.,]\d{1,3})?)>", RegexOptions.None, TimeSpan.FromMilliseconds(200));
    private static readonly Regex YrcHeader = new(@"^\[(\d+),(\d+)\]", RegexOptions.None, TimeSpan.FromMilliseconds(200));
    private static readonly Regex YrcWord = new(@"\((\d+),(\d+),\d+\)", RegexOptions.None, TimeSpan.FromMilliseconds(200));

    public static bool HasCurrentTiming(LyricsDocument document)
    {
        if (document.TimingRevision >= CurrentTimingRevision) return true;
        if (document.TimingRevision != 1) return false;
        if (!document.HasSynchronizedTiming || document.Provider == LyricsProviderKind.Amll) return true;
        // NetEase's old YRC loses the distinction between a hold and a point.
        // A complete ordered Kugou word track can keep its existing offline hit.
        // Older cache entries did not distinguish native KRC from the LRC fallback.
        if (document.Provider != LyricsProviderKind.Kugou) return false;
        foreach (var line in document.Lines)
        {
            if (line.Words.Count == 0 || string.IsNullOrWhiteSpace(line.Words[^1].Text) ||
                string.Concat(line.Words.Select(word => word.Text)).Trim() != line.Text.Trim()) return false;
            var previousEnd = line.Start;
            foreach (var word in line.Words)
            {
                if (word.Start < previousEnd || word.End <= word.Start) return false;
                previousEnd = word.End;
            }
        }
        return true;
    }

    public static LyricsDocument Parse(string text, LyricsProviderKind provider, string? secondary = null, TtmlTimingMode ttmlTiming = TtmlTimingMode.Automatic)
    {
        var ordered = Ordered(ParseSource(text, provider, ttmlTiming, out var synchronized), MaximumLines);
        if (!string.IsNullOrEmpty(secondary))
        {
            var translations = Ordered(ParseSource(secondary, provider, ttmlTiming, out _), int.MaxValue);
            if (translations.Length > 0) ApplyTranslations(ordered, translations);
        }
        return LyricsBodyQualityPolicy.Normalize(LyricsLanguagePolicy.IdentifyProviderTranslations(new LyricsDocument(ordered, provider)
        {
            TimingRevision = CurrentTimingRevision, DeclaresSynchronizedTiming = synchronized,
        }));
    }

    private static List<LyricsLine> ParseSource(string text, LyricsProviderKind provider, TtmlTimingMode timing, out bool synchronized)
    {
        if (text.Length > MaximumCharacters) throw new InvalidDataException("Lyrics exceed the content limit.");
        synchronized = true;
        return text.AsSpan().TrimStart().StartsWith("<") && text.Contains("<tt", StringComparison.OrdinalIgnoreCase)
            ? ParseTtml(text, provider, timing) : ParseTimedText(text, out synchronized);
    }

    private static LyricsLine[] Ordered(List<LyricsLine> lines, int limit)
    {
        // Most providers deliver chronological cues. Only sort on an inversion,
        // retaining stable input order for simultaneous lead and backing lines.
        for (var i = 1; i < lines.Count; i++)
            if (lines[i].Start < lines[i - 1].Start)
                return lines.OrderBy(line => line.Start).Take(limit).ToArray();
        return lines.Count <= limit ? lines.ToArray() : lines.Take(limit).ToArray();
    }

    private static void ApplyTranslations(LyricsLine[] lines, LyricsLine[] translations)
    {
        var indices = AlignTranslations(lines, translations);
        for (var index = 0; index < lines.Length; index++)
        {
            if (indices[index] < 0) continue;
            var line = lines[index];
            var translation = translations[indices[index]];
            lines[index] = line with
            {
                Secondary = translation.Text,
                TranslationOrigin = string.IsNullOrWhiteSpace(translation.Text) ? line.TranslationOrigin : LyricsTranslationOrigin.Provider,
                // External TTML carries the translated text's own primary language.
                // Unlabelled LRC remains unknown until conservative document classification.
                TranslationLanguage = translation.SourceLanguage,
                TranslationLanguageIsExplicit = !string.IsNullOrWhiteSpace(translation.SourceLanguage),
            };
        }
    }

    private static int[] AlignTranslations(LyricsLine[] lines, LyricsLine[] translations)
    {
        var matches = Enumerable.Repeat(-1, lines.Length).ToArray();
        foreach (var group in translations.Select((line, index) => (line, index)).GroupBy(item => item.line.IsBackground))
        {
            var originals = Enumerable.Range(0, lines.Length).Where(i => lines[i].IsBackground == group.Key).ToArray();
            if (originals.Length == 0) continue;
            var cursor = 0;
            foreach (var (translation, index) in group)
            {
                // Prefer the last equal-time original (NetEase may prepend zero-time credits).
                // A backing translation can only attach to a backing vocal, and vice versa.
                long Distance(int original) => Math.Abs((lines[original].Start - translation.Start).Ticks);
                while (cursor + 1 < originals.Length && Distance(originals[cursor + 1]) <= Distance(originals[cursor])) cursor++;
                var original = originals[cursor];
                var distance = Distance(original);
                var previous = matches[original];
                if (distance <= TimeSpan.TicksPerMillisecond * 250 &&
                    (previous < 0 || distance < Math.Abs((lines[original].Start - translations[previous].Start).Ticks)))
                    matches[original] = index;
            }
        }
        return matches;
    }

    private const int MaximumWords = 2_048;
    private const int MaximumOccurrences = 64;

    private static List<LyricsLine> ParseTimedText(string text, out bool synchronized)
    {
        var output = new List<LyricsLine>();
        var plainLines = new List<string>();
        var emptyBoundaries = new List<TimeSpan>();
        Span<TimeSpan> times = stackalloc TimeSpan[MaximumOccurrences];
        double offset = 0;
        var count = 0;
        foreach (var range in text.AsSpan().Split('\n'))
        {
            if (++count > MaximumLines) break;
            var value = text.AsSpan(range).Trim().TrimStart('\uFEFF');
            if (value.IsEmpty)
            {
                // Keep internal section boundaries for an untimed display block.
                // They also prevent language context from crossing a blank verse.
                if (output.Count == 0 && plainLines.Count > 0) plainLines.Add(string.Empty);
                continue;
            }
            if (value[0] != '[')
            {
                if (output.Count == 0) plainLines.Add(value.ToString());
                continue;
            }
            if (value.StartsWith("[offset:", StringComparison.OrdinalIgnoreCase) && value[^1] == ']')
            {
                if (double.TryParse(value[8..^1], CultureInfo.InvariantCulture, out var milliseconds) && double.IsFinite(milliseconds))
                    offset = Math.Clamp(milliseconds, -30_000, 30_000);
                continue;
            }
            var yrc = YrcHeader.EnumerateMatches(value);
            if (yrc.MoveNext())
            {
                ParseYrcLine(value, yrc.Current.Length, output);
                continue;
            }

            var occurrences = 0;
            var contentStart = 0;
            foreach (var stamp in LineStamp.EnumerateMatches(value))
            {
                if (occurrences == 0 && stamp.Index != 0) break;
                if (occurrences < times.Length)
                    times[occurrences++] = Timestamp(value.Slice(stamp.Index + 1, stamp.Length - 2));
                // Extra stamps are omitted from playback, but never shown as lyrics.
                contentStart = stamp.Index + stamp.Length;
            }
            if (occurrences == 0)
            {
                if (output.Count == 0 && !MetadataStamp.IsMatch(value)) plainLines.Add(value.ToString());
                continue;
            }

            var plain = ParseLrcWords(value[contentStart..], times[0], out var lineEnd, out var words);
            if (plain.Length == 0)
            {
                emptyBoundaries.AddRange(times[..occurrences]);
                continue;
            }
            foreach (var start in times[..occurrences])
            {
                // Repeated LRC rows share the authored word intervals and optional end marker.
                var shift = start - times[0];
                IReadOnlyList<LyricsWord> occurrence = words;
                if (shift != TimeSpan.Zero && words.Count > 0)
                {
                    var shifted = new LyricsWord[words.Count];
                    for (var i = 0; i < shifted.Length; i++)
                    {
                        var word = words[i];
                        shifted[i] = word with
                        {
                            Start = word.Start + shift,
                            End = word.End == TimeSpan.MaxValue ? word.End : word.End + shift,
                        };
                    }
                    occurrence = shifted;
                }
                output.Add(new(start, lineEnd + shift, plain, null, occurrence));
            }
            if (output.Count >= MaximumLines) break;
        }
        synchronized = output.Count > 0;
        if (!synchronized)
        {
            if (plainLines.Count > 0)
                output.Add(new(TimeSpan.Zero, TimeSpan.FromHours(24), string.Join(Environment.NewLine, plainLines).TrimEnd(), null, []));
            return output;
        }

        ResolveLineEnds(output, emptyBoundaries, TimeSpan.FromMilliseconds(offset));
        return output;
    }

    private static void ParseYrcLine(ReadOnlySpan<char> value, int header, List<LyricsLine> output)
    {
        var timing = value[1..(header - 1)];
        var separator = timing.IndexOf(',');
        var duration = Milliseconds(timing[(separator + 1)..]);
        if (duration <= TimeSpan.Zero) return;
        var lineStart = Milliseconds(timing[..separator]);
        var stamps = YrcWord.EnumerateMatches(value);
        if (!stamps.MoveNext()) return;
        var words = new List<LyricsWord>();
        var text = new StringBuilder();
        do
        {
            var stamp = stamps.Current;
            var parts = value.Slice(stamp.Index + 1, stamp.Length - 2);
            var first = parts.IndexOf(',');
            var start = Milliseconds(parts[..first]);
            var end = start + Milliseconds(parts[(first + 1)..parts.LastIndexOf(',')]);
            var next = stamps.MoveNext();
            var word = value[(stamp.Index + stamp.Length)..(next ? stamps.Current.Index : value.Length)];
            text.Append(word);
            words.Add(new(word.ToString(), start, end));
            if (!next) break;
        } while (words.Count < MaximumWords);
        output.Add(new(lineStart, lineStart + duration, text.ToString(), null, words));
    }

    private static string ParseLrcWords(ReadOnlySpan<char> content, TimeSpan firstLineStart, out TimeSpan lineEnd,
        out IReadOnlyList<LyricsWord> words)
    {
        lineEnd = firstLineStart;
        var stamps = WordStamp.EnumerateMatches(content);
        if (!stamps.MoveNext())
        {
            words = [];
            return content.Trim().ToString();
        }

        var timed = new List<LyricsWord>();
        words = timed;
        var leading = content[..stamps.Current.Index];
        var plain = new StringBuilder().Append(leading);
        var start = Timestamp(content.Slice(stamps.Current.Index + 1, stamps.Current.Length - 2));
        if (!leading.IsWhiteSpace() && start >= firstLineStart)
            timed.Add(new(leading.ToString(), firstLineStart, start));
        while (true)
        {
            var stamp = stamps.Current;
            var next = stamps.MoveNext();
            var word = content[(stamp.Index + stamp.Length)..(next ? stamps.Current.Index : content.Length)];
            // Keep all visible text even after reaching the word timing limit.
            plain.Append(word);
            if (timed.Count < MaximumWords)
            {
                if (!next && word.IsWhiteSpace())
                {
                    if (start > firstLineStart) lineEnd = start;
                }
                else
                {
                    var end = next ? Timestamp(content.Slice(stamps.Current.Index + 1, stamps.Current.Length - 2)) : TimeSpan.MaxValue;
                    timed.Add(new(word.ToString(), start, end));
                    start = end;
                }
            }
            if (!next) break;
        }
        return plain.ToString().Trim();
    }

    private static void ResolveLineEnds(List<LyricsLine> lines, List<TimeSpan> emptyBoundaries, TimeSpan advance)
    {
        // LRC omits row ends. Blank timestamped cues mark rests. Explicit YRC intervals are independent.
        var boundaries = lines.Exists(line => line.End == line.Start)
            ? lines.Select(line => line.Start).Concat(emptyBoundaries).Distinct().Order().ToArray() : [];
        var keep = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var end = line.End;
            if (end == line.Start)
            {
                var next = Array.BinarySearch(boundaries, line.Start) + 1;
                end = next < boundaries.Length ? boundaries[next] : line.Start + TimeSpan.FromSeconds(5);
            }
            // Resolve missing word/line ends before clipping at zero so cues that
            // have already finished cannot reappear when a positive offset advances them.
            if (end <= advance) continue;
            var words = ClipWords(line.Words, end, advance);
            if (advance != TimeSpan.Zero || end != line.End || !ReferenceEquals(words, line.Words))
                line = line with { Start = Shift(line.Start, advance), End = Shift(end, advance), Words = words };
            lines[keep++] = line;
        }
        lines.RemoveRange(keep, lines.Count - keep);
    }

    private static TimeSpan Shift(TimeSpan time, TimeSpan advance) => time > advance ? time - advance : TimeSpan.Zero;

    private static IReadOnlyList<LyricsWord> ClipWords(IReadOnlyList<LyricsWord> words, TimeSpan end, TimeSpan advance)
    {
        List<LyricsWord>? clipped = null;
        for (var index = 0; index < words.Count; index++)
        {
            var word = words[index];
            // Punctuation can be a point at a word boundary, not a dropped word.
            var wordEnd = word.End > end ? end : word.End;
            var keep = wordEnd > word.Start && wordEnd > advance ||
                wordEnd == word.Start && word.Start >= advance;
            var unchanged = keep && advance == TimeSpan.Zero && wordEnd == word.End && word.Start >= TimeSpan.Zero;
            if (clipped is null)
            {
                if (unchanged) continue;
                clipped = new List<LyricsWord>(words.Count);
                for (var i = 0; i < index; i++) clipped.Add(words[i]);
            }
            if (keep) clipped.Add(unchanged ? word : word with { Start = Shift(word.Start, advance), End = Shift(wordEnd, advance) });
        }
        return clipped ?? words;
    }

    private static List<LyricsLine> ParseTtml(string text, LyricsProviderKind provider, TtmlTimingMode timingMode)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumCharacters,
        };
        // XmlReaderSettings has no portable maximum-depth switch. Scan the bounded
        // document once before materializing it so a hostile deeply nested TTML file
        // cannot drive the recursive node reader or XML DOM into stack exhaustion.
        using (var depthReader = XmlReader.Create(new StringReader(text), settings))
        {
            while (depthReader.Read())
            {
                if (depthReader.Depth > 64)
                {
                    throw new InvalidDataException("Lyrics XML nesting exceeds the supported depth.");
                }
            }
        }

        using var reader = XmlReader.Create(new StringReader(text), settings);
        var document = XDocument.Load(reader);
        // AMLL/Apple lyric documents use media-absolute word stamps. Standard
        // TTML offset expressions are relative to their parent's time container.
        // Callers can state the dialect explicitly; never infer it from numeric ordering.
        var absolute = timingMode == TtmlTimingMode.Absolute ||
            (timingMode == TtmlTimingMode.Automatic && (provider == LyricsProviderKind.Amll ||
            document.Root?.Attributes().Any(attribute => attribute.IsNamespaceDeclaration &&
                (attribute.Value.Contains("itunes.apple.com", StringComparison.OrdinalIgnoreCase) ||
                 attribute.Value == "http://music.apple.com/lyric-ttml-internal")) == true));
        var paragraphs = new List<(XElement Element, TimeSpan ParentStart, TimeSpan Start)>();
        foreach (var paragraph in document.Descendants())
        {
            if (paragraph.Name.LocalName != "p") continue;
            var parentStart = TimeSpan.Zero;
            if (!absolute)
                for (var parent = paragraph.Parent; parent is not null; parent = parent.Parent)
                    if (parent.Attribute("begin") is { } begin) parentStart += Timestamp(begin.Value);
            var start = paragraph.Attribute("begin") is { } stamp ? parentStart + Timestamp(stamp.Value) : parentStart;
            paragraphs.Add((paragraph, parentStart, start));
            if (paragraphs.Count == MaximumLines) break;
        }
        TimeSpan[]? starts = null;
        var output = new List<LyricsLine>(paragraphs.Count);
        foreach (var (paragraph, parentStart, start) in paragraphs)
        {
            if (output.Count >= MaximumLines) break;
            // Only an unspecified, inferred end yields to the next paragraph. A declared
            // parallel interval remains active when a shorter answering voice ends.
            TimeSpan? inferredEnd = null;
            if (paragraph.Attribute("end") is null && paragraph.Attribute("dur") is null)
            {
                starts ??= paragraphs.Select(row => row.Start).Distinct().Order().ToArray();
                var next = Array.BinarySearch(starts, start) + 1;
                inferredEnd = start + TimeSpan.FromSeconds(5);
                if (next < starts.Length && starts[next] < inferredEnd) inferredEnd = starts[next];
            }
            var end = ResolveNestedEnd(paragraph, start, parentStart, TimeSpan.MaxValue, absolute);
            if (end > start)
                ReadTtmlLine(paragraph, start, end, absolute, HasBackgroundRole(paragraph), output, inferredEnd);
        }
        return output;
    }

    private static bool HasBackgroundRole(XElement element)
    {
        for (var attribute = element.FirstAttribute; attribute is not null; attribute = attribute.NextAttribute)
            if (attribute.Name.LocalName == "role" && attribute.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Contains("x-bg", StringComparer.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static (string? Role, bool RubyText) TtmlAttributes(XElement element)
    {
        string? role = null;
        string? ruby = null;
        for (var attribute = element.FirstAttribute; attribute is not null; attribute = attribute.NextAttribute)
        {
            var key = attribute.Name.LocalName;
            if (key.Equals("role", StringComparison.OrdinalIgnoreCase)) role ??= attribute.Value;
            if (key.Equals("ruby", StringComparison.OrdinalIgnoreCase)) ruby ??= attribute.Value;
        }
        return (role, string.Equals(ruby, "text", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ruby, "textContainer", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class TtmlContent
    {
        internal readonly StringBuilder Primary = new();
        internal readonly List<LyricsWord> Words = [];
        internal StringBuilder? Romanization;
        internal StringBuilder? Translation;
        internal string? Language;

        internal void AddTranslation(XElement element)
        {
            var value = element.Value;
            if (string.IsNullOrWhiteSpace(value)) return;
            var language = ExplicitTranslationLanguage(element);
            // A mixture of declarations, including unlabelled spans, is unknown.
            if (Translation is null) Language = language;
            else if (Language != language) Language = null;
            (Translation ??= new StringBuilder()).Append(value);
        }
    }

    private static void ReadTtmlLine(XElement element, TimeSpan start, TimeSpan end, bool absolute,
        bool background, List<LyricsLine> output, TimeSpan? inferredEnd = null)
    {
        var content = new TtmlContent();
        foreach (var node in element.Nodes())
            ReadTtmlNode(node, start, end, content, absolute, output);
        var words = content.Words;
        var text = content.Primary.ToString().Trim();
        if (text.Length == 0 || output.Count >= MaximumLines) return;
        if (end == TimeSpan.MaxValue)
        {
            // A paragraph can omit its end while its words supply the actual endpoint.
            // Only unbounded text/words need the normal next-line or final-row fallback.
            var fallback = inferredEnd ?? start + TimeSpan.FromSeconds(5);
            end = words.Count == 0 ? fallback : TimeSpan.Zero;
            for (var i = 0; i < words.Count; i++)
            {
                var word = words[i];
                if (word.End == TimeSpan.MaxValue)
                    words[i] = word = word with { End = fallback > word.Start ? fallback : word.Start + TimeSpan.FromSeconds(5) };
                if (word.End > end) end = word.End;
            }
        }
        var secondary = (content.Translation ?? content.Romanization)?.ToString().Trim();
        output.Add(new(start, end, text, string.IsNullOrEmpty(secondary) ? null : secondary, words)
        {
            IsBackground = background,
            SourceLanguage = ExplicitSourceLanguage(element),
            TranslationOrigin = content.Translation is null ? LyricsTranslationOrigin.None : LyricsTranslationOrigin.Provider,
            TranslationLanguage = content.Language,
            TranslationLanguageIsExplicit = !string.IsNullOrWhiteSpace(content.Language),
        });
    }

    private static void ReadTtmlNode(XNode node, TimeSpan parentStart, TimeSpan parentEnd, TtmlContent content,
        bool absolute, List<LyricsLine> output)
    {
        var primary = content.Primary;
        if (node is XText literal) { primary.Append(literal.Value); return; }
        if (node is not XElement element) return;
        if (element.Name.LocalName.Equals("br", StringComparison.OrdinalIgnoreCase))
        {
            primary.AppendLine();
            return;
        }
        var (role, rubyText) = TtmlAttributes(element);
        if (rubyText) return;
        var background = false;
        if (!string.IsNullOrEmpty(role))
        {
            var roles = role.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (roles.Any(IsRomanizationRole))
            {
                (content.Romanization ??= new StringBuilder()).Append(element.Value);
                return;
            }
            if (roles.Any(IsTranslationRole))
            {
                content.AddTranslation(element);
                return;
            }
            background = roles.Contains("x-bg", StringComparer.OrdinalIgnoreCase);
        }

        var start = ResolveNestedTime(element.Attribute("begin")?.Value, parentStart, absolute);
        var end = ResolveNestedEnd(element, start, parentStart, parentEnd, absolute);
        if (background)
        {
            if (end > start) ReadTtmlLine(element, start, end, absolute, true, output);
            return;
        }
        if (start < parentStart) start = parentStart;
        if (end > parentEnd) end = parentEnd;
        var words = content.Words;
        var previousWordCount = words.Count;
        var textStart = primary.Length;
        foreach (var child in element.Nodes()) ReadTtmlNode(child, start, end, content, absolute, output);
        // A timed span may contain ruby or translation markup. Use its visible text
        // if it has no finer timed children, retaining the original text positions.
        if (element.Attribute("begin") is not null && end > start && previousWordCount == words.Count && primary.Length > textStart)
        {
            var word = primary.ToString(textStart, primary.Length - textStart).Trim();
            if (word.Length > 0) words.Add(new(word, start, end));
        }
    }

    private static bool IsTranslationRole(string value)
    {
        var normalized = value.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);
        return normalized.Contains("translation", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRomanizationRole(string value)
    {
        var normalized = value.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);
        return normalized.Equals("xroman", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("transliteration", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("romanization", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("pinyin", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExplicitSourceLanguage(XElement paragraph)
    {
        string? source = null;
        // Walk parents only until the paragraph and nearest declaration have
        // both been reached. Never infer a source language from a secondary voice.
        foreach (var node in paragraph.DescendantNodes())
        {
            if (node is not XText text || !ContainsLetter(text.Value)) continue;
            var within = true;
            var secondary = false;
            string? declaration = null;
            for (var parent = text.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent == paragraph) within = false;
                if (within)
                {
                    var (role, rubyText) = TtmlAttributes(parent);
                    if (rubyText || HasBackgroundRole(parent) || role is not null &&
                        role.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                            .Any(value => IsTranslationRole(value) || IsRomanizationRole(value)))
                    {
                        secondary = true;
                        break;
                    }
                }
                declaration ??= parent.Attribute(XNamespace.Xml + "lang")?.Value;
                if (!within && declaration is not null) break;
            }
            if (secondary) continue;
            var language = LyricsTranslationPolicy.NormalizeLanguage(declaration);
            if (language.Length == 0) return null;
            source = source is null || source == language ? language : "mul";
        }
        return source;

        static bool ContainsLetter(string value)
        {
            foreach (var character in value)
                if (char.IsLetter(character)) return true;
            return false;
        }
    }

    private static string? ExplicitTranslationLanguage(XElement translation)
    {
        string? language = null;
        foreach (var node in translation.DescendantNodes())
        {
            if (node is not XText text || string.IsNullOrWhiteSpace(text.Value)) continue;
            string? declared = null;
            for (var current = text.Parent; current is not null; current = current.Parent)
            {
                if (current.Attribute(XNamespace.Xml + "lang") is { } attribute)
                {
                    declared = attribute.Value;
                    break;
                }
                // A language on the source paragraph/document does not identify an
                // unlabelled translation. Only declarations within its span count.
                if (current == translation) break;
            }
            var normalized = LyricsTranslationPolicy.NormalizeLanguage(declared);
            if (normalized.Length == 0 || (language is not null && language != normalized)) return null;
            language = normalized;
        }
        return language;
    }

    private static TimeSpan ResolveNestedTime(string? value, TimeSpan parentStart, bool absolute)
    {
        if (string.IsNullOrWhiteSpace(value)) return parentStart;
        var parsed = Timestamp(value);
        return absolute ? parsed : parentStart + parsed;
    }

    private static TimeSpan ResolveNestedEnd(XElement element, TimeSpan start, TimeSpan parentStart, TimeSpan parentEnd, bool absolute)
    {
        // Relative begin/end share their parent's origin. Only dur is relative to
        // the child start. When both specify an endpoint the earlier one applies.
        var resolved = element.Attribute("end") is { } end ? ResolveNestedTime(end.Value, parentStart, absolute) : parentEnd;
        if (element.Attribute("dur") is { } duration)
        {
            var durationEnd = start + Timestamp(duration.Value);
            if (durationEnd < resolved) resolved = durationEnd;
        }
        return resolved > start ? resolved : start;
    }

    private static TimeSpan Milliseconds(ReadOnlySpan<char> value) => double.TryParse(value, CultureInfo.InvariantCulture, out var result) && double.IsFinite(result)
        ? TimeSpan.FromMilliseconds(Math.Clamp(result, 0, 86_400_000)) : TimeSpan.Zero;

    private static TimeSpan Timestamp(ReadOnlySpan<char> value)
    {
        value = value.Trim();
        if (value.Contains(',')) value = value.ToString().Replace(',', '.');
        if (value.EndsWith("ms", StringComparison.OrdinalIgnoreCase)) return Milliseconds(value[..^2]);
        if (value.EndsWith("s", StringComparison.OrdinalIgnoreCase)) return double.TryParse(value[..^1], CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) ? TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 86_400)) : TimeSpan.Zero;
        if (value.EndsWith("min", StringComparison.OrdinalIgnoreCase) && double.TryParse(value[..^3], CultureInfo.InvariantCulture, out var minutes) && double.IsFinite(minutes))
            return TimeSpan.FromSeconds(Math.Clamp(minutes * 60, 0, 86_400));
        double total = 0;
        var count = 0;
        foreach (var component in value.Split(':'))
        {
            if (!double.TryParse(value[component], CultureInfo.InvariantCulture, out var part) || !double.IsFinite(part) || part < 0)
                return TimeSpan.Zero;
            total = total * 60 + part;
            if (++count == 3) break;
        }
        return TimeSpan.FromSeconds(Math.Clamp(total, 0, 86_400));
    }
}
