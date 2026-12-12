import Foundation
import DropSpaceCore

extension ItemStore {
    public func items(_ query: ItemQuery = .init()) throws -> [DropItem] {
        try readPage(query, after: nil, fullText: true).items
    }

    public func cards(_ query: ItemQuery, after cursor: ItemCursor? = nil) throws -> ItemPage {
        try readPage(query, after: cursor, fullText: false)
    }

    public func cards(_ query: ItemQuery, skipping offset: Int) throws -> ItemPage {
        guard (0...100_000).contains(offset) else { throw DropSpaceError.invalid("Invalid search offset") }
        return try readPage(query, after: nil, fullText: false, skipping: offset)
    }

    public func card(_ id: UUID) throws -> DropItem? {
        try db.rows("SELECT body FROM items WHERE id=? AND hidden=0", [.text(id.uuidString)])
            .first.map { try readItem($0) }
    }

    public func item(_ id: UUID) throws -> DropItem? {
        try db.rows("SELECT i.body,t.content FROM items i LEFT JOIN item_text t ON t.id=i.id WHERE i.id=? AND i.hidden=0",
                    [.text(id.uuidString)]).first.map { try readItem($0, fullText: true) }
    }

    public func revision(_ id: UUID) throws -> Int? {
        try db.rows("SELECT l.revision FROM item_lookup l JOIN items i ON i.id=l.id WHERE l.id=? AND i.hidden=0",
                    [.text(id.uuidString)]).first?["revision"].flatMap(Int.init)
    }

    /// A preview is never used as original text. The same item may have been
    /// pinned or copied elsewhere since it was selected, but never substituted.
    public func expanded(_ expected: DropItem) throws -> DropItem {
        guard let length = expected.deferredTextLength else { return expected }
        try Task.checkCancellation()
        guard let full = try item(expected.id), full.source == expected.source,
              full.fingerprint == expected.fingerprint, full.text?.utf16.count == length else {
            throw DropSpaceError.unavailable("This item is no longer available.")
        }
        return full
    }

    public func visibleCount(source: ItemSource? = nil, pinnedOnly: Bool = false) throws -> Int {
        var query = "SELECT COUNT(*) AS count FROM items WHERE hidden=0"
        var values: [SQLValue] = []
        if let source { query += " AND source=?"; values.append(.integer(Int64(source.rawValue))) }
        if pinnedOnly { query += " AND pinned=1" }
        return Int(try db.rows(query, values).first?["count"] ?? "0") ?? 0
    }

    /// Batch commands intentionally bypass the current search and page.
    public func batch(_ id: UUID) throws -> [DropItem] {
        try db.rows("""
            SELECT i.body,t.content FROM item_lookup l JOIN items i ON i.id=l.id
                LEFT JOIN item_text t ON t.id=i.id
                WHERE i.hidden=0 AND l.batch=? ORDER BY l.batch_index,i.created,i.id
            """, [.text(id.uuidString)], cancellable: true).map { try readItem($0, fullText: true) }
    }

    func batchSelection(_ id: UUID) throws -> [(id: UUID, pinned: Bool)] {
        try db.rows("""
            SELECT i.id,i.pinned FROM item_lookup l JOIN items i ON i.id=l.id
                WHERE i.hidden=0 AND l.batch=?
            """, [.text(id.uuidString)], cancellable: true).compactMap { row in
            row["id"].flatMap(UUID.init(uuidString:)).map { ($0, row["pinned"] == "1") }
        }
    }

    func readItem(_ row: [String: String], fullText: Bool = false) throws -> DropItem {
        guard let body = row["body"] else { throw DropSpaceError.storage("Unreadable workspace record") }
        var item = try decode(DropItem.self, body)
        if fullText, item.deferredTextLength != nil {
            guard let text = row["content"] else { throw DropSpaceError.storage("Original text is missing") }
            item.text = text
            item.deferredTextLength = nil
        }
        return item
    }

