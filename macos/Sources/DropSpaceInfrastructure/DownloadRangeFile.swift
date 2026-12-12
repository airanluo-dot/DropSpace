import Foundation
import CryptoKit
import Darwin
import DropSpaceCore

/// One model part can address a region of the final, private assembly. Parts
/// run in order. Download state and validators remain specific to each source.
struct DownloadRegion: Sendable {
    let url: URL
    let offset: Int64
    let length: Int64
    var end: Int64 { offset + length }

    func openForWriting() throws -> FileHandle {
        let files = try DownloadFiles(staging: url)
        let output = try files.open(files.staging, updating: true)
        let existing = Int64(try output.seekToEnd())
        if existing < end {
            try files.requireSpace(end - existing)
            try output.truncate(atOffset: UInt64(end))
        }
        try output.seek(toOffset: UInt64(offset))
        return output
    }

    /// Import a complete legacy part while hashing it, or hash the region
    /// filled by the current download. Never infer verification from length.
    func verify(hash: String, importing source: URL? = nil) throws -> Bool {
        let files = try DownloadFiles(staging: source ?? url)
        guard let bytes = try files.size(files.staging), source == nil ? bytes >= end : bytes == length else { return false }
        let input = try files.open(files.staging, reading: true)
        defer { try? input.close() }
        let output = source != nil ? try openForWriting() : nil
        defer { try? output?.close() }
        if source == nil { try input.seek(toOffset: UInt64(offset)) }
        var digest = SHA256(), remaining = length
        while remaining > 0 {
            try Task.checkCancellation()
            guard let buffer = try input.read(upToCount: min(Int(remaining), 1024 * 1024)), !buffer.isEmpty else { return false }
            digest.update(data: buffer)
            try output?.write(contentsOf: buffer)
            remaining -= Int64(buffer.count)
        }
        try output?.synchronize()
        return digest.finalize().map { String(format: "%02x", $0) }.joined().caseInsensitiveCompare(hash) == .orderedSame
    }
}

private struct RangeIdentity: Codable, Sendable {
    let source: String, etag: String, length: Int64
    let parts: Int  // Nonzero identifies Beta 1's fixed partition.
    var written: Int64?
    var missing: [HTTPByteRange]?
    var assemblyOffset: Int64?
}

/// The ranges own disjoint positions in one file. A receipt is published only
/// after the corresponding writes are durable. File length is never a receipt.
struct DownloadRangeFile: Sendable {
    let files: DownloadFiles
    let handle: FileHandle
    let plan: DownloadRangePlan
    private let identity: RangeIdentity
    private var offset: Int64 { identity.assemblyOffset ?? 0 }

    /// An incomplete receipt can spare a read of preallocated holes. It
    /// never certifies a completed part or substitutes for its digest.
    static func hasMissingBytes(staging: URL, source: URL) throws -> Bool {
        let files = try DownloadFiles(staging: staging)
        guard let data = try files.read(files.identity, maximum: 65536),
              let saved = try? JSONDecoder().decode(RangeIdentity.self, from: data),
              saved.assemblyOffset != nil, saved.missing?.isEmpty == false else { return false }
        return saved.source == Digests.sha256(Data(source.absoluteString.utf8))
    }

