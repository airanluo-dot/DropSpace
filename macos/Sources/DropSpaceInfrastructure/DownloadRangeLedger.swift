import Foundation
import DropSpaceCore

/// One exclusive writer per interval. Replacement work becomes eligible only
/// after the old reader has flushed its buffered bytes and released its lease.
actor DownloadRangeLedger {
    private struct Slice {
        var next: Int64
        let end: Int64
        var replacement: Bool
        var reader: URLSessionTask?
        var sample = ContinuousClock.now
        var sampleOffset: Int64
        var slots = 0
        var expanding = false
        init(_ range: HTTPByteRange, replacement: Bool = false) {
            next = range.from; sampleOffset = range.from; end = range.to; self.replacement = replacement
        }
        var remaining: Int64 { end - next + 1 }
        var span: HTTPByteRange { .init(from: next, to: end) }
    }
    private let file: DownloadRangeFile
    private var slices: [Int: Slice] = [:]
    private var pending: [Int] = []
    private var nextID = 0
    private var retries = 0, busyWait = 0
    private var lastCheckpoint = ContinuousClock.now
    private var savedBytes: Int64
    private(set) var received: Int64
    private(set) var rejected = false
    private(set) var endpoint: URL

    init(file: DownloadRangeFile, ranges: [HTTPByteRange], endpoint: URL) {
        self.file = file; self.endpoint = endpoint
        received = file.plan.written; savedBytes = received
        for range in ranges {
            slices[nextID] = Slice(range); pending.append(nextID); nextID += 1
        }
    }
    func resetEndpoint(_ source: URL) { endpoint = source }
    func claim() -> Int? { pending.isEmpty ? nil : pending.removeFirst() }
    func interval(_ id: Int) -> HTTPByteRange? { slices[id].flatMap { $0.remaining > 0 ? $0.span : nil } }
    func reject() { rejected = true }
    func retry(status: Int?, delay: TimeInterval) {
        retries += 1
        if status == 429 || status == 503 { busyWait = max(3000, busyWait, Int(delay * 1000)) }
    }
    func snapshot() -> (bytes: Int64, pending: Bool, retries: Int, busy: Int) {
        defer { retries = 0; busyWait = 0 }
        return (received, !pending.isEmpty, retries, busyWait)
    }
    func reading(_ id: Int, task: URLSessionTask?) {
        guard var slice = slices[id] else { return }
        slice.reader = task; slice.sample = .now; slice.sampleOffset = slice.next
        slices[id] = slice
        if slice.expanding { task?.cancel() }
    }
    func replacing(_ id: Int) -> Bool { (slices[id]?.slots ?? 0) > 0 }
    func write(_ id: Int, bytes: Data) throws {
        guard var slice = slices[id], Int64(bytes.count) <= slice.remaining else { throw DropSpaceError.invalid("Unexpected range size") }
        try file.write(bytes, at: slice.next)
        slice.next += Int64(bytes.count); received += Int64(bytes.count)
        slices[id] = slice
    }
    func complete(_ id: Int) throws {
        guard let slice = slices[id] else { return }
        guard slice.remaining > 0 else { slices[id] = nil; return }
        guard slice.slots > 0 else { throw URLError(.networkConnectionLost) }
        try redistribute(id, slots: slice.slots, replacement: !slice.expanding)
    }
    private func redistribute(_ id: Int, slots: Int, replacement: Bool) throws {
        guard let slice = slices.removeValue(forKey: id), slice.remaining > 0 else { return }
        let count = min(slots, DownloadRangePlan.maximumSlices - slices.count)
        for range in try DownloadRangePlan.divide(slice.span, slots: count) {
            slices[nextID] = Slice(range, replacement: replacement)
            pending.append(nextID); nextID += 1
        }
    }
    /// The user raised the limit or switched from a low manual ceiling.
    func expand(to limit: Int) throws {
        let current = slices.count
        guard current > 0, current < limit else { return }
        let slots = max(2, (limit + current - 1) / current)
        let queued = pending; pending.removeAll(keepingCapacity: true)
        let active = Set(slices.keys).subtracting(queued)
        for id in queued {
            guard let slice = slices[id] else { continue }
            let count = min(slots, max(1, Int(slice.remaining / (512 * 1024))))
            try redistribute(id, slots: count, replacement: slice.replacement)
        }
        for id in active {
            guard var slice = slices[id], !slice.replacement, slice.slots == 0 else { continue }
            let count = min(slots, Int(slice.remaining / (512 * 1024)))
            guard count > 1 else { continue }
            slice.expanding = true; slice.slots = count; slices[id] = slice; slice.reader?.cancel()
        }
    }
    /// Only retire live network reads. Disk writes, budget waits and sleeping
    /// retries have no reader registered. Each slow interval is taken over once.
    func rebalance(spare: Int, peerRate: Double, nearEnd: Bool) {
        guard pending.isEmpty, spare > 0 || nearEnd else { return }
        let now = ContinuousClock.now
        var slow: [Int] = []
        for id in Array(slices.keys) {
            guard var slice = slices[id], !slice.replacement, slice.reader != nil, slice.slots == 0, slice.remaining > 0 else { continue }
            let elapsed = slice.sample.duration(to: now).components
            let seconds = Double(elapsed.seconds) + Double(elapsed.attoseconds) / 1e18
            let threshold = Double(slice.remaining) < peerRate / 4 ? 0.15 : 0.35
            guard seconds >= threshold else { continue }
            let rate = Double(slice.next - slice.sampleOffset) / seconds
            slice.sample = now; slice.sampleOffset = slice.next; slices[id] = slice
            if rate < peerRate / 3 && Double(slice.remaining) > rate * 0.5 ||
                spare > 0 && (rate == 0 || (slice.remaining >= 2 * DownloadRangePlan.minimumTail && Double(slice.remaining) > rate)) {
                slow.append(id)
                if slow.count >= max(1, spare) { break }
            }
        }
        var free = spare
        for (index, id) in slow.enumerated() {
            guard var slice = slices[id] else { continue }
            let count = slow.count - index
            let share = (free + count - 1) / count + 1
            slice.slots = max(1, min(32, share, Int(slice.remaining / DownloadRangePlan.minimumTail)))
            free -= slice.slots - 1; slices[id] = slice; slice.reader?.cancel()
        }
    }
    func save(dueOnly: Bool = false) throws {
        if dueOnly && (received == savedBytes || lastCheckpoint.duration(to: .now) < .seconds(3)) { return }
        try file.save(slices.values.compactMap { $0.remaining > 0 ? $0.span : nil })
        lastCheckpoint = .now; savedBytes = received
    }
}
