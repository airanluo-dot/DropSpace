import Foundation

/// Ranges are inclusive. A checkpoint contains only unfilled intervals, never
/// inferred progress from a preallocated file's apparent length.
public struct DownloadRangePlan: Sendable {
    public static let maximumSlices = 512
    public static let minimumTail: Int64 = 16 * 1024
    public let length: Int64
    public let missing: [HTTPByteRange]
    public let written: Int64

    public init(length: Int64, missing: [HTTPByteRange]) throws {
        guard length > 0, missing.count <= Self.maximumSlices else { throw DropSpaceError.invalid("Invalid download range count") }
        var sorted: [HTTPByteRange] = [], written = length
        for range in missing.sorted(by: { $0.from < $1.from }) {
            guard range.from >= 0, range.to >= range.from, range.to < length else { throw DropSpaceError.invalid("Invalid download interval") }
            if let previous = sorted.last {
                guard range.from > previous.to else { throw DropSpaceError.invalid("Overlapping download intervals") }
                if range.from == previous.to + 1 {
                    sorted[sorted.count - 1] = .init(from: previous.from, to: range.to)
                    written -= range.length
                    continue
                }
            }
            sorted.append(range)
            written -= range.length
        }
        self.length = length; self.missing = sorted; self.written = written
    }

    public static func divide(_ range: HTTPByteRange, slots: Int, minimum: Int64 = minimumTail) throws -> [HTTPByteRange] {
        try HTTPByteRange.plan(length: range.length, connections: slots, minimumPartSize: minimum)
            .map { .init(from: $0.from + range.from, to: $0.to + range.from) }
    }

    /// Split large holes, conserving earlier successful writes even when the
    /// live connection setting has changed since the previous process.
    public func resuming(connections: Int, minimum: Int64 = 256 * 1024) throws -> [HTTPByteRange] {
        guard connections > 1, length - written >= 2 * minimum else { return missing }
        let target = max(minimum, (length - written) / Int64(connections))
        var extra = Self.maximumSlices - missing.count
        var result: [HTTPByteRange] = []
        for range in missing {
            let slots = min(extra + 1, connections, max(1, Int((Double(range.length) / Double(target)).rounded())))
            let segments = try Self.divide(range, slots: slots, minimum: minimum)
            extra -= segments.count - 1
            result += segments
        }
        return result
    }
}
