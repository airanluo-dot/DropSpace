import Foundation
import DropSpaceCore

public struct InlineSegment: Sendable {
    public let bytes: Data
    public let total: Int
    public let eof: Bool
    public var text: String { String(decoding: bytes, as: UTF8.self) }
}

extension ItemStore {
    public func indexedSearchText(_ id: UUID) throws -> String? {
        try db.rows("SELECT search FROM item_lookup WHERE id=?", [.text(id.uuidString)]).first?["search"]
    }

    /// Offsets use UTF-16 code units for text and UTF-8 bytes for byte ranges.
    /// Walk a deferred body in bounded chunks without decoding it in full.
    public func inlineSegment(_ expected: DropItem, offset: Int, count: Int, asBytes: Bool = false) throws -> InlineSegment {
        guard offset >= 0, (1...(asBytes ? 524_288 : 65_536)).contains(count), expected.text != nil else {
            throw AgentError.invalid("Expected inline text and a valid range.")
        }
        guard let current = try card(expected.id), current.fingerprint == expected.fingerprint, let text = current.text else {
            throw AgentError("content_changed", "The content has changed.")
        }
        let units = current.deferredTextLength ?? text.utf16.count
        func read(_ length: Int, _ fetch: (Range<Int>) throws -> Data) throws -> InlineSegment {
            let total = asBytes ? length : units
            guard offset <= total else { throw AgentError.invalid("Offset exceeds content length.") }
            let end = min(total, offset + count)
            if asBytes {
                return InlineSegment(bytes: try fetch(offset..<end), total: total, eof: end == total)
            }
            if offset == total { return InlineSegment(bytes: Data(), total: total, eof: true) }
            var location = 0
            var begin: Int?
            for start in stride(from: 0, to: length, by: 65_536) {
                try Task.checkCancellation()
                let bytes = try fetch(start..<min(start + 65_536, length))
                for (index, byte) in bytes.enumerated() where byte & 0xc0 != 0x80 {
                    // UTF-8 stores supplementary scalars in four bytes. They
                    // account for two UTF-16 code units and cannot be split.
                    let next = location + (byte >= 0xf0 ? 2 : 1)
                    if location < offset, offset < next { throw AgentError.invalid("Offset splits a UTF-16 surrogate pair.") }
                    if location == offset { begin = start + index }
                    if next > end, let begin {
                        guard begin < start + index else { throw AgentError.invalid("Use count >= 2 for a surrogate pair.") }
                        return InlineSegment(bytes: try fetch(begin..<(start + index)), total: total, eof: false)
                    }
                    location = next
                }
            }
            guard let begin, location == total else { throw AgentError("content_changed", "Invalid stored text length.") }
            return InlineSegment(bytes: try fetch(begin..<length), total: total, eof: true)
        }
        if current.deferredTextLength == nil {
            let data = Data(text.utf8)
            return try read(data.count) { data.subdata(in: $0) }
        }
        guard let row = try db.rows("SELECT rowid FROM item_text WHERE id=?", [.text(current.id.uuidString)])
            .first?["rowid"].flatMap(Int64.init) else { throw DropSpaceError.storage("Missing text payload") }
        return try db.inlineBody(row: row, read)
    }
}
