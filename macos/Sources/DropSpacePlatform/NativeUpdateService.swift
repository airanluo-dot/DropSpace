import Foundation
import Observation
import DropSpaceCore
import DropSpaceInfrastructure

@MainActor @Observable public final class NativeUpdateService {
    public enum Phase: String { case idle, recovering, checking, available, downloading, ready, preparing, installing, current, cancelled, failed }
    public private(set) var phase: Phase = .idle
    public private(set) var release: MacUpdateManifest?
    public private(set) var archive: URL?
    public private(set) var messageKey: String?
    public private(set) var metrics = DownloadMetrics()
    public private(set) var history: [UpdateInstallPlan] = []
    public var onChecked: ((Date) -> Void)?
    public var onInstall: (() -> Void)?
    public var isBusy: Bool { [.recovering, .checking, .downloading, .preparing, .installing].contains(phase) }
    public var canDownload: Bool { !isBusy && release != nil && archive == nil }
    public var canInstall: Bool { phase == .ready && release != nil && archive != nil }
    public var received: Int64 { metrics.received }
    public var total: Int64? { metrics.total ?? release?.archive.size }
    private let store: MacUpdateStore
    private var settings = AppSettings()
    @ObservationIgnored private var job: Task<Void, Never>?
    @ObservationIgnored private var generation = 0
    @ObservationIgnored private var started = false

    public func statusTitle(_ ui: Localizer) -> String {
        switch phase {
        case .idle: ui(messageKey ?? "UpdateNotChecked")
        case .recovering, .preparing: ui("DownloadStageVerifying")
        case .checking: ui("UpdateChecking")
        case .available: ui("UpdateFound", String(release?.tag.dropFirst("macos-".count) ?? ""))
        case .downloading: ui("UpdateDownloading")
        case .ready: ui("UpdateDownloadedReadyToInstall")
        case .installing: ui("UpdateInstalling")
        case .current: ui(messageKey ?? "UpdateUpToDate")
        case .cancelled, .failed: ui(messageKey ?? "UpdateServiceUnavailable")
        }
    }

    public init(dataDirectory: URL, budget: DownloadBudget) {
        store = MacUpdateStore(dataDirectory: dataDirectory, budget: budget)
    }

    public func configure(_ settings: AppSettings) {
        let startup = !started
        let changed = self.settings.updateChannel != settings.updateChannel
        self.settings = settings
        guard (startup || changed) && phase != .installing else { return }
        started = true
        if changed { cancel(); release = nil; archive = nil; metrics = DownloadMetrics() }
        launch(.recovering) { [self] run in
            do {
                let saved = try await store.history()
                try requireCurrent(run)
                history = saved
                if let (release, archive) = try await store.recover(channel: settings.updateChannel) {
                    try requireCurrent(run)
                    self.release = release
                    self.archive = archive
                    if interrupted(release) { messageKey = "UpdateLastInstallIncomplete" }
                }
            } catch {
                try requireCurrent(run)
                messageKey = error is DropSpaceError ? "UpdateLastDownloadIncomplete" : "UpdateRecoveryFailed"
            }
            try requireCurrent(run)
            phase = archive != nil ? .ready : .idle
            if startup && self.settings.autoCheckForUpdates { try await check(run: run, allowInstallation: true) }
        }
    }

    public func check(allowInstallation: Bool = true) {
        guard !isBusy else { return }
        launch(.checking) { [self] in try await check(run: $0, allowInstallation: allowInstallation) }
    }
    public func download() {
        guard canDownload, let release else { return }
        launch(.downloading) { [self] run in try await fetch(release, run: run) }
    }
    public func install() {
        guard canInstall, let release else { return }
        launch(.preparing) { [self] in try await installReady(release, run: $0) }
    }
    public func cancel() {
        guard isBusy, phase != .installing else { return }
        generation += 1
        job?.cancel()
        messageKey = switch phase {
        case .downloading: "UpdateDownloadCancelled"
        case .preparing: "Mac.InstallCancelled"
        default: "UpdateCheckCancelled"
        }
        phase = archive == nil ? .cancelled : .ready
    }
    public func waitForOperation() async { await job?.value }
    public func shutdown() async {
        cancel()
        await job?.value
    }

    // The previous writer must close its file and publish its last checkpoint
    // before an immediate retry can use that same archive.
    private func launch(_ start: Phase, _ action: @escaping @MainActor (Int) async throws -> Void) {
        generation += 1
        let run = generation
        let previous = job
        phase = start
        messageKey = nil
        job = Task {
            await previous?.value
            defer { if generation == run { job = nil } }
            guard generation == run, !Task.isCancelled else { return }
            do { try await action(run) }
            catch { if generation == run { failed(error) } }
        }
    }

    private func requireCurrent(_ run: Int) throws {
        guard generation == run else { throw CancellationError() }
        try Task.checkCancellation()
    }

    private func interrupted(_ candidate: MacUpdateManifest) -> Bool {
        guard let attempt = history.first(where: { $0.manifest.tag == candidate.tag && $0.application.path == Bundle.main.bundleURL.path }) else { return false }
        return !["completed", "completedPendingCleanup"].contains(attempt.phase)
    }

