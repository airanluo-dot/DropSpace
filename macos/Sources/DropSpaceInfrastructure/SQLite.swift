import Foundation
import CSQLite
import DropSpaceCore

enum SQLValue { case text(String), integer(Int64), double(Double), null }
// This connection is confined to its owning repository actor. No pointer escapes.
final class SQLiteConnection: @unchecked Sendable {
    private var handle: OpaquePointer?
    init(url: URL) throws {
        guard sqlite3_open_v2(url.path, &handle, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, nil) == SQLITE_OK else {
            let message = handle.map { String(cString: sqlite3_errmsg($0)) } ?? "Database open failed"
            if let handle { sqlite3_close(handle) }; handle = nil
            throw DropSpaceError.storage(message)
        }
        sqlite3_busy_timeout(handle, 3000)
        try execute("PRAGMA journal_mode=WAL")
        try execute("PRAGMA foreign_keys=ON")
        try execute("PRAGMA synchronous=FULL")
    }
    deinit { if let handle { sqlite3_close_v2(handle) } }
    func execute(_ sql: String, _ values: [SQLValue] = []) throws {
        try statement(sql, values) { statement in
            var result = sqlite3_step(statement)
            while result == SQLITE_ROW { result = sqlite3_step(statement) }
            guard result == SQLITE_DONE else { throw failure() }
        }
    }
    func rows(_ sql: String, _ values: [SQLValue] = [], cancellable: Bool = false) throws -> [[String: String]] {
        // Search can spend a long time scanning before returning its first row.
        // Install the cancellation handler on this actor-confined read only.
        if cancellable {
            try Task.checkCancellation()
            sqlite3_progress_handler(handle, 2048, { _ in Task.isCancelled ? 1 : 0 }, nil)
        }
        defer { if cancellable { sqlite3_progress_handler(handle, 0, nil, nil) } }
        return try statement(sql, values) { statement in
            var rows: [[String: String]] = []
            while true {
                let status = sqlite3_step(statement)
                if status == SQLITE_DONE { return rows }
                if status == SQLITE_INTERRUPT, cancellable { throw CancellationError() }
                guard status == SQLITE_ROW else { throw failure() }
                var row: [String: String] = [:]
                for index in 0..<sqlite3_column_count(statement) {
                    if let text = sqlite3_column_text(statement,index) {
                        let bytes = UnsafeBufferPointer(start: text, count: Int(sqlite3_column_bytes(statement, index)))
                        row[String(cString: sqlite3_column_name(statement,index))] = String(decoding: bytes, as: UTF8.self)
                    }
                }
                rows.append(row)
            }
        }
    }
    /// SQLite permits incremental BLOB reads of a TEXT column. Keep the
    /// borrowed reader inside this synchronous actor-confined operation.
    func inlineBody<T>(row: Int64, _ consume: (Int, (Range<Int>) throws -> Data) throws -> T) throws -> T {
        var pointer: OpaquePointer?
        guard sqlite3_blob_open(handle, "main", "item_text", "content", row, 0, &pointer) == SQLITE_OK,
              let pointer else { throw failure() }
        defer { sqlite3_blob_close(pointer) }
        let total = Int(sqlite3_blob_bytes(pointer))
        return try consume(total) { range in
            guard range.lowerBound >= 0, range.upperBound <= total else { throw DropSpaceError.invalid("Invalid byte range") }
            if range.isEmpty { return Data() }
            var bytes = Data(count: range.count)
            let result = bytes.withUnsafeMutableBytes { buffer in
                sqlite3_blob_read(pointer, buffer.baseAddress, Int32(range.count), Int32(range.lowerBound))
            }
            guard result == SQLITE_OK else { throw failure() }
            return bytes
        }
    }

    func transaction<T>(_ body: () throws -> T) throws -> T {
        try execute("BEGIN IMMEDIATE")
        do { let value = try body(); try execute("COMMIT"); return value }
        catch { try? execute("ROLLBACK"); throw error }
    }
    /// Stream the old JSON rows once. Reuse the destination statement without
    /// buffering old clipboard bodies or changing the source table mid-scan.
    func indexRecords(_ insert: String, values: (String, Data) throws -> [SQLValue]) throws {
        try statement("SELECT id,body FROM items", []) { read in
            try statement(insert, []) { write in
                while true {
                    try Task.checkCancellation()
                    let status = sqlite3_step(read)
                    if status == SQLITE_DONE { return }
                    guard status == SQLITE_ROW, let id = sqlite3_column_text(read, 0),
                          let bytes = sqlite3_column_text(read, 1) else { throw failure() }
                    let data = Data(bytes: bytes, count: Int(sqlite3_column_bytes(read, 1)))
                    try bind(write, values(String(cString: id), data))
                    guard sqlite3_step(write) == SQLITE_DONE, sqlite3_reset(write) == SQLITE_OK else { throw failure() }
                }
            }
        }
    }

    private func failure() -> DropSpaceError { .storage(String(cString: sqlite3_errmsg(handle))) }
    private func statement<T>(_ sql: String, _ values: [SQLValue], _ body: (OpaquePointer) throws -> T) throws -> T {
        var pointer: OpaquePointer?
        guard sqlite3_prepare_v2(handle,sql,-1,&pointer,nil) == SQLITE_OK, let pointer else { throw failure() }
        defer { sqlite3_finalize(pointer) }
        try bind(pointer, values)
        return try body(pointer)
    }

    private func bind(_ pointer: OpaquePointer, _ values: [SQLValue]) throws {
        for (offset,value) in values.enumerated() {
            let index = Int32(offset + 1); let result: Int32
            switch value {
            case .text(let text): result = sqlite3_bind_text(pointer,index,text,Int32(text.utf8.count),unsafeBitCast(-1, to: sqlite3_destructor_type.self))
            case .integer(let number): result = sqlite3_bind_int64(pointer,index,number)
            case .double(let number): result = sqlite3_bind_double(pointer,index,number)
            case .null: result = sqlite3_bind_null(pointer,index)
            }
            guard result == SQLITE_OK else { throw failure() }
        }
    }
}
