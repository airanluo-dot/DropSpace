import Foundation
import DropSpaceCore

private struct RangeRejected: Error {}

/// A transfer shares connection, bandwidth and transfer leases with every
/// component. Each validated interval writes directly to one private output.
struct ParallelHTTPDownload: Sendable {
    let engine: HTTPDownloader
    let budget: DownloadBudget
    let observation: DownloadObservation
    let userFile: Bool
    private enum Event: Sendable { case worker(Int), tick }
    private enum Probe: Sendable { case unavailable, consumed, accepted(String, Int64, URL) }

    func download(source: URL, files: DownloadFiles, expected: Int64?, maximum: Int64?, region: DownloadRegion?,
                  trusted: @escaping @Sendable (URL) -> Bool,
                  progress: @escaping @Sendable (Int64, Int64?) async -> Void) async throws -> Bool {
        let capacity = await budget.connections.capacity()
        let minimum: Int64 = userFile || capacity.automatic ? 1024 * 1024 : 2 * 1024 * 1024
        if (expected ?? maximum ?? .max) < 2 * minimum && !FileManager.default.fileExists(atPath: files.ranges.path) { return false }
        let probe = try await DownloadRetry.run(retrying: { attempt in await observation.stage(.retryWaiting, attempt: attempt) }) {
            try await self.probe(source, files: files, expected: expected, maximum: maximum, region: region,
                                 trusted: trusted, progress: progress)
        }
        guard case let .accepted(etag, length, endpoint) = probe else {
            if case .consumed = probe { return true }
            return false
        }
        if let expected, expected != length { throw DropSpaceError.invalid("Unexpected download size") }
        if let maximum, length > maximum { throw DropSpaceError.limit("Download size limit") }
        guard length >= 2 * minimum || FileManager.default.fileExists(atPath: files.ranges.path) else { return false }
        let file = try DownloadRangeFile.open(files, source: source, etag: etag, length: length, region: region)
        let initial = file.plan.written
        let intervals = try file.plan.resuming(connections: capacity.limit, minimum: initial > 0 ? 256 * 1024 : minimum)
        let ledger = DownloadRangeLedger(file: file, ranges: intervals, endpoint: endpoint)
        await observation.begin(bytes: initial, total: length)
        await progress(initial, length)
        let owner = UUID()
        do {
            try await schedule(ledger, source: source, owner: owner, etag: etag, length: length, initial: initial,
                               planned: capacity.limit, trusted: trusted, progress: progress)
            await budget.connections.setTarget(nil, for: owner)
            try Task.checkCancellation()
            guard await ledger.received == length else { throw DropSpaceError.invalid("Incomplete download") }
            try file.finish()
            await observation.bytes(length, total: length)
            await progress(length, length)
            return true
        } catch {
            // The task group has joined every writer and released every lease.
            await budget.connections.setTarget(nil, for: owner)
            let received = await ledger.received
            await observation.bytes(received, total: length); await progress(received, length)
            if await ledger.rejected {
                try? file.handle.close()
                try files.cleanRanges()
                try Task.checkCancellation()
                return false
            }
            // A cancelled parent cannot write an atomic receipt. Save the exact
            // holes in a short independent task and await it before returning.
            if received < length { try await Task { try await ledger.save() }.value }
            try? file.handle.close()
            throw error
        }
    }

    private func probe(_ source: URL, files: DownloadFiles, expected: Int64?, maximum: Int64?, region: DownloadRegion?,
                       trusted: @escaping @Sendable (URL) -> Bool,
                       progress: @escaping @Sendable (Int64, Int64?) async -> Void) async throws -> Probe {
        await observation.stage(.waitingConnection)
        let lease = try await budget.connections.acquire()
        await observation.connected(1); await observation.stage(.probing)
        do {
            let (body, response) = try await engine.request(source: source, offset: 0, etag: nil, end: 0, trusted: trusted)
            defer { body.task.cancel() }
            let result: Probe
            if response.statusCode == 200, let declared = response.value(forHTTPHeaderField: "Content-Length").flatMap(Int64.init),
               declared >= 0, try files.size(files.staging) == nil {
                // Servers can ignore Range. Reuse the whole response and its
                // lease instead of spending another GET before writing a byte.
                try await engine.saveBody(body, response: response, source: source, offset: 0, files: files, region: region,
                                          expected: expected, maximum: maximum, observation: observation, progress: progress)
                result = .consumed
            } else if response.statusCode == 206, !encoded(response),
                      let range = HTTPContentRange(response.value(forHTTPHeaderField: "Content-Range")),
                      range.from == 0, range.to == 0,
                      let tag = HTTPResumeMetadata.strongETag(response.value(forHTTPHeaderField: "ETag")),
                      response.value(forHTTPHeaderField: "Content-Length").map({ $0 == "1" }) ?? true {
                var count = 0
                for try await _ in body { count += 1; if count > 1 { break } }
                try await budget.bandwidth.consume(count)
                result = count == 1 ? .accepted(tag, range.length, response.url ?? source) : .unavailable
            } else {
                guard (200...299).contains(response.statusCode) || response.statusCode == 416 else { throw DownloadHTTPFailure(response) }
                result = .unavailable
            }
            await observation.connected(-1); await budget.connections.release(lease)
            return result
        } catch { await observation.connected(-1); await budget.connections.release(lease); throw error }
    }