    static func open(_ files: DownloadFiles, source: URL, etag: String, length: Int64, region: DownloadRegion?) throws -> Self {
        try files.prepareRanges()
        let key = Digests.sha256(Data(source.absoluteString.utf8))
        let identity = RangeIdentity(source: key, etag: etag, length: length, parts: 0, assemblyOffset: region?.offset)
        let old = try files.read(files.identity, maximum: 65536).flatMap { try? JSONDecoder().decode(RangeIdentity.self, from: $0) }
            .flatMap { $0.source == key && $0.etag == etag && $0.length == length ? $0 : nil }
        let legacy = old.map { (2...256).contains($0.parts) } ?? false
        let range = region ?? DownloadRegion(url: files.body, offset: 0, length: length)
        let target = try DownloadFiles(staging: range.url)
        let existing = try target.size(target.staging) ?? 0
        if let old, old.parts == 0, old.assemblyOffset == region?.offset,
           existing >= range.end && (region != nil || existing == length),
           let missing = old.missing, let plan = try? DownloadRangePlan(length: length, missing: missing),
           plan.written == old.written {
            try files.requireSpace(length - plan.written)
            // A crash may have interrupted cleanup of the imported prefix.
            try files.remove(files.staging)
            try files.remove(files.staging.appendingPathExtension("resume.json"))
            return .init(files: files, handle: try range.openForWriting(), plan: plan, identity: identity)
        }

        // Invalidate the old receipt before reusing any of its bytes. Until the
        // replacement receipt commits, legacy parts remain independently usable.
        if !legacy { try files.remove(files.identity) }
        try files.remove(files.body)
        let handle = try range.openForWriting()
        var missing: [HTTPByteRange] = []
        if legacy, let old {
            let partition = try HTTPByteRange.plan(length: length, connections: old.parts, minimumPartSize: 1)
            for (index, interval) in partition.enumerated() {
                let retained = try importPrefix(files: files, source: files.part(index), into: handle,
                                                offset: range.offset + interval.from, maximum: interval.length)
                if retained < interval.length { missing.append(.init(from: interval.from + retained, to: interval.to)) }
            }
        } else {
            let meta = files.staging.appendingPathExtension("resume.json")
            var retained: Int64 = 0
            if let data = try files.read(meta), let saved = try? JSONDecoder().decode(HTTPResumeMetadata.self, from: data),
               saved.identity == key, saved.etag == etag, saved.length == nil || saved.length == length {
                retained = try importPrefix(files: files, source: files.staging, into: handle, offset: range.offset, maximum: length - 1)
            }
            missing = [.init(from: retained, to: length - 1)]
        }
        let plan = try DownloadRangePlan(length: length, missing: missing)
        let output = Self(files: files, handle: handle, plan: plan, identity: identity)
        try output.save(plan.missing)
        if legacy, let old { for index in 0..<old.parts { try files.remove(files.part(index)) } }
        try files.remove(files.staging)
        try files.remove(files.staging.appendingPathExtension("resume.json"))
        return output
    }

    private static func importPrefix(files: DownloadFiles, source: URL, into output: FileHandle,
                                     offset: Int64, maximum: Int64) throws -> Int64 {
        guard let length = try files.size(source), length > 0, length <= maximum else { return 0 }
        let input = try files.open(source, reading: true)
        defer { try? input.close() }
        try output.seek(toOffset: UInt64(offset))
        var count: Int64 = 0
        while let data = try input.read(upToCount: 1024 * 1024), !data.isEmpty {
            try Task.checkCancellation(); count += Int64(data.count)
            guard count <= length else { throw DropSpaceError.invalid("Download prefix changed") }
            try output.write(contentsOf: data)
        }
        return count
    }

    func write(_ bytes: Data, at position: Int64) throws {
        try bytes.withUnsafeBytes { buffer in
            var index = 0
            while index < buffer.count {
                let written = pwrite(handle.fileDescriptor, buffer.baseAddress!.advanced(by: index),
                                     buffer.count - index, offset + position + Int64(index))
                if written < 0 && errno == EINTR { continue }
                guard written > 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
                index += written
            }
        }
    }

    func save(_ missing: [HTTPByteRange]) throws {
        let checkpoint = try DownloadRangePlan(length: identity.length, missing: missing)
        var receipt = identity
        receipt.written = checkpoint.written; receipt.missing = checkpoint.missing
        try handle.synchronize()
        try files.write(receipt, to: files.identity)
    }

    func finish() throws {
        try Task.checkCancellation()
        try save([])
        try handle.close()
        if identity.assemblyOffset == nil {
            guard try files.size(files.body) == identity.length else { throw DropSpaceError.invalid("Incomplete download") }
            guard renamex_np(files.body.path, files.staging.path, UInt32(RENAME_EXCL)) == 0 else {
                throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
            }
        }
    }
}
