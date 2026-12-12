import Foundation

public enum DownloadIntegrity {
    public static func validSHA256(_ value: String) -> Bool {
        value.utf8.count == 64 && value.utf8.allSatisfy { (48...57).contains($0) || (65...70).contains($0) || (97...102).contains($0) }
    }
}

public struct HTTPByteRange: Codable,Equatable,Sendable {
    public let from: Int64; public let to: Int64
    public init(from: Int64, to: Int64) { self.from = from; self.to = to }
    public var length: Int64 { to - from + 1 }
    public static func plan(length: Int64,connections: Int,minimumPartSize: Int64 = 2 * 1024 * 1024) throws -> [HTTPByteRange] {
        guard length > 0,minimumPartSize > 0 else { throw DropSpaceError.invalid("Invalid byte range length") }
        let count = min(Int64(min(256,max(1,connections))),max(1,length / minimumPartSize))
        let quotient = length / count,remainder = length % count
        var offset: Int64 = 0
        return (0..<count).map { index in let size = quotient + (index < remainder ? 1 : 0); defer { offset += size }; return HTTPByteRange(from:offset,to:offset+size-1) }
    }
}
public struct HTTPResumeMetadata: Codable,Sendable {
    public var identity: String
    public var etag: String?
    public var length: Int64?
    public init(identity: String,etag: String?,length: Int64?) { self.identity = identity; self.etag = etag; self.length = length }
    public static func strongETag(_ value: String?) -> String? {
        guard let value, value.utf8.count >= 2, value.utf8.first == 34, value.utf8.last == 34,
              value.utf8.dropFirst().dropLast().allSatisfy({ $0 >= 33 && $0 != 34 && $0 != 127 }) else { return nil }
        return value
    }
    public func accepts(offset: Int64,etag responseTag: String?,contentRange: String?,contentLength: Int64?) -> Bool {
        guard offset > 0, let tag = Self.strongETag(responseTag), tag == etag,
              let range = HTTPContentRange(contentRange), range.from == offset, range.to == range.length - 1 else { return false }
        return (length == nil || length == range.length) && (contentLength == nil || contentLength == range.length - offset)
    }
}
public struct HTTPContentRange: Sendable {
    public let from: Int64, to: Int64, length: Int64
    public init?(_ text: String?) {
        guard let text, let match = text.wholeMatch(of: /^bytes ([0-9]+)-([0-9]+)\/([0-9]+)$/),
              let from = Int64(match.1), let to = Int64(match.2), let length = Int64(match.3),
              from <= to, to < length else { return nil }
        self.from = from; self.to = to; self.length = length
    }
}
public enum DownloadPhase: String,Codable,Sendable { case queued,connecting,downloading,verifying,paused,completed,failed,cancelled }
public struct DownloadRecord: Identifiable,Codable,Sendable {
    public let id: UUID
    public var source: URL
    public var destination: URL
    public var phase: DownloadPhase = .queued
    public var received: Int64 = 0
    public var total: Int64?
    public var expectedSHA256: String?
    public var error: String?
    public var cleanupPending: Bool?
    public var historyRemovalPending: Bool?
    public var cleanupError: String?
    public var stage: DownloadStage?
    public var bytesPerSecond: Double?
    public var activeConnections: Int?
    public var attempt: Int?
    /// Beta 1 stores ordinary staging inside Application Support. New transfers
    /// reserve their name and stage on the destination volume for atomic rename.
    public var reservedOutput: Bool?
    public var publication: DownloadPublication?
    public var created = Date()
    public var updated: Date?
    public var runID: UInt64?
    public init(id: UUID = UUID(),source: URL,destination: URL,expectedSHA256: String? = nil) { self.id = id; self.source = source; self.destination = destination; self.expectedSHA256 = expectedSHA256 }
}

/// Fingerprint captured before a no-overwrite rename. A resumed task can
/// distinguish its published file from a same-named replacement without hashing.
public struct DownloadPublication: Codable, Equatable, Sendable {
    public let device: UInt64, inode: UInt64, bytes: Int64, seconds: Int64, nanoseconds: Int64
    public init(device: UInt64, inode: UInt64, bytes: Int64, seconds: Int64, nanoseconds: Int64) {
        self.device = device; self.inode = inode; self.bytes = bytes; self.seconds = seconds; self.nanoseconds = nanoseconds
    }
}

public enum DownloadStage: String, Codable, Sendable {
    case checking, queued, waitingConnection, connecting, probing, transferring, retryWaiting, merging, verifying, publishing, completed
}
public struct DownloadMetrics: Sendable {
    public var sequence: UInt64 = 0
    public var stage: DownloadStage = .checking
    public var received: Int64 = 0
    public var total: Int64?
    public var bytesPerSecond: Double = 0
    public var activeConnections: Int = 0
    public var attempt: Int = 1
    public var lastByteAt: Date?
    public init() {}
}

public enum DownloadHistory {
    public static func visible(_ records: [DownloadRecord], limit: Int) -> [DownloadRecord] {
        var terminal = 0
        return records.sorted { $0.created > $1.created }.filter {
            if [.completed, .cancelled].contains($0.phase) { terminal += 1; return terminal <= max(0, limit) }
            return true
        }
    }
}
