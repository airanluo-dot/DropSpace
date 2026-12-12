import Foundation

public struct RelayDirectory: Codable, Equatable, Sendable, Identifiable {
    public var path: String
    public var isPaused: Bool
    public var id: String { path }
    public init(path: String, isPaused: Bool = false) {
        self.path = path
        self.isPaused = isPaused
    }
}

public struct RecentFileSettings: Codable, Equatable, Sendable {
    public var directories: [RelayDirectory] = []
    public var retentionDays = 30
    public var countLimit = 500
    public static let directoryLimit = 16
    public var hasEnabledFolders: Bool { directories.contains { !$0.isPaused } }

    public init() {}

    public func validated() -> Self {
        var result = self
        var seen = Set<String>()
        result.directories = directories.compactMap { entry -> RelayDirectory? in
            guard entry.path.hasPrefix("/"), !entry.path.contains("\0"), entry.path.utf16.count <= 32_767 else { return nil }
            // Do not fold case here. APFS volumes can be case-sensitive.
            let path = URL(fileURLWithPath: entry.path, isDirectory: true).standardizedFileURL.path
            guard path != "/", seen.insert(path).inserted else { return nil }
            return RelayDirectory(path: path, isPaused: entry.isPaused)
        }.prefix(Self.directoryLimit).map { $0 }
        result.retentionDays = min(365, max(1, retentionDays))
        result.countLimit = min(5_000, max(10, countLimit))
        return result
    }
}

public struct RecentItemMetadata: Codable, Equatable, Sendable {
    public var watchDirectory: String?
    public var operation: String?
    public var isPartial: Bool
    public var isOutput: Bool { operation != nil }

    public init(watchDirectory: String? = nil, operation: String? = nil, isPartial: Bool = false) {
        self.watchDirectory = watchDirectory
        self.operation = operation
        self.isPartial = isPartial
    }

    public func merging(_ update: Self) -> Self {
        Self(watchDirectory: update.watchDirectory ?? watchDirectory,
             operation: update.operation ?? operation,
             isPartial: update.isOutput ? update.isPartial : isPartial)
    }
}

public enum RecentFilePolicy {
    public static let maximumPending = 2_048
    public static let stabilityInterval: Duration = .milliseconds(900)
    private static let temporaryExtensions: Set<String> = [
        "tmp", "temp", "part", "partial", "crdownload", "download", "filepart",
        "opdownload", "aria2", "lock", "lck", "swp", "swo", "dsdownload", "dropspace-reservation",
        "inprogress", "icloud", "gguf"
    ]

    public static func allowsName(_ url: URL) -> Bool {
        let name = url.lastPathComponent.lowercased()
        return !name.isEmpty && !name.hasPrefix(".") && !name.hasPrefix("~") && !name.hasSuffix("~")
            && !name.contains(".tmp.") && !temporaryExtensions.contains(url.pathExtension.lowercased())
            && !["thumbs.db", "desktop.ini", "dropspace.exe", "dropspace.identity.msix",
                 "llama-server.exe", "llama-cli.exe", "pinned-ai-runtime.zip", "lid.176.bin"].contains(name)
            && !["dlc-dropspace.", "dropspacesetup", "dropspace-win-", "dropspace-cuda-",
                 "dropspace-x64", "dropspace-macos-", "dropspace-mac-"].contains(where: name.hasPrefix)
    }

    public static func isInside(_ path: String, root: String) -> Bool {
        path == root || path.hasPrefix(root == "/" ? "/" : root + "/")
    }
}

extension FileReference {
    /// Fold only paths known to belong to a case-insensitive volume.
    public var pathKey: String {
        (caseSensitive == false ? path.lowercased() : path).precomposedStringWithCanonicalMapping
    }
}
