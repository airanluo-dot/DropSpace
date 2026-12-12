import Foundation
import DropSpaceCore

/// Query only app-managed data. Never resolve or walk a user's file references.
actor SettingsStorage {
    static let shared = SettingsStorage()

    func size(of directory: URL) throws -> Int64 {
        let keys: Set<URLResourceKey> = [.isSymbolicLinkKey, .isRegularFileKey, .fileSizeKey]
        guard let files = FileManager.default.enumerator(at: directory, includingPropertiesForKeys: Array(keys)) else {
            throw DropSpaceError.unavailable("Storage unavailable.")
        }
        var bytes: Int64 = 0
        for case let file as URL in files {
            try Task.checkCancellation()
            // Downloads, caches and journal files can disappear while the summary is being collected.
            guard let info = try? file.resourceValues(forKeys: keys) else { continue }
            if info.isSymbolicLink == true { files.skipDescendants(); continue }
            if info.isRegularFile == true { bytes += Int64(info.fileSize ?? 0) }
        }
        return bytes
    }
}
