import Foundation

public struct LyricsQuery: Codable, Equatable, Sendable {
    public var title: String
    public var artist: String
    public var album: String
    public var duration: Double
    public var trackIdentity: String
    public var albumArtist: String
    public var preferredTranslationLanguage: String = ""
    public var bypassProviderResponseCache = false
    public init(title: String, artist: String = "", album: String = "", duration: Double = 0,
                trackIdentity: String = "", albumArtist: String = "") {
        self.title = title; self.artist = artist; self.album = album; self.duration = duration
        self.trackIdentity = trackIdentity; self.albumArtist = albumArtist
    }
}
public enum LyricsBodyQuality: String, Codable, Sendable { case usable, placeholderOnly, noLyrics, confirmedInstrumental, requestFailed, ambiguous }
public enum LyricsTranslationOrigin: String, Codable, Sendable { case none, provider, localAI }
public enum LyricsLineTranslationState: String, Codable, Sendable { case pending, translated, skipped, failed }
public enum LyricsTimeBasis: String, Codable, Sendable { case timed, estimatedEnd, untimed }
public struct LyricsProviderTranslation: Codable, Equatable, Sendable {
    public var text: String
    public var language: String?
    public var languageIsExplicit: Bool?
    public init(text: String, language: String? = nil, languageIsExplicit: Bool? = nil) {
        self.text = text; self.language = language; self.languageIsExplicit = languageIsExplicit
    }
}
public struct LyricWord: Codable, Equatable, Sendable {
    public var text: String
    public var start: Double
    public var end: Double
    public init(_ text: String, start: Double, end: Double) { self.text = text; self.start = start; self.end = end }
}
public struct LyricLine: Codable, Equatable, Sendable {
    public var start: Double
    public var end: Double
    public var text: String
    public var secondary: String?
    public var words: [LyricWord]
    public var isBackground: Bool?
    public var sourceLanguage: String?
    public var translationOrigin: LyricsTranslationOrigin = .none
    public var translationLanguage: String?
    public var translationLanguageIsExplicit: Bool?
    public var originalProviderTranslation: LyricsProviderTranslation?
    public var localAIAdmissionKey: String?
    public var translationState: LyricsLineTranslationState?
    public var translationReason: String?
    // Missing in older cached documents: unknown timing provenance, not proof
    // that a synthetic whole-track interval is a real lyric sentence.
    public var timeBasis: LyricsTimeBasis? = .timed
    public init(start: Double, end: Double, text: String, secondary: String? = nil, words: [LyricWord] = []) {
        self.start = start; self.end = end; self.text = text; self.secondary = secondary; self.words = words
    }
}
public struct LyricsMatch: Codable, Equatable, Sendable {
    public var title: String
    public var artist: String
    public var album: String
    public var duration: Double
    public var score: Double
    public var candidateID: String?
    public var trackIdentity: String
    public var artistAliases: [String] = []
    public var canonicalTitle = ""
    public var recordingTitle: String { canonicalTitle.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? title : canonicalTitle }
    public var titleAliases: [String] = []
    public init(title: String, artist: String, album: String, duration: Double, score: Double, candidateID: String? = nil, trackIdentity: String = "") {
        self.title = title; self.artist = artist; self.album = album; self.duration = duration; self.score = score
        self.candidateID = candidateID; self.trackIdentity = trackIdentity
    }
}
public struct LyricsDocument: Codable, Equatable, Sendable {
    // Keep timing and source text immutable throughout progressive translation.
    // Translation fields are updated through translationRows, avoiding a cue rebuild.
    public var lines: [LyricLine] {
        get { translationRows }
        set { translationRows = newValue; timeline = LyricsPlaybackTimeline(newValue); resetLanguageData() }
    }
    package var translationRows: [LyricLine]
    private(set) var timeline: LyricsPlaybackTimeline
    private(set) var languageData = LyricsLanguageData()
    mutating func resetLanguageData() { languageData = LyricsLanguageData() }
    public static func == (lhs: Self, rhs: Self) -> Bool {
        lhs.provider == rhs.provider && lhs.match == rhs.match && lhs.providerDataRevision == rhs.providerDataRevision &&
            lhs.bodyQuality == rhs.bodyQuality && lhs.timingRevision == rhs.timingRevision &&
            lhs.sourceSearchIncomplete == rhs.sourceSearchIncomplete && lhs.translationAdmission == rhs.translationAdmission &&
            lhs.lines == rhs.lines
    }
    public var timingRevision: Int? = LyricsParser.timingRevision
    public var sourceSearchIncomplete: Bool?
    public var hasSynchronizedTiming: Bool {
        if lines.count != 1 { return lines.count > 1 }
        let line = lines[0]
        if let basis = line.timeBasis { return basis != .untimed }
        return line.start > 0 || !line.words.isEmpty
    }
    public var provider: LyricsProvider { didSet { if provider != oldValue { resetLanguageData() } } }
    public var match: LyricsMatch? { didSet { if match != oldValue { resetLanguageData() } } }
    public var providerDataRevision = 0 { didSet { if providerDataRevision != oldValue { resetLanguageData() } } }
    public var bodyQuality: LyricsBodyQuality
    public var translationAdmission: LyricsWholeTrackAdmission?
    // Like the baseline JsonIgnore contract, admission is session-only. Reading
    // a persistent source document must re-enter the current model and rules.
    private enum CodingKeys: String, CodingKey {
        case translationRows = "lines", provider, match, providerDataRevision, bodyQuality, timingRevision, sourceSearchIncomplete
    }
    public init(from decoder: any Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        let rows = try values.decode([LyricLine].self, forKey: .translationRows)
        translationRows = rows; timeline = LyricsPlaybackTimeline(rows)
        provider = try values.decode(LyricsProvider.self, forKey: .provider)
        match = try values.decodeIfPresent(LyricsMatch.self, forKey: .match)
        providerDataRevision = try values.decode(Int.self, forKey: .providerDataRevision)
        bodyQuality = try values.decode(LyricsBodyQuality.self, forKey: .bodyQuality)
        timingRevision = try values.decodeIfPresent(Int.self, forKey: .timingRevision)
        sourceSearchIncomplete = try values.decodeIfPresent(Bool.self, forKey: .sourceSearchIncomplete)
    }
    public init(lines: [LyricLine], provider: LyricsProvider) {
        self.provider = provider; bodyQuality = LyricsTextPolicy.quality(lines)
        translationRows = bodyQuality == .usable ? lines : []
        timeline = LyricsPlaybackTimeline(translationRows)
    }
    public func binding(_ match: LyricsMatch, to query: LyricsQuery) -> LyricsDocument {
        var value = self, identity = match; identity.trackIdentity = query.trackIdentity; value.match = identity
        if !value.hasSynchronizedTiming, query.duration > 0, value.lines.count == 1, value.lines[0].start == 0, value.lines[0].end >= 86400 {
            value.lines[0].end = query.duration
            value.lines[0].words = value.lines[0].words.compactMap { word in
                guard query.duration > word.start else { return nil }
                var bounded = word; bounded.end = query.duration; return bounded
            }
        }
        return value
    }
}
public struct LyricsFrame: Equatable, Sendable {
    public var lineIndex: Int?
    public var wordIndex: Int?
    public var wordProgress: Double
}
public enum LyricsTimeline {
    public static func frame(_ document: LyricsDocument, position: Double, delayMilliseconds: Int) -> LyricsFrame {
        let empty = LyricsFrame(lineIndex: nil, wordIndex: nil, wordProgress: 0)
        guard position.isFinite else { return empty }
        let effective = position + Double(min(30000, max(-30000, delayMilliseconds))) / 1000
        guard let found = document.timeline.at(effective).active else { return empty }
        let words = document.lines[found].words
        // Display order can differ from time order. Active words win over held
        // words, and a point cue fills immediately at its timestamp.
        var active: Int?, previous: Int?
        for (index, word) in words.enumerated() where word.start <= effective {
            if word.start >= (previous.map { words[$0].start } ?? -.infinity) { previous = index }
            if effective < word.end, word.start >= (active.map { words[$0].start } ?? -.infinity) { active = index }
        }
        guard let selected = active ?? previous else { return LyricsFrame(lineIndex: found, wordIndex: nil, wordProgress: 0) }
        let word = words[selected]
        let progress = word.end <= word.start ? 1 : (effective - word.start) / (word.end - word.start)
        return LyricsFrame(lineIndex: found, wordIndex: selected, wordProgress: min(1, max(0, progress)))
    }
}
