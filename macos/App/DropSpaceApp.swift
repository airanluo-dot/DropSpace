import SwiftUI
import AppKit
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

@main struct DropSpaceMacApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate
    @State private var model = WorkspaceModel()
    var body: some Scene {
        Window("DropSpace",id: "workspace") {
            MainView(model: model)
                .environment(\.locale, Locale(identifier: model.ui.language))
                .task {
                    delegate.model = model
                    model.requestQuit = { delegate.requestQuit() }
                    await model.start()
                    #if DROPSPACE_WINDOW_REVIEW
                    await ReviewWindows.run(model)
                    #endif
                }
        }
        .defaultSize(width: 1060,height: 720)
        .commands { WorkspaceCommands(model: model) }
        Window(model.ui("NavSettings.Content") + " — DropSpace", id: "settings") {
            SettingsView(model: model).frame(minWidth: 720, minHeight: 560)
        }.defaultSize(width: 820, height: 660)
            .restorationBehavior(.disabled)
        MenuBarExtra {
            Button(model.ui("TrayOpen"), systemImage: "macwindow") { model.openMainWindow?() }
            if model.ready {
                Button(model.ui("Mac.OpenIsland"), systemImage: "capsule.fill") { model.island?.open() }
                Button(model.ui("RetrievalOpen.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"), systemImage: "magnifyingglass") {
                    model.island?.showFromHotkey()
                }
                Button(model.ui("MusicWindowOpen"), systemImage: "music.note.list") { model.musicWindow.show(model) }
                Divider()
                Button(model.ui(model.settings.clipboardPaused ? "TrayResumeClipboard" : "TrayPauseClipboard"), systemImage: model.settings.clipboardPaused ? "play" : "pause") {
                    model.update { $0.clipboardPaused.toggle() }
                }.disabled(!model.settings.privacyChoicesCompleted)
                Button(model.ui("TrayClearClipboard"), systemImage: "trash") {
                    model.navigate(to: "clipboard")
                    model.requestClipboardClear(.all)
                }
                Divider()
                Button(model.ui("NavSettings.Content") + "…", systemImage: "gearshape") { model.openSettings?() }
            }
            Button(model.ui("Mac.Quit"), systemImage: "power") { model.requestQuit?() }.keyboardShortcut("q")
        } label: {
            Label(model.ready ? model.ui(model.settings.clipboardPaused ? "TrayTipPaused" : "TrayTipRecording") : "DropSpace",
                  systemImage: model.settings.clipboardPaused ? "tray" : "tray.and.arrow.down")
        }
    }
}
@MainActor final class AppDelegate: NSObject,NSApplicationDelegate,NSWindowDelegate {
    weak var model: WorkspaceModel? {
        didSet {
            guard let model else { return }
            let files = pendingFiles; pendingFiles.removeAll()
            for request in files { model.intake(request.urls, acquisition: request.acquisition) }
            let services = pendingServices; pendingServices.removeAll()
            for request in services { request.submit(to: model) }
        }
    }
    private let instance = SingleInstance()
    private var pendingFiles: [WorkspaceModel.PendingIntake] = []
    private var pendingServices: [NativeServiceRequest] = []
    private var quitting = false
    private var quitSheetObserver: NSObjectProtocol?
    private var explainingClose = false
    private var closeExplanationTask: Task<Void, Never>?
    func applicationWillFinishLaunching(_ notification: Notification) {
        let override = ProcessInfo.processInfo.environment["DROPSPACE_DATA_DIRECTORY"].map { URL(fileURLWithPath:$0,isDirectory:true) }
        do {
            guard try instance.acquire(directory:StoragePaths(root:override).root,onActivate:{ [weak self] in self?.model?.openMainWindow?() }) else {
                // No database, clipboard monitor or worker exists before this launch gate.
                Darwin.exit(EXIT_SUCCESS)
            }
        } catch {
            let alert = NSAlert(); alert.messageText = Localizer()("Mac.DataDirectoryError"); alert.informativeText = error.localizedDescription; alert.runModal()
            Darwin.exit(EXIT_FAILURE)
        }
    }
    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.regular)
        NSApp.servicesProvider = self
        NSUpdateDynamicServices()
        NSApp.activate(ignoringOtherApps: true)
        NotificationCenter.default.addObserver(self,selector: #selector(windowBecameMain(_:)),name: NSWindow.didBecomeMainNotification,object: nil)
        // SwiftUI may have created/made the initial scene main before this
        // delegate callback. Future notifications alone miss its first close.
        for window in NSApp.windows { attachWorkspaceLifecycle(window) }
    }
    @objc private func windowBecameMain(_ notification: Notification) {
        if let window = notification.object as? NSWindow { attachWorkspaceLifecycle(window) }
    }
    private func attachWorkspaceLifecycle(_ window: NSWindow) {
        if window.isDropSpaceWorkspace { window.delegate = self }
    }
    func applicationShouldHandleReopen(_ sender: NSApplication,hasVisibleWindows flag: Bool) -> Bool { model?.openMainWindow?(); return true }
    func windowShouldClose(_ sender: NSWindow) -> Bool {
        guard let model, model.ready else { requestQuit(); return false }
        if model.settings.closeBehavior == .exit { requestQuit(); return false }
        guard !model.isQuitting else { return false }
        if model.settings.closeExplanationShown { sender.orderOut(nil); return false }
        guard !explainingClose, sender.attachedSheet == nil else { return false }
        explainingClose = true
        let alert = NSAlert()
        alert.messageText = model.ui("CloseToTrayTitle")
        alert.informativeText = model.ui("CloseToTrayContent")
        alert.addButton(withTitle: model.ui("CommonAcknowledge"))
        alert.beginSheetModal(for: sender) { [weak self, weak sender, weak model] response in
            guard let self else { return }
            guard response == .alertFirstButtonReturn, let model, !model.isQuitting else {
                explainingClose = false; return
            }
            closeExplanationTask = Task { [weak self, weak sender] in
                defer { self?.explainingClose = false; self?.closeExplanationTask = nil }
                // Merge only this acknowledgement into the latest settings.
                // A failed atomic save leaves the window visible and notice retryable.
                await model.update { $0.closeExplanationShown = true }.value
                guard !Task.isCancelled, !model.isQuitting, model.settings.closeExplanationShown else { return }
                if model.settings.closeBehavior == .exit { self?.requestQuit() }
                else { sender?.orderOut(nil) }
            }
        }
        return false
    }
    func requestQuit() {
        closeExplanationTask?.cancel()
        let hasSheets = NSApp.windows.contains { $0.attachedSheet != nil }
        if hasSheets && quitSheetObserver == nil {
            quitSheetObserver = NotificationCenter.default.addObserver(forName:NSWindow.didEndSheetNotification,object:nil,queue:.main) { [weak self] _ in
                Task { @MainActor in self?.finishQuitAfterSheets() }
            }
        }
        model?.showsOnboarding = false; model?.showsTextIntake = false; model?.imageExport.dismiss()
        model?.isQuitting = true
        model?.shares?.showsPanel = false; model?.internetShares?.showsPanel = false
        model?.devices?.fileTransfers.showsPanel = false
        model?.previewURL = nil; model?.textPreview = nil; model?.hashResult = nil; model?.lastOutput = nil
        for window in NSApp.windows {
            if let panel = window as? NSOpenPanel { panel.cancel(nil) }
            if let sheet = window.attachedSheet { window.endSheet(sheet) }
        }
        // AppKit cancels termination while a sheet's dismissal animation is active.
        // Wait for the actual end-sheet notification rather than a timing delay.
        if !hasSheets { finishQuitAfterSheets() }
    }
    private func finishQuitAfterSheets() {
        guard !NSApp.windows.contains(where:{ $0.attachedSheet != nil }) else { return }
        if let quitSheetObserver { NotificationCenter.default.removeObserver(quitSheetObserver); self.quitSheetObserver = nil }
        // terminateLater enters a nested AppKit event loop. Invoking terminate
        // inside a Swift task or a main-dispatch block holds that executor and
        // prevents our async shutdown/reply task from making progress.
        RunLoop.main.perform(inModes:[.common]) { MainActor.assumeIsolated { NSApp.terminate(nil) } }
    }
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard !quitting else { return .terminateLater }; quitting = true
        for window in sender.windows { if let sheet = window.attachedSheet { window.endSheet(sheet) } }
        Task { await model?.shutdown(); instance.release(); sender.reply(toApplicationShouldTerminate: true) }
        return .terminateLater
    }
    func application(_ application: NSApplication,open urls: [URL]) {
        let files = urls.filter(\.isFileURL)
        submitFiles(files, acquisition: "macos-open-files")
    }
    private func submitFiles(_ urls: [URL], acquisition: String) {
        guard !urls.isEmpty else { return }
        if let model { model.intake(urls, acquisition: acquisition) }
        else { pendingFiles.append(.init(urls: urls, acquisition: acquisition)) }
    }
    @objc(addToDropSpace:userData:error:)
    func addToDropSpace(_ pasteboard: NSPasteboard, userData: String?, error: AutoreleasingUnsafeMutablePointer<NSString?>) {
        let limit = model?.ready == true ? model?.settings.maxImageBytes : nil
        guard !quitting, model?.isQuitting != true, let request = NativeServiceRequest(pasteboard, maximumImageBytes: limit) else {
            error.pointee = (model?.ui ?? Localizer())("ShareNoAccessibleItems") as NSString
            return
        }
        if let model {
            request.submit(to: model)
            model.openMainWindow?()
        } else { pendingServices.append(request) }
    }
}
struct WorkspaceCommands: Commands {
    let model: WorkspaceModel
    private var editing: NSTextView? { NSApp.keyWindow?.firstResponder as? NSTextView }
    var body: some Commands {
        CommandGroup(replacing: .appTermination) {
            Button(model.ui("Mac.Quit"), systemImage: "power") { model.requestQuit?() }.keyboardShortcut("q")
        }
        if model.ready {
            CommandGroup(replacing: .newItem) {
                Button(model.ui("AddFilesMenuItem.Text"), systemImage: "doc.badge.plus") { model.chooseFiles() }.keyboardShortcut("o")
                Button(model.ui("AddFolderMenuItem.Text"), systemImage: "folder.badge.plus") { model.chooseFiles(foldersOnly: true) }
                Button(model.ui("AddTextUrlMenuItem.Text"), systemImage: "square.and.pencil") {
                    model.openMainWindow?()
                    model.showsTextIntake = true
                }.keyboardShortcut("n")
            }
            CommandGroup(replacing: .undoRedo) {
                Button(model.ui("UndoButton.Content"), systemImage: "arrow.uturn.backward") {
                    if let editor = editing { editor.undoManager?.undo() }
                    else { model.undo() }
                }.configuredShortcut("Undo", model: model)
                Button(model.ui("Mac.Redo"), systemImage: "arrow.uturn.forward") { editing?.undoManager?.redo() }
                    .keyboardShortcut("z", modifiers: [.command, .shift])
            }
            CommandGroup(replacing: .appSettings) {
                Button(model.ui("ShortcutSettings") + "…", systemImage: "gearshape") { model.openSettings?() }.configuredShortcut("Settings", model: model)
                Button(model.ui("ShortcutSettingsAlternate") + "…", systemImage: "gearshape") { model.openSettings?() }.configuredShortcut("SettingsAlternate", model: model)
            }
            CommandGroup(after: .textEditing) {
                Button(model.ui("ShortcutSearch"), systemImage: "magnifyingglass", action: focusSearch).configuredShortcut("Search", model: model)
                Button(model.ui("ShortcutSearchAlternate"), systemImage: "magnifyingglass", action: focusSearch).configuredShortcut("SearchAlternate", model: model)
            }
            CommandMenu(model.ui("Mac.Navigate")) {
                Button(model.ui("NavSpace.Content"), systemImage: "tray") { model.navigate(to: "space") }.configuredShortcut("Space", model: model)
                Button(model.ui("NavClipboard.Content"), systemImage: "clipboard") { model.navigate(to: "clipboard") }.configuredShortcut("Clipboard", model: model)
                Button(model.ui("RetrievalRecent.Content"), systemImage: "clock") { model.navigate(to: "recent") }
                Button(model.ui("NavPinned.Content"), systemImage: "pin") { model.navigate(to: "pinned") }.configuredShortcut("Pinned", model: model)
                Button(model.ui("NavMusic.Content"), systemImage: "music.note") { model.navigate(to: "music") }
                Divider()
                Button(model.ui("MusicWindowOpen"), systemImage: "music.note.list") { model.musicWindow.show(model) }
                Button(model.ui("Mac.OpenIsland"), systemImage: "capsule.fill") { model.island?.open() }
                Button(model.ui("RetrievalOpen.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"), systemImage: "magnifyingglass") {
                    model.island?.showFromHotkey()
                }
            }
        }
    }
    private func focusSearch() {
        if NSApp.keyWindow is IslandPanel {
            model.island?.showFromHotkey()
            return
        }
        if model.isItemSection { model.openMainWindow?() }
        else { model.navigate(to: "space") }
        model.searchFocusRequest = UUID()
    }
}
