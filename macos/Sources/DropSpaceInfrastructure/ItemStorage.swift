import Foundation
import DropSpaceCore

/// Version 2 keeps a bounded card in items.body. Only long text has a separate
/// payload. The search and lightweight metadata table has its own stable row
/// identifier for SQLite FTS, including across VACUUM.
struct ItemStorage {
    private let encoder = JSONEncoder()
    private let decoder = JSONDecoder()

    func prepare(_ db: SQLiteConnection, in directory: URL, onUpgrade: (@Sendable () -> Void)?) throws -> Bool {
        let version = Int(try db.rows("PRAGMA user_version").first?["user_version"] ?? "0") ?? 0
        guard version <= 2 else { throw DropSpaceError.storage("Database belongs to a newer version; original data was preserved.") }
        if version == 2 {
            return try !db.rows("SELECT 1 FROM sqlite_master WHERE name='item_fts'").isEmpty
        }
        if version == 1 {
            onUpgrade?()
            // Include committed WAL pages. Never overwrite a previous upgrade backup.
            let backup = directory.appendingPathComponent("workspace-v1-\(UUID().uuidString).sqlite")
            try db.execute("VACUUM INTO ?", [.text(backup.path)])
        }
        return try db.transaction {
            if version == 0 {
                try db.execute("CREATE TABLE items(id TEXT PRIMARY KEY, source INTEGER NOT NULL, kind INTEGER NOT NULL, pinned INTEGER NOT NULL, created REAL NOT NULL, hidden INTEGER NOT NULL DEFAULT 0, body TEXT NOT NULL)")
                try db.execute("CREATE TABLE undo(slot INTEGER PRIMARY KEY CHECK(slot=1), receipt TEXT NOT NULL, originals TEXT NOT NULL)")
                try db.execute("CREATE TABLE cleanup(path TEXT PRIMARY KEY, attempts INTEGER NOT NULL DEFAULT 0, error TEXT)")
            }
            try db.execute("CREATE TABLE IF NOT EXISTS owned_imports(id TEXT PRIMARY KEY, paths TEXT NOT NULL)")
            try db.execute("CREATE TABLE undo_members(id TEXT PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE, pinned INTEGER NOT NULL)")
            try db.execute("CREATE TABLE item_text(id TEXT PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE, content TEXT NOT NULL)")
            try db.execute("""
                CREATE TABLE item_lookup(
                    key INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE REFERENCES items(id) ON DELETE CASCADE,
                    revision INTEGER NOT NULL, status INTEGER NOT NULL, batch TEXT, batch_index INTEGER,
                    path_key TEXT, payload TEXT, head TEXT NOT NULL COLLATE NOCASE, search TEXT NOT NULL)
                """)
            if version == 1 {
                // File references and small items already have the right JSON
                // representation. Only long text needs an updated card body.
                var deferred: [String] = []
                try db.indexRecords(Self.insertLookup) { id, data in
                    let item = try decoder.decode(DropItem.self, from: data)
                    guard item.id.uuidString == id else { throw DropSpaceError.storage("Mismatched workspace record") }
                    if let text = item.text, text.utf8.count > ImageRules.maximumQRBytes {
                        deferred.append(id)
                        try db.execute("INSERT INTO item_text(id,content) VALUES(?,?)", [.text(id), .text(text)])
                    }
                    return lookupValues(item)
                }
                for id in deferred {
                    try Task.checkCancellation()
                    let key = SQLValue.text(id)
                    guard let body = try db.rows("SELECT body FROM items WHERE id=?", [key]).first?["body"] else {
                        throw DropSpaceError.storage("Unreadable workspace record")
                    }
                    let card = try decoder.decode(DropItem.self, from: Data(body.utf8)).asCard()
                    try db.execute("UPDATE items SET body=? WHERE id=?",
                                   [.text(String(decoding: try encoder.encode(card), as: UTF8.self)), key])
                }
                if let originals = try db.rows("SELECT originals FROM undo WHERE slot=1").first?["originals"] {
                    for original in try decoder.decode([DropItem].self, from: Data(originals.utf8)) {
                        try db.execute("INSERT INTO undo_members SELECT id, ? FROM items WHERE id=?",
                                       [.integer(original.isPinned ? 1 : 0), .text(original.id.uuidString)])
                    }
                    try db.execute("UPDATE undo SET originals='[]'")
                }
                try db.execute("DROP INDEX IF EXISTS items_source_created")
                try db.execute("DROP INDEX IF EXISTS items_pinned_created")
            }
            try db.execute("CREATE INDEX items_live ON items(created DESC,id DESC) WHERE hidden=0")
            try db.execute("CREATE INDEX items_collection ON items(source,created DESC,id DESC) WHERE hidden=0")
            try db.execute("CREATE INDEX items_kept ON items(created DESC,id DESC) WHERE hidden=0 AND pinned=1")
            try db.execute("CREATE INDEX items_pending ON items(id) WHERE hidden=1")
            try db.execute("CREATE INDEX lookup_status ON item_lookup(status)")
            try db.execute("CREATE INDEX lookup_path ON item_lookup(path_key) WHERE path_key IS NOT NULL")
            try db.execute("CREATE INDEX lookup_batch ON item_lookup(batch,batch_index) WHERE batch IS NOT NULL")
            try db.execute("CREATE INDEX lookup_payload ON item_lookup(payload) WHERE payload IS NOT NULL")
            // Only app-owned payload names can enter cleanup. External paths
            // never enter this trigger, even when the user clears all history.
            try db.execute("""
                CREATE TRIGGER queue_owned_payload BEFORE DELETE ON items BEGIN
                    INSERT OR IGNORE INTO cleanup(path)
                        SELECT payload FROM item_lookup WHERE id=old.id AND payload IS NOT NULL;
                END
                """)
            try db.execute("CREATE INDEX lookup_head ON item_lookup(head,length(CAST(search AS BLOB)))")
            try db.execute("CREATE INDEX lookup_embedded_nul ON item_lookup(key) WHERE instr(search,char(0))>0")
            let hasFTS = try !db.rows("SELECT 1 WHERE sqlite_compileoption_used('ENABLE_FTS5')").isEmpty
            if hasFTS {
                // macOS ships SQLite. Use the system tokenizer without a separate
                // search runtime or another copy of the normalized document.
                try db.execute("CREATE VIRTUAL TABLE item_fts USING fts5(search, content='item_lookup', content_rowid='key', tokenize='trigram case_sensitive 1')")
                if version == 1 { try db.execute("INSERT INTO item_fts(item_fts) VALUES('rebuild')") }
                try db.execute("""
                    CREATE TRIGGER lookup_insert AFTER INSERT ON item_lookup BEGIN
                        INSERT INTO item_fts(rowid, search) VALUES(new.key, new.search);
                    END
                    """)
                try db.execute("""
                    CREATE TRIGGER lookup_delete AFTER DELETE ON item_lookup BEGIN
                        INSERT INTO item_fts(item_fts, rowid, search) VALUES('delete', old.key, old.search);
                    END
                    """)
                try db.execute("""
                    CREATE TRIGGER lookup_edit AFTER UPDATE OF search ON item_lookup WHEN old.search != new.search BEGIN
                        INSERT INTO item_fts(item_fts, rowid, search) VALUES('delete', old.key, old.search);
                        INSERT INTO item_fts(rowid, search) VALUES(new.key, new.search);
                    END
                    """)
            }
            try db.execute("PRAGMA user_version=2")
            return hasFTS
        }
    }

