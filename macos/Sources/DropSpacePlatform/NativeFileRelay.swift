import Foundation
import Observation
import DropSpaceCore
import DropSpaceInfrastructure

/// One owner reconciles explicit exports, user-selected folder events, and
/// availability of already admitted items. Its notifications never open UI.
@MainActor @Observable public final class NativeFileRelay {
    public private(set) var issues: [String: String] = [:]
    @ObservationIgnored public var onChange: (() -> Void)?
    @ObservationIgnored public var onFailure: ((String) -> Void)?
    private let store: ItemStore
    private let probe: RelayFileProbe
    @ObservationIgnored private var settings = RecentFileSettings()
    @ObservationIgnored private var subscriptions: [String: Subscription] = [:]
    @ObservationIgnored private var pending: [String: Pending] = [:]
    @ObservationIgnored private var worker: Task<Void, Never>?
    @ObservationIgnored private var maintenance: Task<Void, Never>?
    @ObservationIgnored private var stopped = false

    private struct Subscription {
        let id: UUID
        let stream: RelayEventStream
    }
    private struct Pending {
        var token = UUID()
        var url: URL
        var folder: String?
        var mayDiscover: Bool
        var expectedID: UUID?
        var sample: FileReference?
        var due = ContinuousClock.now
        var attempts = 0
    }

    public init(store: ItemStore, dataRoot: URL) {
        self.store = store
        probe = RelayFileProbe(dataRoot: dataRoot)
    }

    public func start(_ settings: RecentFileSettings) async throws {
        self.settings = settings
        try await resumeWaiting()
        await connectFolders()
        try await collect()
        maintenance = Task { [weak self] in
            var lastCleanup = ContinuousClock.now
            while !Task.isCancelled {
                let delay: Duration = self?.settings.hasEnabledFolders == true ? .seconds(10) : .seconds(60)
                do { try await Task.sleep(for: delay) } catch { return }
                guard let self, !stopped else { return }
                if self.settings.hasEnabledFolders { await connectFolders() }
                if lastCleanup.duration(to: .now) >= .seconds(60) {
                    lastCleanup = .now
                    do { try await collect() } catch { if !Task.isCancelled { onFailure?("OperationIncompleteContent") } }
                }
            }
        }
    }

    public func resumeWaiting() async throws {
        var recovering = ItemQuery()
        recovering.status = .processing
        recovering.limit = RecentFilePolicy.maximumPending
        for item in try await store.cards(recovering).items where item.recent != nil {
            if let file = item.file, pending[file.path] == nil {
                pending[file.path] = Pending(url: URL(fileURLWithPath: file.path, isDirectory: false),
                                             folder: item.recent?.watchDirectory, mayDiscover: false, expectedID: item.id)
            }
        }
        beginChecks()
    }

    public func validateDirectory(_ path: String) async -> String? { await probe.directoryIssue(path) }

    public func configure(_ value: RecentFileSettings) async {
        guard value != settings, !stopped else { return }
        settings = value
        let enabled = Set(value.directories.filter { !$0.isPaused }.map(\.path))
        for path in Array(subscriptions.keys) where !enabled.contains(path) {
            disconnect(path)
        }
        issues = issues.filter { enabled.contains($0.key) }
        await connectFolders()
        do { try await collect() } catch { onFailure?("OperationIncompleteContent") }
    }

    private func connectFolders() async {
        for folder in settings.directories where !folder.isPaused {
            let path = folder.path
            let issue = await probe.directoryIssue(path)
            guard !stopped, settings.directories.contains(folder) else { continue }
            if let issue {
                disconnect(path)
                if issues[path] != issue { issues[path] = issue }
            } else if subscriptions[path] == nil {
                let id = UUID()
                if let stream = RelayEventStream(folder: path, receive: { [weak self] changes, warning in
                    guard let self, subscriptions[path]?.id == id else { return }
                    if let warning {
                        issues[path] = warning
                        if warning == "RelayReasonDirectoryUnavailable" { disconnect(path); return }
                    }
                    for event in changes { admit(event.url, folder: path, isNew: event.isNew) }
                    beginChecks()
                }) {
                    subscriptions[path] = Subscription(id: id, stream: stream)
                    issues[path] = nil
                } else { issues[path] = "RelayReasonWatcherInterrupted" }
            }
        }
    }

