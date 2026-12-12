import Foundation
import Darwin
import DropSpaceCore

public actor DownloadManager {
    private let directory: URL
    private let journal: DownloadJournal
    private let engine: HTTPDownloader
    private var records: [UUID: DownloadRecord] = [:]
    private var order: [UUID] = []
    private var running: [UUID: Task<Void, Never>] = [:]
    private var restoration: Task<Void, Never>?
    private let actions = DownloadPermitPool(limit: 1)
    private var stopping = false
    private var cleanupTimer: Task<Void, Never>?
    private var metricSequence: [UUID: UInt64] = [:]
    private var checkpointed: [UUID: ContinuousClock.Instant] = [:]
    private var completion: (@Sendable (URL) async -> Void)?
    private var listeners: [UUID: AsyncStream<Void>.Continuation] = [:]
    private var notification: Task<Void, Never>?
    public private(set) var recoveryError = false

    public init(directory: URL, budget: DownloadBudget) throws {
        self.directory = directory; engine = HTTPDownloader(budget: budget)
        journal = DownloadJournal(directory: directory)
    }
    public func setCompletionHandler(_ handler: @escaping @Sendable (URL) async -> Void) { completion = handler }

    /// Launch the workspace without waiting for a removed external drive, a
    /// large history or publication recovery. Commands await this single owner.
    public func activate() {
        guard restoration == nil, !stopping else { return }
        restoration = Task { [weak self, journal] in
            let result = await Task.detached(priority: .utility) { journal.load() }.value
            await self?.restore(result.records, incomplete: result.incomplete)
        }
    }
    private func restore(_ entries: [DownloadRecord], incomplete: Bool) async {
        recoveryError = incomplete
        var recovered: [URL] = []
        for var record in entries where records[record.id] == nil {
            record.activeConnections = 0; record.bytesPerSecond = 0
            if record.terminal {
                if let error = record.error {
                    record.cleanupPending = true; record.cleanupError = error; record.error = nil
                }
            } else {
                record.historyRemovalPending = nil; record.cleanupPending = nil
                if record.phase != .failed { record.phase = .paused }
                do {
                    if try Self.didPublish(record) {
                        record.phase = .completed; record.stage = .completed
                        record.error = nil; record.cleanupPending = true
                        try journal.save(record)
                        recovered.append(record.destination)
                    }
                } catch {
                    recoveryError = true
                    if record.terminal { record.cleanupError = Self.code(error) }
                    else { record.phase = .failed; record.error = Self.code(error) }
                }
            }
            order.append(record.id); records[record.id] = record
            if record.terminal && (record.cleanupPending == true || record.historyRemovalPending == true) {
                try? finishCleanup(record.id)
            }
        }
        order.sort { (records[$0]?.created ?? .distantPast) < (records[$1]?.created ?? .distantPast) }
        scheduleCleanup(); notify()
        for output in recovered { await completion?(output) }
    }
    public func retryRecovery() async {
        await restoration?.value
        guard recoveryError, !stopping else { return }
        restoration = nil
        activate()
        await restoration?.value
    }
    private static func didPublish(_ record: DownloadRecord) throws -> Bool {
        guard let fingerprint = record.publication, record.reservedOutput == true else { return false }
        let output = DownloadOutput(id: record.id, destination: record.destination)
        return try DownloadOutput.fingerprint(output.staging) == nil && DownloadOutput.fingerprint(output.destination) == fingerprint
    }

    /// Coalesce progress invalidations. No active view means no wakeups.
    public func changes() -> AsyncStream<Void> {
        let id = UUID(), stream = AsyncStream<Void>.makeStream(bufferingPolicy: .bufferingNewest(1))
        guard !stopping else { stream.continuation.finish(); return stream.stream }
        listeners[id] = stream.continuation
        stream.continuation.onTermination = { [weak self] _ in Task { await self?.unsubscribe(id) } }
        stream.continuation.yield()
        return stream.stream
    }
    private func unsubscribe(_ id: UUID) {
        listeners[id] = nil
        if listeners.isEmpty { notification?.cancel(); notification = nil }
    }
    private func notify(progress: Bool = false) {
        guard !listeners.isEmpty else { return }
        if progress {
            guard notification == nil else { return }
            notification = Task { [weak self] in
                do { try await Task.sleep(for: .milliseconds(100)) } catch { return }
                await self?.notify()
            }
        } else {
            notification?.cancel(); notification = nil
            for listener in listeners.values { listener.yield() }
        }
    }
    public func history(limit: Int = .max) async -> [DownloadRecord] {
        await historyPage(limit: limit).records
    }
    /// Publish one ordered snapshot to the UI. An older active task can
    /// follow the terminal history cutoff, so keep scanning past the page.
    public func historyPage(limit: Int) async -> (records: [DownloadRecord], hasMore: Bool, recoveryError: Bool) {
        activate(); await restoration?.value
        var result: [DownloadRecord] = [], remaining = max(0, limit), hasMore = false
        for id in order.reversed() {
            guard let row = records[id], row.historyRemovalPending != true else { continue }
            if row.terminal {
                guard remaining > 0 else { hasMore = true; continue }
                remaining -= 1
            }
            result.append(row)
        }
        return (result, hasMore, recoveryError)
    }
    public func task(_ id: UUID) async -> DownloadRecord? {
        activate(); await restoration?.value
        guard let row = records[id], row.historyRemovalPending != true else { return nil }
        return row
    }

    public func add(source: URL, directory: URL, name: String? = nil) async throws -> UUID {
        try await action { owner in
            let safe = try DownloadRequestRules.validate(source: source, directory: directory, name: name)
            guard owner.records.count < 10_000 else { throw DropSpaceError.limit("Download history is full") }
            let id = UUID()
            let output = try DownloadOutput.reserve(directory.appendingPathComponent(safe), id: id)
            var record = DownloadRecord(id: id, source: source, destination: output.destination)
            record.reservedOutput = true; record.runID = 1
            do { try Task.checkCancellation(); try owner.store(record) }
            catch { try? output.clean(); throw error }
            owner.order.append(id); owner.start(id); owner.notify(); return id
        }
    }
    public func resume(_ id: UUID) async throws {
        try await action { owner in
            guard var record = owner.records[id], owner.running[id] == nil, [.paused, .failed].contains(record.phase) else { return }
            if try Self.didPublish(record) {
                record.phase = .completed; record.stage = .completed; record.error = nil; record.cleanupPending = true
                try owner.store(record)
                try? owner.finishCleanup(id)
                await owner.completion?(record.destination)
                return
            }
            record.phase = .queued; record.stage = .queued; record.error = nil
            record.runID = (record.runID ?? 0) &+ 1
            try owner.store(record); owner.start(id)
        }
    }
    public func pause(_ id: UUID) async throws { try await action { owner in try await owner.settle(id) } }
    private func settle(_ id: UUID) async throws {
        guard let task = running[id] else { return }
        task.cancel(); await task.value
        if var record = records[id], !record.terminal { record.phase = .paused; try store(record) }
    }
    public func cancel(_ id: UUID) async throws {
        try await action { owner in
            try await owner.settle(id)
            guard var record = owner.records[id], record.phase != .completed else { return }
            record.phase = .cancelled; record.error = nil; record.cleanupPending = true
            try owner.store(record); try owner.finishCleanup(id)
        }
    }
    public func removeHistory(_ id: UUID) async throws {
        try await action { owner in
            guard var record = owner.records[id], record.terminal else { return }
            await owner.running[id]?.value
            record.historyRemovalPending = true; record.cleanupPending = true
            try owner.store(record); try owner.finishCleanup(id)
        }
    }
    public func retryCleanup(_ id: UUID) async throws {
        try await action { owner in
            guard owner.running[id] == nil, owner.records[id]?.cleanupPending == true else { return }
            try owner.finishCleanup(id)
        }
    }
    public func shutdown() async {
        stopping = true; cleanupTimer?.cancel(); cleanupTimer = nil
        notification?.cancel(); notification = nil
        for listener in listeners.values { listener.finish() }; listeners.removeAll()
        let tasks = Array(running.values)
        for task in tasks { task.cancel() }
        for task in tasks { await task.value }
        await restoration?.value
    }
    private func action<T: Sendable>(_ operation: @Sendable (isolated DownloadManager) async throws -> T) async throws -> T {
        activate(); await restoration?.value
        let lease = try await actions.acquire()
        do {
            try Task.checkCancellation(); guard !stopping else { throw CancellationError() }
            let result = try await operation(self); await actions.release(lease); return result
        } catch { await actions.release(lease); throw error }
    }
    private func store(_ record: DownloadRecord) throws {
        var value = record
        value.updated = Date()
        try journal.save(value); records[value.id] = value; notify()
    }
    private func finishCleanup(_ id: UUID) throws {
        guard var record = records[id], record.terminal else { return }
        do {
            if record.reservedOutput == true { try DownloadOutput(id: id, destination: record.destination).clean() }
            try DownloadStaging.clean(legacyStaging(id))
            if record.historyRemovalPending == true {
                try journal.remove(id); records[id] = nil; order.removeAll { $0 == id }; notify()
            } else {
                record.cleanupPending = false; record.cleanupError = nil
                try store(record)
            }
        } catch {
            record.cleanupPending = true; record.cleanupError = Self.code(error)
            records[id] = record; try? journal.save(record); notify(); scheduleCleanup(); throw error
        }
    }
    private func scheduleCleanup() {
        guard !stopping, cleanupTimer == nil, records.values.contains(where: { $0.cleanupPending == true }) else { return }
        cleanupTimer = Task { [weak self] in
            do { try await Task.sleep(for: .seconds(30)) } catch { return }
            await self?.retryPendingCleanup()
        }
    }
    private func retryPendingCleanup() async {
        cleanupTimer = nil
        let ids = records.values.filter { $0.cleanupPending == true }.map(\.id)
        for id in ids { try? await retryCleanup(id) }; scheduleCleanup()
    }
    private static func code(_ error: any Error) -> String {
        if let value = error as? URLError { return "URL:\(value.code.rawValue)" }
        if let value = error as? POSIXError { return "POSIX:\(value.code.rawValue)" }
        if let value = error as? DownloadHTTPFailure { return "HTTP:\(value.status)" }
        return String(describing: type(of: error))
    }
    private func start(_ id: UUID) {
        guard running[id] == nil else { return }
        running[id] = Task { [weak self] in await self?.run(id) }
    }
    private func legacyStaging(_ id: UUID) -> URL { directory.appendingPathComponent(id.uuidString + ".part") }
    private func run(_ id: UUID) async {
        defer { running[id] = nil; metricSequence[id] = nil; checkpointed[id] = nil; scheduleCleanup(); notify() }
        metricSequence[id] = 0
        checkpointed[id] = .now
        guard let record = records[id] else { return }
        do {
            let output = DownloadOutput(id: id, destination: record.destination)
            let file = record.reservedOutput == true ? output.staging : legacyStaging(id)
            if record.reservedOutput == true { try output.validateWorkspace() }
            if try record.publication == nil || DownloadOutput.fingerprint(file) != record.publication {
                if record.publication != nil {
                    // A changed file cannot be resumed against its former validator.
                    try DownloadStaging.clean(file)
                    records[id]?.publication = nil
                }
                try await engine.download(source: record.source, staging: file, sha256: record.expectedSHA256, userFile: true,
                    metrics: { [weak self] metrics in await self?.progress(id, metrics: metrics) })
            }
            try Task.checkCancellation()
            guard var ready = records[id] else { return }
            ready.phase = .verifying; ready.stage = .publishing; ready.bytesPerSecond = 0; ready.activeConnections = 0
            let published = try publish(ready, file: file)
            // The no-overwrite rename has committed. Journal failures are cleanup
            // obligations and must never cause a second copy on retry.
            records[id] = published; notify()
            do { try journal.save(published); try finishCleanup(id) }
            catch { records[id]?.cleanupError = Self.code(error) }
            await completion?(published.destination)
        } catch {
            guard var failed = records[id], !failed.terminal else { return }
            failed.phase = Task.isCancelled ? .paused : .failed
            failed.error = Task.isCancelled ? nil : Self.code(error)
            failed.updated = Date()
            failed.bytesPerSecond = 0; failed.activeConnections = 0
            records[id] = failed
            do { try journal.save(failed) } catch { recoveryError = true }
        }
    }

    private func publish(_ record: DownloadRecord, file: URL) throws -> DownloadRecord {
        var ready = record
        var output = DownloadOutput(id: ready.id, destination: ready.destination)
        if ready.reservedOutput != true {
            // Beta 1 partials can reside on another volume. Leave the original
            // intact until the new checkpoint commits, then clean it as owned data.
            output = try DownloadOutput.reserve(ready.destination, id: ready.id)
            do {
                try FileManager.default.copyItem(at: file, to: output.staging)
                let copy = try FileHandle(forWritingTo: output.staging)
                try copy.synchronize(); try copy.close()
            } catch { try? output.clean(); throw error }
            ready.reservedOutput = true
        }
        guard let fingerprint = try DownloadOutput.fingerprint(output.staging) else { throw DropSpaceError.storage("Missing download output") }
        guard record.received == fingerprint.bytes else { throw DropSpaceError.invalid("Download length changed before publication") }
        ready.received = fingerprint.bytes; ready.total = fingerprint.bytes; ready.publication = fingerprint
        var collisions = 0
        while true {
            ready.destination = output.destination
            do { try store(ready) }
            catch {
                if records[record.id]?.reservedOutput != true { try? output.clean() }
                else if records[record.id]?.destination != output.destination { try? output.releaseName() }
                throw error
            }
            try Task.checkCancellation()
            if try output.publish(expected: fingerprint) { break }
            try output.releaseName()
            collisions += 1
            guard collisions < 100_000 else { throw DropSpaceError.storage("No available download filename") }
            output = try DownloadOutput.reserve(record.destination, id: record.id)
        }
        ready.phase = .completed; ready.stage = .completed; ready.error = nil; ready.cleanupPending = true; ready.updated = Date()
        return ready
    }
    private func progress(_ id: UUID, metrics: DownloadMetrics) {
        guard var record = records[id], let sequence = metricSequence[id], metrics.sequence > sequence else { return }
        metricSequence[id] = metrics.sequence
        if ![.queued, .waitingConnection, .probing, .connecting, .retryWaiting].contains(metrics.stage) {
            record.received = metrics.received; record.total = metrics.total
        }
        record.bytesPerSecond = metrics.bytesPerSecond; record.activeConnections = metrics.activeConnections
        record.updated = Date()
        record.stage = metrics.stage; record.attempt = metrics.attempt
        switch metrics.stage {
        case .checking, .queued: record.phase = .queued
        case .waitingConnection, .connecting, .probing: record.phase = .connecting
        case .transferring, .retryWaiting: record.phase = .downloading
        case .merging, .verifying, .publishing, .completed: record.phase = .verifying
        }
        records[id] = record; notify(progress: true)
        if metrics.stage == .transferring, let last = checkpointed[id], last.duration(to: .now) >= .seconds(3) {
            checkpointed[id] = .now
            do { try journal.save(record) } catch { recoveryError = true }
        }
    }
}

private extension DownloadRecord {
    var terminal: Bool { phase == .completed || phase == .cancelled }
}