    func write(_ item: DropItem, to db: SQLiteConnection, insert: Bool) throws {
        guard item.deferredTextLength == nil else { throw DropSpaceError.invalid("A card cannot replace its original content") }
        let card = item.asCard()
        let key = SQLValue.text(item.id.uuidString)
        let values: [SQLValue] = [
            .integer(Int64(card.source.rawValue)), .integer(Int64(card.kind.rawValue)), .integer(card.isPinned ? 1 : 0),
            .double(card.createdAt.timeIntervalSince1970), .text(String(decoding: try encoder.encode(card), as: UTF8.self)), key
        ]
        try db.execute(insert
            ? "INSERT INTO items(source,kind,pinned,created,body,id) VALUES(?,?,?,?,?,?)"
            : "UPDATE items SET source=?,kind=?,pinned=?,created=?,body=? WHERE id=?", values)
        try db.execute(Self.insertLookup + """
             ON CONFLICT(id) DO UPDATE SET revision=excluded.revision, status=excluded.status, batch=excluded.batch,
                batch_index=excluded.batch_index, path_key=excluded.path_key, payload=excluded.payload,
                head=excluded.head, search=excluded.search
            """, lookupValues(item))
        if card.deferredTextLength != nil, let text = item.text {
            try db.execute("INSERT OR REPLACE INTO item_text(id,content) VALUES(?,?)", [key, .text(text)])
        } else if !insert {
            try db.execute("DELETE FROM item_text WHERE id=?", [key])
        }
    }

    private static let insertLookup = """
        INSERT INTO item_lookup(id,revision,status,batch,batch_index,path_key,payload,head,search)
        VALUES (?,?,?,?,?,?,?,?,?)
        """

    private func lookupValues(_ item: DropItem) -> [SQLValue] {
        let search = item.searchText
        return [
            .text(item.id.uuidString), .integer(Int64(item.revision)), .integer(Int64(item.status.rawValue)),
            item.batchID.map { .text($0.uuidString) } ?? .null,
            item.batchIndex.map { .integer(Int64($0)) } ?? .null,
            item.file.map { .text($0.lookupKey) } ?? .null, item.payloadPath.map(SQLValue.text) ?? .null,
            .text(String(search.unicodeScalars.prefix(8))), .text(search)
        ]
    }

    /// A pin, use or availability edit cannot change the indexed content.
    func writeState(_ card: DropItem, to db: SQLiteConnection) throws {
        let key = SQLValue.text(card.id.uuidString)
        try db.execute("UPDATE items SET source=?,pinned=?,body=? WHERE id=?",
                       [.integer(Int64(card.source.rawValue)), .integer(card.isPinned ? 1 : 0),
                        .text(String(decoding: try encoder.encode(card), as: UTF8.self)), key])
        try db.execute("UPDATE item_lookup SET revision=?,status=? WHERE id=?",
                       [.integer(Int64(card.revision)), .integer(Int64(card.status.rawValue)), key])
    }
}
