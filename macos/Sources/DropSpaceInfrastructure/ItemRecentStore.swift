import Foundation
import DropSpaceCore

extension FileReference {
    // Beta 1 did not persist a volume's case rule. A folded index narrows
    // candidates while retaining the original path for the final comparison.
    var foldedPath: String { path.lowercased().precomposedStringWithCanonicalMapping }
    var lookupKey: String { caseSensitive == true ? pathKey : foldedPath }

    func matchesPath(_ candidate: FileReference) -> Bool {
        if let volumeID, let other = candidate.volumeID, volumeID != other { return false }
        if path == candidate.path { return true }
        guard caseSensitive != true, candidate.caseSensitive != true,
              caseSensitive == false || candidate.caseSensitive == false else { return false }
        return foldedPath == candidate.foldedPath
    }
}

extension ItemStore {
    /// A watched folder and an export can report the same file in either order.
    /// Prefer a manually kept reference; clipboard captures remain independent.
    public func recentFile(_ reference: FileReference) throws -> DropItem? {
        try referenceMatch(reference, hidden: false)?.item
    }

    func referenceMatch(_ reference: FileReference, onlySpace: Bool = false,
                        hidden: Bool?) throws -> (item: DropItem, hidden: Bool)? {
        // Look up the path first. Walking the timeline in source/date order
        // costs a full collection scan for a missing or old reference.
        let visibility = hidden.map { $0 ? "AND i.hidden=1" : "AND i.hidden=0" } ?? ""
        let matches = try db.rows("""
            SELECT i.body,i.hidden FROM item_lookup l CROSS JOIN items i ON i.id=l.id
            WHERE l.path_key IN (?,?) AND l.payload IS NULL AND i.source IN (?,?) \(visibility)
            ORDER BY i.hidden,i.source,i.created DESC,i.id
            """, [.text(reference.path.precomposedStringWithCanonicalMapping), .text(reference.foldedPath),
                  .integer(Int64(ItemSource.space.rawValue)), .integer(Int64((onlySpace ? ItemSource.space : .recent).rawValue))])
        var displaced: (item: DropItem, hidden: Bool)?
        for row in matches {
            let item = try readItem(row)
            guard let original = item.file else { continue }
            let match = (item, row["hidden"] == "1")
            if original.matchesPath(reference) { return match }
            // The relay must mark a displaced mount unavailable. An explicit
            // Finder import on a new volume must get its own reference.
            if !onlySpace, displaced == nil, original.path == reference.path { displaced = match }
        }
        return displaced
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
                if !metadata.isOutput, try referenceMatch(reference, hidden: true) != nil { return nil }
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
