import Foundation
import DropSpaceCore

public struct LRCLibLyricsProvider: LyricsSource {
    public let kind = LyricsProvider.lrclib
    private let http: any LyricsTransport
    public init(http: any LyricsTransport) { self.http = http }
    public func query(_ query: LyricsQuery) async throws -> LyricsDocument {
        try await self.query(query, progress: .init())
    }
    public func query(_ query: LyricsQuery, progress: LyricsSourceProgress) async throws -> LyricsDocument {
        guard query.duration.isFinite, query.duration < Double(Int64.max) else { throw DropSpaceError.invalid("Invalid recording duration") }
        let artists = LyricsMatcher.artistCandidates(query)
        let checkRelease = query.duration > 0 && !artists.isEmpty && !query.album.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        // A later bilingual catalogue row can invalidate the first exact result.
        // Compare all originals for this release before exposing any of them.
        var held: [LyricsDocument] = [], attempted = Set<String>()
        var best = LyricsDocument(lines: [], provider: kind), lastFailure: (any Error)?
        func accept(_ row: LyricsJSON, _ match: LyricsMatch, exact: Bool = false) async throws {
            guard let id = match.candidateID, !attempted.contains(id) else { return }
            if !exact { attempted.insert(id) }
            let parsed = try parse(row).binding(match, to: query)
            if exact && !parsed.lines.isEmpty { attempted.insert(id) }
            let document = try await progress.prepare(parsed, query: query, publish: !checkRelease)
            guard LyricsSelection.usable(document) else { return }
            if checkRelease { held.append(document) }
            best = LyricsSelection.choose(best, document, query: query, primary: kind)
        }
        if checkRelease {
            for artist in LyricsMatcher.searchArtists(query).prefix(2) {
                do {
                    let row = try await http.get(LyricsHTTP.url("https://lrclib.net/api/get", [("track_name", query.title), ("artist_name", artist), ("album_name", query.album), ("duration", String(Int64(query.duration)))]))
                    guard row.isObject, !row["id"].text.isEmpty, case .string = row["trackName"] else { throw DropSpaceError.invalid("Unsupported LRCLIB exact response") }
                    let match = match(row, query)
                    if match.score >= 4 { try await accept(row, match, exact: true) }
                } catch let error as LyricsHTTPError where [400, 404].contains(error.status) { continue }
                catch { if !LyricsCandidateFailure.canContinue(error) { throw error }; lastFailure = error }
            }
        }
        for term in LyricsMatcher.searchTerms(query) {
            if attempted.count == LyricsSelection.maximumCandidates { break }
            let response = try await http.get(LyricsHTTP.url("https://lrclib.net/api/search", [("q", term)]))
            guard case .array = response else { throw DropSpaceError.invalid("Unsupported LRCLIB search response") }
            let rows = response.array
            if checkRelease, let artist = artists.first, let verified = try await compareOriginals(rows, query, artist: artist) {
                return try await progress.prepare(verified, query: query)
            }
            var candidates: [(LyricsJSON, LyricsMatch)] = []
            for row in rows {
                try Task.checkCancellation()
                let body = !row["syncedLyrics"].text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || !row["plainLyrics"].text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                guard body || row["instrumental"].flag == true, !row["id"].text.isEmpty else { continue }
                let match = match(row, query)
                if match.score >= 4 { candidates.append((row, match)) }
            }
            for (row, match) in LyricsSelection.ordered(candidates, query: query, describe: { $0.1 }) {
                if attempted.count == LyricsSelection.maximumCandidates { break }
                do { try await accept(row, match) }
                catch { if !LyricsCandidateFailure.canContinue(error) { throw error }; lastFailure = error }
            }
            if !best.lines.isEmpty, !LyricsSelection.needsLookup(best, target: query.preferredTranslationLanguage) { break }
        }
        for document in held { try Task.checkCancellation(); await progress.report(document) }
        if let lastFailure, best.lines.isEmpty || LyricsSelection.needsLookup(best, target: query.preferredTranslationLanguage) { throw lastFailure }
        return best
    }

    private func match(_ row: LyricsJSON, _ query: LyricsQuery) -> LyricsMatch {
        var match = LyricsMatch(title: row["trackName"].text, artist: row["artistName"].text, album: row["albumName"].text,
                                duration: row["duration"].number, score: 0, candidateID: row["id"].text)
        match.score = LyricsMatcher.score(query, match)
        return match
    }
    private func parse(_ value: LyricsJSON) throws -> LyricsDocument {
        var text = value["syncedLyrics"].text
        if text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { text = value["plainLyrics"].text }
        var document = try LyricsParser.parse(text, provider: kind)
        document.providerDataRevision = 2
        if document.lines.isEmpty, value["instrumental"].flag == true { document.bodyQuality = .confirmedInstrumental }
        return document
    }