    private func readPage(_ query: ItemQuery, after cursor: ItemCursor?, fullText: Bool, skipping offset: Int = 0) throws -> ItemPage {
        try Task.checkCancellation()
        let limit = min(max(0, query.limit), 100_000)
        guard limit > 0 else { return .init(items: [], nextCursor: nil) }
        let needle = ContentRules.normalizeSearch(query.text)
        var filters = ["i.hidden=0"]
        var values: [SQLValue] = []
        if let source = query.source { filters.append("i.source=?"); values.append(.integer(Int64(source.rawValue))) }
        if let kind = query.kind { filters.append("i.kind=?"); values.append(.integer(Int64(kind.rawValue))) }
        if let status = query.status { filters.append("l.status=?"); values.append(.integer(Int64(status.rawValue))) }
        if query.pinnedOnly { filters.append("i.pinned=1") }

        // Read each rank as its own ordered stream. After all exact and prefix
        // matches are exhausted, a common short term can stop at the page limit
        // instead of sorting every matching item before returning a single row.
        var items: [DropItem] = []
        var skip = offset
        var boundary: ItemCursor?
        let lastRank = needle.isEmpty ? 0 : 2
        let firstRank = cursor?.rank ?? 0
        guard (0...lastRank).contains(firstRank) else { throw DropSpaceError.invalid("Invalid search cursor") }
        for rank in firstRank...lastRank {
            var clauses = filters
            var arguments = values
            var source = "items i"
            if rank == cursor?.rank, let cursor {
                clauses.append("(i.created,i.id) < (?,?)")
                arguments += [.double(cursor.timestamp), .text(cursor.id.uuidString)]
            }
            if !needle.isEmpty {
                let head = needle.unicodeScalars.prefix(8)
                if rank < 2 {
                    source = "item_lookup l CROSS JOIN items i ON i.id=l.id"
                    let prefixStart = clauses.count, prefixArgument = arguments.count
                    if rank == 0 || head.count == 8 {
                        clauses.append("l.head=?")
                        arguments.append(.text(String(head)))
                    } else if !needle.contains("\0") {
                        clauses.append("l.head LIKE ? ESCAPE '\\'")
                        let escaped = needle.replacingOccurrences(of: "\\", with: "\\\\")
                            .replacingOccurrences(of: "%", with: "\\%").replacingOccurrences(of: "_", with: "\\_")
                        arguments.append(.text(escaped + "%"))
                    }
                    if rank == 0 {
                        clauses.append("length(CAST(l.search AS BLOB))=?")
                        arguments.append(.integer(Int64(needle.utf8.count)))
                    } else if clauses.count > prefixStart {
                        // A popular prefix can cover the entire library. Read
                        // those hits in timeline order and stop at this page.
                        let probe = try db.rows("SELECT COUNT(*) AS n FROM (SELECT 1 FROM item_lookup l WHERE " +
                            clauses[prefixStart] + " LIMIT 1024)", [arguments[prefixArgument]], cancellable: true)
                        if probe.first?["n"] == "1024" {
                            source = "items i CROSS JOIN item_lookup l ON l.id=i.id"
                        }
                    }
                    clauses.append(rank == 0 ? "l.search=?" : "instr(l.search,?)=1 AND l.search!=?")
                    arguments.append(.text(needle))
                    if rank == 1 { arguments.append(.text(needle)) }
                } else {
                    source = "items i CROSS JOIN item_lookup l ON l.id=i.id"
                    // Probe only lightweight keys. A short miss needs one
                    // sequential scan, not a timeline join per stored item.
                    let candidates: String, value: String
                    if hasFTS, head.count >= 3, !needle.contains("\0"), needle.utf8.count < 50_000 {
                        value = "\"" + needle.replacingOccurrences(of: "\"", with: "\"\"") + "\""
                        candidates = """
                            SELECT rowid AS key FROM item_fts WHERE item_fts MATCH ?
                            UNION ALL SELECT key FROM item_lookup WHERE instr(search,char(0))>0
                            """
                    } else {
                        value = needle
                        candidates = "SELECT key FROM item_lookup WHERE instr(search,?)>1"
                    }
                    let probe = try db.rows("""
                        SELECT COUNT(*) AS n,json_group_array(key) AS ids FROM (\(candidates) LIMIT 1024)
                        """, [.text(value)], cancellable: true)
                    if probe.first?["n"] == "0" { continue }
                    if probe.first?["n"] != "1024", let keys = probe.first?["ids"] {
                        source = "item_lookup l CROSS JOIN items i ON i.id=l.id"
                        clauses.append("l.key IN (SELECT value FROM json_each(?))")
                        arguments.append(.text(keys))
                    }
                    clauses.append("instr(l.search,?)>1")
                    arguments.append(.text(needle))
                }
            } else if query.status != nil {
                source += " JOIN item_lookup l ON l.id=i.id"
            }
            let predicate = clauses.joined(separator: " AND ")
            if skip > 0, rank < lastRank {
                let count = "SELECT COUNT(*) AS n FROM (SELECT 1 FROM " + source + " WHERE " + predicate + " LIMIT ?)"
                let found = try db.rows(count, arguments + [.integer(Int64(skip))], cancellable: true)
                let hits = Int(found.first?["n"] ?? "0") ?? 0
                if hits < skip { skip -= hits; continue }
            }
            let columns = fullText ? "i.body,t.content" : "i.body"
            if fullText { source += " LEFT JOIN item_text t ON t.id=i.id" }
            let sql = "SELECT \(columns) FROM \(source) WHERE " + predicate
                + " ORDER BY i.created DESC,i.id DESC LIMIT ? OFFSET ?"
            arguments += [.integer(Int64(limit + 1 - items.count)), .integer(Int64(skip))]
            skip = 0
            for row in try db.rows(sql, arguments, cancellable: true) {
                if items.count == limit { return try page(items, after: boundary) }
                try Task.checkCancellation()
                let item = try readItem(row, fullText: fullText)
                items.append(item)
                boundary = ItemCursor(rank: rank, timestamp: item.createdAt.timeIntervalSince1970, id: item.id)
            }
        }
        return try page(items, after: nil)
    }

    /// The badge and toggle describe all surviving members of this batch,
    /// including items outside the current page or filter.
    private func page(_ items: [DropItem], after cursor: ItemCursor?) throws -> ItemPage {
        let batches = Set(items.compactMap { ($0.batchCount ?? 0) > 1 ? $0.batchID : nil })
        guard !batches.isEmpty else { return ItemPage(items: items, nextCursor: cursor) }
        let encoded = String(decoding: try JSONEncoder().encode(batches), as: UTF8.self)
        let rows = try db.rows("""
            SELECT l.batch,COUNT(*) AS count,MIN(i.pinned) AS pinned FROM item_lookup l JOIN items i ON i.id=l.id
            WHERE i.hidden=0 AND l.batch IN (SELECT value FROM json_each(?)) GROUP BY l.batch
            """, [.text(encoded)], cancellable: true)
        var counts: [UUID: Int] = [:], pinned = Set<UUID>()
        for row in rows {
            if let batch = row["batch"].flatMap(UUID.init(uuidString:)) {
                counts[batch] = row["count"].flatMap(Int.init)
                if row["pinned"] == "1" { pinned.insert(batch) }
            }
        }
        var cards = items
        for i in cards.indices {
            if let id = cards[i].batchID, let count = counts[id] { cards[i].batchCount = count }
        }
        return ItemPage(items: cards, nextCursor: cursor, fullyPinnedBatches: pinned)
    }

}
