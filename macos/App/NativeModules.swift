import Foundation
import Observation
import DropSpaceCore
import DropSpaceInfrastructure

@MainActor @Observable final class NativeModules {
    let runtime: FeatureModuleRuntime
    private(set) var snapshots: [ModuleSnapshot] = []
    private(set) var packages: [OfficialModulePackage] = []
    private(set) var busy = Set<String>()
    private(set) var retiring = Set<String>()
    var error: String?
    var onChange: (() -> Void)?
    private var observation: Task<Void, Never>?
    private var jobs: [UUID: Task<Void, Never>] = [:]
    private var installs: [String: UUID] = [:]
    private struct Contribution: Equatable {
        let id: String
        let generation: Int
        let island: ModuleIslandContent?
    }
    init(directory: URL, budget: DownloadBudget) throws {
        let store = ModulePackageStore(root: directory, budget: budget)
        let catalog = try OfficialModuleCatalog(budget: budget)
        runtime = FeatureModuleRuntime(store: store, catalog: catalog,
            guardian: Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/module-guardian"))
    }
    func start() async {
        observation = Task { [weak self, runtime] in
            for await values in await runtime.updates() {
                guard let self, !Task.isCancelled else { return }
                let previous = self.published
                snapshots = values
                if previous != published { onChange?() }
            }
        }
        do { try await runtime.initialize(); packages = await runtime.availablePackages() }
        catch { self.error = error.localizedDescription }
    }
    var active: [ModuleSnapshot] { snapshots.filter(\.visible) }
    private var published: [Contribution] {
        active.map { .init(id: $0.installation.id, generation: $0.generation, island: $0.island) }
    }
    var contributions: [ModuleSnapshot] { active.filter { $0.island != nil } }
    var refreshing: Bool { busy.contains("@catalog") }
    func refresh() { perform("@catalog") { runtime in try await runtime.refreshCatalog() } }
    func refreshCatalog() async throws {
        try await runtime.refreshCatalog()
        packages = await runtime.availablePackages()
    }
    func install(_ id: String) { perform(id, install: true) { try await $0.install(id) } }
    func cancelInstall(_ id: String) {
        if let token = installs[id] { jobs[token]?.cancel() }
        else { Task { await runtime.cancelInstall(id) } }
    }
    func enable(_ id: String) { perform(id) { try await $0.enable(id) } }
    func disable(_ id: String) { perform(id, retire: true) { try await $0.disable(id) } }
    func uninstall(_ id: String) { perform(id, retire: true) { try await $0.uninstall(id) } }
    func cleanup(_ id: String) { perform(id) { try await $0.retryCleanup(id) } }
    func clearData(_ selected: ModuleSnapshot) {
        let id = selected.installation.id
        perform(id) { try await $0.clearData(id, expected: selected) }
    }
    private func perform(_ id: String, retire: Bool = false, install: Bool = false,
                         _ operation: @escaping @Sendable (FeatureModuleRuntime) async throws -> Void) {
        guard !retiring.contains(id), retire || !busy.contains(id) else { return }
        if retire { retiring.insert(id) } else { busy.insert(id) }
        let token = UUID(); error = nil
        if install { installs[id] = token }
        jobs[token] = Task { [weak self, runtime] in
            guard let self else { return }
            defer {
                jobs[token] = nil
                if install { installs[id] = nil }
                if retire { retiring.remove(id) } else { busy.remove(id) }
            }
            do { try await operation(runtime) } catch is CancellationError { } catch { self.error = error.localizedDescription }
            packages = await runtime.availablePackages()
        }
    }
    func shutdown() async -> Bool {
        observation?.cancel(); observation = nil
        let owned = Array(jobs.values); for job in owned { job.cancel() }
        let stopped = await runtime.shutdown(); for job in owned { await job.value }; return stopped
    }
}

extension WorkspaceModel {
    var selectedModule: (manifest: ModuleManifest, page: ModulePage?)? {
        guard section.hasPrefix("module:"), let modules else { return nil }
        let parts = section.dropFirst(7).split(separator: "/", omittingEmptySubsequences: false)
        guard parts.count == 2, let snapshot = modules.active.first(where: { $0.installation.id == parts[0] }), let manifest = snapshot.manifest else { return nil }
        if parts[1] == "@settings", !manifest.ui.settings.isEmpty { return (manifest, nil) }
        guard let page = manifest.ui.pages.first(where: { $0.id == parts[1] }) else { return nil }; return (manifest, page)
    }
    func selectModule(_ manifest: ModuleManifest, page: ModulePage?) {
        if !section.hasPrefix("module:") { moduleReturnSection = section }
        section = "module:" + manifest.id + "/" + (page?.id ?? "@settings"); openMainWindow?()
    }
    func closeModule() { section = moduleReturnSection }
}
