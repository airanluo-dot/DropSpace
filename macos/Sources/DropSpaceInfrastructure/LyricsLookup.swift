import Foundation
import DropSpaceCore

public struct LyricsLookupResult: Sendable {
    public var document: LyricsDocument
    public var completedProviders: Int
    public var failures: [String]
    public var cacheWarning: String?
    public var ambiguitySources: [LyricsProvider] = []
    public var usingCacheFallback = false
}
struct LyricsProviderReply: Sendable {
    var document: LyricsDocument?
    var failure: String?
    var accessUnavailable = false
}

/// A presentation timeout retires the waiter, never the actual provider slot.
/// The coordinator retains this owner until the underlying invocation exits.
private actor LyricsProviderCall {
    private var worker: Task<Void, Never>?
    private var timer: Task<Void, Never>?
    private var resolved: LyricsProviderReply?
    private var waiter: CheckedContinuation<LyricsProviderReply, Never>?
    func start(source: any LyricsSource, identifier: (any LyricsLanguageIdentifying)?, query: LyricsQuery, gate: DownloadPermitPool, deadline: ContinuousClock.Instant,
               progress: @escaping @Sendable (LyricsDocument) async -> Void, retired: @escaping @Sendable () async -> Void) {
        worker = Task {
            let reply: LyricsProviderReply
            do {
                let permit = try await gate.acquire()
                do {
                    try Task.checkCancellation()
                    let result = try await source.query(query, progress: .init(identifier: identifier, report: progress))
                    try Task.checkCancellation()
                    reply = .init(document: LyricsSelection.validate(result, query: query))
                } catch {
                    if let qq = source as? QQMusicLyricsProvider, await qq.anonymousRefusal(error) {
                        reply = .init(accessUnavailable: true)
                    } else { reply = .init(failure: error.localizedDescription) }
                }
                await gate.release(permit)
            } catch { reply = .init(failure: error.localizedDescription) }
            finish(reply, cancelWorker: false)
            await retired()
        }
        timer = Task {
            do { try await Task.sleep(until: deadline, clock: .continuous); finish(.init(failure: "Lyrics provider deadline exceeded"), cancelWorker: true) }
            catch { }
        }
    }
    func value() async -> LyricsProviderReply {
        if let resolved { return resolved }
        return await withCheckedContinuation { waiter = $0 }
    }
    func cancel() { finish(.init(failure: "Lyrics lookup cancelled"), cancelWorker: true) }
    func drain() async { cancel(); await worker?.value }
    private func finish(_ reply: LyricsProviderReply, cancelWorker: Bool) {
        if cancelWorker { worker?.cancel() }
        guard resolved == nil else { return }
        resolved = reply; timer?.cancel(); timer = nil
        waiter?.resume(returning: reply); waiter = nil
    }
}