    private func disconnect(_ path: String) {
        subscriptions.removeValue(forKey: path)?.stream.stop()
        // Pause stops discovery. Already presented waiting rows still finish
        // their original check, tied to the same ID.
        for (key, var candidate) in pending where candidate.folder == path {
            if candidate.expectedID == nil { pending[key] = nil }
            else {
                candidate.mayDiscover = false; candidate.token = UUID()
                pending[key] = candidate
            }
        }
    }

    private func admit(_ url: URL, folder: String, isNew: Bool) {
        let path = url.path
        if var previous = pending[path] {
            previous.token = UUID()
            previous.mayDiscover = previous.mayDiscover || isNew
            previous.due = .now.advanced(by: RecentFilePolicy.stabilityInterval)
            previous.sample = nil
            pending[path] = previous
        } else if pending.count < RecentFilePolicy.maximumPending {
            pending[path] = Pending(url: url, folder: folder, mayDiscover: isNew)
        } else { issues[folder] = "RelayReasonEventsOverflow" }
    }

    private func beginChecks() {
        guard worker == nil, !pending.isEmpty, !stopped else { return }
        worker = Task { [weak self] in
            guard let self else { return }
            defer { worker = nil }
            while !pending.isEmpty, !Task.isCancelled {
                let now = ContinuousClock.now
                let candidates = pending.values.filter { $0.due <= now }.sorted { $0.due < $1.due }.prefix(64)
                var changed = false
                for value in candidates {
                    do {
                        if try await advance(value) { changed = true }
                    } catch is CancellationError { return }
                    catch {
                        pending[value.url.path] = nil
                        onFailure?("OperationIncompleteContent")
                    }
                }
                if changed {
                    do { try await collect() } catch { onFailure?("OperationIncompleteContent") }
                    onChange?()
                }
                do { try await Task.sleep(for: .milliseconds(450)) } catch { return }
            }
        }
    }

    /// A volume at a reused mount point is a different source. Keep the
    /// original reference so Locate can restore it or select a new file.
    private func matchVolume(_ candidate: inout DropItem, to previous: FileReference?) {
        guard let previous, let expected = previous.volumeID, let current = candidate.file?.volumeID,
              current != expected else { return }
        candidate.status = .unavailable
        candidate.file = previous
        candidate.file?.lastCheckedAt = Date()
        candidate.file?.availabilityReason = .volumeUnavailable
    }

    private func advance(_ entry: Pending) async throws -> Bool {
        let path = entry.url.path
        guard var candidate = await probe.inspect(entry.url, selectedFolder: entry.folder), let reference = candidate.file else {
            if pending[path]?.token == entry.token { pending[path] = nil }
            return false
        }
        let previous = try await store.recentFile(reference)
        try Task.checkCancellation()
        guard pending[path]?.token == entry.token else { return false }
        if (!entry.mayDiscover && previous == nil) || (entry.expectedID != nil && previous?.id != entry.expectedID) {
            pending[path] = nil
            return false
        }
        matchVolume(&candidate, to: previous?.file)
        let knownOutput = previous?.recent?.isOutput == true && previous?.status == .available
        let sample = entry.sample ?? (knownOutput ? previous?.file : nil)
        let stable = sample?.modifiedAt == reference.modifiedAt && sample?.size == reference.size && sample != nil
        if candidate.status == .available, !stable { candidate.status = .processing }
        let result = try await store.upsertRecent(candidate, metadata: .init(watchDirectory: entry.folder),
                                                  expectedID: previous?.id)
        if pending[path]?.token == entry.token {
            if let result, result.status == .processing {
                var next = entry
                next.expectedID = result.id; next.sample = reference
                next.attempts += 1
                next.due = .now.advanced(by: next.attempts > 12 ? .seconds(5) : RecentFilePolicy.stabilityInterval)
                pending[path] = next
            } else { pending[path] = nil }
        }
        return result?.revision != previous?.revision
    }

