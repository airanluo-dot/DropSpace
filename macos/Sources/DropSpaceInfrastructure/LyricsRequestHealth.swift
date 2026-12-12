import Foundation
import DropSpaceCore

/// Owned by LyricsHTTP. Catalogue and lyric endpoints cool down independently,
/// including QQ Music where both operations use the same POST URL.
struct LyricsRequestHealth {
    struct Endpoint: Hashable {
        let provider: LyricsProvider
        let search: Bool
        init(_ url: URL, qqSearch: Bool?) {
            switch url.host?.lowercased() {
            case "music.163.com": provider = .netEase
            case "c.y.qq.com", "u.y.qq.com": provider = .qqMusic
            case "lyrics.kugou.com", "songsearch.kugou.com": provider = .kugou
            case "lrclib.net": provider = .lrclib
            default: provider = .amll
            }
            search = qqSearch ?? url.path.localizedCaseInsensitiveContains("search")
        }
    }
    private struct State {
        var failures = 0, revision = 0
        var rateLimitUntil: ContinuousClock.Instant?
        var transientUntil: ContinuousClock.Instant?
    }
    private var states: [Endpoint: State] = [:]

    func admit(_ endpoint: Endpoint, now: ContinuousClock.Instant = .now) throws -> Int {
        guard let state = states[endpoint] else { return 0 }
        if let end = state.rateLimitUntil, now < end { throw DropSpaceError.unavailable("Lyrics source rate limit is active") }
        if let end = state.transientUntil, now < end { throw DropSpaceError.unavailable("Lyrics source is temporarily unavailable") }
        return state.revision
    }
    mutating func retryTransientFailures(_ provider: LyricsProvider) {
        for key in states.keys where key.provider == provider {
            states[key]?.revision += 1
            states[key]?.failures = 0
            states[key]?.transientUntil = nil
        }
    }
    mutating func succeeded(_ endpoint: Endpoint, revision: Int) {
        guard states[endpoint]?.revision == revision else { return }
        states[endpoint]?.failures = 0
        states[endpoint]?.transientUntil = nil
    }
    mutating func failed(_ endpoint: Endpoint, rateLimited: Bool = false, retryAfter: Double? = nil,
                         now: ContinuousClock.Instant = .now) {
        var state = states[endpoint] ?? State()
        state.revision += 1
        if rateLimited {
            let seconds = min(86_400, max(1, retryAfter ?? 30))
            state.rateLimitUntil = max(state.rateLimitUntil ?? now, now.advanced(by: .seconds(seconds)))
        } else {
            state.failures = min(6, state.failures + 1)
            if state.failures >= 2 || retryAfter != nil {
                let delay = state.failures >= 2 ? min(30, 2 << (state.failures - 2)) : 0
                let seconds = min(120, max(1, max(Double(delay), retryAfter ?? 0)))
                state.transientUntil = max(state.transientUntil ?? now, now.advanced(by: .seconds(seconds)))
            }
        }
        states[endpoint] = state
    }
    mutating func received(_ result: LyricsJSON, endpoint: Endpoint, revision: Int, catalog: Bool) {
        let fields: [String] = switch endpoint.provider {
        case .netEase: ["code"]
        case .qqMusic: ["code", "retcode", "subcode"]
        case .kugou: ["error_code", "errcode", "status"]
        case .amll: ["status"]
        case .localLrc, .lrclib: []
        }
        for field in fields {
            guard case .number = result[field], let code = Int(result[field].text) else { continue }
            let rejected = switch endpoint.provider {
            case .netEase: code > 0 && code != 200
            case .amll: code != 200
            case .kugou: !KugouLyricsProvider.accepted(field: field, code: code, catalog: catalog)
            default: code != 0
            }
            if rejected {
                failed(endpoint, rateLimited: code == 429 || endpoint.provider == .netEase && code == 405)
                return
            }
        }
        succeeded(endpoint, revision: revision)
    }
    mutating func received(_ error: any Error, endpoint: Endpoint, revision: Int) {
        if let http = error as? LyricsHTTPError {
            switch http.status {
            case 429: failed(endpoint, rateLimited: true, retryAfter: http.retryAfter)
            case 404: succeeded(endpoint, revision: revision)
            case 408, 500...599: failed(endpoint, retryAfter: http.retryAfter)
            default: break
            }
        } else if let url = error as? URLError {
            if url.code != .cancelled { failed(endpoint) }
        } else if error is DecodingError || error is POSIXError { failed(endpoint) }
    }

    static func retryAfter(_ header: String?, now: Date = .now) -> Double? {
        guard let value = header?.trimmingCharacters(in: .whitespacesAndNewlines) else { return nil }
        if let seconds = Double(value), seconds.isFinite, seconds >= 0 { return seconds }
        let parser = DateFormatter()
        parser.locale = Locale(identifier: "en_US_POSIX")
        parser.timeZone = TimeZone(secondsFromGMT: 0)
        parser.dateFormat = "EEE, dd MMM yyyy HH:mm:ss z"
        return parser.date(from: value)?.timeIntervalSince(now)
    }
}
