import Foundation
import Darwin
import DropSpaceCore

/// All native file system inspection happens off the UI actor. Discovery
/// observes external references only and never follows a link to another tree.
actor RelayFileProbe {
    private let excluded: [String]
    init(dataRoot: URL) {
        excluded = [dataRoot, Bundle.main.bundleURL].map { $0.standardizedFileURL.resolvingSymlinksInPath().path }
    }

    private func internalPath(_ path: String) -> Bool {
        excluded.contains { RecentFilePolicy.isInside(path, root: $0) }
    }

    func directoryIssue(_ path: String) -> String? {
        let url = URL(fileURLWithPath: path, isDirectory: true).standardizedFileURL
        guard url.path != "/", !FileReferenceService.isRemote(url.path), !internalPath(url.path),
              url.resolvingSymlinksInPath().path == url.path else { return "RelayReasonDirectoryUnsupported" }
        do {
            let values = try url.resourceValues(forKeys: [.isDirectoryKey, .isReadableKey, .isPackageKey, .volumeIsLocalKey])
            guard values.isDirectory == true, values.isPackage != true, values.volumeIsLocal == true else { return "RelayReasonDirectoryUnsupported" }
            if values.isReadable != true { return "Mac.Workspace.RelayAccessDenied" }
            return nil
        } catch {
            return FileIntake.availabilityReason(error) == .accessDenied ? "Mac.Workspace.RelayAccessDenied" : "RelayReasonDirectoryUnavailable"
        }
    }

    func inspect(_ url: URL, selectedFolder: String?) -> DropItem? {
        let parent = url.deletingLastPathComponent().resolvingSymlinksInPath().path
        var file = FileReference(path: url.path)
        file.lastCheckedAt = Date()
        if internalPath(parent) || (selectedFolder != nil && selectedFolder != parent) {
            // A watched directory may have become a link since its event.
            // Retire an existing pending row without inspecting the new tree.
            file.availabilityReason = .typeChanged
            return DropItem(source: .recent, kind: .file, title: url.lastPathComponent, status: .unavailable, file: file)
        }
        var status: ItemStatus = .available
        do {
            let values = try url.resourceValues(forKeys: [
                .isRegularFileKey, .isSymbolicLinkKey, .volumeUUIDStringKey,
                .volumeSupportsCaseSensitiveNamesKey, .contentModificationDateKey, .fileSizeKey
            ])
            file.volumeID = values.volumeUUIDString
            file.caseSensitive = values.volumeSupportsCaseSensitiveNames
            file.size = values.fileSize.map(Int64.init)
            file.modifiedAt = values.contentModificationDate
            if values.isRegularFile != true || values.isSymbolicLink == true {
                status = .unavailable; file.availabilityReason = .typeChanged
            } else {
                status = Self.readability(url)
                if status == .unavailable { file.availabilityReason = .accessDenied }
            }
        } catch {
            let reason = FileIntake.availabilityReason(error)
            status = reason == .missing ? .missing : .unavailable
            file.availabilityReason = reason
        }
        return DropItem(source: .recent, kind: .file, title: url.lastPathComponent, status: status, file: file)
    }

    private static func readability(_ url: URL) -> ItemStatus {
        let fd = Darwin.open(url.path, O_RDONLY | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC)
        guard fd >= 0 else { return .unavailable }
        defer { Darwin.close(fd) }
        var entry = stat()
        guard fstat(fd, &entry) == 0, (entry.st_mode & S_IFMT) == S_IFREG else { return .unavailable }
        if flock(fd, LOCK_SH | LOCK_NB) != 0, errno == EWOULDBLOCK { return .processing }
        var byte: UInt8 = 0
        return entry.st_size == 0 || Darwin.read(fd, &byte, 1) == 1 ? .available : .unavailable
    }
}
