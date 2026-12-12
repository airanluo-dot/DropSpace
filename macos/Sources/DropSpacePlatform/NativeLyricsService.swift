import Foundation
import Observation
import DropSpaceCore
import DropSpaceInfrastructure

@MainActor @Observable public final class NativeLyricsService {
    public enum Status: String { case disabled, loading, found, notFound, failed, ambiguous }
    public private(set) var document = LyricsDocument(lines: [], provider: .localLrc)
    public private(set) var status: Status = .disabled
    public private(set) var failures: [String] = []
    public private(set) var cacheWarning: String?
    public private(set) var cacheMigrationFailed = false
    public private(set) var cacheBytes: Int64 = 0
    public private(set) var searching = false
    public enum TranslationState: String, Sendable {
        case ready, translating, completed, unavailable, resourcesUnavailable
        init(_ result: PlainHyTranslationResult) {
            switch result.outcome {
            case .translated: self = .completed
            case .noUsefulTranslation: self = .ready
            case .failed:
                switch result.workerFailure {
                case .memoryPressure, .unavailableMemory, .residentLimit: self = .resourcesUnavailable
                case .modelNotReady: self = .ready
                default: self = result.reason == "inference-circuit-paused" ? .ready : .unavailable
                }
            }
        }
    }
    public private(set) var translationState = TranslationState.ready
    public var translating: Bool { translationState == .translating }
    public private(set) var missingTranslation = false
    public private(set) var translationFailure: String?
    public private(set) var translationBackend: String?
    public private(set) var translationFromCache = false
    public private(set) var usedCPUFallback = false
    public private(set) var translationPaused = false
    public private(set) var canRetryGPU = false
    public private(set) var executionStatus = PlainHyRuntimeStatus()
    public private(set) var preferenceGeneration: UInt64 = 0
    public private(set) var ambiguitySources: [LyricsProvider] = []
    public private(set) var usingCacheFallback = false
    public private(set) var clearingCache = false
    public private(set) var qqStatus: QQMusicSessionStatus?
    public private(set) var qqChecking = false
    public private(set) var qqNoticeKey: String?
    public let qqSession: QQMusicSession
    private let qqProvider: QQMusicLyricsProvider
    private let lookup: LyricsLookup
    private let languageIdentifier: FastTextLanguageIdentifier
    private let translationWorker: PlainHyTranslationWorker
    private let translator: PlainHyLyricsTranslator
    private var translationWork: Task<Void, Never>?
    private var translationRevision = 0
    private var translationSource: LyricsDocument?
    private var playback = MediaSnapshot()
    private var lastQuery: LyricsQuery?
    private var lastSettings: LyricsSettings?
    private var work: Task<Void, Never>?
    private var cacheWork: Task<Void, Never>?
    private var cacheRevision = 0
    private var generation = 0
    private var sourceFinal = false
    private var suspended = false
    private var resetCircuitPending = false
    private var resetBackendPending = false
    public init(budget: DownloadBudget, dataDirectory: URL, models: AIModelStore?) {
        let namespace = ProcessInfo.processInfo.environment["DROPSPACE_DATA_DIRECTORY"].map {
            ".validation." + Digests.sha256(Data($0.utf8)).prefix(16)
        } ?? ""
        qqSession = QQMusicSession(storage: QQMusicKeychainStorage(keychain:
            KeychainStore(service: "io.github.airanluo-dot.DropSpace.QQMusic" + namespace)))
        let http = LyricsHTTP(budget: budget)
        languageIdentifier = FastTextLanguageIdentifier(executable: Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/language-worker"),
            model: Bundle.main.bundleURL.appendingPathComponent("Contents/Resources/LanguageModels/lid.176.bin"))
        let cache = LyricsCache(directory: dataDirectory.appendingPathComponent("LyricsCache", isDirectory: true))
        qqProvider = QQMusicLyricsProvider(http: http, session: qqSession)
        lookup = LyricsLookup(sources: [.netEase: NetEaseLyricsProvider(http: http), .qqMusic: qqProvider, .kugou: KugouLyricsProvider(http: http),
                  .lrclib: LRCLibLyricsProvider(http: http), .amll: AMLLLyricsProvider(http: http)], cache: cache, identifier: languageIdentifier, transport: http)
        translationWorker = PlainHyTranslationWorker(executable: Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/plain-lyrics-worker"), models: models)
        translator = PlainHyLyricsTranslator(cache: cache, worker: translationWorker)
    }
    public func configure(snapshot: MediaSnapshot, settings: LyricsSettings, target: LyricsTarget, refresh: Bool = false, resetExecution: Bool = false) {
        guard !suspended else { return }
        #if DEBUG && DROPSPACE_WINDOW_REVIEW
        var settings = settings
        if snapshot.sourceID == "com.dropspace.local-preview" {
            settings.localOnly = true
            settings.aiTranslationEnabled = false
        }
        #endif
        if resetExecution || lastSettings.map({
            $0.enabled != settings.enabled || $0.aiTranslationEnabled != settings.aiTranslationEnabled ||
            $0.aiModelID != settings.aiModelID || $0.gpuAccelerationEnabled != settings.gpuAccelerationEnabled ||
            $0.gpuBackend != settings.gpuBackend
        }) == true {
            resetCircuitPending = true; resetBackendPending = true
            preferenceGeneration &+= 1; executionStatus = .init(); canRetryGPU = false
        }
        // Distributed announcements are local display data. An explicit
        // refresh or reconnect must not turn them into a provider request.
        let snapshot = snapshot.connectedSession
        playback = snapshot
        var query = LyricsQuery(title: snapshot.title, artist: snapshot.artist, album: snapshot.album, duration: snapshot.duration, trackIdentity: snapshot.trackID, albumArtist: snapshot.albumArtist)
        query.preferredTranslationLanguage = target.rawValue
        let reload = refresh || resetCircuitPending || query != lastQuery || LyricsReloadPolicy.requiresReload(lastSettings, settings)
        if settings.cacheMaximumBytes != lastSettings?.cacheMaximumBytes {
            cacheRevision += 1; let revision = cacheRevision, cache = lookup.cache
            cacheWork?.cancel()
            cacheWork = Task { [weak self] in
                do {
                    try await cache.configure(maximumBytes: settings.cacheMaximumBytes)
                    let bytes = try await cache.usage()
                    guard let self, cacheRevision == revision, !Task.isCancelled else { return }
                    cacheBytes = bytes; cacheWarning = nil
                } catch is CancellationError { }
                catch { guard let self, cacheRevision == revision, !Task.isCancelled else { return }; cacheWarning = error.localizedDescription }
            }
        }
        let provisional = query.duration <= 0 || lastQuery.map { previous in
            previous != query && previous.duration > 0 &&
                (previous.trackIdentity == query.trackIdentity || previous.duration == query.duration)
        } == true
        let admissionDelay: Duration = provisional ? .milliseconds(1500) : .milliseconds(400)
        lastQuery = query; lastSettings = settings
        guard reload, !clearingCache else { return }
        generation += 1; let run = generation
        let old = work, oldTranslation = translationWork
        old?.cancel(); oldTranslation?.cancel(); translationWork = nil; translationRevision += 1; translationSource = nil
        translationState = .ready; translationFailure = nil; translationBackend = nil; translationFromCache = false; usedCPUFallback = false
        executionStatus.current = nil
        work = nil; failures = []; ambiguitySources = []; usingCacheFallback = false; missingTranslation = false
        document = LyricsDocument(lines: [], provider: .localLrc)
        status = settings.enabled && !query.title.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? .loading : .disabled
        searching = status == .loading; sourceFinal = false
        let lookup = lookup, request = query, quotaWork = cacheWork
        work = Task { [weak self] in
            defer { if let self, generation == run { searching = false } }
            await old?.value; await oldTranslation?.value
            guard let self, generation == run, !Task.isCancelled else { return }
            let resetBackend = resetBackendPending
            // A completed worker can serve the next track until its own idle
            // timeout. Cancelled inference already drains before this point.
            if resetBackend || !settings.enabled || !settings.aiTranslationEnabled {
                await translationWorker.stop(clearFailures: resetBackend)
            }
            guard generation == run, !Task.isCancelled else { return }
            if resetCircuitPending {
                await translator.resumeInference()
                guard generation == run, !Task.isCancelled else { return }
                resetCircuitPending = false; resetBackendPending = false
                translationPaused = false
                if resetBackend { canRetryGPU = false }
            }
            await quotaWork?.value
            guard generation == run, !Task.isCancelled else { return }
            cacheBytes = (try? await lookup.cache.usage()) ?? 0
            guard status != .disabled else { return }
            do {
                let result = try await lookup.query(request, settings: settings, refresh: refresh, providerAdmissionDelay: admissionDelay) { [weak self] document in
                    await self?.receivePreview(document, generation: run)
                }
                try Task.checkCancellation(); guard generation == run else { return }
                failures = result.failures; cacheWarning = result.cacheWarning
                ambiguitySources = result.ambiguitySources; usingCacheFallback = result.usingCacheFallback
                receiveFinal(result.document, generation: run)
                let bytes = (try? await lookup.cache.usage()) ?? 0
                let migrationFailed = await lookup.cache.migrationFailed
                guard generation == run else { return }
                cacheBytes = bytes; cacheMigrationFailed = migrationFailed
                if qqStatus != nil { qqStatus = await qqSession.status }
            } catch is CancellationError { return }
            catch { guard generation == run, !Task.isCancelled else { return }; failures.append(error.localizedDescription); status = .failed }
        }
    }
    private func receiveFinal(_ incoming: LyricsDocument, generation run: Int) {
        guard generation == run, let settings = lastSettings, let query = lastQuery else { return }
        sourceFinal = true
        guard LyricsSelection.usable(incoming) else {
            translationWork?.cancel(); translationRevision += 1; translationSource = nil; translationState = .ready
            translationFailure = nil; translationBackend = nil; translationFromCache = false; executionStatus.current = nil
            document = incoming; missingTranslation = false
            switch incoming.bodyQuality {
            case .ambiguous: status = .ambiguous
            case .requestFailed: status = .failed
            default: status = .notFound
            }
            return
        }
        if let preview = translationSource, nativeUpgrade(incoming, preview, query: query, settings: settings) { return }
        present(incoming, generation: run, translate: true)
    }
    private func nativeUpgrade(_ original: LyricsDocument, _ value: LyricsDocument, query: LyricsQuery, settings: LyricsSettings) -> Bool {
        guard value.translationAdmission?.decision == .providerTarget, LyricsLanguagePolicy.current(value, target: query.preferredTranslationLanguage),
              LyricsSelection.canUpgrade(original, to: value) else { return false }
        let primary: LyricsProvider = settings.localOnly ? .localLrc : settings.provider
        return LyricsSelection.choose(original, value, query: query, primary: primary, backup: settings.backupProvider) != original
    }
    private func receivePreview(_ incoming: LyricsDocument, generation run: Int) {
        guard generation == run, !Task.isCancelled, let query = lastQuery, let settings = lastSettings else { return }
        if sourceFinal {
            guard let source = translationSource, nativeUpgrade(source, incoming, query: query, settings: settings) else { return }
        }
        // Original lyrics are visible immediately. Only the final winner may
        // allocate a model or start inference, even on a fast primary response.
        present(incoming, generation: run, translate: false)
    }
    private enum Retry { case translation, gpu }
    private func present(_ incoming: LyricsDocument, generation run: Int, translate: Bool, retry: Retry? = nil) {
        guard let settings = lastSettings, let query = lastQuery else { return }
        let target = query.preferredTranslationLanguage
        let previous = translationWork; previous?.cancel(); translationWork = nil
        translationRevision += 1; let revision = translationRevision
        if retry == nil { translationSource = incoming }
        document = PlainHyLyrics.markStates(incoming, target: target); status = .found
        let decision = incoming.translationAdmission?.decision
        missingTranslation = (decision == .allowAI || decision == .providerTarget) &&
            LyricsLanguagePolicy.current(incoming, target: target) &&
            !incoming.lines.contains { LyricsDisplay.secondary($0, target: target, enabled: true, showAI: false) != nil }
        executionStatus.current = nil
        translationState = .ready
        let shouldTranslate = translate && settings.aiTranslationEnabled && !PlainHyLyrics.eligible(incoming, target: target).isEmpty
        translationFailure = nil; translationBackend = nil; translationFromCache = false; usedCPUFallback = false
        guard shouldTranslate || previous != nil else { return }
        let translator = translator, worker = translationWorker
        translationWork = Task { [weak self] in
            await previous?.value
            guard let self, generation == run, translationRevision == revision, !Task.isCancelled else { return }
            guard shouldTranslate else { return }
            if let retry {
                if retry == .gpu { await worker.stop(clearFailures: true) }
                await translator.resumeInference()
                guard translationIsCurrent(run, revision), !Task.isCancelled else { return }
            }
            do {
                await worker.observeExecution { [weak self] value in
                    await self?.receiveExecution(value, run: run, revision: revision)
                }
                try Task.checkCancellation()
                guard translationIsCurrent(run, revision) else { return }
                let result = try await translator.translate(query: query, document: incoming, target: target, settings: settings,
                    position: { [weak self] in await self?.currentPosition() ?? 0 },
                    isCurrent: { [weak self] in await self?.translationIsCurrent(run, revision) ?? false },
                    progress: { [weak self] value in await self?.receiveTranslation(value, source: incoming, target: target, run: run, revision: revision) })
                try Task.checkCancellation(); guard translationIsCurrent(run, revision) else { return }
                let paused = await translator.inferencePaused
                let execution = !result.fromCache && result.outcome == .translated ? await worker.lastExecution : nil
                let bytes = (try? await lookup.cache.usage()) ?? 0
                guard translationIsCurrent(run, revision), !Task.isCancelled else { return }
                receiveTranslation(result.document, source: incoming, target: target, run: run, revision: revision)
                translationFailure = result.reason; translationFromCache = result.fromCache
                translationState = .init(result)
                translationPaused = paused; canRetryGPU = executionStatus.failure != nil
                if let warning = result.cacheWarning { cacheWarning = warning }
                if let execution {
                    translationBackend = execution.backend; usedCPUFallback = execution.usedCPUFallback
                }
                cacheBytes = bytes
            } catch {
                guard translationIsCurrent(run, revision) else { return }
                executionStatus.current = nil
                if error is CancellationError { translationState = .ready }
                else { translationState = .unavailable; translationFailure = error.localizedDescription }
            }
        }
    }
    private func currentPosition() -> Double {
        playback.interpolatedPosition() + Double(lastSettings?.delayMilliseconds ?? 0) / 1000
    }
    private func translationIsCurrent(_ run: Int, _ revision: Int) -> Bool { generation == run && translationRevision == revision }
    private func receiveExecution(_ value: PlainHyRuntimeStatus, run: Int, revision: Int) {
        guard translationIsCurrent(run, revision), !Task.isCancelled else { return }
        executionStatus = value; canRetryGPU = value.failure != nil
        // A cache hit, a rejected song and a paused circuit never start a worker.
        if value.current != nil { translationState = .translating }
    }
    private func receiveTranslation(_ value: LyricsDocument, source: LyricsDocument, target: String, run: Int, revision: Int) {
        guard translationIsCurrent(run, revision), !Task.isCancelled else { return }
        // Only the validated translator publishes on this revision. An incoming
        // provider change increments translationRevision before replacing it.
        guard value.translationAdmission == source.translationAdmission, value.match == source.match else { return }
        document.translationRows = value.lines
        if missingTranslation, document.lines.contains(where: { LyricsDisplay.secondary($0, target: target, enabled: true, showAI: false) != nil }) {
            missingTranslation = false
        }
    }
    /// Reuses the owned lookup/translation retirement chain. No view-owned task
    /// can outlive quit, reconnect or a later settings/track generation.
    public func resumeTranslation(retryGPU: Bool = false) {
        guard !suspended, !clearingCache, let settings = lastSettings, let query = lastQuery,
              let target = LyricsTarget(rawValue: query.preferredTranslationLanguage) else { return }
        translationPaused = false
        if retryGPU { preferenceGeneration &+= 1; executionStatus = .init(); canRetryGPU = false }
        // Resume from validated occurrences of this exact song. Already
        // translated rows stay visible, even if the provider has gone offline.
        if sourceFinal, status == .found, settings.aiTranslationEnabled,
           !PlainHyLyrics.eligible(document, target: target.rawValue).isEmpty {
            present(document, generation: generation, translate: true, retry: retryGPU ? .gpu : .translation)
            return
        }
        resetCircuitPending = true
        resetBackendPending = resetBackendPending || retryGPU
        configure(snapshot: playback, settings: settings, target: target)
    }
    @discardableResult public func clearCache() async -> Bool {
        guard !suspended, !clearingCache else { return false }
        clearingCache = true
        defer {
            clearingCache = false
            if let query = lastQuery, let settings = lastSettings, let target = LyricsTarget(rawValue: query.preferredTranslationLanguage) {
                configure(snapshot: playback, settings: settings, target: target, refresh: true)
            }
        }
        generation += 1; let run = generation; let previous = work, previousTranslation = translationWork
        work = nil; previous?.cancel(); previousTranslation?.cancel(); translationWork = nil
        translationRevision += 1; translationSource = nil; translationState = .ready; searching = false
        executionStatus.current = nil; translationFromCache = false; translationBackend = nil; translationFailure = nil
        await previous?.value; await previousTranslation?.value; await cacheWork?.value
        await lookup.stop(); await languageIdentifier.stop(clearPredictions: true); await translationWorker.stop(); await translator.clearMemo()
        guard generation == run else { return false }
        do {
            try await lookup.clearCache()
            cacheBytes = try await lookup.cache.usage(); cacheWarning = nil; cacheMigrationFailed = false
            return true
        } catch { cacheWarning = error.localizedDescription; return false }
    }

    public func loadQQMusicStatus() async {
        do { try await qqSession.load(); qqStatus = await qqSession.status }
        catch { if !Task.isCancelled { qqNoticeKey = "QqMusicStateStorageError" } }
    }
    @discardableResult public func saveQQMusic(_ session: [QQMusicCookie]) async -> Bool {
        guard !qqChecking, !suspended else { return false }
        qqChecking = true; qqNoticeKey = nil
        do { try await qqSession.save(session) }
        catch { qqChecking = false; qqNoticeKey = "QqMusicSaveFailed"; return false }
        qqStatus = await qqSession.status; qqChecking = false
        await verifyQQMusic()
        refreshQQSource()
        return true
    }
    public func verifyQQMusic() async {
        guard !qqChecking, !suspended else { return }
        qqChecking = true; qqNoticeKey = nil
        do { try await qqProvider.verifySession() }
        catch { if !Task.isCancelled { qqNoticeKey = "QqMusicCheckFailed" } }
        qqStatus = await qqSession.status; qqChecking = false
    }
    @discardableResult public func signOutQQMusic() async -> Bool {
        guard !qqChecking else { return false }
        qqChecking = true; qqNoticeKey = nil
        do { try await qqSession.signOut() }
        catch { qqChecking = false; qqNoticeKey = "QqMusicSaveFailed"; return false }
        qqStatus = await qqSession.status; qqChecking = false
        refreshQQSource()
        return true
    }
    private func refreshQQSource() {
        guard let query = lastQuery, let settings = lastSettings, settings.enabled, !settings.localOnly, settings.provider != .localLrc,
              settings.provider == .qqMusic || settings.backupProvider == .qqMusic || settings.searchRemainingProviders,
              let target = LyricsTarget(rawValue: query.preferredTranslationLanguage) else { return }
        configure(snapshot: playback, settings: settings, target: target, refresh: true)
    }
    public func suspendForReconnect() async { suspended = true; await stop() }
    public func resumeAfterReconnect(snapshot: MediaSnapshot, settings: LyricsSettings, target: LyricsTarget) {
        suspended = false; configure(snapshot: snapshot, settings: settings, target: target)
    }
    public func stop() async {
        generation += 1; let run = generation
        let old = work, oldTranslation = translationWork; work = nil; old?.cancel(); oldTranslation?.cancel(); cacheWork?.cancel()
        translationWork = nil; translationRevision += 1; translationSource = nil; translationState = .ready
        executionStatus.current = nil
        await old?.value; await oldTranslation?.value; await cacheWork?.value; cacheWork = nil
        await lookup.stop(); await languageIdentifier.stop(); await translationWorker.stop()
        await translationWorker.observeExecution(nil)
        guard generation == run else { return }
        lastQuery = nil; lastSettings = nil
        status = .disabled; searching = false; document = .init(lines: [], provider: .localLrc)
    }
}
