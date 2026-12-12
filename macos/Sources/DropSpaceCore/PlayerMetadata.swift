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
        let values = text.split(whereSeparator: { $0 == "/" || $0 == "／" })
        guard values.count == 2, let current = seconds(String(values[0])), let total = seconds(String(values[1])) else { return nil }
        return Self(position: current, duration: total)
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
        guard url.scheme == "https", url.port == nil || url.port == 443,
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
        return valid ? url : nil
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
        ["playbackposition", "seekslider", "seekbar", "trackposition", "playbackprogress", "songprogress", "progressbar",
         "播放进度", "播放進度", "歌曲进度", "歌曲進度", "进度条", "進度列"].contains(where: normalized.contains)
    }
}

public extension PlayerMetadata {
    static func read(_ fields: [PlayerControlField], player: String) -> Self {
        var titles = [String](), artists = [String](), albums = [String]()
        var times = [Double]()
        var artwork: Set<URL> = []
        var result = Self()
        for field in fields {
            let name = field.normalized
            let text = field.text.trimmingCharacters(in: .whitespacesAndNewlines)
            if let url = field.url, let trusted = PlayerArtworkSource.url(url, player: player) {
                artwork.insert(trusted)
            }
            guard !text.isEmpty, text.utf16.count <= 512 else { continue }
            let path = field.url.map { ($0.path + "/" + ($0.fragment ?? "")).lowercased() } ?? ""
            if let pair = PlaybackTimeline.pair(text) { result.timeline = pair; continue }
            if let seconds = PlaybackTimeline.seconds(text) {
                if times.last != seconds { times.append(seconds) }
                continue
            }
            if ["songname", "tracktitle", "songtitle", "currenttitle", "nowplayingtitle",
                "歌曲名", "歌曲标题", "曲名", "歌名", "正在播放"].contains(where: name.contains)
                || path.contains("/song?") || path.contains("/song/") || path.contains("/songdetail/") {
                if !titles.contains(text) { titles.append(text) }
            } else if ["artist", "singer", "performer", "歌手", "艺术家", "藝人"].contains(where: name.contains)
                || path.contains("/artist") || path.contains("/singer") {
                if !artists.contains(text) { artists.append(text) }
            } else if name.contains("album") || name.contains("专辑") || name.contains("專輯") || path.contains("/album") {
                if !albums.contains(text) { albums.append(text) }
            }
        }
        // No content from ambiguous lists reaches the network lyric path.
        guard titles.count == 1 else { return Self() }
        result.title = titles[0]
        if artists.count <= 12 { result.artist = artists.joined(separator: " / ") }
        if albums.count == 1 { result.album = albums[0] }
        if artwork.count == 1 { result.artworkURL = artwork.first }
        if result.timeline == nil, times.count == 2 {
            result.timeline = PlaybackTimeline(position: times[0], duration: times[1])
        }
        return result
    }
}
