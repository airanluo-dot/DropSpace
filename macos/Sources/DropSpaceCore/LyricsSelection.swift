import Foundation

public enum LyricsSelection {
    public static let online: [LyricsProvider] = [.netEase, .qqMusic, .kugou, .lrclib, .amll]
    public static let maximumCandidates = 6
    public static func usable(_ document: LyricsDocument) -> Bool {
        !document.lines.isEmpty || document.bodyQuality == .confirmedInstrumental && document.match != nil
    }
    public static func validate(_ document: LyricsDocument, query: LyricsQuery) -> LyricsDocument {
        if document.bodyQuality == .ambiguous { return document }
        let empty = LyricsDocument(lines: [], provider: document.provider)
        guard var match = document.match, !(match.candidateID ?? "").trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              query.trackIdentity.isEmpty || match.trackIdentity.isEmpty || query.trackIdentity == match.trackIdentity else { return empty }
        match.score = LyricsMatcher.score(query, match)
        guard match.score >= 4, !LyricsMatcher.originalLanguageConflicts(query, document) else { return empty }
        var value = document
        value.bodyQuality = LyricsTextPolicy.quality(value.lines, confirmedInstrumental: document.bodyQuality == .confirmedInstrumental)
        if value.bodyQuality != .usable { value.lines = [] }
        match.trackIdentity = query.trackIdentity; value.match = match
        return value
    }
    public static func target(_ language: String?) -> String { LyricsLanguagePolicy.target(language) }
    public static func trustedTarget(_ document: LyricsDocument, target language: String) -> Bool {
        LyricsLanguagePolicy.hasMatchingProvider(document, target: language)
    }
    public static func completeTarget(_ document: LyricsDocument, target language: String) -> Bool {
        LyricsLanguagePolicy.completeTarget(document, target: language)
    }
    public static func needsLookup(_ document: LyricsDocument, target language: String) -> Bool {
        if document.lines.isEmpty { return document.bodyQuality != .confirmedInstrumental }
        if target(language).isEmpty || trustedTarget(document, target: language) { return false }
        return !LyricsLanguagePolicy.current(document, target: language) || document.translationAdmission?.decision == .allowAI
    }
    public static func needsMoreSources(_ query: LyricsQuery, _ document: LyricsDocument) -> Bool {
        guard let match = document.match else { return true }
        return needsLookup(document, target: query.preferredTranslationLanguage) ||
            !hasAllEvidence(query, match) || LyricsMatcher.needsRecordingComparison(query, match) ||
            document.bodyQuality != .confirmedInstrumental && !document.hasSynchronizedTiming
    }
    public static func sourceRank(_ provider: LyricsProvider, primary: LyricsProvider, backup: LyricsProvider?) -> Int {
        if provider == primary { return 0 }; if provider == backup { return 1 }
        return (online + [.localLrc]).firstIndex(of: provider).map { $0 + 2 } ?? Int.max
    }

    public static func sameRelease(_ requested: String, _ candidate: String) -> Bool {
        func name(_ text: String) -> String {
            let suffix = [" - Single", " - EP"].first { text.lowercased().hasSuffix($0.lowercased()) }
            return LyricsMatcher.normalize(String(text.dropLast(suffix?.count ?? 0)))
        }
        let a = name(requested)
        return !a.isEmpty && a == name(candidate)
    }
    public static func recordingEvidence(_ query: LyricsQuery, _ match: LyricsMatch?) -> Int {
        guard let match else { return 0 }
        let artist = !LyricsMatcher.artistCandidates(query).isEmpty && !match.artist.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        let duration = query.duration > 0 && match.duration > 0 && abs(query.duration - match.duration) <= 2
        return (artist ? 1 : 0) + (sameRelease(query.album, match.album) ? 1 : 0) + (duration ? 1 : 0)
    }
    public static func hasAllEvidence(_ query: LyricsQuery, _ match: LyricsMatch?) -> Bool {
        let expected = 1 + (query.album.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? 0 : 1) + (query.duration > 0 ? 1 : 0)
        return !LyricsMatcher.artistCandidates(query).isEmpty && recordingEvidence(query, match) == expected
    }
    public static func canUpgrade(_ current: LyricsDocument, to candidate: LyricsDocument) -> Bool {
        guard let first = current.match, let second = candidate.match, !candidate.lines.isEmpty,
              !current.hasSynchronizedTiming || candidate.hasSynchronizedTiming,
              wordCoverage(current) == 0 || wordCoverage(candidate) > 0,
              !LyricsMatcher.hasVersionConflict(first.recordingTitle, second.recordingTitle),
              !LyricsMatcher.hasVersionConflict(second.recordingTitle, first.recordingTitle) else { return false }
        if first.duration > 0 && second.duration > 0 && abs(first.duration - second.duration) > 2 { return false }
        if let a = LyricsMatcher.originalLanguage(current), let b = LyricsMatcher.originalLanguage(candidate), a != b { return false }
        if current.provider == candidate.provider, first.candidateID != nil, first.candidateID == second.candidateID { return true }
        let title = ([first.recordingTitle] + first.titleAliases).contains { left in
            ([second.recordingTitle] + second.titleAliases).contains { LyricsMatcher.areTitlesEquivalent(left, $0) }
        }
        let credits = ([first.artist] + first.artistAliases).contains { left in
            ([second.artist] + second.artistAliases).contains { LyricsMatcher.areArtistCreditsCompatible(left, $0) }
        }
        return title && credits && (first.duration > 0 && second.duration > 0 || sameRelease(first.album, second.album))
    }

