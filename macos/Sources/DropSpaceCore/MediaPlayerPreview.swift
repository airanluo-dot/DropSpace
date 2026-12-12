import Foundation

/// This data is intentionally local to the player UI. Distributed notifications
/// have no authenticated sender, so only the fixed state and display labels
/// are admitted. No links, file paths, IDs, artwork or positions are accepted.
public enum MediaPlayerPreview {
    public static let notifications = [
        "com.apple.Music": "com.apple.Music.playerInfo",
        "com.spotify.client": "com.spotify.client.PlaybackStateChanged"
    ]
    public enum Update: Sendable {
        case clear
        case track(MediaSnapshot)
    }

    public static func parse(_ fields: [AnyHashable: Any]?, source: String) -> Update? {
        guard notifications[source] != nil, let fields,
              let state = fields["Player State"] as? String else { return nil }
        if state == "Stopped" { return .clear }
        guard state == "Playing" || state == "Paused" else { return nil }

        func label(_ key: String) -> String {
            guard let text = fields[key] as? String, text.utf16.count <= 512,
                  text.rangeOfCharacter(from: .controlCharacters) == nil else { return "" }
            return text.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        var snapshot = MediaSnapshot()
        snapshot.title = label("Name")
        guard !snapshot.title.isEmpty else { return .clear }
        snapshot.artist = label("Artist")
        snapshot.album = label("Album")
        snapshot.sourceID = source
        snapshot.sourceName = source == "com.apple.Music" ? "Apple Music" : "Spotify"
        snapshot.sourceTrackID = "local-preview"
        snapshot.isBroadcastOnly = true
        snapshot.playing = state == "Playing"
        return .track(snapshot)
    }
}