    private func schedule(_ ledger: DownloadRangeLedger, source: URL, owner: UUID, etag: String, length: Int64,
                          initial: Int64, planned: Int, trusted: @escaping @Sendable (URL) -> Bool,
                          progress: @escaping @Sendable (Int64, Int64?) async -> Void) async throws {
        let start = ContinuousClock.now
        var controller = DownloadConcurrency(length: length, userFile: userFile)
        var previous = initial, originalLimit = planned
        try await withThrowingTaskGroup(of: Event.self) { group in
            var live = 0, tick = true
            defer { group.cancelAll() }
            while true {
                try Task.checkCancellation()
                if tick {
                    let elapsed = start.duration(to: .now).components
                    let milliseconds = Int(elapsed.seconds * 1000 + elapsed.attoseconds / 1_000_000_000_000_000)
                    let state = await ledger.snapshot()
                    let capacity = await budget.connections.capacity(owner)
                    let bandwidth = await budget.bandwidth.status()
                    let target = controller.update(time: milliseconds, bytes: state.bytes, canGrow: state.pending && state.bytes > previous,
                                                   workers: live, capacity: capacity, transfers: await budget.transfers.activeCount,
                                                   bandwidth: bandwidth, retries: state.retries, busyWait: state.busy)
                    await budget.connections.setTarget(target, for: owner)
                    if state.bytes > previous {
                        await observation.bytes(state.bytes, total: length); await progress(state.bytes, length)
                    }
                    previous = state.bytes
                    if capacity.limit > originalLimit && !bandwidth.throttled {
                        try await ledger.expand(to: capacity.limit); originalLimit = capacity.limit
                    } else if !state.pending && !bandwidth.throttled && live > 0 {
                        let workers = max(1, min(target, originalLimit))
                        let rate = Double(state.bytes - initial) * 1000 / Double(max(1, milliseconds)) / Double(workers)
                        await ledger.rebalance(spare: max(0, min(target - live, capacity.free)),
                                               peerRate: rate, nearEnd: length - state.bytes <= length / 100)
                    }
                    try await ledger.save(dueOnly: true)
                    tick = false
                    group.addTask { try await Task.sleep(for: .milliseconds(50)); return .tick }
                }
                while live < controller.target, let id = await ledger.claim() {
                    live += 1
                    group.addTask {
                        do {
                            try await DownloadRetry.run(retrying: { attempt in await observation.stage(.retryWaiting, attempt: attempt) },
                                                        backPressure: { status, delay in await ledger.retry(status: status, delay: delay) }) {
                                try await self.part(id, ledger: ledger, source: source, owner: owner, etag: etag, length: length, trusted: trusted)
                            }
                            try await ledger.complete(id)
                        } catch is RangeRejected { await ledger.reject(); throw RangeRejected() }
                        return .worker(id)
                    }
                }
                guard live > 0, let event = try await group.next() else { return }
                switch event {
                case .worker: live -= 1
                case .tick: tick = true
                }
            }
        }
    }

    private func part(_ id: Int, ledger: DownloadRangeLedger, source: URL, owner: UUID, etag: String, length: Int64,
                      trusted: @escaping @Sendable (URL) -> Bool) async throws {
        guard let interval = await ledger.interval(id) else { return }
        let lease = try await budget.connections.acquire(owner: owner)
        await observation.connected(1)
        do {
            let endpoint = await ledger.endpoint
            var response = try await engine.request(source: endpoint, offset: interval.from, etag: etag, end: interval.to, trusted: trusted)
            if endpoint != source && [401, 403, 404, 410].contains(response.1.statusCode) {
                response.0.task.cancel()
                await ledger.resetEndpoint(source)
                response = try await engine.request(source: source, offset: interval.from, etag: etag, end: interval.to, trusted: trusted)
            }
            let (body, http) = response
            defer { body.task.cancel() }
            if http.statusCode == 200 || http.statusCode == 416 { throw RangeRejected() }
            guard (200...299).contains(http.statusCode) else { throw DownloadHTTPFailure(http) }
            guard http.statusCode == 206, !encoded(http),
                  let range = HTTPContentRange(http.value(forHTTPHeaderField: "Content-Range")),
                  range.from == interval.from, range.to == interval.to, range.length == length,
                  http.value(forHTTPHeaderField: "ETag") == etag,
                  http.value(forHTTPHeaderField: "Content-Length").map({ Int64($0) == interval.length }) ?? true else { throw RangeRejected() }
            var buffer = Data(); buffer.reserveCapacity(131072)
            var remaining = interval.length
            await ledger.reading(id, task: body.task)
            do {
                for try await byte in body {
                    buffer.append(byte)
                    guard Int64(buffer.count) <= remaining else { throw RangeRejected() }
                    if buffer.count >= 131072 {
                        try Task.checkCancellation()
                        await ledger.reading(id, task: nil)
                        try await budget.bandwidth.consume(buffer.count)
                        try await ledger.write(id, bytes: buffer)
                        remaining -= Int64(buffer.count); buffer.removeAll(keepingCapacity: true)
                        if await ledger.replacing(id) { break }
                        await ledger.reading(id, task: body.task)
                    }
                }
            } catch {
                try Task.checkCancellation()
                if await !ledger.replacing(id) { throw error }
            }
            await ledger.reading(id, task: nil)
            if !buffer.isEmpty {
                try Task.checkCancellation()
                try await budget.bandwidth.consume(buffer.count)
                try await ledger.write(id, bytes: buffer); remaining -= Int64(buffer.count)
            }
            if remaining > 0, await !ledger.replacing(id) { throw URLError(.networkConnectionLost) }
            await observation.connected(-1); await budget.connections.release(lease)
        } catch {
            await ledger.reading(id, task: nil)
            await observation.connected(-1); await budget.connections.release(lease); throw error
        }
    }

    private func encoded(_ response: HTTPURLResponse) -> Bool {
        response.value(forHTTPHeaderField: "Content-Encoding").map { $0.lowercased() != "identity" } ?? false
    }
}