    /// Keep the six body reads useful even when several catalogue rows describe
    /// the same release. An equally credible conflicting edition gets a slot.
    public static func ordered<T>(_ candidates: [T], query: LyricsQuery, describe: (T) -> LyricsMatch) -> [T] {
        let ranks = candidates.map { value in
            let match = describe(value)
            return (match: match, evidence: recordingEvidence(query, match), spelling: LyricsMatcher.spellingMatch(query, match))
        }
        var order = ranks.indices.sorted { i, j in
            let a = ranks[i], b = ranks[j]
            if (a.match.score >= 4) != (b.match.score >= 4) { return a.match.score >= 4 }
            if a.evidence != b.evidence { return a.evidence > b.evidence }
            if a.spelling != b.spelling { return !a.spelling }
            if a.match.score != b.match.score { return a.match.score > b.match.score }
            return LyricsMatcher.durationError(query, a.match.duration) < LyricsMatcher.durationError(query, b.match.duration)
        }
        if let index = order.first, LyricsMatcher.needsRecordingComparison(query, ranks[index].match),
           let conflict = order.dropFirst().firstIndex(where: {
               ranks[$0].match.score >= 4 && ranks[$0].evidence == ranks[index].evidence &&
               LyricsMatcher.conflictingCandidates(query, ranks[index].match, ranks[$0].match)
           }) {
            let other = order.remove(at: conflict); order.insert(other, at: 1)
        }
        return order.map { candidates[$0] }
    }

    private struct Quality {
        let duration: Double
        let timed: Double
        let words: Double
        init(_ document: LyricsDocument, expected: Double) {
            let actual = document.match?.duration ?? 0
            let hasDuration = actual.isFinite && actual > 0
            duration = expected > 0 && hasDuration ? max(0, 1 - max(0, abs(expected - actual) - 1) / expected) : 0
            let limit = expected > 0 ? expected + 2 : hasDuration ? actual + 2 : 86_400
            var count = 0, sung = 0, covered = 0, zeroStart = 0, multipleStarts = false
            var firstStart: Double?
            func compact(_ text: String) -> String {
                String(String.UnicodeScalarView(text.unicodeScalars.filter { !CharacterSet.whitespacesAndNewlines.contains($0) }))
            }
            for line in document.lines where !LyricsTextPolicy.isCredit(line.text) {
                let text = compact(line.text) as NSString
                guard text.length > 0 else { continue }
                if let firstStart { multipleStarts = multipleStarts || line.start != firstStart } else { firstStart = line.start }
                count += text.length
                guard line.start >= 0, line.end > line.start, line.end <= limit, line.timeBasis != .untimed else { continue }
                let previous = covered
                var cursor = 0, previousEnd = line.start
                for word in line.words where word.start >= previousEnd && word.end > word.start && word.end <= line.end {
                    let value = compact(word.text)
                    guard !value.isEmpty else { continue }
                    let found = text.range(of: value, options: .literal, range: NSRange(location: cursor, length: text.length - cursor))
                    guard found.location != NSNotFound else { continue }
                    covered += found.length; cursor = NSMaxRange(found); previousEnd = word.end
                }
                if line.start > 0 || covered > previous { sung += text.length }
                else { zeroStart += text.length }
            }
            if multipleStarts { sung += zeroStart }
            timed = Double(sung) / Double(max(count, 1)); words = Double(covered) / Double(max(count, 1))
        }
    }
    public static func wordCoverage(_ document: LyricsDocument) -> Double {
        document.lines.contains(where: { !$0.words.isEmpty }) ? Quality(document, expected: 0).words : 0
    }

    /// Strict recording identity precedes timing quality and user source order.
    public static func choose(_ current: LyricsDocument, _ candidate: LyricsDocument, query: LyricsQuery,
                              primary: LyricsProvider, backup: LyricsProvider? = nil) -> LyricsDocument {
        guard usable(candidate) else { return current }
        guard usable(current) else { return candidate }
        let target = query.preferredTranslationLanguage
        let a = recordingEvidence(query, candidate.match), b = recordingEvidence(query, current.match)
        if a != b { return a > b ? candidate : current }
        let typoA = candidate.match.map { LyricsMatcher.spellingMatch(query, $0) } ?? false
        let typoB = current.match.map { LyricsMatcher.spellingMatch(query, $0) } ?? false
        if typoA != typoB { return typoA ? current : candidate }
        if candidate.lines.isEmpty != current.lines.isEmpty { return candidate.lines.isEmpty ? current : candidate }
        if candidate.hasSynchronizedTiming != current.hasSynchronizedTiming { return candidate.hasSynchronizedTiming ? candidate : current }
        if !target.isEmpty {
            let fullA = completeTarget(candidate, target: target), fullB = completeTarget(current, target: target)
            if fullA != fullB { return fullA ? candidate : current }
            let nativeA = trustedTarget(candidate, target: target), nativeB = trustedTarget(current, target: target)
            if nativeA != nativeB { return nativeA ? candidate : current }
        }
        if candidate.provider != current.provider {
            return sourceRank(candidate.provider, primary: primary, backup: backup) <
                sourceRank(current.provider, primary: primary, backup: backup) ? candidate : current
        }
        let left = Quality(candidate, expected: query.duration), right = Quality(current, expected: query.duration)
        if (left.words > 0) != (right.words > 0) { return left.words > 0 ? candidate : current }
        if left.duration != right.duration { return left.duration > right.duration ? candidate : current }
        if left.timed != right.timed { return left.timed > right.timed ? candidate : current }
        if left.words != right.words { return left.words > right.words ? candidate : current }
        if candidate.match?.score != current.match?.score { return (candidate.match?.score ?? 0) > (current.match?.score ?? 0) ? candidate : current }
        return (candidate.match?.candidateID ?? "").utf16.lexicographicallyPrecedes((current.match?.candidateID ?? "").utf16) ? candidate : current
    }
}
