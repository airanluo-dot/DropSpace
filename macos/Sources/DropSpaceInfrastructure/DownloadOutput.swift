import Foundation
import Darwin
import DropSpaceCore

/// A transfer owns one hidden directory on the selected volume and one
/// name reservation. Neither cleanup nor history removal touches user output.
struct DownloadOutput {
    let id: UUID
    let destination: URL
    private var directory: URL { destination.deletingLastPathComponent() }
    private var root: URL { directory.appendingPathComponent(".dropspace-downloads", isDirectory: true) }
    private var workspace: URL { root.appendingPathComponent(id.uuidString, isDirectory: true) }
    private var owner: URL { workspace.appendingPathComponent("owner") }
    private var marker: URL {
        let key = destination.lastPathComponent.precomposedStringWithCanonicalMapping.lowercased()
        return root.appendingPathComponent(Digests.sha256(Data(key.utf8)) + ".reservation")
    }
    private var identity: Data { Data(id.uuidString.utf8) }
    var staging: URL { workspace.appendingPathComponent("file.part") }

    static func reserve(_ requested: URL, id: UUID) throws -> Self {
        let folder = requested.deletingLastPathComponent()
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let base = folder.resolvingSymlinksInPath()
        let stem = requested.deletingPathExtension().lastPathComponent
        let suffix = requested.pathExtension.isEmpty ? "" : "." + requested.pathExtension
        for index in 0..<100_000 {
            try Task.checkCancellation()
            let name = index == 0 ? requested.lastPathComponent : stem + " (\(index))" + suffix
            let output = Self(id: id, destination: base.appendingPathComponent(name))
            var info = stat()
            if lstat(output.destination.path, &info) == 0 { continue }
            guard errno == ENOENT else { throw posix() }
            try ensureDirectory(output.root)
            do { try AtomicFile.writeNew(output.identity, to: output.marker) }
            catch let error as POSIXError where error.code == .EEXIST {
                guard try output.owns(output.marker) else { continue }
            }
            do {
                if mkdir(output.workspace.path, 0o700) == 0 {
                    do { try AtomicFile.writeNew(output.identity, to: output.owner) }
                    catch { _ = rmdir(output.workspace.path); throw error }
                } else {
                    guard errno == EEXIST, try output.owns(output.owner) else { throw DropSpaceError.storage("Download staging is occupied") }
                }
                return output
            } catch { try? output.releaseName(); throw error }
        }
        throw DropSpaceError.storage("No available download filename")
    }

    private static func ensureDirectory(_ url: URL) throws {
        if mkdir(url.path, 0o700) != 0 && errno != EEXIST { throw posix() }
        var info = stat()
        guard lstat(url.path, &info) == 0, info.st_mode & S_IFMT == S_IFDIR else {
            throw DropSpaceError.storage("Unsafe download directory")
        }
    }

    private func owns(_ url: URL) throws -> Bool {
        guard directory.resolvingSymlinksInPath().path == directory.path else { throw DropSpaceError.storage("Download folder moved") }
        let files = try DownloadFiles(staging: directory.appendingPathComponent("file.part"))
        guard try files.size(url) == Int64(identity.count) else { return false }
        return try files.read(url, maximum: 64) == identity
    }

    func validateWorkspace() throws {
        guard try owns(owner) else { throw DropSpaceError.storage("Download workspace moved") }
    }

    func releaseName() throws {
        if try owns(marker), unlink(marker.path) != 0 && errno != ENOENT { throw Self.posix() }
    }

    func clean() throws {
        let ownWorkspace = try owns(owner)
        if ownWorkspace {
            try DownloadStaging.clean(staging)
            guard unlink(owner.path) == 0 || errno == ENOENT else { throw Self.posix() }
            _ = rmdir(workspace.path)
        }
        if try owns(marker) {
            guard unlink(marker.path) == 0 || errno == ENOENT else { throw Self.posix() }
        } else if !ownWorkspace { return }
        _ = rmdir(root.path)
    }

    static func fingerprint(_ url: URL) throws -> DownloadPublication? {
        var info = stat()
        guard lstat(url.path, &info) == 0 else { if errno == ENOENT { return nil }; throw posix() }
        guard info.st_mode & S_IFMT == S_IFREG, info.st_nlink == 1 else { throw DropSpaceError.invalid("Unsafe download file") }
        return .init(device: UInt64(truncatingIfNeeded: info.st_dev), inode: UInt64(info.st_ino), bytes: Int64(info.st_size),
                     seconds: Int64(info.st_mtimespec.tv_sec), nanoseconds: Int64(info.st_mtimespec.tv_nsec))
    }

    /// RENAME_EXCL preserves a file placed at the reserved name by another
    /// application. The caller journals each new destination before retrying.
    func publish(expected: DownloadPublication) throws -> Bool {
        try validateWorkspace()
        guard try owns(marker) else { return false }
        guard try Self.fingerprint(staging) == expected else { throw DropSpaceError.invalid("Download changed during publication") }
        if renamex_np(staging.path, destination.path, UInt32(RENAME_EXCL)) == 0 { return true }
        if errno == EEXIST { return false }
        throw Self.posix()
    }

    private static func posix() -> POSIXError { POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
}