public actor LyricsLookup {
    private let sources: [LyricsProvider: any LyricsSource]
    private let identifier: (any LyricsLanguageIdentifying)?
    public nonisolated let cache: LyricsCache
    private var gates: [LyricsProvider: DownloadPermitPool] = [:]
    private var invocations: [UUID: LyricsProviderCall] = [:]
    private let transport: LyricsHTTP?
    public init(sources: [LyricsProvider: any LyricsSource], cache: LyricsCache, identifier: (any LyricsLanguageIdentifying)? = nil,
                transport: LyricsHTTP? = nil) {
        self.sources = sources; self.cache = cache; self.identifier = identifier; self.transport = transport
    }
    private static func revision(_ provider: LyricsProvider) -> Int {
        switch provider {
        case .netEase, .qqMusic: 4
        case .kugou, .lrclib: 2
        case .amll: 1
        case .localLrc: 0
        }
    }

    public func query(_ requested: LyricsQuery, settings: LyricsSettings, refresh: Bool = false,
                      providerAdmissionDelay: Duration = .zero, preview: @escaping @Sendable (LyricsDocument) async -> Void = { _ in }) async throws -> LyricsLookupResult {
        try Task.checkCancellation()
        var query = requested; query.bypassProviderResponseCache = refresh
        let primary: LyricsProvider = settings.localOnly ? .localLrc : settings.provider
        let backup = primary != .localLrc && settings.backupProvider != primary && settings.backupProvider != .localLrc ? settings.backupProvider : nil
        let empty = LyricsDocument(lines: [], provider: primary)
        guard settings.enabled, !query.title.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return .init(document: empty, completedProviders: 0, failures: []) }
        guard query.duration.isFinite, query.duration < Double(Int64.max / 1000) else { throw DropSpaceError.invalid("Invalid recording duration") }
        var allowed: [LyricsProvider] = []
        if primary != .localLrc {
            if let backup { allowed.append(backup) }
            if settings.searchRemainingProviders { allowed += LyricsSelection.online.filter { $0 != primary && !allowed.contains($0) } }
            if refresh, let transport {
                for source in [primary] + allowed { await transport.retryTransientFailures(source) }
            }
        }
        let local = LocalLyricsProvider(directory: URL(fileURLWithPath: settings.localLrcDirectory, isDirectory: true))
        if primary == .localLrc && settings.localLrcDirectory.isEmpty { return .init(document: empty, completedProviders: 1, failures: []) }

        var warning: String?, fallback: LyricsDocument?, legacyIdentity: String?
        let generation = await cache.generation, key = try Self.key(query, primary: primary, backup: backup, remaining: settings.searchRemainingProviders)
        if primary != .localLrc {
            do {
                var stored = try await cache.readDocument(identity: key)
                let legacy = stored == nil
                if legacy {
                    let old = try Self.key(query, primary: primary, backup: backup, remaining: settings.searchRemainingProviders, legacy: true)
                    stored = try await cache.readDocument(identity: old)
                    if stored != nil { legacyIdentity = old }
                }
                if let stored, stored.provider == primary || allowed.contains(stored.provider), let match = stored.match {
                    let plain = legacy && stored.provider == .lrclib && !stored.hasSynchronizedTiming && LyricsSelection.hasAllEvidence(query, match)
                    let current = stored.providerDataRevision >= Self.revision(stored.provider)
                    if (plain || current) && !(legacy && LyricsMatcher.needsRecordingComparison(query, match)) {
                        let value = try await LyricsSourceProgress(identifier: identifier).prepare(
                            LyricsSelection.validate(stored, query: query), query: query, publish: false)
                        if LyricsSelection.usable(value) {
                            fallback = value
                            if !refresh, !legacy, value.sourceSearchIncomplete != true, value.timingRevision == LyricsParser.timingRevision,
                               value.hasSynchronizedTiming || value.bodyQuality == .confirmedInstrumental || allowed.isEmpty {
                                return .init(document: value, completedProviders: 0, failures: [])
                            }
                            if !refresh, !plain, allowed.isEmpty || LyricsSelection.hasAllEvidence(query, match) { await preview(value) }
                        }
                    }
                }
            } catch is CancellationError { throw CancellationError() }
            catch { warning = error.localizedDescription }
            // A provisional duration should not trigger a duplicate network
            // search. Cache reads, manual refresh and local folders stay instant.
            if !refresh && providerAdmissionDelay > .zero { try await Task.sleep(for: providerAdmissionDelay) }
        }
        try Task.checkCancellation()
        let result = try await collect(query, primary: primary, backup: backup, allowed: allowed, fallback: fallback,
                                       primarySource: primary == .localLrc ? local : sources[primary],
                                       deadline: .now.advanced(by: .seconds(24)), preview: preview)
        try Task.checkCancellation()
        var document = result.document
        if LyricsSelection.usable(document), !result.usingFallback, primary != .localLrc {
            document.providerDataRevision = Self.revision(document.provider)
            if let match = document.match {
                document.sourceSearchIncomplete = !result.failures.isEmpty && LyricsSelection.needsMoreSources(query, document) &&
                    (!document.hasSynchronizedTiming || LyricsMatcher.needsRecordingComparison(query, match) ||
                     query.duration > 0 && LyricsMatcher.durationError(query, match.duration) > 2)
            }
            // Preserve verified originals even when another provider lacked a translation.
            do { try await cache.writeDocument(identity: key, document: document, generation: generation, retiring: legacyIdentity) }
            catch { warning = error.localizedDescription }
        } else if !LyricsSelection.usable(document), document.bodyQuality != .ambiguous, !result.failures.isEmpty || result.completedProviders == 0 {
            document.bodyQuality = .requestFailed
        }
        return .init(document: document, completedProviders: result.completedProviders, failures: result.failures,
                     cacheWarning: warning, ambiguitySources: result.ambiguitySources, usingCacheFallback: result.usingFallback)
    }
    private func collect(_ query: LyricsQuery, primary: LyricsProvider, backup: LyricsProvider?, allowed: [LyricsProvider],
                         fallback: LyricsDocument?, primarySource: (any LyricsSource)?, deadline: ContinuousClock.Instant,
                         preview: @escaping @Sendable (LyricsDocument) async -> Void) async throws -> LyricsSearchSnapshot {
        let updates = AsyncStream<Void>.makeStream(bufferingPolicy: .bufferingNewest(1))
        let cancelled = LyricsSearchCancellation()
        let search = LyricsSearchSession(query: query, primary: primary, backup: backup, hasOtherSources: !allowed.isEmpty,
                                         cancelled: cancelled, signal: updates.continuation, preview: preview)
        return try await withTaskCancellationHandler {
            var work: [LyricsProvider: Task<Void, Never>] = [:], timers: [Task<Void, Never>] = []
            var remaining = allowed, supplemental = false
            var qualityDeadline: ContinuousClock.Instant?, hedgeDeadline: ContinuousClock.Instant?
            func wake(at instant: ContinuousClock.Instant) {
                timers.append(Task { do { try await Task.sleep(until: instant, clock: .continuous); updates.continuation.yield(()) } catch {} })
            }
            func admit(_ kind: LyricsProvider, source: (any LyricsSource)?) {
                work[kind] = Task {
                    do {
                        let reply = try await self.invoke(kind, source: source, query: query, deadline: deadline) { await search.report($0) }
                        await search.finished(kind, reply: reply)
                    } catch { await search.finished(kind, reply: .init(failure: error.localizedDescription)) }
                }
            }
            admit(primary, source: primarySource); wake(at: deadline)
            defer { work.values.forEach { $0.cancel() }; timers.forEach { $0.cancel() }; updates.continuation.finish() }
            var iterator = updates.stream.makeAsyncIterator()
            while true {
                try Task.checkCancellation()
                let state = await search.snapshot()
                if ContinuousClock.now >= deadline { return await search.close(fallback: fallback) }
                if !supplemental, state.reported.contains(primary) || state.completed.contains(primary) {
                    supplemental = true
                    if !state.sufficient.contains(primary) {
                        if let backup {
                            remaining.removeAll { $0 == backup }; admit(backup, source: sources[backup])
                            hedgeDeadline = .now.advanced(by: .milliseconds(150)); wake(at: hedgeDeadline!)
                        } else { for kind in remaining { admit(kind, source: sources[kind]) }; remaining = [] }
                    } else { remaining = [] }
                }
                if supplemental, let backup, !remaining.isEmpty,
                   state.reported.contains(backup) || state.completed.contains(backup) || hedgeDeadline.map({ ContinuousClock.now >= $0 }) == true {
                    if !state.sufficient.contains(backup) { for kind in remaining { admit(kind, source: sources[kind]) } }
                    remaining = []
                }
                // The primary and an admitted backup each own their full deadline.
                // Only lower sources share the short window after a complete match.
                let extra = Set(work.keys.filter { $0 != primary && $0 != backup })
                let pending = extra.subtracting(state.completed)
                if !pending.isEmpty {
                    let backupReady = backup.map { state.completed.contains($0) && state.sufficient.contains($0) } == true
                    if backupReady || qualityDeadline.map({ ContinuousClock.now >= $0 }) == true {
                        await search.retire(pending)
                        for kind in pending { work.removeValue(forKey: kind)?.cancel() }
                    } else if qualityDeadline == nil,
                              let ready = LyricsSelection.online.firstIndex(where: { extra.contains($0) && state.completed.contains($0) && state.sufficient.contains($0) }),
                              !LyricsSelection.online.prefix(ready).contains(where: pending.contains) {
                        qualityDeadline = .now.advanced(by: .milliseconds(300)); wake(at: qualityDeadline!)
                    }
                }
                if Set(work.keys).isSubset(of: state.completed), remaining.isEmpty { return await search.close(fallback: fallback) }
                guard await iterator.next() != nil else { try Task.checkCancellation(); return await search.close(fallback: fallback) }
            }
        } onCancel: { cancelled.cancel(); updates.continuation.yield(()) }
    }
    private func invoke(_ kind: LyricsProvider, source: (any LyricsSource)?, query: LyricsQuery, deadline: ContinuousClock.Instant, progress: @escaping @Sendable (LyricsDocument) async -> Void) async throws -> LyricsProviderReply {
        try Task.checkCancellation()
        guard let source else { return .init(failure: "Lyrics source registration is unavailable") }
        let call = LyricsProviderCall(), id = UUID()
        let gate = gates[kind] ?? DownloadPermitPool(limit: 2); gates[kind] = gate; invocations[id] = call
        await call.start(source: source, identifier: identifier, query: query, gate: gate, deadline: min(deadline, .now.advanced(by: .seconds(8))), progress: progress) { await self.retired(id) }
        let reply = await withTaskCancellationHandler { await call.value() } onCancel: { Task { await call.cancel() } }
        try Task.checkCancellation(); return reply
    }
    private func retired(_ id: UUID) { invocations.removeValue(forKey: id) }
    public func clearCache() async throws {
        try await cache.clear()
        for source in sources.values { await source.clearResponseCache() }
    }
    public func stop() async {
        let owned = Array(invocations.values)
        for call in owned { await call.cancel() }
        for call in owned { await call.drain() }
    }
    private static func key(_ query: LyricsQuery, primary: LyricsProvider, backup: LyricsProvider?, remaining: Bool, legacy: Bool = false) throws -> String {
        struct Identity: Encodable { var version: String; var matcher: String; var title: String; var artist: String; var albumArtist: String; var album: String; var duration: Double; var trackIdentity: String; var target: String; var primary: LyricsProvider; var backup: LyricsProvider?; var remaining: Bool }
        let encoder = JSONEncoder(); encoder.outputFormatting = [.sortedKeys]
        return String(decoding: try encoder.encode(Identity(
            version: legacy ? "mac-source-v2-progressive-quality1" : "mac-source-v3-recording-timing",
            matcher: legacy ? "recording-identity-v5-featured-performers" : LyricsMatcher.version,
            title: query.title, artist: query.artist, albumArtist: query.albumArtist, album: query.album, duration: query.duration, trackIdentity: query.trackIdentity, target: LyricsSelection.target(query.preferredTranslationLanguage), primary: primary, backup: backup, remaining: remaining)), as: UTF8.self)
    }
}
