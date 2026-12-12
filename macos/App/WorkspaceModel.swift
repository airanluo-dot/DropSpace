import AppKit
import SwiftUI
import Observation
import ServiceManagement
import Quartz
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

@MainActor @Observable final class WorkspaceModel {
    var settings = AppSettings()
    var items: [DropItem] = [] { didSet { projectBatches() } }
    var fullyPinnedBatches = Set<UUID>()
    var batchProjection = BatchProjection(items: [], expanded: [])
    var islandRecent: [DropItem] = []
    var recentFiles: NativeFileRelay?
    let referenceWindow = NativeReferenceWindow()
    var islandSpace: [DropItem] = []
    var islandSpaceCount = 0
    var islandClipboard: [DropItem] = []
    var selection = Set<UUID>() { didSet { refreshSelection() } }
    private(set) var selected: [DropItem] = []
    var expandedBatches = Set<UUID>() { didSet { projectBatches() } }
    var section = "space"
    var settingsSection = "General"
    var search = ""
    var kindFilter: ItemKind?
    var statusFilter: ItemStatus?
    var sourceFilter: ItemSource?
    var pinnedFilter = false
    var nextCursor: ItemCursor?
    var loadingItems = false
    var queryFailed = false
    var error: String?
    var status: String?
    private(set) var ready = false
    private(set) var upgradingWorkspace = false
    private(set) var startupFailure: String?
    @ObservationIgnored private var startupTask: Task<Void, Never>?
    var savingSettings = false
    private var settingsTask: Task<Void,Never>?
    var undoReceipt: UndoReceipt?
    var clearRequest: ClipboardClearRequest?
    var showsOnboarding = false
    var showsTextIntake = false
    let imageExport: NativeImageExport
    var hashResult: String?
    var hashOutputURL: URL?
    var lastOutput: URL?
    var previewItem: DropItem?
    var previewURL: URL? {
        didSet { if previewURL == nil { previewItem = nil } }
    }
    var textPreview: DropItem?
    var store: ItemStore?
    let paths: StoragePaths
    let preferences: SettingsStore
    let payloads: PayloadStore
    let actions: ItemActions
    let actionJobs = NativeActionJobs()
    let fileReferences = FileReferenceService()
    var clipboard: ClipboardCapture?
    var refreshTask: Task<Void,Never>?
    var undoTask: Task<Void,Never>?
    @ObservationIgnored var islandItemsTask: Task<Void, Never>?
    @ObservationIgnored var previewTask: Task<Void, Never>?
    @ObservationIgnored var refreshGeneration = 0
    @ObservationIgnored var queryGeneration = 0
    @ObservationIgnored var previousQuery: ItemQuery?
    var hasMoreItems: Bool { nextCursor != nil }
    var openMainWindow: (() -> Void)?
    var openSettings: (() -> Void)?
    var requestQuit: (() -> Void)?
    var island: IslandController?
    let hotkey = GlobalHotkey()
    let musicWindowHotkey = GlobalHotkey(identifier: 2)
    let musicWindow = NativeMusicWindow()
    let qqMusicLogin = QQMusicLoginWindow()
    let agentAccess = NativeAgentAccess()
    struct PendingIntake { let urls: [URL]; let acquisition: String }
    var pendingIntake: [PendingIntake] = []
    private var pendingText: [(text: String, acquisition: String)] = []
    private var pendingImages: [(data: Data, acquisition: String)] = []
    var intakeCounts: (accepted: Int, rejected: Int)? {
        didSet { intakeNoticeID = UUID() }
    }
    private(set) var intakeNoticeID = UUID()
    @ObservationIgnored private var intakeTasks: [UUID: Task<Void, Never>] = [:]
    var searchFocusRequest = UUID()
    var listFocusRequest = UUID()
    let media = NativeMediaService()
    let musicRestart = NativeMusicRestart()
    var neteaseControls: NativeNeteaseControls { media.neteaseControls }
    private var musicSuspended = false
    let spectrum = NativeSpectrumService()
    let activities = NativeSystemActivities()
    let downloadBudget = DownloadBudget()
    @ObservationIgnored lazy var downloadLimits = DownloadLimitEditor(model: self)
    var downloads: DownloadManager?
    var updates: NativeUpdateService?
    var lyrics: NativeLyricsService?
    var aiModels: NativeAIModels?
    var modules: NativeModules?
    var devices: NativeDevices?
    var shares: NativeShares?
    var internetShares: NativeInternetShares?
    var promisedFiles: NativePromisedFiles?
    var isQuitting = false
    var moduleReturnSection = "space"
    var ui: Localizer { Localizer(settings.language) }
    func openComponentSettings() { settingsSection = "DLC"; openSettings?() }
    private func projectBatches() {
        batchProjection = BatchProjection(items: items, expanded: expandedBatches)
        if !selection.isEmpty { selection.formIntersection(batchProjection.visible.map(\.id)) }
    }
    private func refreshSelection() {
        selected = selection.isEmpty ? [] : batchProjection.visible.filter { selection.contains($0.id) }
    }
    func toggleBatch(_ id: UUID) {
        if !expandedBatches.insert(id).inserted { expandedBatches.remove(id) }
    }
    init() {
        let path = ProcessInfo.processInfo.environment["DROPSPACE_DATA_DIRECTORY"].map { URL(fileURLWithPath: $0,isDirectory: true) }
        paths = StoragePaths(root: path)
        preferences = SettingsStore(file: paths.settings)
        payloads = PayloadStore(directory: paths.payloads)
        actions = ItemActions(payloads: payloads, references: fileReferences)
        let imageActions = actions
        imageExport = NativeImageExport(
            readSize: { try await imageActions.imageSize($0) },
            export: { try await imageActions.image($0.item, format: $0.format, width: $0.width, height: $0.height,
                                                 stripMetadata: true, keepAspectRatio: $0.keepAspect,
                                                 outputSuffix: $0.action == .resizeImage ? "resized" : "converted", directory: $0.directory) })
        imageExport.onCommit = { [weak self] url, action in
            _ = await self?.registerOutput(url, operation: action.rawValue)
        }
        imageExport.onOutput = { [weak self] in self?.lastOutput = $0 }
    }
    func start() async {
        guard !ready, !isQuitting else { return }
        if let startupTask { await startupTask.value; return }
        startupFailure = nil
        upgradingWorkspace = false
        let task = Task {
            defer { startupTask = nil }
            await openWorkspace()
        }
        startupTask = task
        await task.value
    }

