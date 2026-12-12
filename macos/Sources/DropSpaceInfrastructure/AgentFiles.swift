import Foundation
import Darwin
import DropSpaceCore

/// Agent discovery and grant files stay in their own private directory. All I/O is
/// relative to the checked directory descriptor and never traverses a linked file.
struct AgentFiles: Sendable {
    let root: URL
    var discovery: URL { root.appendingPathComponent("endpoint.json") }

    func prepare() throws {
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let fd = try directory()
        close(fd)
    }
    private func directory() throws -> Int32 {
        let fd = open(root.path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC)
        guard fd >= 0 else { throw failure() }
        var info = stat()
        guard fstat(fd, &info) == 0, info.st_uid == getuid(), info.st_mode & 0o077 == 0 else {
            close(fd)
            throw AgentError.unavailable("Agent directory must be private to this account.")
        }
        return fd
    }
    private func existing(_ name: String, in directory: Int32) throws -> Bool {
        var info = stat()
        if fstatat(directory, name, &info, AT_SYMLINK_NOFOLLOW) != 0 {
            if errno == ENOENT { return false }
            throw failure()
        }
        guard info.st_mode & S_IFMT == S_IFREG, info.st_uid == getuid(), info.st_nlink == 1,
              info.st_mode & 0o077 == 0 else { throw AgentError.unavailable("Invalid agent file location.") }
        return true
    }
    func read(_ name: String, limit: Int = 131_072) throws -> Data? {
        let parent = try directory()
        defer { close(parent) }
        guard try existing(name, in: parent) else { return nil }
        let fd = openat(parent, name, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else { throw failure() }
        defer { close(fd) }
        var info = stat()
        guard fstat(fd, &info) == 0, info.st_mode & S_IFMT == S_IFREG, info.st_nlink == 1, info.st_uid == getuid(),
              info.st_size > 0, info.st_size <= limit else { throw AgentError.unavailable("Invalid agent file.") }
        let bytes = try FileHandle(fileDescriptor: fd, closeOnDealloc: false).read(upToCount: limit + 1)
        guard let bytes, bytes.count == info.st_size else { throw AgentError.unavailable("Agent file changed.") }
        return bytes
    }
    func write(_ bytes: Data, to name: String) throws {
        let parent = try directory()
        defer { close(parent) }
        _ = try existing(name, in: parent)
        let temporary = ".write-" + UUID().uuidString
        let fd = openat(parent, temporary, O_WRONLY | O_NOFOLLOW | O_CREAT | O_EXCL | O_CLOEXEC, 0o600)
        guard fd >= 0 else { throw failure() }
        defer { close(fd); unlinkat(parent, temporary, 0) }
        let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: false)
        try handle.write(contentsOf: bytes)
        try handle.synchronize()
        guard renameat(parent, temporary, parent, name) == 0 else { throw failure() }
    }
    func remove(_ name: String) throws {
        let parent = try directory()
        defer { close(parent) }
        if try existing(name, in: parent), unlinkat(parent, name, 0) != 0 { throw failure() }
    }
    private func failure() -> POSIXError { POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
}
