import Foundation
import DropSpaceCore

public struct KugouLyricsProvider: LyricsSource {
    public let kind = LyricsProvider.kugou
    private let http: any LyricsTransport
    public init(http: any LyricsTransport) { self.http = http }
    public func query(_ query: LyricsQuery) async throws -> LyricsDocument {
        try await self.query(query, progress: .init())
    }
    public func query(_ query: LyricsQuery, progress: LyricsSourceProgress) async throws -> LyricsDocument {
        guard query.duration.isFinite, query.duration < Double(Int64.max / 1000) else { throw DropSpaceError.invalid("Invalid recording duration") }
        var remaining = LyricsSelection.maximumCandidates, catalogRemaining = 3, attempted = Set<String>(), hashes = Set<String>()
        var failure: (any Error)?
        var best = LyricsDocument(lines: [], provider: kind)
        func readCandidates(_ root: LyricsJSON, recording: LyricsMatch? = nil) async throws {
            for (candidate, key) in Self.choose(root, query: query, recording: recording) {
                if remaining == 0 { break }
                let id = candidate.candidateID!
                guard attempted.insert(id).inserted else { continue }; remaining -= 1
                do {
                    let parameters = [("ver", "1"), ("client", "pc"), ("id", id), ("accesskey", key)]
                    var document: LyricsDocument
                    do {
                        let reply = try await http.get(LyricsHTTP.url("https://lyrics.kugou.com/download", parameters + [("fmt", "krc"), ("charset", "utf8")]))
                        try Self.validate(reply, field: "content", shape: .text)
                        document = try KugouKRCParser.parse(reply["content"].text)
                    } catch let error as DropSpaceError where Self.canRetryPlain(error) && remaining > 0 {
                        remaining -= 1
                        let reply = try await http.get(LyricsHTTP.url("https://lyrics.kugou.com/download", parameters + [("fmt", "lrc"), ("charset", "utf8")]))
                        try Self.validate(reply, field: "content", shape: .text)
                        let content = reply["content"].text
                        guard content.utf16.count <= 2 * 1024 * 1024, let bytes = Data(base64Encoded: content.filter { !$0.isWhitespace }) else { throw DropSpaceError.invalid("Invalid or oversized Kugou lyric content") }
                        document = try LyricsParser.parse(String(decoding: bytes, as: UTF8.self), provider: kind)
                    }
                    try Task.checkCancellation(); document.providerDataRevision = 2
                    if !document.lines.isEmpty {
                        document = try await progress.prepare(document.binding(candidate, to: query), query: query)
                        best = LyricsSelection.choose(best, document, query: query, primary: kind)
                    }
                } catch { if !LyricsCandidateFailure.canContinue(error) { throw error }; failure = error }
            }
        }
        let direct = try await http.get(LyricsHTTP.url("https://lyrics.kugou.com/search", [("ver", "1"), ("man", "yes"), ("client", "pc"), ("keyword", query.title), ("duration", String(Int64(max(0, query.duration) * 1000)))]))
        try Self.validate(direct, field: "candidates", shape: .array)
        try await readCandidates(direct)
        if !LyricsSelection.needsLookup(best, target: query.preferredTranslationLanguage) { return best }
        for terms in LyricsMatcher.searchTerms(query) {
            if remaining == 0 || catalogRemaining == 0 { break }
            let search = try await http.get(LyricsHTTP.url("https://songsearch.kugou.com/song_search_v2", [("keyword", terms), ("page", "1"), ("pagesize", "20"), ("platform", "WebFilter"), ("filter", "2"), ("iscorrection", "1"), ("privilege_filter", "0")]))
            try Self.validate(search, field: "data", shape: .object, catalog: true)
            guard case .array = search["data"]["lists"] else { throw DropSpaceError.invalid("Unsupported Kugou catalogue list") }
            var matches: [LyricsMatch] = []
            for item in search["data"]["lists"].array {
                let title = Self.catalogTitle(item), artist = item["SingerName"].text, album = item["AlbumName"].text, duration = item["Duration"].number
                let singers = item["Singers"].array.map { [$0["name"].text, $0["hl"].text] }
                let canonical = singers.map { $0[0] }.joined(separator: "; ")
                let aliases = singers.contains(where: { !$0[1].isEmpty }) && singers.allSatisfy({ !$0[0].isEmpty }) &&
                    LyricsMatcher.areArtistCreditsCompatible(artist, canonical) ? LyricsMatcher.projectArtists(query, sourceArtists: singers) : []
                let score = LyricsMatcher.score(query, title: title, artist: artist, album: album, duration: duration, artistAliases: aliases)
                if score >= 4, !item["FileHash"].text.isEmpty {
                    var match = LyricsMatch(title: title, artist: artist, album: album, duration: duration, score: score, candidateID: item["FileHash"].text)
                    match.artistAliases = aliases; matches.append(match)
                }
            }
            let ordered = LyricsSelection.ordered(matches, query: query) { $0 }
            for recording in ordered {
                if remaining == 0 || catalogRemaining == 0 { break }
                let hash = recording.candidateID!
                guard hashes.insert(hash.lowercased()).inserted else { continue }; catalogRemaining -= 1
                do {
                    let reply = try await http.get(LyricsHTTP.url("https://lyrics.kugou.com/search", [("ver", "1"), ("man", "yes"), ("client", "pc"), ("hash", hash)]))
                    try Self.validate(reply, field: "candidates", shape: .array)
                    try await readCandidates(reply, recording: recording)
                } catch { if !LyricsCandidateFailure.canContinue(error) { throw error }; failure = error }
            }
            if !LyricsSelection.needsLookup(best, target: query.preferredTranslationLanguage) { break }
        }
        if let failure, LyricsSelection.needsLookup(best, target: query.preferredTranslationLanguage) { throw failure }
        return best
    }
    private static func choose(_ root: LyricsJSON, query: LyricsQuery, recording: LyricsMatch?) -> [(LyricsMatch, String)] {
        var candidates: [(LyricsMatch, String)] = []
        for item in root["candidates"].array {
            let title = item["song"].text, artist = item["singer"].text
            var album = item["album"].text, duration = item["duration"].number / 1000
            var aliases = [String]()
            if let recording, LyricsMatcher.areTitlesEquivalent(recording.title, title), LyricsMatcher.areArtistCreditsCompatible(recording.artist, artist) {
                aliases = recording.artistAliases
                if duration <= 0 { duration = recording.duration }
                if album.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { album = recording.album }
            }
            let score = LyricsMatcher.score(query, title: title, artist: artist, album: album, duration: duration, artistAliases: aliases)
            if score >= 4, !item["id"].text.isEmpty, !item["accesskey"].text.isEmpty {
                var match = LyricsMatch(title: title, artist: artist, album: album, duration: duration, score: score, candidateID: item["id"].text)
                match.artistAliases = aliases
                candidates.append((match, item["accesskey"].text))
            }
        }
        return LyricsSelection.ordered(candidates, query: query) { $0.0 }
    }
    static func accepted(field: String, code: Int, catalog: Bool) -> Bool {
        field == "status" ? code == (catalog ? 1 : 200) : field == "errcode" && !catalog ? [0, 200].contains(code) : code == 0
    }
    private enum Shape { case array, object, text }
    private static func validate(_ value: LyricsJSON, field: String, shape: Shape, catalog: Bool = false) throws {
        guard value.isObject else { throw DropSpaceError.invalid("Unsupported Kugou response shape") }
        for property in ["error_code", "errcode", "status"] where !value[property].isNull {
            guard case .number = value[property], value[property].number.rounded() == value[property].number else { throw DropSpaceError.invalid("Unsupported Kugou response status") }
            let code = Int(value[property].text) ?? -1
            let success = accepted(field: property, code: code, catalog: catalog)
            if !success { throw DropSpaceError.unavailable("Kugou rejected the request (\(value[property].text))") }
        }
        switch (shape, value[field]) {
        case (.array, .array), (.object, .object), (.text, .string): break
        default: throw DropSpaceError.invalid("Unsupported Kugou response payload")
        }
    }
    private static func canRetryPlain(_ error: DropSpaceError) -> Bool { switch error { case .invalid, .limit: true; default: false } }
    private static func catalogTitle(_ item: LyricsJSON) -> String {
        let title = item["SongName"].text.trimmingCharacters(in: .whitespacesAndNewlines), suffix = item["Suffix"].text.trimmingCharacters(in: .whitespacesAndNewlines)
        return title.isEmpty || suffix.isEmpty || LyricsMatcher.normalize(title).hasSuffix(LyricsMatcher.normalize(suffix)) ? title : title + " " + suffix
    }
}
