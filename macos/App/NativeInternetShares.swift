import SwiftUI
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

@MainActor @Observable final class NativeInternetShares {
    var showsPanel = false {
        didSet { if !showsPanel { select(nil) } }
    }
    private(set) var records: [InternetShareRecord] = []
    private(set) var selected: UUID?
    private(set) var descriptor: ShareDescriptor?
    private(set) var creating = false
    private(set) var revoking = false
    private(set) var progress: InternetShareProgress?
    private(set) var backendURL: URL?
    var showsQR = false
    var error: String?
    var feedbackKey: String?
    var isConfigured: Bool { backendURL != nil }
    var externallyConfigured: Bool { environmentValue != nil }
    private let environmentValue: String?
    private let service: InternetShareService
    private weak var model: WorkspaceModel?
    private var descriptors: [UUID: ShareDescriptor] = [:]
    private var creation: Task<ShareDescriptor, any Error>?
    private var revocation: Task<Void, any Error>?
    private var initialization: Task<Void, Never>?
    private var expiry: Task<Void, Never>?
    private var stopped = false

    init(model: WorkspaceModel) throws {
        self.model = model
        let environment = ProcessInfo.processInfo.environment
        environmentValue = environment["DROPSPACE_SHARE_BACKEND_URL"]
        let namespace = environment["DROPSPACE_DATA_DIRECTORY"].map { ".validation." + Digests.sha256(Data($0.utf8)).prefix(16) } ?? ""
        service = try InternetShareService(directory: model.paths.root.appendingPathComponent("InternetShares"), endpoint: nil,
            budget: model.downloadBudget, keys: KeychainStore(service: "io.github.airanluo-dot.DropSpace.InternetShare" + namespace))
        configure(settings: model.settings)
        initialization = Task { [weak self] in
            guard let self else { return }
            do { try await service.initialize(); await reload() }
            catch is CancellationError {}
            catch { self.error = error.localizedDescription }
        }
    }