    /// Called only after a successful final publication. A cancelled or failed
    /// transfer never exposes its staging file to this path.
    @discardableResult public func registerOutput(_ url: URL, operation: String, partial: Bool = false) async throws -> DropItem? {
        let url = url.standardizedFileURL
        guard !stopped, url.isFileURL, RecentFilePolicy.allowsName(url),
              let candidate = await probe.inspect(url, selectedFolder: nil), candidate.status == .available else { return nil }
        pending[url.path] = nil
        let path = url.deletingLastPathComponent().path
        let metadata = RecentItemMetadata(watchDirectory: subscriptions[path] == nil ? nil : path,
                                          operation: operation, isPartial: partial)
        guard let result = try await store.upsertRecent(candidate, metadata: metadata) else { return nil }
        try await collect()
        onChange?()
        return result
    }

    /// UI validation cannot promote a file before two matching samples. If an
    /// output changed outside a watched folder, start that same stability check.
    public func resolve(_ expected: DropItem) async throws -> URL {
        guard let file = expected.file, !stopped else { throw FileAvailabilityReason.missing }
        let url = URL(fileURLWithPath: file.path, isDirectory: false)
        let pendingToken = pending[file.path]?.token
        if pendingToken != nil, expected.recent?.isOutput != true { throw FileAvailabilityReason.storageUnavailable }
        guard var candidate = await probe.inspect(url, selectedFolder: expected.recent?.watchDirectory), let observed = candidate.file,
              let current = try await store.card(expected.id), let reference = current.file,
              reference.hasSameIdentity(as: file), current.kind == .file, !stopped else {
            throw FileAvailabilityReason.storageUnavailable
        }
        try Task.checkCancellation()
        guard pending[file.path]?.token == pendingToken else { throw FileAvailabilityReason.storageUnavailable }
        matchVolume(&candidate, to: file)
        if candidate.status == .available, observed.volumeID == file.volumeID, observed.size == file.size,
           observed.modifiedAt == file.modifiedAt, current.status == .available {
            return url
        }
        if pendingToken != nil { throw observed.availabilityReason ?? FileAvailabilityReason.storageUnavailable }
        if candidate.status == .available { candidate.status = .processing }
        if candidate.status == .processing {
            var entry = Pending(url: url, folder: current.recent?.watchDirectory, mayDiscover: false, expectedID: current.id)
            entry.sample = observed
            entry.due = .now.advanced(by: RecentFilePolicy.stabilityInterval)
            pending[file.path] = entry
            beginChecks()
        }
        let fresh = try await store.upsertRecent(candidate, metadata: .init(), expectedID: current.id)
        if let fresh, current.revision != fresh.revision { onChange?() }
        throw candidate.file?.availabilityReason ?? FileAvailabilityReason.storageUnavailable
    }

    public func forget(_ items: [DropItem]) {
        for item in items where item.recent != nil {
            if let file = item.file { pending[file.path] = nil }
        }
    }

    private func collect() async throws {
        let removed = try await store.applyRecentRetention(settings)
        guard !removed.isEmpty else { return }
        pending = pending.filter { value in value.value.expectedID.map { !removed.contains($0) } ?? true }
        onChange?()
    }

    public func shutdown() async {
        stopped = true
        let owners = [worker, maintenance].compactMap { $0 }
        owners.forEach { $0.cancel() }
        for observer in subscriptions.values { observer.stream.stop() }
        subscriptions.removeAll()
        pending.removeAll()
        for task in owners { await task.value }
        maintenance = nil; worker = nil
        onChange = nil; onFailure = nil
    }
}
