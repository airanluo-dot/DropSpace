import Foundation
import DropSpaceCore

public struct ModuleSnapshot: Sendable {
    public let installation: ModuleInstallation
    public let state: ModuleRunState
    public let manifest: ModuleManifest?
    public let island: ModuleIslandContent?
    public let progress: DownloadMetrics?
    public let generation: Int
    public var retirementOnly: Bool { installation.id == "dropspace.sample" }
    public var visible: Bool { !retirementOnly && installation.enabled && state == .running && installation.version == manifest?.version }
}

/// Application service: owns generations, transactions and workers. Disk IO and
/// protocol IO remain in separate actors; views only consume validated snapshots.
public actor FeatureModuleRuntime {
    // Only touched on this actor, including operation tasks inheriting isolation.
    private final class Slot {
        var installation: ModuleInstallation
        var manifest: ModuleManifest?
        var pendingManifest: ModuleManifest?
        var removing = false
        var progress: DownloadMetrics?
        var transfer: UUID?
        var worker: ModuleWorkerClient?
        var workerID: UUID?
        var state: ModuleRunState = .stopped
        var generation = 0
        var calls: [UUID: @Sendable () -> Void] = [:]
        var island: ModuleIslandContent?
        let gate = DownloadPermitPool(limit: 1)
        init(_ installation: ModuleInstallation) { self.installation = installation }
    }
    private let store: ModulePackageStore, catalog: OfficialModuleCatalog, guardian: URL
    private let systemVersion: OperatingSystemVersion
    private var slots: [String: Slot] = [:]
    private var packages: [OfficialModulePackage] = []
    private var initialization: Task<Void, any Error>?
    private var startupRetirements = Set<String>()
    private var disposed = false
    private var expiry: Task<Void, Never>?
    private var operations: [UUID: Task<Void, any Error>] = [:]
    private var observers: [UUID: AsyncStream<[ModuleSnapshot]>.Continuation] = [:]
    public init(store: ModulePackageStore, catalog: OfficialModuleCatalog, guardian: URL,
                systemVersion: OperatingSystemVersion = ProcessInfo.processInfo.operatingSystemVersion) {
        self.store = store; self.catalog = catalog; self.guardian = guardian; self.systemVersion = systemVersion
    }
    public func snapshots() -> [ModuleSnapshot] {
        let installed = slots.values.compactMap { slot -> ModuleSnapshot? in
            let item = slot.installation
            guard item.version != nil || item.enabled || item.dataVersion > 0 || item.transaction != .none ||
                  item.errorCode != nil || slot.worker != nil || packages.contains(where: { $0.id == item.id }) else { return nil }
            return ModuleSnapshot(installation: item, state: slot.state, manifest: slot.manifest,
                island: slot.island.flatMap { $0.expiresAt > Date() ? $0 : nil }, progress: slot.progress, generation: slot.generation)
        }
        return (installed + packages.filter { slots[$0.id] == nil }.map {
            ModuleSnapshot(installation: .init(id: $0.id, enabled: false, dataVersion: 0), state: .stopped,
                           manifest: nil, island: nil, progress: nil, generation: 0)
        }).sorted { $0.installation.id < $1.installation.id }
    }
    public func availablePackages() -> [OfficialModulePackage] { packages }
    public func updates() -> AsyncStream<[ModuleSnapshot]> {
        let id = UUID(), pair = AsyncStream<[ModuleSnapshot]>.makeStream(bufferingPolicy: .bufferingNewest(1))
        guard !disposed else { pair.continuation.finish(); return pair.stream }
        observers[id] = pair.continuation; pair.continuation.yield(snapshots())
        pair.continuation.onTermination = { [weak self] _ in Task { await self?.removeObserver(id) } }
        return pair.stream
    }
    private func removeObserver(_ id: UUID) { observers[id] = nil }
    private func notify() { let current = snapshots(); for observer in observers.values { observer.yield(current) } }
    public func initialize() async throws {
        guard !disposed else { throw CancellationError() }
        let task = initialization ?? Task { try await recover() }
        initialization = task
        try await task.value
        try requireAlive()
    }
    public func refreshCatalog() async throws {
        try await initialize(); try await catalog.refresh(); try requireAlive()
        packages = await catalog.packages; notify()
    }
    private func requireAlive() throws { try Task.checkCancellation(); if disposed { throw CancellationError() } }
    private func slot(_ id: String) throws -> Slot {
        try requireAlive(); guard ModuleContract.validID(id) else { throw DropSpaceError.invalid("ModuleNotOfficial") }
        if let slot = slots[id] { return slot }
        guard packages.contains(where: { $0.id == id }) else { throw DropSpaceError.invalid("ModuleNotOfficial") }
        let result = Slot(.init(id: id, enabled: false, dataVersion: 0)); slots[id] = result; return result
    }
    private func current(_ slot: Slot, _ generation: Int) throws {
        try requireAlive(); guard slot.generation == generation else { throw CancellationError() }
    }
    @discardableResult private func retire(_ slot: Slot) -> Int {
        slot.generation += 1; slot.island = nil
        if slot.state == .running || slot.state == .starting { slot.state = .stopping }
        for cancel in slot.calls.values { cancel() }; scheduleExpiry(); notify(); return slot.generation
    }
    private func call<T: Sendable>(_ slot: Slot, generation: Int, transfer: Bool = false,
                                   _ operation: @escaping @Sendable () async throws -> T) async throws -> T {
        try current(slot, generation)
        let id = UUID(), task = Task { try await operation() }
        slot.calls[id] = { task.cancel() }
        if transfer { slot.transfer = id }
        defer { slot.calls[id] = nil; if transfer { slot.transfer = nil } }
        let value = try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
        try current(slot, generation); return value
    }
    private func run(_ id: String, clearingData: Bool = false, bindGeneration: Bool = false,
                     _ operation: @escaping @Sendable (isolated FeatureModuleRuntime) async throws -> Void) async throws {
        let target = try slot(id), token = UUID(), gate = target.gate
        let requested = target.generation
        let task = Task {
            let permit = try await gate.acquire()
            do {
                try requireAlive()
                guard clearingData || !target.installation.hasUnknownDataFormat else { throw DropSpaceError.invalid("ModuleStateInvalid") }
                if bindGeneration { try current(target, requested) }
                try await operation(self)
                target.pendingManifest = nil
                await gate.release(permit)
            } catch {
                target.pendingManifest = nil
                if target.state == .starting || (target.state == .stopped && target.installation.enabled) { target.state = .faulted }
                if !target.installation.hasUnknownDataFormat {
                    if !(error is CancellationError) { target.installation.errorCode = Self.errorCode(error) }
                    if target.installation.transaction != .none { target.installation.transaction = .pendingCleanup }
                }
                notify()
                await gate.release(permit)
                throw error
            }
        }
        operations[token] = task; defer { operations[token] = nil }
        try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
    }
    private func publish(_ slot: Slot, _ value: ModuleInstallation) async throws {
        try await store.write(value)
        let crashed = slot.state == .faulted && slot.installation.errorCode == "ModuleCrashed"
        slot.installation = value
        if crashed && value.enabled && value.errorCode == nil { slot.installation.errorCode = "ModuleCrashed" }
        notify()
    }
    private func removeVersion(_ id: String, _ version: String?) async throws -> Bool {
        guard let version else { return true }; return try await store.removeVersion(id, version: version)
    }
    private func verifiedInstallations() -> [String: ModuleInstallation] {
        Dictionary(uniqueKeysWithValues: slots.values.filter {
            $0.manifest != nil && $0.manifest?.version == $0.installation.version && !$0.removing && !$0.installation.pendingUninstall
        }.map { ($0.installation.id, $0.installation) })
    }
    private func validate(_ manifest: ModuleManifest, dataVersion: Int, installed: [String: ModuleInstallation]? = nil) throws {
        try ModuleContract.validate(manifest, installed: installed ?? verifiedInstallations(), systemVersion: systemVersion)
        guard dataVersion == 0 || dataVersion == manifest.data.version else { throw DropSpaceError.invalid("ModuleDataMigrationUnsupported") }
    }
    private static func completedCleanup(_ entry: ModuleInstallation) -> ModuleInstallation {
        var value = entry
        if value.pendingUninstall { value.version = nil }
        value.transaction = .none; value.candidateVersion = nil; value.previousVersion = nil; value.errorCode = nil; return value
    }
    private func recover() async throws {
        packages = await catalog.packages
        let entries = try await store.load(); try requireAlive()
        for entry in entries { slots[entry.id] = Slot(entry) }
        defer { startupRetirements.removeAll() }
        // All packages are verified before dependency resolution. A state file
        // alone is never evidence that another module's binary exists.
        for entry in entries {
            guard let slot = slots[entry.id], !entry.hasUnknownDataFormat else { continue }
            do {
                var value = entry
                if [.downloading, .preparing, .activating].contains(value.transaction) {
                    let clean = try await removeVersion(value.id, value.candidateVersion == value.version ? nil : value.candidateVersion)
                    if clean { value.transaction = .none; value.candidateVersion = nil; value.previousVersion = nil; value.errorCode = "ModuleInterrupted" }
                    else { value.transaction = .pendingCleanup; value.errorCode = "ModuleCleanupPending" }
                    try await publish(slot, value)
                }
                if [.cleaning, .pendingCleanup].contains(value.transaction) {
                    if value.candidateVersion == value.version, value.version != nil, !value.pendingUninstall { throw DropSpaceError.invalid("ModuleStateInvalid") }
                    if try await removeVersion(value.id, value.candidateVersion) { value = Self.completedCleanup(value) }
                    else { value.transaction = .pendingCleanup; value.errorCode = "ModuleCleanupPending" }
                    try await publish(slot, value)
                }
                if try await !store.removeStaging(value.id) {
                    value.transaction = .pendingCleanup; value.errorCode = "ModuleCleanupPending"; try await publish(slot, value)
                }
                if let version = value.version, !value.pendingUninstall { slot.manifest = try await store.readManifest(value.id, version: version) }
            } catch { slot.state = .faulted; slot.installation.errorCode = Self.errorCode(error) }
        }
        let failures = ModuleContract.recoveryFailures(installed: verifiedInstallations(),
            manifests: slots.compactMapValues(\.manifest), systemVersion: systemVersion)
        for (id, reason) in failures {
            guard let slot = slots[id] else { continue }
            slot.manifest = nil
            slot.state = .faulted
            slot.installation.errorCode = Self.errorCode(DropSpaceError.invalid(reason))
        }
        for entry in entries {
            guard let slot = slots[entry.id], slot.state != .faulted, let manifest = slot.manifest,
                  slot.installation.enabled, entry.id != "dropspace.sample", !startupRetirements.contains(entry.id) else { continue }
            defer { slot.pendingManifest = nil }
            do { try await activate(slot, manifest: manifest, generation: slot.generation) }
            catch is CancellationError where startupRetirements.contains(entry.id) { continue }
            catch { slot.state = .faulted; slot.installation.errorCode = Self.errorCode(error) }
        }
        notify()
    }
    public func install(_ id: String) async throws {
        try await initialize()
        guard id != "dropspace.sample", let package = packages.first(where: { $0.id == id }) else { throw DropSpaceError.unavailable("ModuleCatalogUnavailable") }
        try await installPackage(package)
    }
    public func cancelInstall(_ id: String) {
        guard let slot = slots[id], let token = slot.transfer else { return }
        slot.calls[token]?()
    }
    // Internal so deterministic tests can exercise the actual transaction with
    // preverified local ZIP bytes without adding the sample to the public catalog.
    func installPackage(_ package: OfficialModulePackage) async throws {
        try await initialize(); try ModuleCatalogRules.require(package)
        if slots[package.id] == nil { slots[package.id] = Slot(.init(id: package.id, enabled: false, dataVersion: 0)) }
        try await run(package.id, bindGeneration: true) { owner in try await owner.installCore(package) }
    }
    private func report(_ metrics: DownloadMetrics, id: String, generation: Int) {
        guard let slot = slots[id], slot.generation == generation,
              metrics.sequence > slot.progress?.sequence ?? 0 else { return }
        slot.progress = metrics
        notify()
    }
    private func installCore(_ package: OfficialModulePackage) async throws {
        let slot = try slot(package.id), old = slot.installation, previousManifest = slot.manifest
        if let previous = old.version.flatMap({ ModuleContract.version($0) }), let next = ModuleContract.version(package.version),
           next.lexicographicallyPrecedes(previous) { throw DropSpaceError.invalid("ModuleDowngradeRejected") }
        if old.version == package.version, old.transaction == .none { try await enableCore(slot); return }
        guard old.transaction == .none else { throw DropSpaceError.unavailable("ModuleCleanupPending") }
        try requireUnused(package.id, replacement: package.version)
        var generation = slot.generation, switched = false, candidate: ModuleManifest?
        var transaction = old; transaction.transaction = .downloading; transaction.candidateVersion = package.version
        transaction.previousVersion = old.version; transaction.errorCode = nil
        try await publish(slot, transaction)
        do {
            let store = store, installed = verifiedInstallations(), transfer = generation
            let manifest = try await call(slot, generation: generation, transfer: true) { [weak self] in
                try await store.prepare(package, installed: installed) { [weak self] sample in
                    await self?.report(sample, id: package.id, generation: transfer)
                }
            }
            slot.progress = nil
            try validate(manifest, dataVersion: old.dataVersion); candidate = manifest; try current(slot, generation)
            try reserveDependencies(slot, manifest: manifest, generation: generation)
            transaction.transaction = .preparing
            try await publish(slot, transaction); try current(slot, generation)
            generation = retire(slot); switched = true
            guard await stop(slot) else { throw DropSpaceError.unavailable("ModuleStopUnconfirmed") }
            transaction.transaction = .activating; transaction.dataVersion = manifest.data.version
            try await publish(slot, transaction); try current(slot, generation)
            let commit = ModuleInstallation(id: package.id, version: package.version, enabled: true, dataVersion: manifest.data.version,
                                            transaction: .cleaning, candidateVersion: old.version)
            try await activate(slot, manifest: manifest, generation: generation, commit: commit)
        } catch {
            // Recovery must run even when the request that owned the download was
            // canceled. Generation checks still prevent reactivating retired UI.
            slot.progress = nil
            let failure = error, superseded = slot.generation != generation || disposed
            let rollback = Task {
                if switched { retire(slot) }
                let recovery = slot.generation
                let stopped = switched ? await stop(slot) : true
                let clean = stopped ? try await store.removeVersion(package.id, version: package.version) : false
                let staging = try await store.removeStaging(package.id)
                var restored = old
                if !(failure is CancellationError) { restored.errorCode = Self.errorCode(failure) }
                restored.transaction = clean && staging ? .none : .pendingCleanup; restored.candidateVersion = clean ? nil : package.version
                if switched { restored.dataVersion = max(old.dataVersion, candidate?.data.version ?? 0) }
                try await publish(slot, restored); slot.manifest = previousManifest
                slot.pendingManifest = nil
                if switched, let version = old.version, old.enabled, stopped, !superseded, slot.generation == recovery {
                    let manifest = try await store.readManifest(package.id, version: version)
                    try validate(manifest, dataVersion: old.dataVersion); try await activate(slot, manifest: manifest, generation: recovery)
                }
            }
            try await rollback.value; throw failure
        }
        // Commit has succeeded. A cleanup error must never roll back usable code.
        let finalize = Task {
            var cleanup = slot.installation
            let clean = try await removeVersion(package.id, cleanup.candidateVersion)
            let staging = try await store.removeStaging(package.id)
            if clean && staging { cleanup = Self.completedCleanup(cleanup) }
            else { cleanup.transaction = .pendingCleanup; cleanup.errorCode = "ModuleCleanupPending" }
            try await publish(slot, cleanup)
        }
        try await finalize.value
    }
    public func enable(_ id: String) async throws {
        try await initialize(); try await run(id, bindGeneration: true) { owner in try await owner.enableCore(owner.slot(id)) }
    }
    private func enableCore(_ slot: Slot) async throws {
        guard slot.installation.id != "dropspace.sample" else { throw DropSpaceError.invalid("ModuleNotOfficial") }
        guard let version = slot.installation.version else { throw DropSpaceError.unavailable("ModuleNotInstalled") }
        if slot.state == .running && slot.installation.enabled { return }
        guard !slot.installation.pendingUninstall, [.none, .pendingCleanup].contains(slot.installation.transaction) else { throw DropSpaceError.unavailable("ModuleCleanupPending") }
        let generation = retire(slot)
        guard await stop(slot) else { throw DropSpaceError.unavailable("ModuleStopUnconfirmed") }
        let manifest = try await store.readManifest(slot.installation.id, version: version)
        try validate(manifest, dataVersion: slot.installation.dataVersion)
        var value = slot.installation; value.enabled = true; value.errorCode = nil
        try await activate(slot, manifest: manifest, generation: generation, commit: value)
    }
    public func disable(_ id: String) async throws {
        try requireAlive()
        startupRetirements.insert(id); if let existing = slots[id] { retire(existing) }
        defer { startupRetirements.remove(id) }
        // Once UI and calls have been withdrawn, a disappearing settings view
        // or disconnected Agent must not strand an invisible running worker.
        try await Task {
            try await initialize()
            retire(try slot(id))
            try await finishRetirement(id, uninstall: false)
        }.value
    }
    public func uninstall(_ id: String) async throws {
        try await initialize()
        let target = try slot(id)
        guard !target.removing else { throw DropSpaceError.unavailable("ModuleDependencyInUse") }
        try requireUnused(id)
        target.removing = true
        defer { target.removing = false }
        retire(target)
        try await Task { try await finishRetirement(id, uninstall: true) }.value
    }
    private func finishRetirement(_ id: String, uninstall: Bool) async throws {
        try await run(id) { owner in
            if uninstall { try owner.requireUnused(id) }
            let slot = try owner.slot(id)
            var value = slot.installation; value.enabled = false
            // Even a persistence failure cannot leave a withdrawn worker running.
            do { try await owner.publish(slot, value) }
            catch { _ = await owner.stop(slot); throw error }
            guard await owner.stop(slot) else { throw DropSpaceError.unavailable("ModuleStopUnconfirmed") }
            guard uninstall else { return }
            if let prior = value.candidateVersion, prior != value.version, try await !owner.store.removeVersion(id, version: prior) { throw DropSpaceError.unavailable("ModuleCleanupPending") }
            let version = value.version; value.transaction = .cleaning; value.candidateVersion = version
            try await owner.publish(slot, value)
            let clean = try await owner.removeVersion(id, version)
            let staging = try await owner.store.removeStaging(id)
            value.version = nil; value.transaction = clean && staging ? .none : .pendingCleanup
            value.candidateVersion = clean ? nil : version; value.errorCode = clean && staging ? nil : "ModuleCleanupPending"
            try await owner.publish(slot, value); if clean { slot.manifest = nil }; owner.notify()
        }
    }
    /// A disabled package may still be the link between a running module
    /// and a required library. Visit every version once and check each edge.
    private func dependencies(of roots: [ModuleManifest]) -> [ModuleDependency] {
        var remaining = roots, visited = Set<String>(), result: [ModuleDependency] = []
        while let manifest = remaining.popLast() {
            guard visited.insert(manifest.id + "/" + manifest.version).inserted else { continue }
            for dependency in manifest.dependencies {
                result.append(dependency)
                if let installed = slots[dependency.id]?.manifest { remaining.append(installed) }
                if let pending = slots[dependency.id]?.pendingManifest { remaining.append(pending) }
            }
        }
        return result
    }
    private func requireUnused(_ id: String, replacement: String? = nil) throws {
        let roots = slots.values.compactMap { $0.installation.enabled ? $0.manifest : nil } + slots.values.compactMap(\.pendingManifest)
        for dependency in dependencies(of: roots) where dependency.id == id {
            guard let replacement, dependency.supports(replacement) else { throw DropSpaceError.unavailable("ModuleDependencyInUse") }
        }
    }
    private func reserveDependencies(_ slot: Slot, manifest: ModuleManifest, generation: Int) throws {
        try current(slot, generation)
        guard !slot.removing else { throw CancellationError() }
        if slot.pendingManifest == manifest { return }
        for dependency in dependencies(of: [manifest]) {
            guard dependency.id != manifest.id, let target = slots[dependency.id], !target.removing,
                  !target.installation.pendingUninstall, let installed = target.manifest, installed.version == target.installation.version,
                  dependency.supports(installed.version), target.pendingManifest.map({ dependency.supports($0.version) }) ?? true else {
                throw DropSpaceError.invalid("DependencyUnavailable:" + dependency.id)
            }
        }
        if slot.installation.version != manifest.version { try requireUnused(manifest.id, replacement: manifest.version) }
        slot.pendingManifest = manifest
    }
    private func activate(_ slot: Slot, manifest: ModuleManifest, generation: Int, commit: ModuleInstallation? = nil) async throws {
        try reserveDependencies(slot, manifest: manifest, generation: generation)
        slot.state = .starting; notify()
        let id = manifest.id, identity = UUID()
        let executable = try await store.versionDirectory(id, version: manifest.version).appendingPathComponent(manifest.entryPoint)
        let data = try await store.dataDirectory(id); try current(slot, generation)
        let worker = ModuleWorkerClient(guardian: guardian, executable: executable, dataDirectory: data, manifest: manifest,
            onExit: { [weak self] in Task { await self?.exited(id, identity: identity, generation: generation) } })
        slot.worker = worker; slot.workerID = identity
        do {
            try await call(slot, generation: generation) { try await worker.start() }
            let saved = try await store.readSettings(id)
            let settings = try ModuleContract.resolveSettings(manifest, saved: saved)
            if !settings.isEmpty { _ = try await call(slot, generation: generation) { try await worker.request("settings", payload: Self.payload(settings)) } }
            try current(slot, generation)
            guard await worker.processState().running else { throw DropSpaceError.unavailable("ModuleCrashed") }
            try current(slot, generation)
            guard slot.state == .starting else { throw DropSpaceError.unavailable("ModuleCrashed") }
            // Keep the previous manifest paired with the previous version until
            // the new worker has acknowledged all settings and its journal commits.
            if let commit { try await store.write(commit); slot.installation = commit }
            slot.manifest = manifest
            if slot.generation == generation && !disposed {
                if slot.state == .starting { slot.state = .running }
                else { slot.state = .faulted; slot.installation.errorCode = "ModuleCrashed" }
            }
            notify()
        } catch {
            let stopped = await stop(slot)
            if slot.generation == generation { slot.state = .faulted }
            guard stopped else { throw DropSpaceError.unavailable("ModuleStopUnconfirmed") }
            throw error
        }
    }
    private func exited(_ id: String, identity: UUID, generation: Int) {
        guard !disposed, let slot = slots[id], slot.workerID == identity, slot.generation == generation,
              slot.state == .running || slot.state == .starting else { return }
        slot.state = .faulted; slot.island = nil; slot.installation.errorCode = "ModuleCrashed"; scheduleExpiry(); notify()
    }
    private func stop(_ slot: Slot) async -> Bool {
        slot.island = nil; scheduleExpiry()
        if let worker = slot.worker {
            slot.state = .stopping; notify()
            guard await worker.stop() else { slot.state = .faulted; notify(); return false }
        }
        slot.worker = nil; slot.workerID = nil; slot.state = .stopped; notify(); return true
    }
    public func invoke(_ id: String, action: String, input: ModuleJSON = .object([]), expectedGeneration: Int? = nil) async throws -> ModuleReply {
        try await initialize(); let slot = try slot(id)
        guard id != "dropspace.sample", expectedGeneration == nil || expectedGeneration == slot.generation,
              slot.installation.enabled, slot.state == .running, let worker = slot.worker, let manifest = slot.manifest,
              slot.installation.version == manifest.version,
              manifest.ui.pages.flatMap(\.actions).contains(where: { $0.id == action }) else { throw DropSpaceError.unavailable("ModuleActionUnavailable") }
        let generation = slot.generation
        let reply = try await call(slot, generation: generation) { try await worker.request("action", payload: .object([.init("action", .string(action)), .init("input", input)])) }
        guard slot.state == .running else { throw CancellationError() }
        if let island = reply.island { try ModuleContract.validateIsland(island, manifest: manifest, now: Date()); slot.island = island; scheduleExpiry() }
        notify(); return reply
    }
    public func readSettings(_ id: String, expectedGeneration: Int? = nil) async throws -> [String: String] {
        try await initialize()
        let slot = try slot(id), generation = slot.generation
        guard let manifest = slot.manifest, !slot.installation.pendingUninstall, !slot.installation.hasUnknownDataFormat,
              expectedGeneration == nil || generation == expectedGeneration else { throw DropSpaceError.unavailable("ModuleNotInstalled") }
        let saved = try await store.readSettings(id)
        try current(slot, generation)
        return try ModuleContract.resolveSettings(manifest, saved: saved)
    }
    public func writeSetting(_ id: String, key: String, value: String) async throws {
        try await writeSettings(id, values: [key: value])
    }
    public func writeSettings(_ id: String, values changes: [String: String], expectedGeneration: Int? = nil) async throws {
        try await initialize()
        try await run(id, bindGeneration: true) { owner in
            let slot = try owner.slot(id), generation = slot.generation
            guard id != "dropspace.sample", slot.state == .running, slot.installation.enabled,
                  let worker = slot.worker, let manifest = slot.manifest, manifest.version == slot.installation.version,
                  expectedGeneration == nil || expectedGeneration == generation else { throw DropSpaceError.unavailable("ModuleNotRunning") }
            let saved = changes.count < manifest.ui.settings.count ? try await owner.store.readSettings(id) : [:]
            let values = try ModuleContract.resolveSettings(manifest, saved: saved, changes: changes)
            let payload = Self.payload(values)
            _ = try await owner.call(slot, generation: generation) { try await worker.request("settings", payload: payload) }
            do {
                try owner.current(slot, generation)
                try await owner.store.writeSettings(id, values: values)
            } catch {
                // Acknowledged settings must not diverge from the durable values.
                owner.retire(slot)
                _ = await owner.stop(slot)
                throw error
            }
        }
    }
    private static func payload(_ values: [String: String]) -> ModuleJSON { .object(values.sorted { $0.key < $1.key }.map { .init($0.key, .string($0.value)) }) }
    public func clearData(_ id: String, expected: ModuleSnapshot? = nil) async throws {
        try await initialize()
        try await run(id, clearingData: true, bindGeneration: true) { owner in
            let slot = try owner.slot(id)
            if let expected {
                guard expected.generation == slot.generation, expected.installation == slot.installation else {
                    throw DropSpaceError.unavailable("ModuleResultExpired")
                }
            }
            guard !slot.installation.enabled, slot.worker == nil else { throw DropSpaceError.unavailable("ModuleDisableBeforeDataRemoval") }
            try await owner.store.clearData(id)
            var value = slot.installation; value.dataVersion = slot.manifest?.data.version ?? 0; value.errorCode = nil
            try await owner.publish(slot, value)
        }
    }
    public func retryCleanup(_ id: String) async throws {
        try await initialize()
        try await run(id) { owner in
            let slot = try owner.slot(id), value = slot.installation
            guard value.transaction == .pendingCleanup else { return }
            let version = value.candidateVersion
            if version == value.version, version != nil, !value.pendingUninstall { throw DropSpaceError.invalid("ModuleStateInvalid") }
            let running = slot.state == .running && value.version != nil && value.version != version
            if !running, await !owner.stop(slot) { throw DropSpaceError.unavailable("ModuleStopUnconfirmed") }
            if let version, try await !owner.store.removeVersion(id, version: version) { throw DropSpaceError.unavailable("ModuleCleanupPending") }
            guard try await owner.store.removeStaging(id) else { throw DropSpaceError.unavailable("ModuleCleanupPending") }
            let completed = Self.completedCleanup(value); try await owner.publish(slot, completed)
            if completed.version == nil { slot.manifest = nil }
            if !running, completed.enabled, completed.version != nil, id != "dropspace.sample" { try await owner.enableCore(slot) }; owner.notify()
        }
    }
    private func scheduleExpiry() {
        expiry?.cancel(); expiry = nil
        guard !disposed, let deadline = slots.values.compactMap({ $0.island?.expiresAt }).min() else { return }
        expiry = Task { [weak self] in
            do { try await Task.sleep(for: .seconds(max(0.001, deadline.timeIntervalSinceNow))); await self?.expire() } catch {}
        }
    }
    private func expire() {
        for slot in slots.values where (slot.island?.expiresAt ?? .distantFuture) <= Date() { slot.island = nil }
        scheduleExpiry(); notify()
    }
    public func shutdown() async -> Bool {
        disposed = true; expiry?.cancel(); expiry = nil
        for slot in slots.values { retire(slot) }
        initialization?.cancel(); for operation in operations.values { operation.cancel() }
        _ = try? await initialization?.value
        let pending = Array(operations.values); for task in pending { _ = try? await task.value }
        var confirmed = true
        for slot in slots.values { if await !stop(slot) { confirmed = false } }
        await catalog.stop(); for observer in observers.values { observer.finish() }; observers.removeAll()
        return confirmed
    }
    public func diagnostics() -> (workers: Int, calls: Int, expiry: Bool) {
        (slots.values.filter { $0.worker != nil }.count, slots.values.reduce(0) { $0 + $1.calls.count }, expiry != nil)
    }
    private static func errorCode(_ error: any Error) -> String {
        let text = error.localizedDescription
        return text.utf16.count <= 256 && ["Module", "HostInterfaceRequired", "RequiredCapabilityMissing:", "DependencyUnavailable:"].contains(where: text.hasPrefix) ? text : "ModuleOperationFailed"
    }
}
