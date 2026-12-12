import Foundation
import CryptoKit
import Darwin
import DropSpaceCore

public struct StoragePaths: Sendable {
    public let root: URL
    public var payloads: URL { root.appendingPathComponent("Payloads",isDirectory: true) }
    public var settings: URL { root.appendingPathComponent("settings.json") }
    public var cache: URL { root.appendingPathComponent("Cache",isDirectory: true) }
    public var exports: URL { FileManager.default.urls(for: .downloadsDirectory,in: .userDomainMask)[0].appendingPathComponent("DropSpace Exports",isDirectory: true) }
    public init(root: URL? = nil) {
        self.root = root ?? FileManager.default.urls(for: .applicationSupportDirectory,in: .userDomainMask)[0].appendingPathComponent("DropSpace/macOS",isDirectory: true)
    }
}
public actor SettingsStore: SettingsPersistence {
    private let file: URL
    public init(file: URL) { self.file = file }
    public func load() throws -> AppSettings {
        guard FileManager.default.fileExists(atPath: file.path) else { return try AppSettings().validated() }
        let data = try Data(contentsOf: file)
        guard data.count <= 2 * 1024 * 1024 else { throw DropSpaceError.storage("Settings file exceeds limit; original was preserved") }
        return try SettingsMerge.decodeStored(data)
    }
    public func save(_ settings: AppSettings) throws {
        let validated = try settings.validated()
        let encoder = JSONEncoder(); encoder.outputFormatting = [.prettyPrinted,.sortedKeys]
        let bytes = try encoder.encode(validated)
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(),withIntermediateDirectories: true,attributes: [.posixPermissions: 0o700])
        try bytes.write(to: file,options: .atomic)
    }
}
public actor PayloadStore {
    public let directory: URL
    public init(directory: URL) { self.directory = directory }
    public func importPromisedFile(_ source: URL) throws -> String {
        let values = try source.resourceValues(forKeys: [.isSymbolicLinkKey,.isDirectoryKey])
        guard values.isSymbolicLink != true else { throw DropSpaceError.invalid("A promised file must not be a symbolic link") }
        try FileManager.default.createDirectory(at: directory,withIntermediateDirectories: true,attributes: [.posixPermissions: 0o700])
        let suffix = source.pathExtension.filter { $0.isASCII && $0.isLetter || $0.isNumber }
        let name = UUID().uuidString + (suffix.isEmpty ? "" : "." + String(suffix.prefix(12)))
        let temporary = directory.appendingPathComponent(".import-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: temporary) }
        try FileManager.default.copyItem(at: source,to: temporary)
        try Task.checkCancellation()
        guard renamex_np(temporary.path,directory.appendingPathComponent(name).path,UInt32(RENAME_EXCL)) == 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        return name
    }
    public func write(_ bytes: Data, extension suffix: String) throws -> String {
        guard suffix.range(of: "^[a-zA-Z0-9]{1,12}$",options: .regularExpression) != nil else { throw DropSpaceError.invalid("Payload extension") }
        try FileManager.default.createDirectory(at: directory,withIntermediateDirectories: true,attributes: [.posixPermissions: 0o700])
        let name = UUID().uuidString + "." + suffix
        try AtomicFile.writeNew(bytes,to: directory.appendingPathComponent(name))
        return name
    }
    public func url(_ name: String) throws -> URL {
        guard !name.isEmpty, name != ".", name != "..", !name.contains("/"), !name.contains("\\"), !name.contains("\0") else { throw DropSpaceError.invalid("Unsafe payload path") }
        let value = directory.appendingPathComponent(name)
        let attributes = try? FileManager.default.attributesOfItem(atPath: value.path)
        guard attributes?[.type] as? FileAttributeType != .typeSymbolicLink else { throw DropSpaceError.invalid("Linked payload") }
        return value
    }
    public func availability(_ name: String) throws -> FileAvailability {
        let value = try url(name)
        do {
            guard try value.resourceValues(forKeys: [.isReadableKey]).isReadable == true else {
                return .init(status: .unavailable, reason: .accessDenied)
            }
            return .init(status: .available, resolvedURL: value)
        } catch let error as CocoaError where error.code == .fileReadNoSuchFile || error.code == .fileNoSuchFile {
            return .init(status: .missing, reason: .missing)
        } catch { return .init(status: .unavailable, reason: .storageUnavailable) }
    }
    public func remove(_ name: String) throws {
        let value = try url(name)
        if (try? value.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true {
            // The name is a flat app-owned payload. FileManager removes directory contents
            // without following child symbolic links; external reference paths never enter here.
            try FileManager.default.removeItem(at: value)
            return
        }
        let fd = open(directory.path,O_RDONLY | O_DIRECTORY | O_NOFOLLOW)
        guard fd >= 0 else { if errno == ENOENT { return }; throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        defer { close(fd) }
        if unlinkat(fd,name,0) != 0 && errno != ENOENT { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
    }
    public func reconcile(_ store: ItemStore) async throws {
        // Work in key order so one failed deletion cannot starve a later
        // payload. A cancelled pass leaves the remaining work in SQLite.
        var cursor = ""
        while true {
            let names = try await store.pendingCleanup(after: cursor)
            guard let last = names.last else { break }
            var removed: [String] = [], failures: [String: String] = [:]
            for name in names {
                try Task.checkCancellation()
                do { try remove(name); removed.append(name) }
                catch { failures[name] = String(describing: type(of: error)) }
            }
            try await store.finishCleanup(removed, failures: failures)
            cursor = last
        }
    }
}
public enum Digests {
    public static func sha256(_ data: Data) -> String { SHA256.hash(data: data).map { String(format: "%02x",$0) }.joined() }
    public static func sha256(file: URL) throws -> String {
        let handle = try FileHandle(forReadingFrom: file); defer { try? handle.close() }
        var hash = SHA256()
        while let bytes = try handle.read(upToCount: 1024 * 1024), !bytes.isEmpty { try Task.checkCancellation(); hash.update(data: bytes) }
        return hash.finalize().map { String(format: "%02x",$0) }.joined()
    }
}