    private func openWorkspace() async {
        do {
            settings = try await preferences.load()
            applyAppearance(settings.theme)
            let directory = paths.root
            let onUpgrade: @Sendable () -> Void = { [weak self] in
                Task { @MainActor in self?.upgradingWorkspace = true }
            }
            try Task.checkCancellation()
            let store = try await Task.detached(priority: .userInitiated) {
                try ItemStore(directory: directory, onUpgrade: onUpgrade)
            }.value
            try Task.checkCancellation()
            try await downloadBudget.configure(settings)
            let manager = try DownloadManager(directory: directory.appendingPathComponent("Downloads"), budget: downloadBudget)
            try await store.recoverAfterLaunch()
            try await store.applyRetention(days: settings.retentionDays, count: settings.retentionItemCount)
            try await payloads.reconcile(store)
            let pendingUndo = try await store.pendingUndo()
            try Task.checkCancellation()
            let relay = NativeFileRelay(store: store, dataRoot: directory)
            relay.onChange = { [weak self] in self?.refresh() }
            relay.onFailure = { [weak self] key in self?.error = self?.ui(key) }
            do { try await relay.start(settings.recentFiles) }
            catch { await relay.shutdown(); throw error }
            // Publish the workspace only after all retryable storage operations have succeeded.
            self.store = store
            recentFiles = relay
            downloads = manager
            await manager.setCompletionHandler { [weak self] output in
                await self?.finishedDownload(output)
            }
            await manager.activate()
            promisedFiles = NativePromisedFiles(importer: PromisedFileImporter(store: store, payloads: payloads, references: fileReferences))
            promisedFiles?.onChange = { [weak self] in self?.refresh() }
            await promisedFiles?.activate()
            undoReceipt = pendingUndo; scheduleUndo()
            guard !isQuitting else { return }
            let captureBoard: NSPasteboard
            #if DEBUG
            if ProcessInfo.processInfo.environment["DROPSPACE_DATA_DIRECTORY"] != nil,
               let name = ProcessInfo.processInfo.environment["DROPSPACE_VALIDATION_PASTEBOARD"], name.hasPrefix("DropSpace.Validation.") {
                captureBoard = NSPasteboard(name: .init(name))
            } else { captureBoard = .general }
            #else
            captureBoard = .general
            #endif
            let clipboard = ClipboardCapture(store: store, payloads: payloads, pasteboard: captureBoard, references: fileReferences)
            self.clipboard = clipboard
            clipboard.onChange = { [weak self] in self?.refresh(affectedSource: .clipboard) }
            clipboard.onError = { [weak self] message in self?.error = message }
            ready = true; section = settings.launchPage
            refresh()
            let pending = pendingIntake; pendingIntake.removeAll()
            for request in pending { intake(request.urls, acquisition: request.acquisition) }
            let texts = pendingText; pendingText.removeAll()
            for request in texts { addText(request.text, acquisition: request.acquisition) }
            let images = pendingImages; pendingImages.removeAll()
            for request in images { addImage(request.data, acquisition: request.acquisition) }
            showsOnboarding = !settings.privacyChoicesCompleted
            try await clipboard.configure(settings)
            island = IslandController(model: self)
            musicWindow.onVisibilityChanged = { [weak self] active in self?.island?.refresh(musicWindowActivated: active) }
            activities.onChange = { [weak self] in self?.island?.activityChanged() }
            await activities.configure(settings.systemActivities)
            hotkey.action = { [weak self] in self?.island?.showFromHotkey() }
            musicWindowHotkey.action = { [weak self] in
                guard let self, !isQuitting else { return }
                musicWindow.show(self)
            }
            do { try registerShortcuts(settings) } catch { self.error = error.localizedDescription }
            aiModels = optionalService { try NativeAIModels(directory: directory.appendingPathComponent("Models"), budget: downloadBudget) }
            lyrics = NativeLyricsService(budget: downloadBudget, dataDirectory: directory, models: aiModels?.store)
            aiModels?.beforeChange = { [weak self] in await self?.lyrics?.stop() }
            aiModels?.afterChange = { [weak self] in
                guard let self, !musicSuspended, !isQuitting else { return }; lyrics?.configure(snapshot: media.snapshot, settings: settings.lyrics, target: settings.lyricsTranslationTarget, refresh: true, resetExecution: true)
            }
            await aiModels?.retryCleanup()
            spectrum.onPresentationChange = { [weak self] in self?.island?.refresh() }
            media.onChange = { [weak self] snapshot in
                guard let self, !musicSuspended, !isQuitting else { return }; lyrics?.configure(snapshot: snapshot, settings: settings.lyrics, target: settings.lyricsTranslationTarget)
                spectrum.configure(snapshot: snapshot, settings: settings); island?.refresh()
            }
            media.configureDownloads(downloadBudget)
            media.start(settings: settings)
            updates = NativeUpdateService(dataDirectory: paths.root, budget: downloadBudget)
            updates?.onChecked = { [weak self] date in self?.update { $0.lastUpdateCheck = date } }
            updates?.onInstall = { [weak self] in self?.requestQuit?() }
            modules = optionalService { try NativeModules(directory: directory.appendingPathComponent("Modules"), budget: downloadBudget) }
            modules?.onChange = { [weak self] in
                guard let self else { return }
                if section.hasPrefix("module:"), selectedModule == nil { closeModule() }
                island?.refresh()
            }
            await modules?.start()
            devices = optionalService {
                try NativeDevices(directory: directory.appendingPathComponent("DropLink"),
                                  validationNamespace: ProcessInfo.processInfo.environment["DROPSPACE_DATA_DIRECTORY"],
                                  capture: clipboard, payloads: payloads, resolveReference: { [weak self] item in
                    guard let self else { throw CancellationError() }
                    return try await checkedContentURL(item)
                })
            }
            devices?.onPaired = { [weak self] peer in
                self?.update { value in value.setClipboardMode(value.defaultClipboardSyncMode, for: peer.id) }
            }
            devices?.onUnpaired = { [weak self] id in self?.update { $0.setClipboardMode(nil, for: id) } }
            devices?.onError = { [weak self] in self?.error = $0 }
            devices?.onReceive = { [weak self, store] message in
                guard let self else { throw CancellationError() }
                let item = try FileIntake.handoff(message, settings: settings)
                try Task.checkCancellation(); try await store.insert([item]); refresh()
            }
            do { try await devices?.configure(settings) } catch { self.error = error.localizedDescription }
            shares = optionalService { try NativeShares(model: self) }
            internetShares = optionalService { try NativeInternetShares(model: self) }
            await agentAccess.start(model: self)
            guard !isQuitting else { return }
            try NativeUpdateService.acknowledgeLaunch(dataDirectory: paths.root)
            updates?.configure(settings)
            refresh()
        } catch {
            guard !isQuitting else { return }
            if ready { self.error = error.localizedDescription }
            else { startupFailure = error.localizedDescription }
        }
    }