    /// Changing the backend affects new shares only. Existing handles remain
    /// tied to their original origin and their original Keychain account.
    func configure(settings: AppSettings) {
        backendURL = ShareServiceAddress.parse(environmentValue ?? settings.internetShareBackendURL,
                                               environment: environmentValue != nil)
    }
    func reload() async {
        guard !stopped else { return }
        let now = Date()
        descriptors = descriptors.filter { $0.value.expiresAt > now }
        if let selected, descriptors[selected] == nil { descriptor = nil; showsQR = false }
        do {
            let values = try await service.records()
            guard !stopped else { return }
            records = values.sorted { $0.expiresAt > $1.expiresAt }
            let active = Set(records.filter { $0.state == .completed && $0.expiresAt > Date() }.map(\.id))
            descriptors = descriptors.filter { active.contains($0.key) }
            if let selected {
                if records.contains(where: { $0.id == selected }) {
                    descriptor = descriptors[selected]
                    if descriptor == nil { showsQR = false }
                } else {
                    self.selected = nil
                    descriptor = nil
                    showsQR = false
                }
            }
            scheduleExpiry()
        } catch is CancellationError {} catch { self.error = error.localizedDescription }
    }
    private func scheduleExpiry() {
        expiry?.cancel()
        let now = Date()
        guard let next = records.map(\.expiresAt).filter({ $0 > now }).min() else { expiry = nil; return }
        expiry = Task { [weak self] in
            do { try await Task.sleep(for: .seconds(next.timeIntervalSince(now))) } catch { return }
            await self?.reload()
        }
    }
    func select(_ id: UUID?) {
        selected = id
        descriptor = id.flatMap { descriptors[$0] }.flatMap { $0.expiresAt > Date() ? $0 : nil }
        showsQR = false
        feedbackKey = nil
        error = nil
    }
    func create(_ items: [DropItem]) {
        guard !stopped, !creating, let model else { return }
        showsPanel = true
        select(nil)
        guard model.settings.enableInternetSharing, isConfigured else { return }
        Task { [weak self] in
            guard let self else { return }
            do {
                let result = try await createShare(items)
                if showsPanel { select(result.id); feedbackKey = "ShareReadyTitle" }
            } catch is CancellationError { feedbackKey = "ActionCancelled" }
            catch { self.error = error.localizedDescription }
        }
    }
    func createShare(_ items: [DropItem], lifetime: TimeInterval = 86_400) async throws -> ShareDescriptor {
        guard !stopped, let model else { throw CancellationError() }
        guard !creating, !revoking else { throw DropSpaceError.unavailable(model.ui("TransferBusyContent")) }
        guard model.settings.enableInternetSharing, let backendURL else { throw DropSpaceError.unavailable(model.ui("NetworkActionSetupRequired")) }
        creating = true
        defer { creating = false; progress = nil; creation = nil }
        let task = Task { [self] in
            let sources = try await model.shareSources(items)
            try Task.checkCancellation()
            guard !stopped, self.backendURL == backendURL, model.settings.enableInternetSharing else { throw CancellationError() }
            let result = try await service.create(sources, enabled: true, lifetime: lifetime, using: backendURL) {
                [weak self] value in await self?.report(value)
            }
            if Task.isCancelled || stopped {
                let cleanup = Task { try await self.service.revoke(result.id) }
                try await cleanup.value
                throw CancellationError()
            }
            return result
        }
        creation = task
        do {
            let value = try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
            descriptors[value.id] = value
            await reload()
            return value
        } catch {
            await reload()
            throw error
        }
    }
    private func report(_ value: InternetShareProgress) { progress = value }
    func cancel() { creation?.cancel(); revocation?.cancel() }
    func copy() {
        guard let descriptor, descriptor.expiresAt > Date(), let model else { return }
        Task { [weak self] in
            do {
                try await model.copyShare(descriptor)
                if self?.selected == descriptor.id { self?.feedbackKey = "ItemCopied" }
            } catch is CancellationError {} catch { self?.error = error.localizedDescription }
        }
    }
    func toggleQR() {
        guard let descriptor, descriptor.expiresAt > Date() else { showsQR = false; return }
        showsQR.toggle()
    }
    func revoke(_ id: UUID) {
        Task { [weak self] in
            guard let self else { return }
            do {
                let result = try await revokeShare(id)
                if selected == nil || selected == id { feedbackKey = result ? "RevokeShareCompleted" : "ActionUnavailable" }
            } catch is CancellationError { feedbackKey = "ActionCancelled" }
            catch { self.error = error.localizedDescription }
        }
    }
    func revokeShare(_ id: UUID) async throws -> Bool {
        guard !stopped, let model else { throw CancellationError() }
        guard !creating, !revoking else { throw DropSpaceError.unavailable(model.ui("TransferBusyContent")) }
        revoking = true; error = nil; feedbackKey = nil
        defer { revoking = false; revocation = nil }
        guard try await service.records().contains(where: { $0.id == id }) else { return false }
        try Task.checkCancellation()
        if selected == id { descriptor = nil; showsQR = false }
        let task = Task { try await service.revoke(id) }
        revocation = task
        do {
            try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
            descriptors[id] = nil
            await reload()
            return true
        } catch {
            await reload()
            throw error
        }
    }
    func shutdown() async -> Bool {
        stopped = true
        expiry?.cancel(); creation?.cancel(); revocation?.cancel(); initialization?.cancel()
        let retired = await service.shutdown()
        if retired { _ = await creation?.result; _ = await revocation?.result; await initialization?.value }
        descriptor = nil; descriptors.removeAll(); showsQR = false
        return retired
    }
}

struct InternetSharesButton: View {
    @Bindable var shares: NativeInternetShares
    let model: WorkspaceModel
    var body: some View {
        Button(model.ui("Mac.InternetManage"), systemImage: "lock.shield") { shares.showsPanel = true }
            .accessibilityIdentifier("InternetSharesButton")
            .sheet(isPresented: $shares.showsPanel) { InternetSharesView(shares: shares, model: model) }
    }
}

