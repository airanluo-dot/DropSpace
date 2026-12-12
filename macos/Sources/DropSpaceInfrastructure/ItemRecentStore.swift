import Foundation
import DropSpaceCore

extension ItemStore {
    /// A watched folder and an export can report the same file in either order.
    /// Prefer a manually kept reference; clipboard captures remain independent.
    public func recentFile(_ reference: FileReference) throws -> DropItem? {
        // A deleted URL cannot tell us whether its volume folded case. Resolve
        // that ambiguity against the originally stored volume, not the host.
        let folded = reference.caseSensitive == true ? reference.pathKey : reference.path.lowercased()
        let matches = try db.rows("""
            SELECT i.body FROM item_lookup l JOIN items i ON i.id=l.id
            WHERE l.path_key IN (?,?,?) AND i.hidden=0 AND i.source IN (?,?) AND l.payload IS NULL
            ORDER BY i.source,i.created DESC,i.id
            """, [.text(reference.pathKey), .text(reference.path), .text(folded),
                  .integer(Int64(ItemSource.space.rawValue)), .integer(Int64(ItemSource.recent.rawValue))])
        for row in matches {
            let item = try readItem(row)
            guard let original = item.file else { continue }
            if original.path == reference.path || original.caseSensitive == false && original.pathKey == folded { return item }
        }
        return nil
    }

    /// The ID check and merge are one write. Delayed stability samples cannot
    /// recreate an item after Remove/Locate or modify a new occupant of the path.
    public func upsertRecent(_ candidate: DropItem, metadata: RecentItemMetadata,
                             expectedID: UUID? = nil, now: Date = Date()) throws -> DropItem? {
        guard candidate.kind == .file, let reference = candidate.file, candidate.payloadPath == nil else {
            throw DropSpaceError.invalid("Relay requires an external file reference")
        }
        return try db.transaction {
            let previous = try recentFile(reference)
            if let expectedID, previous?.id != expectedID { return nil }
            if let previous, previous.kind != .file { return nil }
            if let oldVolume = previous?.file?.volumeID, let observedVolume = reference.volumeID,
               oldVolume != observedVolume { return nil }
            guard var current = previous else {
                guard candidate.status == .available || candidate.status == .processing else { return nil }
                // An unseen delete followed by a stale event must not create a
                // second row while the first is in the active Undo window.
                if !metadata.isOutput, try !db.rows("""
                    SELECT 1 FROM item_lookup l JOIN items i ON i.id=l.id
                    WHERE l.path_key=? AND i.hidden=1 AND i.source IN (?,?) LIMIT 1
                    """, [.text(reference.pathKey), .integer(Int64(ItemSource.recent.rawValue)),
                          .integer(Int64(ItemSource.space.rawValue))]).isEmpty { return nil }
                var initial = candidate
                initial.source = .recent
                initial.createdAt = now
                initial.recent = metadata
                try put(initial, insert: true)
                return initial
            }
            let merged = current.recent?.merging(metadata) ?? metadata
            let observed = candidate.status == .available || candidate.status == .processing
            let dataChanged = current.status != candidate.status || observed && (
                current.file?.modifiedAt != reference.modifiedAt || current.file?.size != reference.size)
            guard dataChanged || current.file?.availabilityReason != reference.availabilityReason ||
                    current.title != candidate.title || current.recent != merged else { return current }
            if dataChanged, current.source == .recent, candidate.status == .available { current.createdAt = now }
            current.title = candidate.title
            current.status = candidate.status
            current.recent = merged
            if candidate.status == .missing || candidate.status == .unavailable {
                current.file?.availabilityReason = reference.availabilityReason
                current.file?.lastCheckedAt = reference.lastCheckedAt
            } else {
                let bookmark = current.file?.bookmark
                current.file = reference
                if reference.bookmark == nil { current.file?.bookmark = bookmark }
            }
            current.revision += 1
            try put(current, insert: false)
            return current
        }
    }

    public func retainRecent(_ id: UUID) throws {
        try db.transaction {
            guard var current = try card(id), current.source == .recent else { return }
            current.source = .space
            current.revision += 1
            try storage.writeState(current, to: db)
        }
    }
}