    private func optionalService<T>(_ create: () throws -> T) -> T? {
        do { return try create() }
        catch { self.error = error.localizedDescription; return nil }
    }
    private func applyAppearance(_ theme: Theme) {
        NSApp.appearance = theme == .system ? nil : NSAppearance(named: theme == .dark ? .darkAqua : .aqua)
    }
    private func registerShortcuts(_ value: AppSettings, replacing old: AppSettings? = nil) throws {
        let changes = [(hotkey, value.quickPanelHotkey, old?.quickPanelHotkey),
                       (musicWindowHotkey, value.musicWindowHotkey, old?.musicWindowHotkey)]
            .filter { $0.1 != $0.2 }
        // Free both old bindings before an exchange. A conflict on startup
        // must leave the other independently usable shortcut registered.
        for (key, _, _) in changes { key.unregister() }
        var firstError: Error?
        for (key, gesture, _) in changes where !gesture.isEmpty {
            do { try key.register(gesture) }
            catch { firstError = firstError ?? error }
        }
        if let firstError { throw firstError }
    }
    private func save(_ proposed: AppSettings) async throws {
        savingSettings = true; defer { savingSettings = false }
        let old = settings
        let previousLoginStatus = SMAppService.mainApp.status
        do {
            let value = try proposed.validated()
            try registerShortcuts(value, replacing: old)
            if value.startAtLogin != old.startAtLogin || (!old.privacyChoicesCompleted && value.privacyChoicesCompleted && value.startAtLogin) {
                if value.startAtLogin { try SMAppService.mainApp.register() }
                else if SMAppService.mainApp.status == .enabled || SMAppService.mainApp.status == .requiresApproval { try await SMAppService.mainApp.unregister() }
            }
            try await clipboard?.configure(value)
            try await devices?.configure(value)
            try await downloadBudget.configure(value)
            try await preferences.save(value)
            settings = value; media.start(settings: value); island?.refresh(); updates?.configure(value)
            internetShares?.configure(settings: value)
            if !musicSuspended {
                spectrum.configure(snapshot: media.snapshot, settings: value)
                lyrics?.configure(snapshot: media.snapshot, settings: value.lyrics, target: value.lyricsTranslationTarget)
            }
            await activities.configure(value.systemActivities, requestPermission: value.systemActivities.showApplicationNotifications && !old.systemActivities.showApplicationNotifications)
            applyAppearance(value.theme)
            if value.language != old.language { referenceWindow.refreshTitle() }
            showsOnboarding = !value.privacyChoicesCompleted
            self.error = nil
            if value.recentFiles != old.recentFiles { await recentFiles?.configure(value.recentFiles) }
            if value.retentionDays != old.retentionDays || value.retentionItemCount != old.retentionItemCount {
                await applyClipboardRetention()
            }
        } catch {
            try? await downloadBudget.configure(old)
            try? await clipboard?.configure(old)
            try? await devices?.configure(old)
            try? registerShortcuts(old, replacing: proposed)
            if SMAppService.mainApp.status != previousLoginStatus {
                if previousLoginStatus == .enabled || previousLoginStatus == .requiresApproval { try? SMAppService.mainApp.register() }
                else { try? await SMAppService.mainApp.unregister() }
            }
            throw error
        }
    }
    private func enqueueSettings(_ change: (inout AppSettings) -> Void) -> Task<Void, Error> {
        let baseline = settings; var requested = baseline; change(&requested)
        let previous = settingsTask
        let operation = Task { [weak self] in
            await previous?.value
            guard let self else { throw CancellationError() }
            try await save(SettingsMerge.merge(baseline: baseline, requested: requested, latest: settings))
        }
        settingsTask = Task { [weak self] in
            do { try await operation.value }
            catch { self?.error = error.localizedDescription }
        }
        return operation
    }
    func updateChecked(_ change: (inout AppSettings) -> Void) async throws {
        try await enqueueSettings(change).value
    }
    @discardableResult func update(_ change: (inout AppSettings) -> Void) -> Task<Void, Never> {
        _ = enqueueSettings(change)
        return settingsTask!
    }
    func intake(_ urls: [URL]) {
        intake(urls, acquisition: "file-drop")
    }
    func intake(_ urls: [URL], acquisition: String) {
        guard !isQuitting else { return }
        guard ready else { pendingIntake.append(.init(urls: urls, acquisition: acquisition)); return }
        let id = UUID()
        intakeTasks[id] = Task {
            defer { intakeTasks.removeValue(forKey: id) }
            do {
                guard let store else { return }
                let configuration = settings
                var result = try await fileReferences.prepare(urls,source: .space,settings: configuration)
                for index in result.items.indices { result.items[index].batchAcquisition = acquisition }
                try Task.checkCancellation(); guard !isQuitting else { throw CancellationError() }
                let committed = try await store.insertFileCandidates(result.items)
                try Task.checkCancellation(); guard !isQuitting else { throw CancellationError() }
                if undoReceipt != nil { undoReceipt = try await store.pendingUndo(); scheduleUndo() }
                intakeCounts = (committed.items.count, committed.rejected + result.failures.count)
                if !result.failures.isEmpty { error = result.failures.joined(separator: "\n") }
                refresh()
            } catch is CancellationError {} catch { self.error = error.localizedDescription }
        }
    }
    func intakePromised(_ receivers: [NSFilePromiseReceiver]) -> Bool {
        guard ready, !isQuitting, let promisedFiles else { return false }
        return promisedFiles.receive(receivers, settings: settings)
    }
    func addText(_ text: String) {
        addText(text, acquisition: "manual-text-url")
    }
    func addText(_ text: String, acquisition: String) {
        guard !isQuitting else { return }
        guard ready else { pendingText.append((text, acquisition)); return }
        let id = UUID()
        intakeTasks[id] = Task {
            defer { intakeTasks.removeValue(forKey: id) }
            do {
                guard let store else { return }
                let configuration = settings
                var item = try await Task.detached(priority: .userInitiated) {
                    try FileIntake.text(text, source: .space, settings: configuration)
                }.value
                item.batchID = UUID(); item.batchIndex = 0; item.batchCount = 1; item.batchAcquisition = acquisition
                try Task.checkCancellation(); guard !isQuitting else { throw CancellationError() }
                try await store.insert([item])
                try Task.checkCancellation(); guard !isQuitting else { throw CancellationError() }
                refresh()
            } catch is CancellationError {} catch { self.error = error.localizedDescription }
        }
    }
    func addImage(_ data: Data) { addImage(data, acquisition: "image-drop") }
    func addImage(_ data: Data, acquisition: String) {
        guard !isQuitting else { return }
        guard ready, let store else { pendingImages.append((data, acquisition)); return }
        let id = UUID(), configuration = settings
        intakeTasks[id] = Task {
            defer { intakeTasks[id] = nil }
            do {
                let (details, hash) = try await Task.detached(priority: .userInitiated) {
                    try (FileIntake.imageInfo(data, settings: configuration), Digests.sha256(data))
                }.value
                try Task.checkCancellation()
                let name = try await payloads.write(data, extension: details.suffix)
                var item = DropItem(source: .space, kind: .image, title: ui(ItemKind.image.labelResource),
                                    payloadPath: name, fingerprint: hash, batchID: id)
                item.image = ImageDetails(width: details.width, height: details.height, bytes: Int64(data.count))
                item.batchIndex = 0; item.batchCount = 1; item.batchAcquisition = acquisition
                do { try Task.checkCancellation(); try await store.insert([item]) }
                catch { try? await payloads.remove(name); throw error }
                intakeCounts = (1, 0)
                refresh()
            } catch is CancellationError { }
            catch { self.error = error.localizedDescription }
        }
    }
    func chooseFiles() { chooseFiles(foldersOnly: false) }
    func chooseFiles(foldersOnly: Bool) {
        let panel = NSOpenPanel(); panel.canChooseDirectories = true; panel.canChooseFiles = !foldersOnly; panel.allowsMultipleSelection = true
        panel.begin { [weak self] response in if response == .OK { self?.intake(panel.urls, acquisition: foldersOnly ? "folder-picker" : "file-picker") } }
    }
    func download(_ url: URL) {
        Task { do {
            let directory = settings.defaultDownloadDirectory.isEmpty ? FileManager.default.urls(for: .downloadsDirectory,in: .userDomainMask)[0] : URL(fileURLWithPath: settings.defaultDownloadDirectory)
            _ = try await downloads?.add(source: url,directory: directory)
        } catch { self.error = error.localizedDescription } }
    }
    func reconnectMusic() {
        guard ready, !isQuitting else { return }
        musicRestart.begin { [weak self] in
            guard let self else { throw CancellationError() }
            musicSuspended = true; media.suspend()
            defer {
                musicSuspended = false
                if !isQuitting {
                    media.resume()
                    // Stop reset the query fence: same-track recovery must reload
                    // while still allowing the persistent lyric cache to be used.
                    lyrics?.resumeAfterReconnect(snapshot: media.snapshot, settings: settings.lyrics, target: settings.lyricsTranslationTarget)
                    spectrum.resumeAfterReconnect(snapshot: media.snapshot, settings: settings)
                    island?.refresh()
                }
            }
            await lyrics?.suspendForReconnect()
            try await spectrum.suspendForReconnect()
            await media.drain()
            try Task.checkCancellation()
            guard !isQuitting else { throw CancellationError() }
            try await media.reconnect()
        }
    }
    func shutdown() async {
        isQuitting = true
        startupTask?.cancel()
        await startupTask?.value
        referenceWindow.close()
        previewTask?.cancel()
        islandItemsTask?.cancel()
        musicWindow.close()
        qqMusicLogin.close()
        hotkey.stop()
        musicWindowHotkey.stop()
        await agentAccess.stop()
        await imageExport.shutdown()
        await actionJobs.shutdown()
        await musicRestart.shutdown()
        await neteaseControls.shutdown()
        if await promisedFiles?.shutdown() == false { error = "Promised-file provider is still retiring; its staging lease remains for recovery." }
        let pendingIntakes = Array(intakeTasks.values)
        for task in pendingIntakes { task.cancel() }
        if await fileReferences.shutdown() == false { error = "File metadata native IO is still retiring" }
        for task in pendingIntakes { await task.value }
        await downloadLimits.flush()
        await settingsTask?.value
        refreshTask?.cancel(); undoTask?.cancel(); media.suspend(); island?.stop()
        await media.drain()
        if await spectrum.shutdown() == false { error = "Audio capture cleanup remains pending." }
        await lyrics?.stop()
        aiModels?.afterChange = nil; await aiModels?.shutdown()
        await clipboard?.stopAndDrain()
        await devices?.shutdown()
        if await shares?.shutdown() == false { error = "Nearby share native IO is still retiring" }
        if await internetShares?.shutdown() == false { error = "Internet share native IO is still retiring" }
        await updates?.shutdown()
        if await modules?.shutdown() == false { error = "ModuleStopUnconfirmed" }
        await downloads?.shutdown()
        await recentFiles?.shutdown()
        activities.stop()
        do { try await store?.finalizeOnShutdown(); if let store { try await payloads.reconcile(store) } } catch { self.error = error.localizedDescription }
    }
}