private struct InternetSharesView: View {
    @Bindable var shares: NativeInternetShares
    let model: WorkspaceModel
    @State private var revokeTarget: InternetShareRecord?
    private var ui: Localizer { model.ui }
    var body: some View {
        ShareSheet(ui: ui, title: ui("InternetSharingTitle.Text"), symbol: "lock.shield", feedback: shares.feedbackKey,
                   error: shares.error, close: { shares.showsPanel = false }) {
            if !shares.isConfigured {
                Text(ui(shares.externallyConfigured ? "Mac.InternetBackendMissing" : "Mac.ShareSetup"))
                    .accessibilityIdentifier("InternetBackendUnavailable")
            }
            if !model.settings.enableInternetSharing { Text(ui("Mac.InternetDisabled")).foregroundStyle(.secondary) }
            if !model.settings.enableInternetSharing || !shares.isConfigured {
                Button(ui("DevicesSharingSection.Text") + "…", systemImage: "gearshape") {
                    shares.showsPanel = false
                    model.settingsSection = "Devices"
                    model.openSettings?()
                }
            }
            if shares.creating || shares.revoking { activity }
            if shares.records.isEmpty {
                if !shares.creating { Text(ui("Mac.InternetEmpty")).foregroundStyle(.secondary) }
            } else {
                List(selection: controlBinding(get: { shares.selected }, set: shares.select)) {
                    ForEach(shares.records) { record in
                        VStack(alignment: .leading, spacing: 2) {
                            ShareRow(ui: ui, name: record.displayName, count: record.itemCount, bytes: record.totalBytes, expires: record.expiresAt)
                            Text(ui("Mac.InternetState." + record.state.rawValue) + " · " + (record.endpoint.host ?? ""))
                                .font(.caption).foregroundStyle(.secondary)
                        }.tag(record.id)
                    }
                }.frame(height: min(192, CGFloat(shares.records.count) * 76 + 18)).accessibilityIdentifier("InternetSharesList")
            }
            if let record = shares.records.first(where: { $0.id == shares.selected }) {
                if let descriptor = shares.descriptor {
                    Text(ui("EncryptedShareReady")).font(.callout)
                    ShareLinkActions(ui: ui, descriptor: descriptor, showsQR: shares.showsQR, copy: shares.copy,
                                     toggleQR: shares.toggleQR, revoke: { revokeTarget = record })
                        .disabled(shares.creating || shares.revoking)
                } else if !shares.revoking {
                    if record.state == .completed { Text(ui("Mac.InternetLinkNotRetained")).font(.caption) }
                    if let error = record.error { Text(verbatim: error).font(.caption).foregroundStyle(.red).textSelection(.enabled) }
                    if let error = record.cleanupError { Text(verbatim: error).font(.caption).foregroundStyle(.red).textSelection(.enabled) }
                    if record.state == .revoked {
                        Button(ui("ModuleRetryCleanup"), systemImage: "arrow.clockwise") { shares.revoke(record.id) }
                    } else {
                        Button(ui("RevokeShareButton"), role: .destructive) { revokeTarget = record }.disabled(shares.creating)
                    }
                }
            }
        }
        .confirmationDialog(ui("RevokeShareTitle"), isPresented: controlBinding(
            get: { revokeTarget != nil }, set: { if !$0 { revokeTarget = nil } }
        ), presenting: revokeTarget) { target in
            Button(ui("RevokeShareButton"), role: .destructive) { shares.revoke(target.id) }
        } message: { target in Text(target.displayName + "\n" + ui("RevokeShareContent")) }
        .task { await shares.reload() }
    }
    private var activity: some View {
        HStack(spacing: 12) {
            switch shares.progress {
            case let .uploading(sent, total), let .staging(sent, total):
                VStack(alignment: .leading, spacing: 6) {
                    Text(ui(progressKey))
                    TransferProgress(ui: ui, current: sent, total: total, pending: true)
                }
            default:
                ProgressView().controlSize(.small)
                Text(ui(progressKey))
                Spacer()
            }
            Button(ui("CommonCancel"), systemImage: "xmark.circle") { shares.cancel() }
        }
    }
    private var progressKey: String {
        if shares.revoking { return "Mac.Revoking" }
        switch shares.progress {
        case .staging, .none: return "FileTransferPreparing"
        case .waiting: return "Mac.WaitingForSlot"
        case .creating: return "Mac.InternetState.creating"
        case .uploading: return "Mac.InternetState.uploading"
        case .cleaning: return "Mac.InternetWorking"
        }
    }
}
