import Foundation

/// The versioned, offline Windows catalogue. A name can expand a search without
/// proving a recording. The caller verifies duration, edition and full credits.
enum LyricsNameAliases {
    private struct Catalogue: Decodable {
        struct Singer: Decodable { let name: String; let songs: [String: String] }
        let ver: Int
        let singers: [String: Singer]
    }
    private struct Song: Equatable, Sendable { let title: String; let confirmsRecording: Bool }
    private struct Artist: Sendable {
        let name: String
        let key: String
        let songs: [String: Song]
    }
    private static let artists: [String: Artist] = {
        guard let url = Bundle.module.url(forResource: "RecordingNameAliases", withExtension: "json", subdirectory: "Resources"),
              let data = try? Data(contentsOf: url), let catalogue = try? JSONDecoder().decode(Catalogue.self, from: data),
              catalogue.ver == 1 else { return [:] }
        var result: [String: Artist] = [:]
        for (alias, entry) in catalogue.singers.prefix(16) {
            var songs = [String: Song](), collisions = Set<String>()
            for (original, translated) in entry.songs.prefix(256) {
                // The catalogue does not assert that guest names are aliases.
                let confirms = !LyricsMatcher.hasFeaturedArtistCredit(original) && !LyricsMatcher.hasFeaturedArtistCredit(translated)
                let song = Song(title: translated, confirmsRecording: confirms)
                for key in [titleKey(original), titleKey(translated)] {
                    if let previous = songs[key], previous != song { collisions.insert(key) }
                    else { songs[key] = song }
                }
            }
            for key in collisions { songs.removeValue(forKey: key) }
            let artist = Artist(name: entry.name, key: LyricsMatcher.fold(entry.name), songs: songs)
            result[LyricsMatcher.fold(alias)] = artist
            result[artist.key] = artist
        }
        return result
    }()

    static func canonical(_ key: String) -> String { artists[key]?.key ?? key }

    static func searchTerm(title: String, artist credit: String) -> String? {
        guard let artist = artists[LyricsMatcher.fold(credit)] else { return nil }
        let mapped = artist.songs[LyricsMatcher.fold(title)].map { LyricsMatcher.searchTitle($0.title) } ?? title
        let result = "\(mapped) \(artist.name)".trimmingCharacters(in: .whitespacesAndNewlines)
        return result.caseInsensitiveCompare("\(title) \(credit)") == .orderedSame ? nil : result
    }

    static func equivalent(_ left: String, _ right: String, for credit: String) -> Bool {
        guard let artist = artists[LyricsMatcher.fold(credit)],
              let a = artist.songs[titleKey(left)], a.confirmsRecording,
              let b = artist.songs[titleKey(right)], b.confirmsRecording else { return false }
        return titleKey(a.title) == titleKey(b.title)
    }

    private static func titleKey(_ title: String) -> String { LyricsMatcher.fold(LyricsMatcher.searchTitle(title)) }
}