    /// A title's script is not evidence of the language sung. On a conflict,
    /// require a distinct ID with the same sung text under the alternate title.
    private func compareOriginals(_ rows: [LyricsJSON], _ query: LyricsQuery, artist: String) async throws -> LyricsDocument? {
        let artists = LyricsMatcher.artistCandidates(query)
        var entries: [(LyricsJSON, LyricsMatch)] = [], names: [String] = []
        for row in rows {
            try Task.checkCancellation()
            let seconds = row["duration"].number, credit = row["artistName"].text, album = row["albumName"].text
            guard seconds > 0, abs(seconds - query.duration) <= 3, !row["id"].text.isEmpty else { continue }
            let (singer, alias) = Self.pair(credit)
            guard let confirmed = artists.first(where: { LyricsMatcher.areArtistCreditsCompatible($0, credit) ||
                Self.differentScripts(singer, alias) && LyricsMatcher.areArtistCreditsCompatible($0, alias) }),
                LyricsSelection.sameRelease(query.album, album) || album.lowercased() == (confirmed + " - " + query.album).lowercased() else { continue }
            let title = row["trackName"].text, (name, alternate) = Self.pair(title)
            let sameAlternate = !alternate.isEmpty && LyricsMatcher.areTitlesEquivalent(query.title, alternate)
            guard sameAlternate || LyricsMatcher.areTitlesEquivalent(query.title, name),
                  !LyricsMatcher.hasVersionConflict(query.title, title), !LyricsMatcher.hasVersionConflict(title, query.title) else { continue }
            var match = match(row, query)
            if !alternate.isEmpty { match.titleAliases = [name, alternate] }
            if credit != confirmed { match.artistAliases = [confirmed] }
            match.score = LyricsMatcher.score(query, match)
            entries.append((row, match))
            let other = sameAlternate ? name : alternate
            if names.count < 2, Self.differentScripts(query.title, other), !names.contains(where: { $0.lowercased() == other.lowercased() }) { names.append(other) }
        }
        guard let name = names.first, entries.count >= 2 else { return nil }
        let options = try entries.compactMap { row, match -> (LyricsDocument, Set<String>)? in
            try Task.checkCancellation()
            let document = try parse(row).binding(match, to: query)
            let fragments = Self.fragments(document)
            return fragments.count >= 24 ? (document, fragments) : nil
        }
        guard let first = options.first, options.dropFirst().contains(where: { !Self.agrees(first.1, $0.1) }) else { return nil }
        var ambiguous = LyricsDocument(lines: [], provider: kind)
        ambiguous.bodyQuality = .ambiguous
        guard names.count == 1 else { return ambiguous }
        let response = try await http.get(LyricsHTTP.url("https://lrclib.net/api/search",
            [("track_name", name), ("artist_name", artist), ("album_name", query.album)]))
        guard case .array = response else { throw DropSpaceError.invalid("Unsupported LRCLIB alias response") }
        let referenceBodies = try response.array.compactMap { row -> (String, Set<String>)? in
            try Task.checkCancellation()
            let id = row["id"].text, seconds = row["duration"].number
            guard !id.isEmpty, seconds > 0, abs(seconds - query.duration) <= 3,
                  LyricsMatcher.areTitlesEquivalent(name, row["trackName"].text),
                  LyricsMatcher.areArtistCreditsCompatible(artist, row["artistName"].text),
                  LyricsSelection.sameRelease(query.album, row["albumName"].text) else { return nil }
            let fragments = try Self.fragments(parse(row))
            return fragments.count >= 24 ? (id, fragments) : nil
        }
        let confirmed = options.filter { document, fragments in
            (document.match?.score ?? 0) >= 4 && referenceBodies.contains { id, reference in
                id != document.match?.candidateID && Self.agrees(reference, fragments)
            }
        }
        guard let witness = confirmed.first, confirmed.dropFirst().allSatisfy({ Self.agrees(witness.1, $0.1) }) else { return ambiguous }
        return confirmed.dropFirst().reduce(witness.0) { LyricsSelection.choose($0, $1.0, query: query, primary: kind) }
    }
    private static func pair(_ value: String) -> (String, String) {
        guard value.hasSuffix(")"), let index = value.lastIndex(of: "("), index != value.startIndex else { return (value, "") }
        return (String(value[..<index]).trimmingCharacters(in: .whitespaces),
                String(value[value.index(after: index)..<value.index(before: value.endIndex)]).trimmingCharacters(in: .whitespaces))
    }
    private static func differentScripts(_ left: String, _ right: String) -> Bool {
        func latin(_ value: String) -> Bool {
            let letters = value.unicodeScalars.filter(LyricsLanguagePolicy.isLetter)
            return !letters.isEmpty && letters.allSatisfy { $0.value < 0x250 }
        }
        func other(_ value: String) -> Bool { value.unicodeScalars.filter { $0.value >= 0x250 && LyricsLanguagePolicy.isLetter($0) }.count >= 2 }
        return latin(left) && other(right) || latin(right) && other(left)
    }
    private static func fragments(_ document: LyricsDocument) -> Set<String> {
        let sung = document.lines.lazy.filter { !LyricsTextPolicy.isCredit($0.text) }.flatMap { $0.text.unicodeScalars }
        let letters = Array(sung.filter(LyricsLanguagePolicy.isLetter).prefix(4096))
        guard letters.count >= 8 else { return [] }
        return Set((0...(letters.count - 8)).map { String(String.UnicodeScalarView(letters[$0..<$0 + 8])).lowercased() })
    }
    private static func agrees(_ a: Set<String>, _ b: Set<String>) -> Bool {
        a.intersection(b).count * 10 >= max(a.count, b.count) * 7
    }
}

enum LyricsCandidateFailure {
    static func canContinue(_ error: any Error) -> Bool {
        if error is CancellationError || Task.isCancelled { return false }
        if let http = error as? LyricsHTTPError { return [404, 408].contains(http.status) || (500...599).contains(http.status) }
        if error is DecodingError || error is URLError || error is POSIXError { return true }
        if let native = error as? DropSpaceError { switch native { case .invalid, .limit, .storage: return true; default: return false } }
        return (error as NSError).domain == XMLParser.errorDomain
    }
}
