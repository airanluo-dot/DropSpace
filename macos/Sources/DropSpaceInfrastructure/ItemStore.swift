import Foundation
import DropSpaceCore

public actor ItemStore: ItemRepository {
    let db: SQLiteConnection
    private var referenceID: UUID?
    private let encoder = JSONEncoder()
    private let decoder = JSONDecoder()
    let storage = ItemStorage()
    let hasFTS: Bool
    public init(directory: URL) throws {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        db = try SQLiteConnection(url: directory.appendingPathComponent("workspace.sqlite"))
        hasFTS = try storage.prepare(db, in: directory)
    }
    public func refreshFileStatus(expected: DropItem, availability: FileAvailability) throws -> FileStatusRefresh {
        try Task.checkCancellation()
        return try db.transaction {
            guard var current = try card(expected.id) else { return .init(accepted: false, current: nil) }
            let sameFile = expected.file.flatMap { reference in
                current.file.map { reference.hasSameIdentity(as: $0) }
            } ?? (expected.file == nil && current.file == nil && expected.payloadPath != nil)
            guard sameFile, expected.kind == current.kind, expected.payloadPath == current.payloadPath else {
                return .init(accepted: false, current: current)
            }
            // Only the stability owner may promote a waiting relay record.
            if current.status == .processing, current.recent != nil {
                return .init(accepted: false, current: current)
            }
            let reason = expected.file == nil ? nil : availability.reason
            let observed = availability.observed
            let changed = expected.status != availability.status || expected.file?.availabilityReason != reason
                || (current.payloadPath == nil && observed != nil && observed != expected.file)
            if changed {
                guard current.revision == expected.revision else { return .init(accepted: false, current: current) }
                let previousKey = current.file?.pathKey
                if let observed, let original = current.file, current.payloadPath == nil {
                    if observed.path != original.path { current.title = URL(fileURLWithPath: observed.path).lastPathComponent }
                    current.file = observed
                }
                current.status = availability.status; current.file?.availabilityReason = availability.reason
                current.file?.lastCheckedAt = availability.checkedAt; current.revision += 1
                if current.file?.pathKey == previousKey, current.file?.path == expected.file?.path {
                    try storage.writeState(current, to: db)
                } else { try put(current, insert: false) }
            }
            // Reconfirm storage even when metadata was unchanged. Another window
            // may have replaced/hidden this reference while the filesystem blocked.
            return .init(accepted: current.status == availability.status && current.file?.availabilityReason == reason, current: current)
        }
    }
    public func markUsed(_ ids: [UUID], now: Date = Date()) throws {
        try Task.checkCancellation()
        try db.transaction {
            for id in Set(ids) {
                guard var current = try card(id) else { continue }
                current.lastUsedAt = now; current.revision += 1
                try storage.writeState(current, to: db)
            }
        }
    }
    public func toggleBatchPin(_ id: UUID, now: Date = Date()) throws -> UndoReceipt? {
        let members = try batchSelection(id)
        return try setPinned(members.map(\.id), pinned: members.contains { !$0.pinned }, now: now)
    }
    public func removeBatch(_ id: UUID, now: Date = Date()) throws -> UndoReceipt? {
        try remove(batchSelection(id).map(\.id), now: now)
    }
    public func insert(_ items: [DropItem]) throws {
        try Task.checkCancellation()
        try db.transaction { for item in items { try put(item, insert: true) } }
    }
    /// Re-adding a reference restores only that row during Undo. New rows
    /// share one commit, with independent savepoints for partial success.
    public func insertFileCandidates(_ candidates: [DropItem]) throws -> ItemImportResult {
        try db.transaction {
            if let pending = try pendingUndo(), pending.expiresAt <= Date() { try finalizeCore() }
            var additions: [DropItem] = [], reused: [DropItem] = []
            var seen = Set<String>()
            for item in candidates {
                try Task.checkCancellation()
                guard item.source == .space, let file = item.file, item.payloadPath == nil else {
                    throw DropSpaceError.invalid("Reference intake requires ordinary Space files")
                }
                guard seen.insert(file.pathKey).inserted else { continue }
                let matches = try db.rows("""
                    SELECT i.body,i.hidden FROM item_lookup l JOIN items i ON i.id=l.id
                    WHERE i.source=? AND l.path_key IN (?,?) AND l.payload IS NULL
                    ORDER BY i.hidden,i.created DESC,i.id LIMIT 1
                    """, [.integer(Int64(ItemSource.space.rawValue)), .text(file.pathKey), .text(file.path)])
                guard let row = matches.first else { additions.append(item); continue }
                var current = try readItem(row)
                if row["hidden"] == "1" {
                    current.revision += 1
                    try storage.writeState(current, to: db)
                    try db.execute("UPDATE items SET hidden=0 WHERE id=?", [.text(current.id.uuidString)])
                    try db.execute("DELETE FROM undo_members WHERE id=?", [.text(current.id.uuidString)])
                }
                reused.append(current)
            }
            if reused.count > 0, let receipt = try pendingUndo(), receipt.kind == .remove {
                let count = Int(try db.rows("SELECT COUNT(*) AS n FROM undo_members").first?["n"] ?? "0") ?? 0
                if count == 0 { try db.execute("DELETE FROM undo") }
                else if count != receipt.count {
                    let updated = UndoReceipt(id: receipt.id, expiresAt: receipt.expiresAt, count: count, kind: .remove)
                    try db.execute("UPDATE undo SET receipt=?", [.text(try encode(updated))])
                }
            }
            var accepted: [DropItem] = [], rejected = 0
            for var item in additions {
                try Task.checkCancellation()
                item.batchIndex = accepted.count; item.batchCount = additions.count
                try db.execute("SAVEPOINT candidate")
                do {
                    try put(item, insert: true)
                    accepted.append(item)
                } catch let error as DropSpaceError {
                    switch error {
                    case .storage, .invalid:
                        try db.execute("ROLLBACK TO candidate")
                        rejected += 1
                    default: throw error
                    }
                }
                try db.execute("RELEASE candidate")
            }
            return .init(items: accepted + reused, rejected: rejected)
        }
    }
    public func replace(_ item: DropItem) throws {
        try db.transaction {
            guard let body = try db.rows("SELECT body FROM items WHERE id=? AND hidden=0",[.text(item.id.uuidString)]).first?["body"] else { throw DropSpaceError.unavailable("The record was removed") }
            let old = try decode(DropItem.self,body)
            guard item.revision == old.revision + 1 else { throw DropSpaceError.unavailable("The record changed. Refresh before trying again.") }
            if let owned = old.payloadPath, owned != item.payloadPath {
                try db.execute("INSERT OR IGNORE INTO cleanup(path) VALUES(?)",[.text(owned)])
            }
            try put(item,insert: false)
        }
    }
    func put(_ item: DropItem, insert: Bool) throws {
        try storage.write(item, to: db, insert: insert)
    }
    public func remove(_ ids: [UUID], now: Date = Date()) throws -> UndoReceipt? {
        try mutate(ids, now: now, kind: .remove, pinned: nil)
    }
    public func setPinned(_ ids: [UUID], pinned: Bool, now: Date = Date()) throws -> UndoReceipt? {
        try mutate(ids, now: now, kind: .pin, pinned: pinned)
    }
    public func prepareClear(_ range: ClipboardClearRange, now: Date = Date(), calendar: Calendar = .current) throws -> ClipboardClearRequest {
        let from = range.from(now: now, calendar: calendar)
        var clause = "source=? AND pinned=0 AND hidden=0 AND created<=?"
        var values: [SQLValue] = [.integer(Int64(ItemSource.clipboard.rawValue)), .double(now.timeIntervalSince1970)]
        if let from { clause += " AND created>=?"; values.append(.double(from.timeIntervalSince1970)) }
        let ids = try db.rows("SELECT id FROM items WHERE " + clause, values, cancellable: true)
            .compactMap { $0["id"].flatMap(UUID.init(uuidString:)) }
        return .init(range: range, ids: ids)
    }
    public func clearClipboard(_ request: ClipboardClearRequest, now: Date = Date()) throws -> UndoReceipt? {
        try mutate(request.ids, now: now, kind: .clear, pinned: nil)
    }
    private func mutate(_ ids: [UUID], now: Date, kind: UndoReceipt.Kind, pinned: Bool?) throws -> UndoReceipt? {
        guard !ids.isEmpty else { return try pendingUndo() }
        return try db.transaction {
            let keys = try encode(ids)
            var members = "SELECT id,pinned FROM items WHERE hidden=0 AND id IN (SELECT value FROM json_each(?))"
            if let pinned { members += pinned ? " AND pinned=0" : " AND pinned=1" }
            // The confirmation owns the original IDs. New arrivals and items
            // pinned since the sheet was opened cannot be removed by Clear.
            if kind == .clear { members += " AND source=\(ItemSource.clipboard.rawValue) AND pinned=0" }
            guard try !db.rows(members + " LIMIT 1", [.text(keys)]).isEmpty else { return try pendingUndo() }
            try Task.checkCancellation()
            try finalizeCore()
            try db.execute("INSERT INTO undo_members(id,pinned) " + members, [.text(keys)])
            let count = Int(try db.rows("SELECT COUNT(*) AS n FROM undo_members").first?["n"] ?? "0") ?? 0
            if let pinned { try writePinState(pinned) }
            else { try db.execute("UPDATE items SET hidden=1 WHERE id IN (SELECT id FROM undo_members)") }
            let receipt = UndoReceipt(expiresAt: now.addingTimeInterval(8), count: count, kind: kind, pinValue: pinned)
            try db.execute("INSERT INTO undo(slot,receipt,originals) VALUES(1,?,'[]')", [.text(try encode(receipt))])
            return receipt
        }
    }
    private func writePinState(_ pinned: Bool?) throws {
        let value = pinned.map { $0 ? "1" : "0" } ?? "(SELECT pinned FROM undo_members WHERE id=items.id)"
        try db.execute("""
            UPDATE items SET pinned=\(value),
                body=json_set(body,'$.isPinned',json(CASE WHEN \(value) THEN 'true' ELSE 'false' END),
                    '$.revision',json_extract(body,'$.revision')+1)
            WHERE id IN (SELECT id FROM undo_members)
            """)
        try db.execute("UPDATE item_lookup SET revision=revision+1 WHERE id IN (SELECT id FROM undo_members)")
    }
    public func undo(_ token: UUID, now: Date = Date()) throws {
        try db.transaction {
            guard let receipt = try pendingUndo(), receipt.id == token, now < receipt.expiresAt else {
                throw DropSpaceError.unavailable("Undo expired")
            }
            if receipt.kind == .pin { try writePinState(nil) }
            else {
                try db.execute("""
                    UPDATE items SET hidden=0,body=json_set(body,'$.revision',json_extract(body,'$.revision')+1)
                    WHERE hidden=1 AND id IN (SELECT id FROM undo_members)
                    """)
                try db.execute("UPDATE item_lookup SET revision=revision+1 WHERE id IN (SELECT id FROM undo_members)")
            }
            try db.execute("DELETE FROM undo_members")
            try db.execute("DELETE FROM undo")
        }
    }
    public func pendingUndo() throws -> UndoReceipt? {
        guard let body = try db.rows("SELECT receipt FROM undo WHERE slot=1").first?["receipt"] else { return nil }
        return try decode(UndoReceipt.self, body)
    }
    public func finalizeUndo(now: Date = Date()) throws {
        if let receipt = try pendingUndo(), receipt.expiresAt <= now { try db.transaction { try finalizeCore() } }
    }
    public func finalizeOnShutdown() throws { try db.transaction { try finalizeCore() } }
    public func recoverAfterLaunch(now: Date = Date()) throws {
        for row in try db.rows("SELECT id FROM owned_imports") {
            if let id = row["id"].flatMap(UUID.init(uuidString:)) { try abandonOwnedImport(id) }
        }
        guard let receipt = try pendingUndo() else { return }
        if receipt.kind != .pin && now < receipt.expiresAt { try undo(receipt.id, now: now) }
        else { try db.transaction { try finalizeCore() } }
    }
    private func finalizeCore() throws {
        try db.execute("DELETE FROM items WHERE hidden=1")
        try db.execute("DELETE FROM undo_members")
        try db.execute("DELETE FROM undo")
    }
    public func protectReference(_ id: UUID?) { referenceID = id }
    @discardableResult public func applyRetention(days: Int, count: Int, now: Date = Date()) throws -> Set<UUID> {
        try expire(source: .clipboard, days: days, count: count, now: now)
    }
    public func applyRecentRetention(_ settings: RecentFileSettings, now: Date = Date()) throws -> Set<UUID> {
        try expire(source: .recent, days: settings.retentionDays, count: settings.countLimit, now: now)
    }
    private func expire(source: ItemSource, days: Int, count: Int, now: Date) throws -> Set<UUID> {
        let criteria = source == .recent ? "AND NOT EXISTS(SELECT 1 FROM item_lookup l WHERE l.id=i.id AND l.payload IS NOT NULL)" : ""
        // Rank only eligible items. Neither a pending unpin nor an open reference
        // should displace another record from the retention budget.
        let rows = try db.rows("""
            WITH eligible AS (
                SELECT i.id,i.created,ROW_NUMBER() OVER (ORDER BY i.created DESC,i.id DESC) AS n
                FROM items i WHERE i.source=? AND i.hidden=0 AND i.pinned=0 AND i.id!=?
                AND i.id NOT IN (SELECT id FROM undo_members) \(criteria)
            )
            DELETE FROM items WHERE id IN (SELECT id FROM eligible WHERE created<? OR n>?) RETURNING id
            """, [.integer(Int64(source.rawValue)), .text(referenceID?.uuidString ?? ""),
                  .double(now.timeIntervalSince1970 - Double(days) * 86_400), .integer(Int64(count))])
        return Set(rows.compactMap { $0["id"].flatMap(UUID.init(uuidString:)) })
    }
    public func pendingCleanup(after: String = "") throws -> [String] {
        try db.rows("""
            SELECT c.path FROM cleanup c WHERE c.path > ?
            AND NOT EXISTS(SELECT 1 FROM item_lookup l WHERE l.payload=c.path)
            AND NOT EXISTS(SELECT 1 FROM owned_imports o, json_each(o.paths) p WHERE p.value=c.path)
            ORDER BY c.path LIMIT 128
            """, [.text(after)]).compactMap { $0["path"] }
    }
    func finishCleanup(_ successes: [String], failures: [String: String]) throws {
        try db.transaction {
            if !successes.isEmpty {
                try db.execute("DELETE FROM cleanup WHERE path IN (SELECT value FROM json_each(?))", [.text(try encode(successes))])
            }
            for (name, error) in failures { try finishCleanup(name, error: error) }
        }
    }
    public func finishCleanup(_ path: String, error: String? = nil) throws {
        if let error { try db.execute("UPDATE cleanup SET attempts=attempts+1,error=? WHERE path=?",[.text(error),.text(path)]) }
        else { try db.execute("DELETE FROM cleanup WHERE path=?",[.text(path)]) }
    }
    public func payloadIsReferenced(_ path: String) throws -> Bool {
        try !db.rows("SELECT 1 FROM item_lookup WHERE payload=? LIMIT 1", [.text(path)]).isEmpty
    }
    public func beginOwnedImport(_ lease: OwnedImportLease) throws {
        try Task.checkCancellation()
        try db.execute("INSERT INTO owned_imports(id,paths) VALUES(?,?)",
                       [.text(lease.id.uuidString), .text(try encode([lease.stagingName]))])
    }
    public func reserveOwnedImport(_ id: UUID, name: String) throws {
        try Task.checkCancellation()
        guard !name.isEmpty, name != ".", name != "..",
              !name.contains("/"), !name.contains("\\"), !name.contains("\0") else {
            throw DropSpaceError.invalid("Unsafe owned import name")
        }
        var paths = try ownedImportPaths(id)
        guard !paths.contains(name) else { throw DropSpaceError.invalid("Duplicate owned import reservation") }
        paths.append(name)
        try db.execute("UPDATE owned_imports SET paths=? WHERE id=?", [.text(try encode(paths)), .text(id.uuidString)])
    }
    public func commitOwnedImportItem(_ id: UUID, item: DropItem) throws {
        try Task.checkCancellation()
        try db.transaction {
            let reserved = try ownedImportPaths(id)
            guard let adopted = item.payloadPath, reserved.dropFirst().contains(adopted),
                  item.batchID == id else { throw DropSpaceError.invalid("Owned import commit does not match its reservation") }
            try put(item, insert: true)
            // One row and its custody transfer commit together. A later file
            // failure/cancellation must not roll back this successful record.
            try db.execute("UPDATE owned_imports SET paths=? WHERE id=?",
                           [.text(try encode(reserved.filter { $0 != adopted })), .text(id.uuidString)])
        }
    }
    public func abandonOwnedImport(_ id: UUID) throws {
        try db.transaction {
            for path in try ownedImportPaths(id) {
                if try !payloadIsReferenced(path) { try db.execute("INSERT OR IGNORE INTO cleanup(path) VALUES(?)", [.text(path)]) }
            }
            try db.execute("DELETE FROM owned_imports WHERE id=?", [.text(id.uuidString)])
        }
    }
    public func discardUncreatedOwnedImport(_ id: UUID) throws {
        guard try ownedImportPaths(id).count == 1 else { throw DropSpaceError.invalid("An import with payload reservations cannot be discarded") }
        try db.execute("DELETE FROM owned_imports WHERE id=?", [.text(id.uuidString)])
    }
    private func ownedImportPaths(_ id: UUID) throws -> [String] {
        guard let value = try db.rows("SELECT paths FROM owned_imports WHERE id=?", [.text(id.uuidString)]).first?["paths"] else {
            throw DropSpaceError.unavailable("Owned import reservation is no longer active")
        }
        return try decode([String].self, value)
    }
    private func encode<T: Encodable>(_ value: T) throws -> String { String(decoding: try encoder.encode(value),as: UTF8.self) }
    func decode<T: Decodable>(_ type: T.Type, _ text: String) throws -> T { try decoder.decode(type,from: Data(text.utf8)) }
}
