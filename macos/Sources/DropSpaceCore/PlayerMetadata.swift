import Foundation

/// The accessibility adapter forwards only semantic nodes from a playback
/// region. Arbitrary window titles, list selections and search text are never
/// interpreted as the recording or submitted to a lyrics provider.
public struct PlayerMetadata: Equatable, Sendable {
    public var title = ""
    public var artist = ""
    public var album = ""
    public var artworkURL: URL?
    public var timeline: PlaybackTimeline?
    public init() {}
}

public struct PlaybackTimeline: Equatable, Sendable {
    public let position: Double
    public let duration: Double
    public init?(position: Double, duration: Double) {
        guard duration.isFinite, position.isFinite, (0...86400).contains(duration), duration > 0,
              (0...duration).contains(position) else { return nil }
        self.position = position; self.duration = duration
    }
    public static func seconds(_ text: String) -> Double? {
        let fields = text.trimmingCharacters(in: .whitespacesAndNewlines).split(separator: ":", omittingEmptySubsequences: false)
        guard fields.count == 2 || fields.count == 3, let first = fields.first, (1...3).contains(first.count),
              first.allSatisfy(\.isNumber), let firstValue = Int(first) else { return nil }
        var total = firstValue
        for field in fields.dropFirst() {
            guard field.count == 2, field.allSatisfy(\.isNumber), let value = Int(field), (0..<60).contains(value) else { return nil }
            total = total * 60 + value
        }
        return Double(total)
    }
    public static func pair(_ text: String) -> Self? {
        guard text.contains(":") else { return nil }
        let values = text.lowercased().split(whereSeparator: { $0 == "/" || $0 == "／" })
        if values.count == 2, let current = seconds(String(values[0])), let total = seconds(String(values[1])) {
            return Self(position: current, duration: total)
        }
        // VoiceOver player descriptions can speak both values without a slash.
        let lower = text.lowercased()
        guard [" of ", " out of ", "共", "总时长", "總時長"].contains(where: lower.contains) else { return nil }
        let stamps = text.split(whereSeparator: { !$0.isNumber && $0 != ":" }).compactMap { seconds(String($0)) }
        guard stamps.count == 2 else { return nil }
        return Self(position: stamps[0], duration: stamps[1])
    }
    /// A number from a volume slider cannot become a seek capability. Check
    /// both the labeled progress control and its correspondence to elapsed time.
    public func sliderRange(minimum: Double, maximum: Double, value: Double) -> ClosedRange<Double>? {
        guard minimum.isFinite, maximum.isFinite, maximum > minimum, value.isFinite,
              (minimum...maximum).contains(value) else { return nil }
        let sampled = (value - minimum) * duration / (maximum - minimum)
        guard abs(sampled - position) <= max(2, duration * 0.012) else { return nil }
        return minimum...maximum
    }
}

public enum PlayerArtworkSource {
    /// Artwork URLs originate in a connected player, not in a general URL field.
    /// Never let a player direct an implicit request to a local address or custom host.
    public static func url(_ url: URL, player: String) -> URL? {
        guard url.scheme == "https" || url.scheme == "http", url.port == nil || url.port == 443,
              url.user == nil, url.password == nil, let host = url.host?.lowercased(),
              !url.path.isEmpty, url.absoluteString.utf8.count <= 2048 else { return nil }
        let valid: Bool
        switch player {
        case "com.spotify.client":
            valid = ["i.scdn.co", "mosaic.scdn.co", "image-cdn-ak.spotifycdn.com", "image-cdn-fa.spotifycdn.com"].contains(host)
        case "com.netease.163music":
            valid = ["p1.music.126.net", "p2.music.126.net", "p3.music.126.net", "p4.music.126.net"].contains(host)
        case "com.tencent.QQMusicMac":
            valid = ["y.gtimg.cn", "qpic.y.qq.com"].contains(host)
        case "com.kugou.mac.Music":
            valid = ["imgessl.kugou.com", "imge.kugou.com"].contains(host)
        default: valid = false
        }
        guard valid else { return nil }
        if url.scheme == "https" { return url }
        // Older player views still publish http artwork links. Upgrade only
        // the approved CDN host and never transmit a cleartext request.
        var components = URLComponents(url: url, resolvingAgainstBaseURL: false)
        components?.scheme = "https"
        return components?.url
    }
}

public enum PlayerSessionSelection {
    /// Keep the selected playing session stable. A stopped but connected app
    /// must never hide a paused track or the only actionable transport.
    public static func select(_ candidates: [MediaSnapshot], current: String) -> MediaSnapshot {
        let actual = candidates.filter { $0.hasSession && !$0.isBroadcastOnly }
        if actual.isEmpty {
            return candidates.first { $0.isBroadcastOnly && $0.playing && $0.sourceID == current }
                ?? candidates.first { $0.isBroadcastOnly && $0.playing }
                ?? candidates.first { $0.isBroadcastOnly && $0.sourceID == current }
                ?? candidates.first { $0.isBroadcastOnly }
                ?? MediaSnapshot()
        }
        return actual.first { $0.playing && $0.sourceID == current }
            ?? actual.first { $0.playing && !$0.title.isEmpty }
            ?? actual.first(where: \.playing)
            ?? actual.first { $0.sourceID == current && !$0.title.isEmpty }
            ?? actual.first { !$0.title.isEmpty }
            ?? actual.first
            ?? MediaSnapshot()
    }
}

