import Foundation

public struct MacVersion: Comparable, Equatable, Sendable {
    public let major: Int
    public let minor: Int
    public let patch: Int
    public let beta: Int?

    public init(_ tag: String) throws {
        let pattern = /^macos-v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-beta\.([1-9][0-9]*))?$/
        guard let match = tag.wholeMatch(of: pattern),
              let major = Int(match.1), let minor = Int(match.2), let patch = Int(match.3),
              match.4 == nil || Int(match.4!) != nil else {
            throw DropSpaceError.invalid("Invalid macOS release version")
        }
        self.major = major; self.minor = minor; self.patch = patch
        beta = match.4.flatMap { Int($0) }
    }

    public static func < (lhs: Self, rhs: Self) -> Bool {
        if lhs.major != rhs.major { return lhs.major < rhs.major }
        if lhs.minor != rhs.minor { return lhs.minor < rhs.minor }
        if lhs.patch != rhs.patch { return lhs.patch < rhs.patch }
        switch (lhs.beta, rhs.beta) {
        case (.none, _): return false
        case (.some, .none): return true
        case (.some(let a), .some(let b)): return a < b
        }
    }
}

public struct MacUpdateManifest: Codable, Equatable, Sendable {
    public let schemaVersion: Int
    public let platform: String
    public let architecture: String
    public let tag: String
    public let channel: UpdateChannel
    public let bundleID: String
    public let bundleVersion: String
    public let minimumOS: String
    public let windowsBaseline: String
    public let signing: String
    public let notarized: Bool
    public let archive: Asset
    public let installer: Asset
    public let releaseNotes: String
    public let releaseURL: URL

    public struct Asset: Codable, Equatable, Sendable {
        public let name: String
        public let url: URL
        public let size: Int64
        public let sha256: String
    }

    public func validate(channel requestedChannel: UpdateChannel, os: OperatingSystemVersion) throws {
        let version = try MacVersion(tag)
        guard schemaVersion == 1, platform == "macos", architecture == "arm64",
              bundleID == Baseline.bundleID,
              bundleVersion.wholeMatch(of: /^[1-9][0-9]*$/) != nil, Int(bundleVersion) != nil,
              channel == (version.beta == nil ? .stable : .beta),
              requestedChannel == .beta || channel == .stable,
              // The reference version can advance independently of the Mac
              // channel. Treat it as structured release metadata, never trust.
              (try? MacVersion("macos-" + windowsBaseline)) != nil, signing == "ad-hoc", !notarized,
              releaseNotes.utf8.count <= 65536,
              releaseURL.absoluteString == "https://github.com/airanluo-dot/DropSpace/releases/tag/\(tag)" else {
            throw DropSpaceError.invalid("Incompatible macOS update manifest")
        }
        let parts = minimumOS.split(separator: ".", omittingEmptySubsequences: false)
        let components = parts.compactMap { Int($0) }
        guard (2...3).contains(parts.count), components.count == parts.count,
              parts.allSatisfy({ $0.utf8.allSatisfy { (48...57).contains($0) } }), components[0] >= 26 else {
            throw DropSpaceError.invalid("Invalid minimum macOS version")
        }
        let required = [components[0], components[1], components.count == 3 ? components[2] : 0]
        let current = [os.majorVersion, os.minorVersion, os.patchVersion]
        guard !current.lexicographicallyPrecedes(required) else {
            throw DropSpaceError.unavailable("This update requires macOS \(minimumOS) or later")
        }
        for (asset, name) in [(archive, "DropSpace-macOS-arm64.zip"), (installer, "DropSpace-macOS-arm64.dmg")] {
            guard asset.name == name, asset.size > 0, asset.size <= 2 * 1024 * 1024 * 1024,
                  asset.sha256.range(of: "^[0-9a-f]{64}$", options: .regularExpression) != nil,
                  asset.url.absoluteString == "https://github.com/airanluo-dot/DropSpace/releases/download/\(tag)/\(name)" else {
                throw DropSpaceError.invalid("Invalid same-release macOS artifact")
            }
        }
    }
}