    private func check(run: Int, allowInstallation: Bool) async throws {
        phase = .checking
        let candidate = try await store.check(channel: settings.updateChannel)
        try requireCurrent(run)
        onChecked?(Date())
        let current = try MacVersion("macos-" + Baseline.version)
        guard let candidate, try MacVersion(candidate.tag) > current else {
            if archive != nil { phase = .ready; return }
            release = nil
            phase = .current
            if settings.updateChannel == .stable && current.beta != nil { messageKey = "UpdateNoDowngrade" }
            return
        }
        // A stale mirror cannot silently replace a verified newer download.
        if let release, archive != nil, try MacVersion(release.tag) > MacVersion(candidate.tag) {
            phase = .ready
            return
        }
        if release?.tag != candidate.tag || release?.archive != candidate.archive {
            archive = nil
            metrics = DownloadMetrics()
        }
        release = candidate
        // A recovered or manually downloaded package stays ready. Only a
        // newly completed automatic download can request an automatic restart.
        if archive != nil {
            phase = .ready
            if interrupted(candidate) { messageKey = "UpdateLastInstallIncomplete" }
            return
        }
        phase = .available
        guard settings.autoDownloadUpdates else { return }
        try await fetch(candidate, run: run)
        if interrupted(candidate) { messageKey = "UpdateLastInstallIncomplete"; return }
        if allowInstallation && settings.autoInstallUpdates { try await installReady(candidate, run: run) }
    }

    private func fetch(_ release: MacUpdateManifest, run: Int) async throws {
        phase = .downloading
        messageKey = nil
        metrics = DownloadMetrics()
        let result = try await store.download(release, metrics: { [weak self] sample in
            await self?.progress(sample, run: run)
        }, progress: { _, _ in })
        try requireCurrent(run)
        archive = result
        phase = .ready
    }

    private func progress(_ sample: DownloadMetrics, run: Int) {
        guard generation == run, phase == .downloading, sample.sequence >= metrics.sequence else { return }
        metrics = sample
    }

    private func failed(_ error: Error) {
        let invalid: Bool
        if case DropSpaceError.invalid = error { invalid = true }
        else { invalid = error is DecodingError }
        switch phase {
        case .checking:
            onChecked?(Date())
            if (error as? URLError)?.code == .timedOut { messageKey = "UpdateServiceTimedOut" }
            else { messageKey = invalid ? "UpdateServiceValidationFailed" : "UpdateServiceUnavailable" }
        case .downloading:
            messageKey = invalid ? "UpdateDownloadIntegrityFailed" : "UpdateDownloadFailed"
        case .preparing:
            if invalid { archive = nil; messageKey = "UpdateInstallIntegrityFailed" }
            else if case DropSpaceError.storage = error { messageKey = "UpdateInstallStateFailed" }
            else { messageKey = "Mac.ManualUpdate" }
        default: messageKey = "UpdateRecoveryFailed"
        }
        phase = archive == nil ? .failed : .ready
    }

    private func installReady(_ release: MacUpdateManifest, run: Int) async throws {
        try requireCurrent(run)
        guard let archive, onInstall != nil else { throw DropSpaceError.unavailable("Update cannot be installed") }
        phase = .preparing
        messageKey = nil
        let (plan, url) = try await store.prepare(archive: archive, manifest: release, application: Bundle.main.bundleURL)
        let helper = url.deletingLastPathComponent().appendingPathComponent("helper-\(plan.id.uuidString)")
        var helperProcess: Process?
        do {
            try requireCurrent(run)
            let embedded = Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/DropSpaceUpdateHelper")
            guard FileManager.default.isExecutableFile(atPath: embedded.path) else {
                throw DropSpaceError.unavailable("Update helper is missing")
            }
            // The helper must be independent of the bundle it will replace.
            try FileManager.default.copyItem(at: embedded, to: helper)
            defer { try? FileManager.default.removeItem(at: helper) }
            guard try Digests.sha256(file: helper) == Digests.sha256(file: embedded) else {
                throw DropSpaceError.invalid("Update helper copy changed")
            }
            let process = Process()
            process.executableURL = helper
            process.arguments = [url.path]
            process.standardInput = FileHandle.nullDevice
            process.standardOutput = FileHandle.nullDevice
            process.standardError = FileHandle.nullDevice
            try process.run()
            helperProcess = process
            let deadline = ContinuousClock.now.advanced(by: .seconds(20))
            while process.isRunning && ContinuousClock.now < deadline {
                try requireCurrent(run)
                if let bytes = try? Data(contentsOf: url), let saved = try? JSONDecoder().decode(UpdateInstallPlan.self, from: bytes),
                   saved.id == plan.id, saved.phase == "waitingForExit", saved.helperPID == process.processIdentifier {
                    phase = .installing
                    onInstall?()
                    return
                }
                try await Task.sleep(for: .milliseconds(50))
            }
            throw DropSpaceError.unavailable("The update helper could not prepare installation")
        } catch {
            if let helperProcess { await ProcessRunner.stop(helperProcess) }
            try? FileManager.default.removeItem(at: plan.candidate)
            var failed = plan
            failed.phase = Task.isCancelled ? "cancelled" : "failed"
            failed.message = error.localizedDescription
            try? failed.save(to: url)
            if generation == run { history.insert(failed, at: 0) }
            throw error
        }
    }

    public static func acknowledgeLaunch(dataDirectory: URL) throws {
        let environment = ProcessInfo.processInfo.environment
        guard let value = environment["DROPSPACE_UPDATE_TOKEN"], let token = UUID(uuidString: value),
              let receiptPath = environment["DROPSPACE_UPDATE_RECEIPT"] else { return }
        let expected = dataDirectory.appendingPathComponent("Updates/\(token.uuidString).receipt")
        guard URL(fileURLWithPath: receiptPath) == expected else { throw DropSpaceError.invalid("Unexpected update receipt location") }
        try AtomicFile.writeNew(Data(value.utf8), to: expected)
    }
}