/// A playback region is a labeled now-playing group or the smallest group
/// containing playback and skip controls. No playlist/table rows are admitted.
public struct PlayerControlField: Sendable {
    public let identifier: String
    public let label: String
    public let text: String
    public let url: URL?
    public init(identifier: String, label: String, text: String, url: URL?) {
        self.identifier = identifier
        self.label = label
        self.text = text
        self.url = url
    }

    public var normalized: String {
        (identifier + label).lowercased().filter { $0.isLetter || $0.isNumber }
    }
    public var isProgress: Bool {
        let name = normalized
        guard !["volume", "音量", "loudness"].contains(where: name.contains) else { return false }
        return ["playbackposition", "seekslider", "seekbar", "trackposition", "playbackprogress", "playprogress",
                "songprogress", "progressbar", "trackprogress", "progressslider", "playerprogress",
                "播放进度", "播放進度", "歌曲进度", "歌曲進度", "进度条", "進度條", "進度列"].contains(where: name.contains)
    }
}

public extension PlayerMetadata {
    static func read(_ fields: [PlayerControlField], player: String) -> Self {
        var titles = [String](), artists = [String](), albums = [String]()
        var times = [Double]()
        var elapsed: Double?, duration: Double?
        var artwork: Set<URL> = []
        var result = Self()
        for field in fields {
            if let url = field.url, let trusted = PlayerArtworkSource.url(url, player: player) {
                artwork.insert(trusted)
            }
            let raw = field.text.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !raw.isEmpty, raw.utf16.count <= 512 else { continue }
            let (name, text) = field.labeledValue(raw)
            guard !text.isEmpty else { continue }
            let path = field.url.map { ($0.path + "/" + ($0.fragment ?? "")).lowercased() } ?? ""
            if ["songname", "tracktitle", "trackname", "songtitle", "currenttitle", "nowplayingtitle", "playingtitle",
                "歌曲名", "歌曲标题", "歌曲標題", "曲名", "歌名", "正在播放"].contains(where: name.contains)
                || name == "title" || name == "nowplaying" || path.contains("/song?") || path.contains("/song/") || path.contains("/songdetail/") {
                if !titles.contains(text) { titles.append(text) }
            } else if ["artist", "singer", "performer", "歌手", "艺术家", "藝術家", "藝人"].contains(where: name.contains)
                || path.contains("/artist") || path.contains("/singer") {
                if !artists.contains(text) { artists.append(text) }
            } else if name.contains("album") || name.contains("专辑") || name.contains("專輯") || path.contains("/album") {
                if !albums.contains(text) { albums.append(text) }
            } else if let pair = PlaybackTimeline.pair(text) {
                result.timeline = pair
            } else if let seconds = PlaybackTimeline.seconds(text) {
                if ["elapsed", "playedtime", "currenttime", "已播放", "已播", "当前时间", "目前時間"].contains(where: name.contains) {
                    elapsed = seconds
                } else if ["total", "duration", "时长", "時長", "总时间", "總時間"].contains(where: name.contains) {
                    duration = seconds
                }
                if times.last != seconds { times.append(seconds) }
            }
        }
        // No content from ambiguous lists reaches the network lyric path.
        guard titles.count == 1 else { return Self() }
        result.title = titles[0]
        if artists.count <= 12 { result.artist = artists.joined(separator: " / ") }
        if albums.count == 1 { result.album = albums[0] }
        if artwork.count == 1 { result.artworkURL = artwork.first }
        if result.timeline == nil {
            if let elapsed, let duration {
                result.timeline = PlaybackTimeline(position: elapsed, duration: duration)
            } else if times.count == 2 {
                // An explicit label wins over traversal order.
                let firstIsTotal = times[0] == duration || times[1] == elapsed
                result.timeline = PlaybackTimeline(position: times[firstIsTotal ? 1 : 0], duration: times[firstIsTotal ? 0 : 1])
            }
        }
        return result
    }
}

private extension PlayerControlField {
    /// Some native and web players expose the label and value together in
    /// AXDescription. Only consume known prefixes, preserving colons in titles.
    func labeledValue(_ raw: String) -> (String, String) {
        if let colon = raw.firstIndex(where: { $0 == ":" || $0 == "：" }) {
            let key = raw[..<colon].lowercased().filter { !$0.isWhitespace }
            if ["title", "tracktitle", "trackname", "songname", "songtitle", "nowplaying", "artist", "singer",
                "performer", "album", "elapsed", "currenttime", "duration", "total", "歌曲名", "歌曲名称", "歌曲名稱",
                "歌曲标题", "歌曲標題", "曲名", "歌名", "正在播放", "歌手", "艺术家", "藝術家", "藝人", "专辑",
                "專輯", "已播放", "已播", "当前时间", "目前時間", "时长", "時長", "总时长", "總時長"].contains(key) {
                return (key, raw[raw.index(after: colon)...].trimmingCharacters(in: .whitespacesAndNewlines))
            }
        }
        return (normalized, raw)
    }
}
