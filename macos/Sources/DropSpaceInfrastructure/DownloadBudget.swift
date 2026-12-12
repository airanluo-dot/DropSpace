import Foundation
import DropSpaceCore

/// Admit the oldest eligible waiter. A rate-limited transfer cannot block
/// another owner. Lowering a ceiling never interrupts a request already writing.
public actor DownloadPermitPool {
    private struct Waiter {
        let id: UUID, owner: UUID?
        let continuation: CheckedContinuation<UUID, any Error>
    }
    struct Capacity: Sendable {
        let automatic: Bool, limit: Int, free: Int, current: Int
    }
    private var limit: Int
    private var automatic = false
    private var active = Set<UUID>()
    private var owners: [UUID: UUID] = [:]
    private var counts: [UUID: Int] = [:]
    private var targets: [UUID: Int] = [:]
    private var waiting: [Waiter] = []
    public init(limit: Int) { self.limit = max(1,limit) }
    public var activeCount: Int { active.count }
    public var configuredLimit: Int { limit }
    public func setLimit(_ value: Int, automatic: Bool = false) throws {
        guard (1...256).contains(value) else { throw DropSpaceError.invalid("Connection budget") }
        self.automatic = automatic; limit = automatic ? 256 : value; admit()
    }
    func capacity(_ owner: UUID? = nil) -> Capacity {
        .init(automatic: automatic, limit: limit, free: max(0, limit - active.count), current: owner.flatMap { counts[$0] } ?? 0)
    }
    func setTarget(_ target: Int?, for owner: UUID) {
        targets[owner] = target; admit()
    }
    private func eligible(_ owner: UUID?) -> Bool {
        guard automatic, let owner, let target = targets[owner] else { return true }
        return counts[owner, default: 0] < target
    }
    private func reserve(_ id: UUID, owner: UUID?) {
        active.insert(id)
        if let owner { owners[id] = owner; counts[owner, default: 0] += 1 }
    }
    public func acquire(deadline: ContinuousClock.Instant? = nil, owner: UUID? = nil) async throws -> UUID {
        try Task.checkCancellation(); let id = UUID()
        if let deadline, ContinuousClock.now >= deadline { throw URLError(.timedOut) }
        if active.count < limit && eligible(owner) { reserve(id, owner: owner); return id }
        let expiry = deadline.map { deadline in Task {
            do { try await Task.sleep(until: deadline, clock: .continuous); cancel(id, timedOut: true) } catch {}
        } }
        defer { expiry?.cancel() }
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                waiting.append(.init(id: id, owner: owner, continuation: continuation))
            }
        } onCancel: { Task { await self.cancel(id) } }
    }
    public func release(_ id: UUID) {
        active.remove(id)
        if let owner = owners.removeValue(forKey: id) {
            counts[owner, default: 1] -= 1
            if counts[owner] == 0 { counts[owner] = nil }
        }
        admit()
    }
    private func cancel(_ id: UUID, timedOut: Bool = false) {
        guard let index = waiting.firstIndex(where: { $0.id == id }) else { return }
        let continuation = waiting.remove(at: index).continuation
        if timedOut { continuation.resume(throwing: URLError(.timedOut)) }
        else { continuation.resume(throwing: CancellationError()) }
    }
    private func admit() {
        while active.count < limit, let index = waiting.firstIndex(where: { eligible($0.owner) }) {
            let waiter = waiting.remove(at: index)
            reserve(waiter.id, owner: waiter.owner); waiter.continuation.resume(returning: waiter.id)
        }
    }
}

/// A single FIFO token bucket shared by user files, models, updates and modules.
/// Only the head of the queue schedules a wakeup, even at 256 connections.
public actor DownloadBandwidth {
    private struct Waiter {
        let id: UUID
        var remaining: Int
        let continuation: CheckedContinuation<Void, any Error>
    }
    private var rate: Int64 = 0
    private var tokens: Double = 1
    private var updated = ContinuousClock.now
    private var lastWait: ContinuousClock.Instant?
    private var waiting: [Waiter] = []
    private var timer: Task<Void, Never>?
    public init() {}
    private var capacity: Double { max(1, Double(rate) / 10) }
    func status() -> (rate: Int64, throttled: Bool) {
        (rate, lastWait.map { $0.duration(to: .now) < .seconds(1) } ?? false)
    }
    public func setLimit(_ value: Int64) throws {
        guard (0...1_073_741_824).contains(value) else { throw DropSpaceError.invalid("Bandwidth limit") }
        guard value != rate else { return }
        rate = value; tokens = capacity; updated = .now; lastWait = nil; grant()
    }
    public func consume(_ count: Int) async throws {
        guard count >= 0 else { throw DropSpaceError.invalid("Negative bandwidth request") }
        try Task.checkCancellation()
        guard rate > 0, count > 0 else { return }
        let id = UUID()
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                waiting.append(.init(id: id, remaining: count, continuation: continuation))
                if waiting.count == 1 { grant() }
            }
        } onCancel: { Task { await self.cancel(id) } }
    }
    private func cancel(_ id: UUID) {
        guard let index = waiting.firstIndex(where: { $0.id == id }) else { return }
        waiting.remove(at: index).continuation.resume(throwing: CancellationError())
        if index == 0 { grant() }
    }
    private func grant() {
        timer?.cancel(); timer = nil
        let now = ContinuousClock.now, elapsed = updated.duration(to: now).components
        let seconds = Double(elapsed.seconds) + Double(elapsed.attoseconds) / 1e18
        tokens = min(capacity, tokens + seconds * Double(rate)); updated = now
        while !waiting.isEmpty {
            if rate > 0 {
                let granted = min(waiting[0].remaining, Int(tokens))
                waiting[0].remaining -= granted; tokens -= Double(granted)
                if waiting[0].remaining > 0 {
                    lastWait = now
                    let target = min(Double(waiting[0].remaining), max(1, capacity * 0.8))
                    let delay = max(0.001, (target - tokens) / Double(rate))
                    timer = Task { [weak self] in
                        do { try await Task.sleep(for: .seconds(delay)) } catch { return }
                        await self?.grant()
                    }
                    return
                }
            }
            waiting.removeFirst().continuation.resume()
        }
    }
}

public final class DownloadBudget: Sendable {
    public let transfers = DownloadPermitPool(limit:2)
    public let connections = DownloadPermitPool(limit:64)
    public let bandwidth = DownloadBandwidth()
    public init() {}
    public func configure(_ settings: AppSettings) async throws {
        let value = try settings.validated()
        try await transfers.setLimit(value.maxConcurrentDownloads)
        try await connections.setLimit(value.maxDownloadConnections, automatic: value.automaticDownloadConnections)
        try await bandwidth.setLimit(value.downloadSpeedLimitBytesPerSecond)
    }
}
