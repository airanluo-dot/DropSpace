using System.Text;
using System.Text.RegularExpressions;

namespace DropSpace.Core.Lyrics;

public static partial class LyricsMatcher
{
    public const string Version = "recording-identity-v8-orthography";
    // Exact title, release and timing only. Do not award the four full-credit points.
    private const double LeadOnlyDuetScore = 6 + 1 + 2;
    private const int MaximumMetadataCharacters = 2_048;
    // These Unicode regex tokens recognize publisher suffixes, not UI strings.
    private static readonly Regex PlayerSuffix = new(@"\s*[-|–]\s*(?:Apple Music|QQ\u97f3\u4e50|\u7f51\u6613\u4e91\u97f3\u4e50|\u9177\u72d7\u97f3\u4e50|Spotify|YouTube)\s*$", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex FeaturedArtistDecoration = new(
        @"(?:\s*(?:\(|\[|（|【)\s*(?:feat(?:uring)?|ft|with)(?:\.\s*|\s+)[^\)\]）】]+(?:\)|\]|）|】)\s*|\s*[-–—:]\s*(?:feat(?:uring)?|ft|with)(?:\.\s*|\s+).+|\s+(?:feat(?:uring)?|ft)(?:\.\s*|\s+).+)$",
        RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex FeaturedArtistNames = new(
        @"\b(?:feat(?:uring)?|ft|with)(?:\.\s*|\s+)([^\)\]）】]+)",
        RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex FeaturedArtistCredit = new(
        @"(?:\(|\[|（|【)\s*(?:feat(?:uring)?|ft|with)(?:\.\s*|\s+)([^\)\]）】]+)(?:\)|\]|）|】)",
        RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex ReleaseDecoration = new(
        @"(?:\s*(?:\(|\[|（|【)\s*(?:(?:\d{4}\s*)?remaster(?:ed)?(?:\s*\d{4})?|explicit|clean|album\s+version|single\s+version|original\s+motion\s+picture\s+soundtrack)(?:\)|\]|）|】)\s*|\s*[-–—:]\s*(?:(?:\d{4}\s*)?remaster(?:ed)?(?:\s*\d{4})?|explicit|clean|album\s+version|single\s+version|original\s+motion\s+picture\s+soundtrack))$",
        RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex DisplayDecoration = new(
        @"(?:\s*[(\[（【]\s*(?<kind>official\s+(?:audio|(?:music\s+)?video))\s*[)\]）】]|\s+[-–—|]\s*(?<kind>official\s+(?:audio|(?:music\s+)?video)))\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex ReleaseEdition = new(
        @"(?:[(\[（【]|\s[-–—:]\s*)\s*(?<kind>explicit|clean|album\s+version|single\s+version)\s*(?:[)\]）】]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    // Publisher descriptions are not part of the sung title. Keep language
    // identity separately so cleaning a search cannot select another language.
    private static readonly Regex SoundtrackDecoration = new(
        @"\s*(?:\(|\[|（|【)\s*[^\)\]）】]*(?:\u4e3b\u9898\u66f2|\u4e3b\u984c\u66f2|\u7247\u5934\u66f2|\u7247\u982d\u66f2|\u7247\u5c3e\u66f2|\u63d2\u66f2|\u63a8\u5e7f\u66f2|\u63a8\u5ee3\u66f2)\s*(?:\)|\]|）|】)\s*$",
        RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex LanguageDecoration = new(
        @"\s*(?:\(|\[|（|【)\s*(\u4e2d\u6587|\u56fd\u8bed|\u570b\u8a9e|\u666e\u901a\u8bdd|\u666e\u901a\u8a71|\u82f1\u8bed|\u82f1\u8a9e|\u82f1\u6587|\u65e5\u8bed|\u65e5\u8a9e|\u65e5\u6587|\u97e9\u8bed|\u97d3\u8a9e|\u97e9\u6587|\u97d3\u6587|\u7ca4\u8bed|\u7cb5\u8a9e)(?:\u7248|\u7248\u672c)\s*(?:\)|\]|）|】)\s*$",
        RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex EnglishLanguageDecoration = new(
        @"(?:\s*[(\[（【]\s*(english|japanese|chinese|mandarin|cantonese|korean)\s+(?:version|ver\.?)\s*[)\]）】]|\s+[-–—]\s*(english|japanese|chinese|mandarin|cantonese|korean)\s+(?:version|ver\.?))\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex BilingualTitle = new(
        @"^([\u3400-\u9fff]{2,})\s+[A-Za-z][A-Za-z0-9 '’,:!?\-]+$",
        RegexOptions.None, TimeSpan.FromMilliseconds(100));
    private static readonly Regex ArtistCreditSeparator = new(
        @"\s*(?:;|；|,|，|、|&|＆)\s*|\s+[/／]\s+|(?<=[^\u0000-\u007F])[/／]|[/／](?=[^\u0000-\u007F])|\s+(?:feat(?:uring)?|ft|with|x)\.?\s+",
        RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    // Some SMTC publishers expose display-ready metadata such as
    // "Artist — Album" in the artist field while leaving AlbumTitle empty.
    // Preserve the original credit, but also expose the leading segment as an
    // alternative candidate. This is a publisher-agnostic recovery rule, not
    // an app identity check.
    private static readonly Regex PublisherMetadataSeparator = new(
        @"\s+(?:—|–|•|·)\s+|[\r\n]+",
        RegexOptions.None, TimeSpan.FromMilliseconds(100));
    private static readonly Regex FastSagaReleaseCredit = new(
        @"(?:\s*[,;&]\s*)?Fast\s*&\s*Furious:\s*The\s+Fast\s+Saga(?=\s*(?:[,;]|$))",
        RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private const string EnglishRecordingKinds = @"live|remix|acoustic|instrumental|karaoke|radio|extended|edit|demo|concert|cover|sped[\s-]*up|slowed";
    private const string ChineseRecordingKinds = "现场|現場|混音|伴奏|翻唱|不插电|不插電";
    private const string RecordingYear = @"(?:19|20)[0-9]{2}";
    private const string EditionSeparator = @"[\s\p{Pd}()\[\]【】]*";
    // Only canonicalize a complete edition suffix. A venue, remixer or other recording
    // credit remains part of the title and must match across catalogues.
    private static readonly Regex RecordingSuffix = new(
        @"(?:[\(\[【–—-]\s*|\s+|(?<=[\u3400-\u9fff])(?=[a-z]|(?:" + ChineseRecordingKinds + @")版))" +
        @"(?:(?<before>" + RecordingYear + @")" + EditionSeparator + @")?(?<kind>" + EnglishRecordingKinds + "|" + ChineseRecordingKinds + @")" +
        @"(?:\s*(?:版本?|ver(?:sion)?\.?))?(?:" + EditionSeparator + @"(?<after>" + RecordingYear + @"))?\s*[\)\]】]*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex DisambiguatingVersionWords = new(
        @"\b(?:" + EnglishRecordingKinds + @")\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var input = WithoutPlayerSuffix(Limit(value).Normalize(NormalizationForm.FormKC));
        // A lower-case scalar can occupy two UTF-16 code units.
        Span<char> result = input.Length <= 256 ? stackalloc char[2 * input.Length] : new char[2 * input.Length];
        var written = 0;
        foreach (var rune in input.EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune))
                written += Rune.ToLowerInvariant(rune).EncodeToUtf16(result[written..]);
        return result[..written].SequenceEqual(input) ? input : new string(result[..written]);
    }

    public static string NormalizeTitle(string value) => ArtistCreditOrthography.FoldTitle(value);

    // Some catalogues expose a short name and a decorated display title.
    // Keep real recording labels and performer credits in the identity.
    // Ordinary translated display text is only a possible search alias.
    public static string RecordingTitle(string name, string display)
    {
        if (string.IsNullOrWhiteSpace(name)) return display;
        if (display.Length <= name.Length || !display.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return name;
        return HasVersionConflict(name, display) || HasFeaturedArtistCredit(display) ||
            Edition(display, contentRating: true).Length > 0 || Edition(display, contentRating: false).Length > 0
            ? display : name;
    }

    public static string SearchTitle(string value)
    {
        var title = WithoutPlayerSuffix(Limit(value));
        if (!title.AsSpan().ContainsAny("([（【-–—:|fFwW")) return title.Trim();
        title = FeaturedArtistCredit.Replace(title, string.Empty);
        // Process stacked decorations, e.g. feat followed by [Chinese version].
        for (var pass = 0; pass < 4; pass++)
        {
            var before = title;
            title = DisplayDecoration.Replace(title, string.Empty);
            title = LanguageDecoration.Replace(title, string.Empty);
            title = EnglishLanguageDecoration.Replace(title, string.Empty);
            title = SoundtrackDecoration.Replace(title, string.Empty);
            title = FeaturedArtistDecoration.Replace(title, string.Empty);
            title = ReleaseDecoration.Replace(title, string.Empty);
            if (title == before) break;
        }
        return title.Trim();
    }

    public static IReadOnlyList<string> SearchTerms(LyricsQuery query) => SearchTerms(query, out _);

    public static IReadOnlyList<string> SearchTerms(LyricsQuery query, out string? scriptFallback)
    {
        ArgumentNullException.ThrowIfNull(query);
        scriptFallback = null;
        var title = SearchTitle(query.Title);
        var artists = SearchArtists(query).ToArray();
        var first = artists.FirstOrDefault();
        if (DisplayDecoration.IsMatch(Limit(query.Title)))
            return new[] { $"{title} {first}".Trim(), $"{query.Title} {first}".Trim(), title }
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var terms = new List<string>(3);
        void Add(string value)
        {
            if (terms.Count < 3 && !string.IsNullOrWhiteSpace(value) && !terms.Contains(value, StringComparer.OrdinalIgnoreCase))
                terms.Add(value);
        }

        foreach (var artist in artists)
        {
            if (LyricsNameAliases.SearchTerm(title, artist) is not { } mapped) continue;
            Add(mapped);
            Add($"{title} {first}".Trim());
            Add(title);
            return terms;
        }

        if (first is not null) Add($"{title} {first}".Trim());
        if (Normalize(title) is "kaiju" or "怪獣" && query.ArtistCandidates.Any(Sakanaction))
        {
            Add("怪獣 サカナクション");
            Add("Kaiju Sakanaction");
        }
        if (artists.Any(artist => Normalize(artist) == "abeltesfaye")) Add($"{title} The Weeknd");
        if (artists.Length > 1) Add($"{title} {artists[1]}".Trim());
        Add(title);
        if (terms.Count < 3)
        {
            var count = terms.Count;
            Add(ArtistCreditOrthography.AlternateSearchTitle(title));
            if (terms.Count > count) scriptFallback = terms[^1];
        }
        return terms;
    }

    public static IEnumerable<string> SearchArtists(LyricsQuery query) => ExpandArtistCandidates(
        string.IsNullOrWhiteSpace(query.Artist) ? query.AlbumArtist : query.Artist)
        // Prefer complete performer credits over the publisher's "Artist — Album" display string.
        .OrderBy(artist => PublisherMetadataSeparator.IsMatch(artist) ? 1 : 0);

    public static IReadOnlyList<string> ExpandArtistCandidates(params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var candidates = new List<string>();
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var limited = Limit(value).Trim();
            candidates.Add(limited);
            var separator = PublisherMetadataSeparator.Match(limited);
            if (separator.Success && separator.Index > 0)
            {
                var leadingCredit = limited[..separator.Index].Trim();
                if (leadingCredit.Length > 0) candidates.Add(leadingCredit);
            }
        }

        return values.Length <= 1 ? candidates : candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static IReadOnlyList<string> ExpandRecordingArtistCandidates(string title, string artist)
    {
        var candidates = ExpandArtistCandidates(artist);
        if (candidates.Count == 0 || FeaturedArtistSuffix(title) is not { } suffix) return candidates;
        return candidates.Select(value => value + suffix).ToArray();
    }

    public static bool HasFeaturedArtistCredit(string title)
    {
        title = Limit(title);
        return FeaturedArtistCredit.IsMatch(title) || FeaturedArtistDecoration.IsMatch(title);
    }

    public static string TitleWithoutFeaturedArtists(string title) => FeaturedArtistDecoration.Replace(
        FeaturedArtistCredit.Replace(Limit(title), string.Empty), string.Empty).Trim();

    private static string? FeaturedArtistSuffix(string title)
    {
        // A featured performer can live only in the title. Removing that decoration
        // for search must not also remove it from the recording's required credits.
        title = Limit(title);
        if (!title.AsSpan().ContainsAny("fFwW")) return null;
        var credit = FeaturedArtistCredit.Match(title);
        if (credit.Success)
        {
            var suffix = new StringBuilder();
            for (var count = 0; count < 16 && credit.Success; count++, credit = credit.NextMatch())
                suffix.Append("; ").Append(credit.Groups[1].ValueSpan.Trim());
            return suffix.ToString();
        }
        var decoration = FeaturedArtistDecoration.Match(LanguageDecoration.Replace(title, string.Empty));
        if (!decoration.Success) return null;
        var names = FeaturedArtistNames.Match(decoration.Value);
        return names.Success ? "; " + names.Groups[1].Value.Trim() : null;
    }

    // Bounded publisher evidence: https://sakanaction.jp/news/detail/2959 and ?lang=en.
    // This never provides a general romanization/fuzzy-title equivalence.
    private static bool Sakanaction(string artist) => Normalize(artist) is "sakanaction" or "サカナクション" or "鱼韵" or "魚韻";
    private static bool KnownRecordingAlias(string title, string artist) => Sakanaction(artist) &&
        Normalize(SearchTitle(title)) is "kaiju" or "怪獣";

    public static bool AreTitlesEquivalent(string left, string right) =>
        !HasVersionConflict(left, right) && !HasVersionConflict(right, left) &&
        ComparableTitle(left) is { Length: > 0 } title && title == ComparableTitle(right);

    public static bool AreArtistCreditsCompatible(string left, string right) => ArtistSimilarity(left, right) == 1;

    // A catalogue artist's own aliases can identify that performer within a collaboration.
    // The complete projected list still has to pass the recording matcher.
    public static string? FindCreditedArtistName(string fullCredit, IEnumerable<string> names) =>
        FindCreditedArtistName(fullCredit, names, false);

    public static string? FindCreditedArtistName(string fullCredit, IEnumerable<string> names, bool multipleSourceArtists) =>
        FindCreditedArtistName(RequestedCredits(fullCredit, multipleSourceArtists), names);

    private static string[] RequestedCredits(string fullCredit, bool multipleSourceArtists)
    {
        var requested = ArtistCredits(fullCredit);
        if (multipleSourceArtists && fullCredit.AsSpan().ContainsAny('/', '／'))
            return requested.Concat(ArtistCreditSeparator.Split(Limit(fullCredit)).SelectMany(SlashCredits))
                .Distinct(StringComparer.Ordinal).ToArray();
        return requested;
    }

    private static string? FindCreditedArtistName(string[] requested, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            var parts = ArtistCredits(name);
            if (parts.Length > 0 && parts.All(requested.Contains)) return name;
        }
        return null;
    }

    // Each row contains one source artist's canonical name followed by that
    // artist's aliases. Never turn an individual alias into a whole band's credit.
    public static string[] ProjectArtistCredits(LyricsQuery query, string[][] sourceArtists)
    {
        if (sourceArtists.Length == 0) return [];
        var candidates = query.ArtistCandidates;
        var result = new List<string>(candidates.Count);
        var credits = new string[sourceArtists.Length];
        var unique = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < Math.Min(4, candidates.Count); index++)
        {
            var requested = RequestedCredits(candidates[index], sourceArtists.Length > 1);
            unique.Clear();
            for (var artist = 0; artist < sourceArtists.Length; artist++)
            {
                var names = sourceArtists[artist];
                credits[artist] = FindCreditedArtistName(requested, names) ?? names[0];
                if (!unique.Add(Normalize(credits[artist]))) break;
            }
            if (unique.Count != credits.Length) continue;
            var credit = string.Join("; ", credits);
            if (credit.Length > 0 && !result.Contains(credit)) result.Add(credit);
        }
        return result.ToArray();
    }

    // Collection admission is not authorization to publish an original. Unknown
    // cross-script artists reach the selector only with exact title/version and
    // independent duration evidence; the strict Score remains the rules fallback.
    public static double CandidateScore(LyricsQuery query, string title, string artist, string album,
        double durationSeconds, IReadOnlyList<string>? artistAliases = null) =>
        CandidateScore(query, title, artist, album, durationSeconds, artistAliases, null);

    public static double CandidateScore(LyricsQuery query, string title, string artist, string album,
        double durationSeconds, IReadOnlyList<string>? artistAliases, IReadOnlyList<string>? titleAliases)
    {
        var strict = Score(query, title, artist, album, durationSeconds, artistAliases, titleAliases);
        if (strict >= 4 || !query.CollectSelectionCandidates) return strict;
        // Alias projections may change the selected evidence. Without any
        // projections the unaliased score has already been computed above.
        var hasAliases = artistAliases?.Count > 0 || titleAliases?.Count > 0;
        return (hasAliases && Score(query, title, artist, album, durationSeconds) >= 4 ||
            HasSelectionEvidence(query, title, artist, durationSeconds, album)) ? 4 : 0;
    }

    public static bool IsSafeSelectionCandidate(LyricsQuery query, string title, string artist, double durationSeconds, string album = "") =>
        Score(query, title, artist, album, durationSeconds) >= 4 || HasSelectionEvidence(query, title, artist, durationSeconds, album);

    private static bool HasSelectionEvidence(LyricsQuery query, string title, string artist, double durationSeconds, string album)
    {
        if (string.IsNullOrWhiteSpace(artist) || !double.IsFinite(durationSeconds) || durationSeconds < 0) return false;
        var durationKnown = query.Duration > TimeSpan.Zero && durationSeconds > 0;
        if (durationKnown && Math.Abs(query.Duration.TotalSeconds - durationSeconds) >
            DurationTolerance(query.Duration.TotalSeconds, durationSeconds)) return false;

        var requested = query.ArtistCandidates;
        if (requested.Count == 0 && string.IsNullOrWhiteSpace(query.Album) && query.Duration <= TimeSpan.Zero) return false;
        artist += FeaturedArtistSuffix(title);
        var similarity = ArtistSimilarity(requested, artist);
        if (similarity > 0 && similarity < 1) return false;
        // Unknown cross-script aliases can be reviewed using independent metadata.
        // Different known Latin credits or a partial collaboration cannot be rescued by a model.
        static bool Latin(string text)
        {
            foreach (var rune in text.EnumerateRunes())
                if (rune.Value >= 0x0250 && Rune.IsLetter(rune)) return false;
            return true;
        }
        if (similarity < 1 && Latin(artist) && requested.Any(Latin)) return false;
        return (similarity == 1 || durationKnown ||
            Normalize(query.Album) is { Length: > 0 } requestedAlbum && requestedAlbum == Normalize(album)) &&
            AreTitlesEquivalent(query.Title, title);
    }

    public static double Score(LyricsQuery query, LyricsMatchInfo match) => Score(query,
        string.IsNullOrWhiteSpace(match.CanonicalTitle) ? match.Title : match.CanonicalTitle,
        match.Artist, match.Album, match.DurationSeconds, match.ArtistAliases,
        string.IsNullOrWhiteSpace(match.CandidateId) ? null : match.TitleAliases);

    public static double Score(LyricsQuery query, string title, string artist, string album, double durationSeconds,
        IReadOnlyList<string>? artistAliases = null) => Score(query, title, artist, album, durationSeconds, artistAliases, null);

    public static double Score(LyricsQuery query, string title, string artist, string album, double durationSeconds,
        IReadOnlyList<string>? artistAliases, IReadOnlyList<string>? titleAliases)
    {
        var durationKnown = query.Duration > TimeSpan.Zero && double.IsFinite(durationSeconds) && durationSeconds > 0;
        var durationDelta = durationKnown ? Math.Abs(query.Duration.TotalSeconds - durationSeconds) : double.PositiveInfinity;
        var durationMatches = durationKnown && durationDelta <= DurationTolerance(query.Duration.TotalSeconds, durationSeconds);
        if (durationKnown && !durationMatches) return 0;

        var requested = query.ArtistCandidates;
        var titleScore = TitleSimilarity(query.Title, title);
        if (titleScore < 1 && durationMatches && requested.Any(value => KnownRecordingAlias(query.Title, value)) &&
            KnownRecordingAlias(title, artist)) titleScore = 1;
        // Some media publishers reverse title and artist fields.
        if (titleScore < 0.4)
        {
            var reversed = TitleSimilarity(query.Title, artist);
            if (reversed > 0.8 && ArtistSimilarity(requested, title) > 0.8)
            {
                (title, artist) = (artist, title);
                titleScore = reversed;
            }
        }
        if (HasVersionConflict(query.Title, title)) return 0;
        var closeDuration = durationDelta <= 3;
        if (!closeDuration)
        {
            var requestedEdition = Edition(query.Title, contentRating: false);
            if (requestedEdition.Length > 0 && Edition(title, contentRating: false) != requestedEdition) return 0;
            // A music video's runtime may include an introduction absent from the studio recording.
            if (DisplayDecoration.Match(Limit(query.Title)).Groups["kind"].Value.EndsWith("video", StringComparison.OrdinalIgnoreCase) &&
                Normalize(query.Title) != Normalize(title)) return 0;
        }

        var suffix = FeaturedArtistSuffix(title);
        var artistScore = ArtistSimilarity(requested, artist + suffix);
        if (artistAliases is not null)
            for (var index = 0; index < Math.Min(16, artistAliases.Count) && artistScore < 1; index++)
                artistScore = Math.Max(artistScore, ArtistSimilarity(requested, artistAliases[index] + suffix));
        if (artistScore < 1 && KnownFastXRecordingCredits(query, title, artist + suffix, album, durationSeconds, requested))
            artistScore = 1;
        var artistKnown = requested.Count > 0 && !string.IsNullOrWhiteSpace(artist);
        var artistMatches = artistKnown && artistScore == 1;
        if (artistKnown && !artistMatches)
        {
            // Some players publish only the lead performer of an album duet. This
            // is directional: never discard a requested guest or infer an alias.
            return artistScore == 0.5 && titleScore == 1 && IsLeadOnlyDuet(query, title, artist, album, durationSeconds)
                ? LeadOnlyDuetScore : 0;
        }
        var albumScore = Similarity(query.Album, album);
        // A pinned translated name expands the catalogue lookup only for this artist.
        // It cannot erase recording/language labels or compensate for uncertain credits/time.
        if (titleScore < 1 && artistScore == 1 && durationMatches &&
            requested.Any(value => LyricsNameAliases.AreRecordingTitlesEquivalent(query.Title, title, value)) &&
            !HasVersionConflict(title, query.Title))
            titleScore = 1;
        if (titleScore < 1 && titleAliases is not null && artistScore == 1 && closeDuration &&
            QualifiedRecordingSuffix(query.Title) == QualifiedRecordingSuffix(title) &&
            !HasVersionConflict(title, query.Title) && titleAliases.Take(16).Any(alias => AreTitlesEquivalent(query.Title, alias)))
            titleScore = 1;
        // An appended English title needs independent artist and duration evidence.
        var bilingualMatch = titleScore < 1 && artistScore == 1 && durationMatches && BilingualBaseMatches(query.Title, title);
        if (bilingualMatch) titleScore = Math.Max(titleScore, 0.95);
        if (titleScore < 1 && !(bilingualMatch && titleScore >= 0.95))
        {
            if (artistScore != 1 || albumScore != 1 || !closeDuration ||
                QualifiedRecordingSuffix(query.Title) != QualifiedRecordingSuffix(title) ||
                !AdjacentTitleTransposition(query.Title, title)) return 0;
            titleScore = 0.9;
        }
        // Album names can contain ordinary words such as "live", "remix" and
        // "acoustic" without describing this track's recording. Hard version
        // and language conflicts belong to the track title; album metadata
        // remains independent corroboration below rather than a version label.
        var albumMatches = !string.IsNullOrWhiteSpace(query.Album) && !string.IsNullOrWhiteSpace(album) && albumScore >= 0.6;
        if (!artistMatches && !albumMatches && !closeDuration) return 0;

        // Provider catalogues often omit an album, use a compilation/deluxe album, or
        // round duration differently. Keep title mandatory, but let independent artist,
        // album and duration evidence corroborate one another instead of requiring every
        // optional field to be present and identical.
        if (requested.Count > 0 && !artistKnown && !albumMatches && !durationMatches) return 0;
        if (!string.IsNullOrWhiteSpace(query.Album) && !artistMatches)
        {
            if (!string.IsNullOrWhiteSpace(album) && !albumMatches) return 0;
            if (string.IsNullOrWhiteSpace(album) && !durationMatches) return 0;
        }
        return titleScore * 6 + artistScore * 4 + albumScore
            + (durationMatches ? 2 : 0);
    }

    private static bool IsLeadOnlyDuet(LyricsQuery query, string title, string artist, string album, double seconds)
    {
        if (query.Duration <= TimeSpan.Zero || !double.IsFinite(seconds) || seconds <= 0 ||
            Math.Abs(query.Duration.TotalSeconds - seconds) > 1 || query.ArtistCandidates.Count != 1 ||
            string.IsNullOrWhiteSpace(query.Artist) || PublisherMetadataSeparator.IsMatch(Limit(query.Artist)) ||
            HasFeaturedArtistCredit(query.Title) ||
            HasFeaturedArtistCredit(title) || NormalizeTitle(query.Title) is not { Length: > 0 } name ||
            name != NormalizeTitle(title) || NormalizeTitle(query.Album) is not { Length: > 0 } release ||
            release != NormalizeTitle(album) || HasVersionConflict(title, query.Title)) return false;
        return ArtistCredits(query.Artist) is [var lead] && ArtistCredits(artist) is [var first, _] && lead == first;
    }

    private static double ArtistSimilarity(IReadOnlyList<string> requested, string candidate)
    {
        var best = 0d;
        for (var i = 0; i < requested.Count && best < 1; i++)
            best = Math.Max(best, ArtistSimilarity(requested[i], candidate));
        return best;
    }

    private static double ArtistSimilarity(string left, string right)
    {
        if (left == right) return ArtistCredits(left).Length > 0 ? 1 : 0;
        if (Sakanaction(left) && Sakanaction(right)) return 1;
        var requested = ArtistCredits(left);
        var candidates = ArtistCredits(right);
        if (requested.Length == 0 || candidates.Length == 0) return 0;
        var overlap = requested.Count(candidates.Contains) / (double)Math.Max(requested.Length, candidates.Length);
        // Extra/missing performers can identify another recording. A subset does
        // not authorize that recording; aliases retain all individual credits.
        if (overlap == 1) return overlap;
        return MatchesSlashCredits(left, candidates) || MatchesSlashCredits(right, requested) ? 1 : overlap;
    }

    // SMTC sometimes joins multiple performers with a tight slash. Only split a field
    // when the other catalogue actually lists the resulting full names independently.
    private static bool MatchesSlashCredits(string value, string[] expected)
    {
        if (expected.Length < 2 || !value.Contains('/') && !value.Contains('／')) return false;
        var parts = ArtistCreditSeparator.Split(Limit(value)).SelectMany(credit =>
        {
            var canonical = CanonicalArtistCredit(credit);
            if (expected.Contains(canonical)) return new[] { canonical };
            return SlashCredits(credit);
        }).Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        return parts.Length == expected.Length && parts.All(expected.Contains);
    }

    private static string[] SlashCredits(string credit)
    {
        var split = credit.Split(['/', '／'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Preserve compact initialisms such as AC/DC as a single artist name.
        return split.Length > 1 && split.Any(name => name.Length > 2)
            ? split.Select(CanonicalArtistCredit).ToArray() : [CanonicalArtistCredit(credit)];
    }

    private static string[] ArtistCredits(string value)
    {
        var credits = ArtistCreditSeparator.Split(Limit(value));
        if (credits.Length == 1)
        {
            credits[0] = CanonicalArtistCredit(credits[0]);
            return credits[0].Length == 0 ? [] : credits;
        }
        return credits.Select(CanonicalArtistCredit).Where(item => item.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static bool KnownFastXRecordingCredits(LyricsQuery query, string title, string artist, string album,
        double durationSeconds, IReadOnlyList<string> requested)
    {
        // Bounded catalogue equivalence, not a general permission to discard credits.
        // Apple Music lists the franchise entity beside the artists, with G Herbo
        // in the title: https://music.apple.com/us/song/1685731986.
        // The release owner's tracklist confirms all three performers:
        // https://www.universalmusic.com.br/2023/05/22/virgin-artist-partner-group-e-universal-pictures-em-parceria-com-universal-music-group-anunciam-o-lancamento-de-fast-x-original-motion-picture-soundtrack/
        if (query.Duration.TotalSeconds is < 148 or > 151 || !double.IsFinite(durationSeconds) || durationSeconds is < 148 or > 151 ||
            !Normalize(album).StartsWith("fastxoriginalmotionpicturesoundtrack", StringComparison.Ordinal) ||
            ComparableTitle(query.Title) != "mycity" || ComparableTitle(title) != "mycity" ||
            HasVersionConflict(title, query.Title)) return false;
        var publisherSeparator = PublisherMetadataSeparator.Match(query.Artist);
        var requestedAlbum = string.IsNullOrWhiteSpace(query.Album) && publisherSeparator.Success
            ? query.Artist[(publisherSeparator.Index + publisherSeparator.Length)..] : query.Album;
        if (!Normalize(requestedAlbum).StartsWith("fastxoriginalmotionpicturesoundtrack", StringComparison.Ordinal)) return false;
        bool CompletePerformers(string credit)
        {
            var values = ArtistCredits(credit);
            return values.Length == 3 && values.Contains("24kgoldn") && values.Contains("kanebrown") && values.Contains("gherbo");
        }
        // Require the exact known entity as well as all actual vocal credits.
        // Neither a narrower AlbumArtist nor an unknown fourth artist is an alias.
        return requested.Any(credit => FastSagaReleaseCredit.IsMatch(credit) &&
            CompletePerformers(FastSagaReleaseCredit.Replace(credit, string.Empty))) &&
            CompletePerformers(FastSagaReleaseCredit.Replace(artist, string.Empty));
    }

    // Exact whole-credit alias, corroborated by Apple Music's Starboy catalogue:
    // https://music.apple.com/qa/song/1677006158. Never infer aliases from substrings.
    private static string CanonicalArtistCredit(string value) => Normalize(value) switch
    {
        "abeltesfaye" or "theweeknd" => "theweeknd",
        // Same artist ID in the Korean and US Apple catalogues:
        // https://music.apple.com/kr/artist/409076743 and https://music.apple.com/us/artist/409076743
        "아이유" => "iu",
        // The artist's release credits explicitly use both names; this exact
        // alias does not discard arbitrary Latin suffixes from Chinese names.
        // https://www.bilibili.com/video/BV18s411F7uC/ (official Gujian publisher).
        "孙晔" or "孙晔gary" => "孙晔",
        var normalized => LyricsNameAliases.CanonicalNormalizedArtist(normalized)
    };

    private static double TitleSimilarity(string left, string right)
    {
        var direct = Similarity(left, right);
        if (direct == 1) return direct;
        var a = ComparableTitle(left);
        var b = ComparableTitle(right);
        if (a.Length == 0 || b.Length == 0) return direct;
        if (a == b) return 1;
        if (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal))
            direct = Math.Max(direct, (double)Math.Min(a.Length, b.Length) / Math.Max(a.Length, b.Length));
        return Math.Max(direct, EditSimilarity(a, b));
    }

    private static bool BilingualBaseMatches(string left, string right)
    {
        var a = SearchTitle(left);
        var b = SearchTitle(right);
        var am = BilingualTitle.Match(a);
        var bm = BilingualTitle.Match(b);
        return bm.Success && ArtistCreditOrthography.Fold(a) == ArtistCreditOrthography.Fold(bm.Groups[1].Value) ||
            am.Success && ArtistCreditOrthography.Fold(b) == ArtistCreditOrthography.Fold(am.Groups[1].Value);
    }

    private static string ComparableTitle(string value)
    {
        var title = SearchTitle(value).Normalize(NormalizationForm.FormKC);
        var suffix = RecordingSuffix.Match(title);
        if (suffix.Success && suffix.Index > 0)
            title = title[..suffix.Index] + CanonicalRecordingKind(suffix.Groups["kind"].Value) +
                suffix.Groups["before"].Value + suffix.Groups["after"].Value;
        return NormalizeTitle(title);
    }

    private static double Similarity(string left, string right)
    {
        var a = NormalizeTitle(left);
        var b = NormalizeTitle(right);
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        if (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal))
            return (double)Math.Min(a.Length, b.Length) / Math.Max(a.Length, b.Length);
        return 0;
    }

    private static double EditSimilarity(string left, string right)
    {
        const int maxRunes = 256;
        if (left.Length is < 5 or > 2 * maxRunes || right.Length is < 5 or > 2 * maxRunes) return 0;

        static int CopyRunes(string text, Span<Rune> output)
        {
            var count = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                if (count == output.Length) return 0;
                output[count++] = rune;
            }
            return count;
        }

        Span<Rune> a = stackalloc Rune[maxRunes];
        Span<Rune> b = stackalloc Rune[maxRunes];
        a = a[..CopyRunes(left, a)];
        b = b[..CopyRunes(right, b)];
        if (a.Length < 5 || b.Length < 5) return 0;
        if (a.Length > b.Length)
        {
            var temp = a;
            a = b;
            b = temp;
        }

        // A score of at least 0.78 permits at most 22% edits. Any path
        // leaving this diagonal band already requires more than that.
        var length = b.Length;
        var maxEdits = length * 22 / 100;
        if (b.Length - a.Length > maxEdits) return 0;
        var prefix = a.CommonPrefixLength(b);
        a = a[prefix..];
        b = b[prefix..];
        while (!a.IsEmpty && a[^1] == b[^1])
        {
            a = a[..^1];
            b = b[..^1];
        }
        if (a.IsEmpty) return 1 - b.Length / (double)length;

        Span<int> previous = stackalloc int[a.Length + 1];
        Span<int> current = stackalloc int[a.Length + 1];
        for (var column = 0; column <= a.Length; column++) previous[column] = column;
        for (var row = 1; row <= b.Length; row++)
        {
            var first = Math.Max(1, row - maxEdits);
            var last = Math.Min(a.Length, row + maxEdits);
            var best = maxEdits + 1;
            current[first - 1] = first == 1 ? row : best;
            if (last < a.Length) current[last + 1] = best;
            for (var column = first; column <= last; column++)
            {
                var edit = previous[column - 1] + (a[column - 1] == b[row - 1] ? 0 : 1);
                current[column] = Math.Min(Math.Min(current[column - 1], previous[column]) + 1, edit);
                best = Math.Min(best, current[column]);
            }
            if (best > maxEdits) return 0;
            var temp = previous;
            previous = current;
            current = temp;
        }
        var similarity = 1 - previous[a.Length] / (double)length;
        return similarity >= 0.78 ? similarity : 0;
    }

    private static double DurationTolerance(double requested, double candidate) =>
        Math.Clamp(Math.Max(20, Math.Min(requested, candidate) * 0.08), 20, 40);

    // Catalogues round independently; distinguish meaningful timing differences before
    // spending the fixed body-download budget, without ranking sub-second roundoff.
    public static double DurationError(LyricsQuery query, double seconds) =>
        query.Duration > TimeSpan.Zero && double.IsFinite(seconds) && seconds > 0
            ? Math.Max(0, Math.Abs(query.Duration.TotalSeconds - seconds) - 1)
            : double.PositiveInfinity;

    public static bool IsSpellingMatch(LyricsQuery query, LyricsMatchInfo match)
    {
        var title = string.IsNullOrWhiteSpace(match.CanonicalTitle) ? match.Title : match.CanonicalTitle;
        return !string.Equals(query.Title, title, StringComparison.OrdinalIgnoreCase) && AdjacentTitleTransposition(query.Title, title);
    }

    internal static bool IsLeadOnlyDuet(LyricsQuery query, LyricsMatchInfo match) =>
        match.Score == LeadOnlyDuetScore && IsLeadOnlyDuet(query, match.Title, match.Artist, match.Album, match.DurationSeconds);

    public static bool NeedsRecordingComparison(LyricsQuery query, LyricsMatchInfo match) =>
        IsLeadOnlyDuet(query, match) || query.ArtistCandidates.Count == 0 || query.Duration <= TimeSpan.Zero || IsSpellingMatch(query, match) ||
        Edition(query.Title, contentRating: true).Length == 0 && Edition(match.Title, contentRating: true).Length > 0;

    public static bool ConflictingCandidates(LyricsQuery query, LyricsMatchInfo first, LyricsMatchInfo other)
    {
        if (IsLeadOnlyDuet(query, first) && IsLeadOnlyDuet(query, other) &&
            !AreArtistCreditsCompatible(first.Artist, other.Artist)) return true;
        if (query.ArtistCandidates.Count == 0 && first.Artist.Length > 0 && other.Artist.Length > 0 &&
            !first.ArtistAliases.Prepend(first.Artist).Any(left =>
                other.ArtistAliases.Prepend(other.Artist).Any(right => AreArtistCreditsCompatible(left, right)))) return true;
        if (query.Duration <= TimeSpan.Zero && first.DurationSeconds > 0 && other.DurationSeconds > 0 &&
            Math.Abs(first.DurationSeconds - other.DurationSeconds) > 2) return true;
        if (IsSpellingMatch(query, first) && IsSpellingMatch(query, other) && !AreTitlesEquivalent(first.Title, other.Title)) return true;
        var rating = Edition(first.Title, contentRating: true);
        var otherRating = Edition(other.Title, contentRating: true);
        return rating.Length > 0 && otherRating.Length > 0 && rating != otherRating;
    }

    private static bool AdjacentTitleTransposition(string left, string right)
    {
        var a = ComparableTitle(left);
        var b = ComparableTitle(right);
        if (a.Length != b.Length || a.Length is < 8 or > 256) return false;
        var first = 0;
        while (first < a.Length && a[first] == b[first]) first++;
        return first + 1 < a.Length && char.IsLetter(a[first]) && char.IsLetter(a[first + 1]) &&
            a[first] == b[first + 1] && a[first + 1] == b[first] &&
            a.AsSpan(first + 2).SequenceEqual(b.AsSpan(first + 2));
    }

    private static string Edition(string title, bool contentRating)
    {
        for (var edition = ReleaseEdition.Match(Limit(title)); edition.Success; edition = edition.NextMatch())
        {
            var kind = Normalize(edition.Groups["kind"].Value);
            if (contentRating == (kind is "clean" or "explicit")) return kind;
        }
        return string.Empty;
    }

    // The base title may have a declared translation. A venue or remix credit does
    // not automatically translate with it, even when both titles merely say "live".
    private static string QualifiedRecordingSuffix(string value)
    {
        var title = SearchTitle(value).Normalize(NormalizationForm.FormKC);
        var kind = DisambiguatingVersionWords.Match(title);
        if (!kind.Success || kind.Index == 0) return string.Empty;
        var opening = title.LastIndexOfAny(['(', '[', '【', '–', '—'], kind.Index);
        var genericSuffix = RecordingSuffix.Match(title);
        if (genericSuffix.Success && (opening < 0 || genericSuffix.Index <= opening + 1)) return string.Empty;
        return ArtistCreditOrthography.Fold(title[(opening < 0 ? kind.Index : opening)..]);
    }

    public static bool HasVersionConflict(string requested, string candidate)
    {
        if (requested == candidate) return false;
        var requestedEdition = Edition(requested, contentRating: true);
        var candidateEdition = Edition(candidate, contentRating: true);
        if (requestedEdition.Length > 0 && candidateEdition.Length > 0 &&
            requestedEdition != candidateEdition) return true;
        var requestedLanguage = LanguageVersion(requested);
        var candidateLanguage = LanguageVersion(candidate);
        if (candidateLanguage is not null && requestedLanguage != candidateLanguage)
            return true;
        var requestedLabels = Labels(requested);
        var candidateLabels = Labels(candidate);
        // A plain SMTC title must not resolve to a Live/Remix/Acoustic candidate.
        // "Original" and "Version" alone do not constitute a hard conflict.
        if (requestedLabels is null) return candidateLabels is not null;
        return candidateLabels is null || !requestedLabels.SetEquals(candidateLabels);
    }

    private static string? LanguageVersion(string value)
    {
        var title = DisplayDecoration.Replace(WithoutPlayerSuffix(Limit(value)), string.Empty);
        var match = LanguageDecoration.Match(title);
        if (!match.Success)
        {
            match = EnglishLanguageDecoration.Match(title);
            if (!match.Success) return null;
            var language = match.Groups[1].Value + match.Groups[2].Value;
            return language.ToLowerInvariant() switch
            {
                "english" => "en", "japanese" => "ja", "chinese" or "mandarin" => "zh-Hans",
                "cantonese" => "yue", "korean" => "ko", _ => null,
            };
        }
        return match.Groups[1].Value switch
        {
            "\u4e2d\u6587" or "\u56fd\u8bed" or "\u570b\u8a9e" or "\u666e\u901a\u8bdd" or "\u666e\u901a\u8a71" => "zh-Hans",
            "\u82f1\u6587" or "\u82f1\u8bed" or "\u82f1\u8a9e" => "en",
            "\u65e5\u6587" or "\u65e5\u8bed" or "\u65e5\u8a9e" => "ja",
            "\u97e9\u6587" or "\u97d3\u6587" or "\u97e9\u8bed" or "\u97d3\u8a9e" => "ko",
            "\u7ca4\u8bed" or "\u7cb5\u8a9e" => "yue",
            _ => null,
        };
    }

    private static HashSet<string>? Labels(string value)
    {
        HashSet<string>? labels = null;
        var title = SearchTitle(value).Normalize(NormalizationForm.FormKC);
        var suffix = RecordingSuffix.Match(title);
        if (suffix.Success && suffix.Index > 0)
        {
            labels = new(StringComparer.OrdinalIgnoreCase) { CanonicalRecordingKind(suffix.Groups["kind"].Value) };
            if (suffix.Groups["before"].Success) labels.Add(suffix.Groups["before"].Value);
            if (suffix.Groups["after"].Success) labels.Add(suffix.Groups["after"].Value);
            title = title[..suffix.Index];
        }
        for (var word = DisambiguatingVersionWords.Match(title); word.Success; word = word.NextMatch())
        {
            labels ??= new(StringComparer.OrdinalIgnoreCase);
            labels.Add(CanonicalRecordingKind(word.Value));
        }
        return labels;
    }

    private static string CanonicalRecordingKind(string value) => value switch
    {
        "现场" or "現場" => "live",
        "混音" => "remix",
        "伴奏" => "instrumental",
        "翻唱" => "cover",
        "不插电" or "不插電" => "acoustic",
        _ => Normalize(value),
    };

    private static string WithoutPlayerSuffix(string value) => value.AsSpan().ContainsAny('-', '|', '–')
        ? PlayerSuffix.Replace(value, string.Empty) : value;

    private static string Limit(string value)
    {
        var head = value.AsSpan(0, Math.Min(value.Length, MaximumMetadataCharacters));
        // In the BMP the scalar and UTF-16 limits agree. U+FFFE is rejected by
        // String.Normalize, even though it is a valid scalar in publisher text.
        if (!head.ContainsAnyInRange('\ud800', '\udfff'))
            return value[..head.Length].Replace('\ufffe', '\ufffd');

        var length = 0;
        var remaining = MaximumMetadataCharacters;
        var repair = false;
        foreach (var rune in value.EnumerateRunes())
        {
            repair |= rune.Value == 0xfffe || rune == Rune.ReplacementChar && value[length] != '\ufffd';
            length += rune.Utf16SequenceLength;
            if (--remaining == 0) break;
        }
        if (!repair) return value[..length];
        return string.Create(length, value, static (output, input) =>
        {
            foreach (var rune in input.AsSpan(0, output.Length).EnumerateRunes())
            {
                var safe = rune.Value == 0xfffe ? Rune.ReplacementChar : rune;
                output = output[safe.EncodeToUtf16(output)..];
            }
        });
    }
}