public enum MacUpdateOrigin {
    public static let downloads = URL(string: "https://github.com/airanluo-dot/DropSpace/releases/download/macos-\(Baseline.version)/DropSpace-macOS-arm64.dmg")!
    public static let releases = URL(string: "https://api.github.com/repos/airanluo-dot/DropSpace/releases?per_page=100")!
    public static func feed(_ channel: UpdateChannel) -> URL {
        URL(string: "https://airanluo-dot.github.io/DropSpace/api/macos/v1/\(channel.rawValue).json")!
    }
    public static func allowsAssetRedirect(_ url: URL, original: URL) -> Bool {
        guard url.scheme == "https", url.user == nil, url.password == nil,
              url.port == nil || url.port == 443, url.fragment == nil else { return false }
        switch url.host?.lowercased() {
        case "github.com": return url == original
        case "release-assets.githubusercontent.com", "objects.githubusercontent.com": return true
        default: return false
        }
    }
}

/// Fallback for an unavailable Pages feed. Never select Windows or module
/// releases from the mixed repository and never trust a supplied asset URL.
public struct MacPublishedRelease: Decodable, Sendable {
    private struct Asset: Decodable, Sendable {
        let name: String, browser_download_url: String, size: Int64
        let digest: String?
    }
    private let tag_name: String, html_url: String
    private let draft: Bool, prerelease: Bool
    private let assets: [Asset]
    public var manifestURL: URL {
        URL(string: "https://github.com/airanluo-dot/DropSpace/releases/download/\(tag_name)/update-manifest-macos.json")!
    }

    public static func latest(_ data: Data, channel: UpdateChannel) throws -> Self? {
        let entries = try JSONDecoder().decode([Self].self, from: data)
        var best: (version: MacVersion, entry: Self)?
        for entry in entries.prefix(100) {
            guard !entry.draft, let version = try? MacVersion(entry.tag_name),
                  entry.prerelease == (version.beta != nil), !entry.prerelease || channel == .beta,
                  entry.html_url == "https://github.com/airanluo-dot/DropSpace/releases/tag/" + entry.tag_name else { continue }
            if let best, best.version >= version { continue }
            best = (version, entry)
        }
        guard let hit = best?.entry else { return nil }
        let metadata = try hit.asset("update-manifest-macos.json")
        guard (1...131072).contains(metadata.size), metadata.browser_download_url == hit.manifestURL.absoluteString else {
            throw DropSpaceError.invalid("Invalid macOS manifest asset")
        }
        return hit
    }
    private func asset(_ name: String) throws -> Asset {
        let matches = assets.filter { $0.name == name }
        guard matches.count == 1, let asset = matches.first else { throw DropSpaceError.invalid("Missing or duplicate macOS asset") }
        return asset
    }
    public func verify(_ manifest: MacUpdateManifest, byteCount: Int, digest: String) throws {
        let metadata = try asset("update-manifest-macos.json")
        guard manifest.tag == tag_name, byteCount == metadata.size,
              metadata.digest == nil || metadata.digest == "sha256:" + digest else { throw DropSpaceError.invalid("Mismatched macOS release") }
        for value in [manifest.archive, manifest.installer] {
            let published = try asset(value.name)
            guard published.size == value.size, published.browser_download_url == value.url.absoluteString,
                  published.digest == nil || published.digest == "sha256:" + value.sha256 else {
                throw DropSpaceError.invalid("Mismatched macOS release artifact")
            }
        }
    }
}

public struct MacUpdateFeed: Codable, Sendable {
    public let schemaVersion: Int
    public let platform: String
    public let channel: UpdateChannel
    public let release: MacUpdateManifest?
    public func validate(channel expected: UpdateChannel) throws {
        guard schemaVersion == 1, platform == "macos", channel == expected else {
            throw DropSpaceError.invalid("Unexpected update feed platform or channel")
        }
    }
}
