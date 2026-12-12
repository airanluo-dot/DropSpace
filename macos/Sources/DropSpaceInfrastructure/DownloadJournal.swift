import Foundation
import Darwin
import DropSpaceCore

/// Isolate failures to one task. A partially readable Beta 1 history is
/// preserved verbatim and every recoverable row migrates independently.
struct DownloadJournal: Sendable {
    private let directory: URL
    private var tasks: URL { directory.appendingPathComponent("tasks", isDirectory: true) }

    init(directory: URL) { self.directory = directory }
    private func prepare() throws {
        try FileManager.default.createDirectory(at: tasks, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        try DownloadFiles(staging: directory.appendingPathComponent("history.json")).check(tasks)
    }

    private func file(_ id: UUID) -> URL { tasks.appendingPathComponent(id.uuidString + ".json") }
    func save(_ entry: DownloadRecord) throws {
        try prepare()
        let url = file(entry.id)
        let files = try DownloadFiles(staging: url)
        _ = try files.size(url)
        let data = try JSONEncoder().encode(entry)
        guard data.count < 256 * 1024 else { throw DropSpaceError.limit("Download history entry size") }
        // A cancelled transfer must still be able to persist its paused state.
        try data.write(to: url, options: .atomic)
    }
    func remove(_ id: UUID) throws {
        let url = file(id)
        try DownloadFiles(staging: url).remove(url)
    }

    func load() -> (records: [DownloadRecord], incomplete: Bool) {
        var records: [DownloadRecord] = []
        var incomplete = false
        do { try prepare() } catch { return ([], true) }
        do {
            let old = directory.appendingPathComponent("history.json")
            if let bytes = try DownloadFiles(staging: old).read(old, maximum: 32 * 1024 * 1024) {
                if let rows = try? JSONSerialization.jsonObject(with: bytes) as? [Any] {
                    for element in rows {
                        guard let row = element as? [String: Any],
                              let entry = try? JSONDecoder().decode(DownloadRecord.self, from: JSONSerialization.data(withJSONObject: row)),
                              valid(entry) else { incomplete = true; continue }
                        if !FileManager.default.fileExists(atPath: file(entry.id).path) { try save(entry) }
                    }
                } else { incomplete = true }
                if incomplete {
                    let archived = directory.appendingPathComponent("history-beta1-" + UUID().uuidString + ".json")
                    try FileManager.default.moveItem(at: old, to: archived)
                } else {
                    // Do not leave a second history of successfully migrated URLs.
                    try DownloadFiles(staging: old).remove(old)
                }
            }
        } catch { incomplete = true }
        do {
            let contents = try FileManager.default.contentsOfDirectory(at: tasks, includingPropertiesForKeys: nil)
            for url in contents where url.pathExtension == "json" {
                guard let id = UUID(uuidString: url.deletingPathExtension().lastPathComponent), file(id).lastPathComponent == url.lastPathComponent,
                      let data = try? DownloadFiles(staging: url).read(url, maximum: 256 * 1024),
                      let entry = try? JSONDecoder().decode(DownloadRecord.self, from: data), entry.id == id, valid(entry)
                else { incomplete = true; continue }
                records.append(entry)
            }
        } catch { incomplete = true }
        return (records.sorted { $0.created < $1.created }, incomplete)
    }

    private func valid(_ entry: DownloadRecord) -> Bool {
        let destination = entry.destination
        guard destination.isFileURL, destination.path.hasPrefix("/"), !destination.path.contains("\0"),
              !["", ".", ".."].contains(destination.lastPathComponent),
              destination.standardizedFileURL.path == destination.path,
              entry.received >= 0, (entry.total ?? 0) >= 0,
              ["http", "https"].contains(entry.source.scheme?.lowercased() ?? ""),
              entry.source.host != nil, entry.source.user == nil, entry.source.password == nil else { return false }
        return true
    }
}
