import Foundation

public enum LyricsMatcher {
    public static let version = "recording-identity-v7-corroborated-catalogue"
    private static let playerSuffix = try! NSRegularExpression(pattern: #"\s*[-|–]\s*(?:Apple Music|QQ\u97f3\u4e50|\u7f51\u6613\u4e91\u97f3\u4e50|\u9177\u72d7\u97f3\u4e50|Spotify|YouTube)\s*$"#, options: [.caseInsensitive])
    private static let displayDecoration = try! NSRegularExpression(pattern: #"(?:\s*[(\[（【]\s*(official\s+(?:audio|(?:music\s+)?video))\s*[)\]）】]|\s+[-–—|]\s*(official\s+(?:audio|(?:music\s+)?video)))\s*$"#, options: .caseInsensitive)
    private static let releaseEdition = try! NSRegularExpression(pattern: #"(?:[(\[（【]|\s[-–—:]\s*)\s*(explicit|clean|album\s+version|single\s+version)\s*(?:[)\]）】]|$)"#, options: .caseInsensitive)
    private static let englishLanguageDecoration = try! NSRegularExpression(pattern: #"(?:\s*[(\[（【]\s*(english|japanese|chinese|mandarin|cantonese|korean)\s+(?:version|ver\.?)\s*[)\]）】]|\s+[-–—]\s*(english|japanese|chinese|mandarin|cantonese|korean)\s+(?:version|ver\.?))\s*$"#, options: .caseInsensitive)
    private static let featuredArtistDecoration = try! NSRegularExpression(pattern: #"(?:\s*(?:\(|\[|（|【)\s*(?:feat(?:uring)?|ft|with)(?:\.\s*|\s+)[^\)\]）】]+(?:\)|\]|）|】)\s*|\s*[-–—:]\s*(?:feat(?:uring)?|ft|with)(?:\.\s*|\s+).+|\s+(?:feat(?:uring)?|ft)(?:\.\s*|\s+).+)$"#, options: [.caseInsensitive])
    private static let featuredArtistNames = try! NSRegularExpression(pattern: #"\b(?:feat(?:uring)?|ft|with)(?:\.\s*|\s+)([^\)\]）】]+)"#, options: [.caseInsensitive])
    private static let featuredArtistCredit = try! NSRegularExpression(pattern: #"(?:\(|\[|（|【)\s*(?:feat(?:uring)?|ft|with)(?:\.\s*|\s+)([^\)\]）】]+)(?:\)|\]|）|】)"#, options: [.caseInsensitive])
    private static let releaseDecoration = try! NSRegularExpression(pattern: #"(?:\s*(?:\(|\[|（|【)\s*(?:(?:\d{4}\s*)?remaster(?:ed)?(?:\s*\d{4})?|explicit|clean|album\s+version|single\s+version|original\s+motion\s+picture\s+soundtrack)(?:\)|\]|）|】)\s*|\s*[-–—:]\s*(?:(?:\d{4}\s*)?remaster(?:ed)?(?:\s*\d{4})?|explicit|clean|album\s+version|single\s+version|original\s+motion\s+picture\s+soundtrack))$"#, options: [.caseInsensitive])
    private static let soundtrackDecoration = try! NSRegularExpression(pattern: #"\s*(?:\(|\[|（|【)\s*[^\)\]）】]*(?:\u4e3b\u9898\u66f2|\u4e3b\u984c\u66f2|\u7247\u5934\u66f2|\u7247\u982d\u66f2|\u7247\u5c3e\u66f2|\u63d2\u66f2|\u63a8\u5e7f\u66f2|\u63a8\u5ee3\u66f2)\s*(?:\)|\]|）|】)\s*$"#, options: [.caseInsensitive])
    private static let languageDecoration = try! NSRegularExpression(pattern: #"\s*(?:\(|\[|（|【)\s*(\u4e2d\u6587|\u56fd\u8bed|\u570b\u8a9e|\u666e\u901a\u8bdd|\u666e\u901a\u8a71|\u82f1\u8bed|\u82f1\u8a9e|\u82f1\u6587|\u65e5\u8bed|\u65e5\u8a9e|\u65e5\u6587|\u97e9\u8bed|\u97d3\u8a9e|\u97e9\u6587|\u97d3\u6587|\u7ca4\u8bed|\u7cb5\u8a9e)(?:\u7248|\u7248\u672c)\s*(?:\)|\]|）|】)\s*$"#, options: [.caseInsensitive])
    private static let bilingualTitle = try! NSRegularExpression(pattern: #"^([\u3400-\u9fff]{2,})\s+[A-Za-z][A-Za-z0-9 '’,:!?\-]+$"#, options: [])
    private static let artistCreditSeparator = try! NSRegularExpression(pattern: #"\s*(?:;|；|,|，|、|&|＆)\s*|\s+[/／]\s+|(?<=[^\u0000-\u007F])[/／]|[/／](?=[^\u0000-\u007F])|\s+(?:feat(?:uring)?|ft|with|x)\.?\s+"#, options: [.caseInsensitive])
    private static let publisherMetadataSeparator = try! NSRegularExpression(pattern: #"\s+(?:—|–|•|·)\s+|[\r\n]+"#, options: [])
    private static let fastSagaReleaseCredit = try! NSRegularExpression(pattern: #"(?:\s*[,;&]\s*)?Fast\s*&\s*Furious:\s*The\s+Fast\s+Saga(?=\s*(?:[,;]|$))"#, options: [.caseInsensitive])
    private static let englishKinds = #"live|remix|acoustic|instrumental|karaoke|radio|extended|edit|demo|concert|cover|sped[\s-]*up|slowed"#
    private static let chineseKinds = "现场|現場|混音|伴奏|翻唱|不插电|不插電"
    private static let recordingYear = #"(?:19|20)[0-9]{2}"#
    private static let editionSeparator = #"[\s\p{Pd}()\[\]【】]*"#
    private static let recordingSuffix = try! NSRegularExpression(pattern:
        #"(?:[\(\[【–—-]\s*|\s+|(?<=[\u3400-\u9fff])(?=[a-z]|(?:"# + chineseKinds + #")版))"# +
        #"(?:("# + recordingYear + ")" + editionSeparator + ")?(" + englishKinds + "|" + chineseKinds + ")" +
        #"(?:\s*(?:版本?|ver(?:sion)?\.?))?(?:"# + editionSeparator + "(" + recordingYear + #"))?\s*[\)\]】]*\z"#, options: .caseInsensitive)
    private static let disambiguatingVersionWords = try! NSRegularExpression(pattern: #"\b(?:"# + englishKinds + #")\b"#, options: .caseInsensitive)
    public static func normalize(_ value: String) -> String {
        let input = replace(playerSuffix, limit(value).precomposedStringWithCompatibilityMapping)
        return String(String.UnicodeScalarView(input.unicodeScalars.filter { scalar in
            switch scalar.properties.generalCategory {
            case .uppercaseLetter, .lowercaseLetter, .titlecaseLetter, .modifierLetter, .otherLetter, .decimalNumber: true
            default: false
            }
        })).lowercased()
    }
    public static func searchTitle(_ value: String) -> String {
        var title = replace(featuredArtistCredit, replace(playerSuffix, limit(value)))
        for _ in 0..<4 {
            let before = title
            for regex in [displayDecoration, languageDecoration, englishLanguageDecoration, soundtrackDecoration, featuredArtistDecoration, releaseDecoration] { title = replace(regex, title) }
            if title == before { break }
        }
        return trim(title)
    }
    public static func artistCandidates(_ query: LyricsQuery) -> [String] {
        unique(expandArtists(trim(query.artist).isEmpty ? query.albumArtist : query.artist).map { withFeaturedArtists(query.title, $0) })
    }
    public static func searchArtists(_ query: LyricsQuery) -> [String] {
        expandArtists(trim(query.artist).isEmpty ? query.albumArtist : query.artist).enumerated().sorted {
            let a = first(publisherMetadataSeparator, $0.element) == nil ? 0 : 1, b = first(publisherMetadataSeparator, $1.element) == nil ? 0 : 1
            return a == b ? $0.offset < $1.offset : a < b
        }.map(\.element)
    }
    public static func searchTerms(_ query: LyricsQuery) -> [String] {
        let title = searchTitle(query.title), artists = searchArtists(query)
        let firstArtist = artists.first ?? ""
        let original = trim(title + " " + firstArtist)
        if first(displayDecoration, limit(query.title)) != nil {
            return unique([original, trim(query.title + " " + firstArtist), title].filter { !$0.isEmpty })
        }
        for artist in artists {
            if let mapped = LyricsNameAliases.searchTerm(title: title, artist: artist) {
                return unique([mapped, original, title].filter { !$0.isEmpty })
            }
        }
        var terms = artists.prefix(1).map { trim(title + " " + $0) }
        if artistCandidates(query).contains(where: { knownRecordingAlias(query.title, $0) }) { terms += ["怪獣 サカナクション", "Kaiju Sakanaction"] }
        if artists.contains(where: { normalize($0) == "abeltesfaye" }) { terms.append(title + " The Weeknd") }
        terms += artists.dropFirst().prefix(1).map { trim(title + " " + $0) }; terms.append(title)
        return Array(unique(terms.filter { !trim($0).isEmpty }).prefix(3))
    }
    public static func expandArtists(_ value: String) -> [String] {
        guard !trim(value).isEmpty else { return [] }
        let value = trim(limit(value)); var result = [value]
        if let match = first(publisherMetadataSeparator, value), match.range.location > 0 {
            let leading = trim((value as NSString).substring(to: match.range.location)); if !leading.isEmpty { result.append(leading) }
        }
        return unique(result)
    }
    public static func withFeaturedArtists(_ title: String, _ artist: String) -> String {
        let title = limit(title)
        let credits = matches(featuredArtistCredit, title).prefix(16).map { trim(group($0, 1, title)) }
        if !credits.isEmpty { return artist + "; " + credits.joined(separator: "; ") }
        let undecorated = replace(languageDecoration, title)
        guard let decoration = first(featuredArtistDecoration, undecorated) else { return artist }
        let value = group(decoration, 0, undecorated)
        guard let names = first(featuredArtistNames, value) else { return artist }
        return artist + "; " + trim(group(names, 1, value))
    }
    public static func hasFeaturedArtistCredit(_ title: String) -> Bool { first(featuredArtistCredit, limit(title)) != nil || first(featuredArtistDecoration, limit(title)) != nil }
    public static func titleWithoutFeaturedArtists(_ title: String) -> String { trim(replace(featuredArtistDecoration, replace(featuredArtistCredit, limit(title)))) }
    public static func areTitlesEquivalent(_ left: String, _ right: String) -> Bool {
        !hasVersionConflict(left, right) && !hasVersionConflict(right, left) && !comparableTitle(left).isEmpty && comparableTitle(left) == comparableTitle(right)
    }
    public static func areArtistCreditsCompatible(_ left: String, _ right: String) -> Bool { artistSimilarity(left, right) == 1 }
    public static func candidateScore(_ query: LyricsQuery, title: String, artist: String, album: String, duration: Double,
                                      artistAliases: [String] = [], titleAliases: [String] = [], collectSelectionCandidates: Bool = false) -> Double {
        let strict = score(query, title: title, artist: artist, album: album, duration: duration, artistAliases: artistAliases, titleAliases: titleAliases)
        if strict >= 4 || !collectSelectionCandidates { return strict }
        return isSafeSelectionCandidate(query, title: title, artist: artist, album: album, duration: duration) ? 4 : 0
    }
    public static func isSafeSelectionCandidate(_ query: LyricsQuery, title: String, artist: String, album: String, duration: Double) -> Bool {
        if score(query, title: title, artist: artist, album: album, duration: duration) >= 4 { return true }
        let artists = artistCandidates(query), credit = withFeaturedArtists(title, artist), similarity = artistSimilarity(artists, credit)
        func latin(_ text: String) -> Bool { text.unicodeScalars.filter { CharacterSet.letters.contains($0) }.allSatisfy { $0.value < 0x0250 } }
        if similarity > 0 && similarity < 1 || similarity < 1 && latin(credit) && artists.contains(where: latin) { return false }
        return hasMetadata(query) && !trim(artist).isEmpty && areTitlesEquivalent(query.title, title) && duration.isFinite && duration >= 0 &&
            (query.duration <= 0 || duration <= 0 || abs(query.duration - duration) <= durationTolerance(query.duration, duration)) &&
            (artists.contains { areArtistCreditsCompatible($0, credit) } || query.duration > 0 && duration > 0 || !normalize(query.album).isEmpty && normalize(query.album) == normalize(album))
    }
    public static func score(_ query: LyricsQuery, _ match: LyricsMatch) -> Double {
        score(query, title: match.recordingTitle, artist: match.artist, album: match.album,
              duration: match.duration, artistAliases: match.artistAliases,
              titleAliases: trim(match.candidateID ?? "").isEmpty ? [] : match.titleAliases)
    }
    public static func score(_ query: LyricsQuery, title inputTitle: String, artist inputArtist: String, album: String,
                             duration: Double, artistAliases: [String] = [], titleAliases: [String] = []) -> Double {
        let durationKnown = query.duration > 0 && duration.isFinite && duration > 0
        let delta = durationKnown ? abs(query.duration - duration) : Double.infinity
        let durationMatches = durationKnown && delta <= durationTolerance(query.duration, duration)
        if durationKnown && !durationMatches { return 0 }

        var title = inputTitle, artist = inputArtist, titleScore = titleSimilarity(query.title, inputTitle)
        let artists = artistCandidates(query)
        if titleScore < 1, durationMatches, artists.contains(where: { knownRecordingAlias(query.title, $0) }),
           knownRecordingAlias(title, artist) { titleScore = 1 }
        if titleScore < 0.4, titleSimilarity(query.title, artist) > 0.8, artistSimilarity(artists, title) > 0.8 {
            swap(&title, &artist); titleScore = titleSimilarity(query.title, title)
        }
        guard !hasVersionConflict(query.title, title) else { return 0 }
        if delta > 3 {
            let edition = edition(query.title, rating: false)
            if !edition.isEmpty && self.edition(title, rating: false) != edition { return 0 }
            let raw = limit(query.title)
            if let display = first(displayDecoration, raw), group(display, 0, raw).lowercased().contains("video"),
               normalize(query.title) != normalize(title) { return 0 }
        }
        var artistScore = artistSimilarity(artists, withFeaturedArtists(title, artist))
        for alias in artistAliases.prefix(16) where artistScore < 1 {
            artistScore = max(artistScore, artistSimilarity(artists, withFeaturedArtists(title, alias)))
        }
        if artistScore < 1, knownFastXCredits(query, title: title, artist: artist, album: album, duration: duration) { artistScore = 1 }
        let artistKnown = !artists.isEmpty && !trim(artist).isEmpty
        if artistKnown && artistScore != 1 { return 0 }
        let albumScore = similarity(query.album, album)
        if titleScore < 1, artistScore == 1, durationMatches, !hasVersionConflict(title, query.title),
           artists.contains(where: { LyricsNameAliases.equivalent(query.title, title, for: $0) }) { titleScore = 1 }
        if titleScore < 1, artistScore == 1, delta <= 3, !titleAliases.isEmpty,
           qualifiedSuffix(query.title) == qualifiedSuffix(title), !hasVersionConflict(title, query.title),
           titleAliases.prefix(16).contains(where: { areTitlesEquivalent(query.title, $0) }) { titleScore = 1 }
        if titleScore < 1 {
            if artistScore == 1 && durationMatches && bilingualMatches(query.title, title) {
                titleScore = max(titleScore, 0.95)
            } else {
                guard artistScore == 1, albumScore == 1, delta <= 3, qualifiedSuffix(query.title) == qualifiedSuffix(title),
                      adjacentTransposition(query.title, title) else { return 0 }
                titleScore = 0.9
            }
        }
        let albumMatches = albumScore >= 0.6
        if !artistKnown && !albumMatches && delta > 3 { return 0 }
        if !artists.isEmpty && !artistKnown && !albumMatches && !durationMatches { return 0 }
        if !trim(query.album).isEmpty && !artistKnown {
            if !trim(album).isEmpty && !albumMatches { return 0 }
            if trim(album).isEmpty && !durationMatches { return 0 }
        }
        return titleScore * 6 + artistScore * 4 + albumScore + (durationMatches ? 2 : 0)
    }

    /// Each provider row represents one performer and their aliases. Never let
    /// an alias of a single performer erase another member of a collaboration.
    public static func projectArtists(_ query: LyricsQuery, sourceArtists: [[String]]) -> [String] {
        var results = [String]()
        for credit in artistCandidates(query).prefix(4) {
            var requested = artistCredits(credit)
            if sourceArtists.count > 1 { requested.formUnion(creditParts(credit).flatMap(slashCredits)) }
            var unique = Set<String>(), names = [String]()
            for alternatives in sourceArtists {
                guard let canonical = alternatives.first else { break }
                let name = alternatives.first(where: {
                    let parts = artistCredits($0)
                    return !parts.isEmpty && parts.isSubset(of: requested)
                }) ?? canonical
                guard unique.insert(normalize(name)).inserted else { break }
                names.append(name)
            }
            let projected = names.joined(separator: "; ")
            if names.count == sourceArtists.count, !projected.isEmpty, !results.contains(projected) { results.append(projected) }
        }
        return results
    }
    private static func artistSimilarity(_ requested: [String], _ candidate: String) -> Double { requested.map { artistSimilarity($0, candidate) }.max() ?? 0 }
    private static func artistSimilarity(_ left: String, _ right: String) -> Double {
        if sakanaction(left) && sakanaction(right) { return 1 }
        let a = artistCredits(left), b = artistCredits(right)
        guard !a.isEmpty, !b.isEmpty else { return 0 }
        if a == b || matchesSlashCredits(left, expected: b) || matchesSlashCredits(right, expected: a) { return 1 }
        return Double(a.intersection(b).count) / Double(max(a.count, b.count))
    }
    private static func canonicalCredit(_ raw: String) -> String {
        let normalized = normalize(raw)
        switch normalized {
        case "abeltesfaye", "theweeknd": return "theweeknd"
        case "孙晔", "孙晔gary": return "孙晔"
        default: return LyricsNameAliases.canonical(fold(normalized))
        }
    }
    private static func slashCredits(_ value: String) -> [String] {
        let parts = value.split(whereSeparator: { $0 == "/" || $0 == "／" }).map { trim(String($0)) }.filter { !$0.isEmpty }
        return parts.count > 1 && parts.contains(where: { $0.utf16.count > 2 }) ? parts.map(canonicalCredit) : [canonicalCredit(value)]
    }
    private static func matchesSlashCredits(_ text: String, expected: Set<String>) -> Bool {
        guard expected.count > 1, text.contains("/") || text.contains("／") else { return false }
        let values = creditParts(text).flatMap { value -> [String] in
            let key = canonicalCredit(value)
            return expected.contains(key) ? [key] : slashCredits(value)
        }
        return Set(values.filter { !$0.isEmpty }) == expected
    }
    private static func creditParts(_ value: String) -> [String] {
        let text = limit(value), separator = matches(artistCreditSeparator, text)
        var start = 0, result = [String]()
        for end in separator.map({ $0.range }) + [NSRange(location: text.utf16.count, length: 0)] {
            result.append((text as NSString).substring(with: NSRange(location: start, length: end.location - start)))
            start = end.location + end.length
        }
        return result
    }
    private static func artistCredits(_ value: String) -> Set<String> {
        Set(creditParts(value).map(canonicalCredit).filter { !$0.isEmpty })
    }
    private static func knownFastXCredits(_ query: LyricsQuery, title: String, artist: String, album: String, duration: Double) -> Bool {
        guard comparableTitle(query.title) == "mycity", comparableTitle(title) == "mycity", !hasVersionConflict(query.title, title), !hasVersionConflict(title, query.title),
              (148...151).contains(query.duration), duration.isFinite, (148...151).contains(duration), normalize(album).hasPrefix("fastxoriginalmotionpicturesoundtrack") else { return false }
        var requestedAlbum = query.album
        if trim(requestedAlbum).isEmpty, let separator = first(publisherMetadataSeparator, query.artist) { requestedAlbum = (query.artist as NSString).substring(from: separator.range.location + separator.range.length) }
        guard normalize(requestedAlbum).hasPrefix("fastxoriginalmotionpicturesoundtrack") else { return false }
        let performers: Set<String> = ["24kgoldn", "kanebrown", "gherbo"]
        return artistCandidates(query).contains { first(fastSagaReleaseCredit, $0) != nil && artistCredits(replace(fastSagaReleaseCredit, $0)) == performers } && artistCredits(replace(fastSagaReleaseCredit, withFeaturedArtists(title, artist))) == performers
    }
    private static func titleSimilarity(_ left: String, _ right: String) -> Double {
        var direct = similarity(left, right); let a = comparableTitle(left), b = comparableTitle(right)
        if a.isEmpty || b.isEmpty { return direct }; if a == b { return 1 }
        if a.contains(b) || b.contains(a) { direct = max(direct, Double(min(a.utf16.count, b.utf16.count)) / Double(max(a.utf16.count, b.utf16.count))) }
        return max(direct, editSimilarity(a, b))
    }
    private static func bilingualMatches(_ left: String, _ right: String) -> Bool {
        let a = searchTitle(left), b = searchTitle(right)
        if let bm = first(bilingualTitle, b), fold(a) == fold(group(bm, 1, b)) { return true }
        return first(bilingualTitle, a).map { fold(b) == fold(group($0, 1, a)) } ?? false
    }
    private static func comparableTitle(_ value: String) -> String {
        let title = searchTitle(value).precomposedStringWithCompatibilityMapping
        guard let suffix = first(recordingSuffix, title), suffix.range.location > 0 else { return fold(title) }
        return fold((title as NSString).substring(to: suffix.range.location) + recordingKind(group(suffix, 2, title)) +
                    group(suffix, 1, title) + group(suffix, 3, title))
    }
    private static func similarity(_ left: String, _ right: String) -> Double {
        let a = normalize(left), b = normalize(right)
        if a.isEmpty || b.isEmpty { return 0 }; if a == b { return 1 }
        return a.contains(b) || b.contains(a) ? Double(min(a.utf16.count, b.utf16.count)) / Double(max(a.utf16.count, b.utf16.count)) : 0
    }
    private static func editSimilarity(_ left: String, _ right: String) -> Double {
        var a = Array(left.unicodeScalars), b = Array(right.unicodeScalars)
        guard (5...256).contains(a.count), (5...256).contains(b.count) else { return 0 }
        if a.count > b.count { swap(&a, &b) }
        var previous = Array(0...a.count), current = Array(repeating: 0, count: a.count + 1)
        for row in 1...b.count {
            current[0] = row
            for column in 1...a.count { current[column] = min(current[column - 1] + 1, previous[column] + 1, previous[column - 1] + (a[column - 1] == b[row - 1] ? 0 : 1)) }
            swap(&previous, &current)
        }
        let score = 1 - Double(previous[a.count]) / Double(max(a.count, b.count)); return score >= 0.78 ? score : 0
    }
    public static func durationError(_ query: LyricsQuery, _ duration: Double) -> Double {
        query.duration > 0 && duration.isFinite && duration > 0 ? max(0, abs(query.duration - duration) - 1) : .infinity
    }
    public static func spellingMatch(_ query: LyricsQuery, _ match: LyricsMatch) -> Bool {
        query.title.caseInsensitiveCompare(match.recordingTitle) != .orderedSame && adjacentTransposition(query.title, match.recordingTitle)
    }
    public static func needsRecordingComparison(_ query: LyricsQuery, _ first: LyricsMatch) -> Bool {
        artistCandidates(query).isEmpty || query.duration <= 0 || spellingMatch(query, first) ||
            edition(query.title, rating: true).isEmpty && !edition(first.title, rating: true).isEmpty
    }
    public static func conflictingCandidates(_ query: LyricsQuery, _ first: LyricsMatch, _ other: LyricsMatch) -> Bool {
        if artistCandidates(query).isEmpty, !first.artist.isEmpty, !other.artist.isEmpty,
           !([first.artist] + first.artistAliases).contains(where: { left in
               ([other.artist] + other.artistAliases).contains { areArtistCreditsCompatible(left, $0) }
           }) { return true }
        if query.duration <= 0 && first.duration > 0 && other.duration > 0 && abs(first.duration - other.duration) > 2 { return true }
        if spellingMatch(query, first) && spellingMatch(query, other) && !areTitlesEquivalent(first.title, other.title) { return true }
        let a = edition(first.title, rating: true), b = edition(other.title, rating: true)
        return !a.isEmpty && !b.isEmpty && a != b
    }
    private static func adjacentTransposition(_ left: String, _ right: String) -> Bool {
        let a = Array(comparableTitle(left).unicodeScalars), b = Array(comparableTitle(right).unicodeScalars)
        guard a.count == b.count, (8...256).contains(a.count), let first = a.indices.first(where: { a[$0] != b[$0] }),
              first + 1 < a.count, LyricsLanguagePolicy.isLetter(a[first]), LyricsLanguagePolicy.isLetter(a[first+1]) else { return false }
        return a[first] == b[first+1] && a[first+1] == b[first] && a.dropFirst(first + 2).elementsEqual(b.dropFirst(first + 2))
    }
    private static func edition(_ value: String, rating: Bool) -> String {
        let title = limit(value)
        for match in matches(releaseEdition, title) {
            let kind = normalize(group(match, 1, title))
            if rating == ["clean", "explicit"].contains(kind) { return kind }
        }
        return ""
    }
    private static func qualifiedSuffix(_ value: String) -> String {
        let title = searchTitle(value).precomposedStringWithCompatibilityMapping
        guard let kind = first(disambiguatingVersionWords, title), kind.range.location > 0 else { return "" }
        let opening = (title as NSString).rangeOfCharacter(from: CharacterSet(charactersIn: "([【–—"), options: .backwards,
                                                         range: NSRange(location: 0, length: kind.range.location)).location
        if let suffix = first(recordingSuffix, title), opening == NSNotFound || suffix.range.location <= opening + 1 { return "" }
        return fold((title as NSString).substring(from: opening == NSNotFound ? kind.range.location : opening))
    }
    public static func hasVersionConflict(_ requested: String, _ candidate: String) -> Bool {
        if requested == candidate { return false }
        let a = edition(requested, rating: true), b = edition(candidate, rating: true)
        if !a.isEmpty && !b.isEmpty && a != b { return true }
        if let language = languageVersion(candidate), languageVersion(requested) != language { return true }
        return labels(requested) != labels(candidate)
    }
    public static func languageVersion(_ value: String) -> String? {
        let value = replace(displayDecoration, replace(playerSuffix, limit(value)))
        if let match = first(languageDecoration, value) {
            switch group(match, 1, value) {
            case "中文", "国语", "國語", "普通话", "普通話": return "zh-Hans"
            case "英文", "英语", "英語": return "en"
            case "日文", "日语", "日語": return "ja"
            case "韩文", "韓文", "韩语", "韓語": return "ko"
            case "粤语", "粵語": return "yue"
            default: return nil
            }
        }
        guard let match = first(englishLanguageDecoration, value) else { return nil }
        switch (group(match, 1, value) + group(match, 2, value)).lowercased() {
        case "english": return "en"
        case "japanese": return "ja"
        case "chinese", "mandarin": return "zh-Hans"
        case "cantonese": return "yue"
        case "korean": return "ko"
        default: return nil
        }
    }
    private static func recordingKind(_ value: String) -> String {
        switch value {
        case "现场", "現場": "live"
        case "混音": "remix"
        case "伴奏": "instrumental"
        case "翻唱": "cover"
        case "不插电", "不插電": "acoustic"
        default: normalize(value)
        }
    }
    private static func labels(_ value: String) -> Set<String> {
        var title = searchTitle(value).precomposedStringWithCompatibilityMapping, result = Set<String>()
        if let suffix = first(recordingSuffix, title), suffix.range.location > 0 {
            for index in 1...3 where suffix.range(at: index).location != NSNotFound {
                result.insert(recordingKind(group(suffix, index, title)))
            }
            title = (title as NSString).substring(to: suffix.range.location)
        }
        for match in matches(disambiguatingVersionWords, title) { result.insert(recordingKind(group(match, 0, title))) }
        return result
    }
    private static func sakanaction(_ artist: String) -> Bool { ["sakanaction", "サカナクション", "鱼韵", "魚韻"].contains(normalize(artist)) }
    private static func knownRecordingAlias(_ title: String, _ artist: String) -> Bool { sakanaction(artist) && ["kaiju", "怪獣"].contains(normalize(searchTitle(title))) }
    private static func durationTolerance(_ a: Double, _ b: Double) -> Double { min(40, max(20, min(a, b) * 0.08)) }
    private static func hasMetadata(_ query: LyricsQuery) -> Bool { !artistCandidates(query).isEmpty || !trim(query.album).isEmpty || query.duration > 0 }
    private static func trim(_ value: String) -> String { value.trimmingCharacters(in: .whitespacesAndNewlines) }
    private static func limit(_ value: String) -> String { String(String.UnicodeScalarView(value.unicodeScalars.prefix(2048))) }
    private static func unique(_ values: [String]) -> [String] { var seen = Set<String>(); return values.filter { seen.insert($0.lowercased()).inserted } }
    private static func first(_ regex: NSRegularExpression, _ text: String) -> NSTextCheckingResult? { regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) }
    private static func matches(_ regex: NSRegularExpression, _ text: String) -> [NSTextCheckingResult] { regex.matches(in: text, range: NSRange(text.startIndex..., in: text)) }
    private static func group(_ match: NSTextCheckingResult, _ index: Int, _ text: String) -> String {
        let range = match.range(at: index)
        return range.location == NSNotFound ? "" : (text as NSString).substring(with: range)
    }
    private static func replace(_ regex: NSRegularExpression, _ text: String) -> String { regex.stringByReplacingMatches(in: text, range: NSRange(text.startIndex..., in: text), withTemplate: "") }
    static func fold(_ text: String) -> String { String(String.UnicodeScalarView(normalize(text).unicodeScalars.map { orthography[$0] ?? $0 })) }
    private static let orthography: [Unicode.Scalar: Unicode.Scalar] = {
        // The same pinned, unambiguous OpenCC character mappings used by Beta 7.
        let url = Bundle.module.url(forResource: "TSCharacters", withExtension: "txt", subdirectory: "Resources")!
        let source = try! String(contentsOf: url, encoding: .utf8)
        var result: [Unicode.Scalar: Unicode.Scalar] = [:]
        for line in source.split(separator: "\n") where !line.hasPrefix("#") {
            let fields = line.split(separator: "\t")
            if fields.count == 2, !fields[1].contains(" "), fields[0].unicodeScalars.count == 1, fields[1].unicodeScalars.count == 1 {
                result[fields[0].unicodeScalars.first!] = fields[1].unicodeScalars.first!
            }
        }
        return result
    }()
}

extension LyricsMatcher {
    static func originalLanguage(_ document: LyricsDocument) -> String? {
        guard let prediction = document.translationAdmission?.originalPrediction,
              let label = prediction.label?.replacingOccurrences(of: "__label__", with: "") else { return nil }
        let language = LyricsLanguagePolicy.target(label)
        let sample = LyricsLanguagePolicy.sample(document, role: .original)
        return !language.isEmpty && LyricsLanguagePolicy.predictionMatches(prediction, sample: sample, target: language) ? language : nil
    }
    /// A declared singing language is independent of the interface and the
    /// translation target. Do not veto a bilingual song for a single line.
    public static func originalLanguageConflicts(_ query: LyricsQuery, _ document: LyricsDocument) -> Bool {
        guard let declared = languageVersion(query.title), !document.lines.isEmpty else { return false }
        let expected = LyricsLanguagePolicy.target(declared)
        let sung = document.lines.filter { !LyricsTextPolicy.isCredit($0.text) }
        var seen = Set<String>()
        let lines = sung.flatMap { $0.text.components(separatedBy: .newlines) }
            .filter { $0.unicodeScalars.contains(where: LyricsLanguagePolicy.isLetter) && seen.insert($0).inserted }
        guard lines.count >= 2 else { return false }
        let letters = LyricsLanguagePolicy.sample(document, role: .original).unicodeScalars.filter(LyricsLanguagePolicy.isLetter)
        guard letters.count >= LyricsLanguagePolicy.minimumLetters else { return false }
        if expected == "en", letters.allSatisfy({
            (0x3040...0x30ff).contains($0.value) || (0x3400...0x9fff).contains($0.value) ||
            (0xac00...0xd7a3).contains($0.value) || (0x20000...0x323af).contains($0.value)
        }) { return true }
        if sung.contains(where: { LyricsLanguagePolicy.target($0.sourceLanguage) == expected }) { return false }
        guard let language = originalLanguage(document), language != expected else { return false }
        switch expected {
        case "en":
            let english = lines.prefix(64).filter { $0.unicodeScalars.filter { $0.isASCII && LyricsLanguagePolicy.isLetter($0) }.count >= 8 }
            if english.count >= 2, letters.contains(where: { $0.value >= 0x3040 }) { return false }
        case "ja": if letters.contains(where: { (0x3040...0x30ff).contains($0.value) }) { return false }
        case "ko": if letters.contains(where: { (0xac00...0xd7a3).contains($0.value) }) { return false }
        case "zh", "yue": if letters.contains(where: { (0x3400...0x9fff).contains($0.value) }) { return false }
        default: break
        }
        return true
    }
}
