import SwiftUI
import AppKit
import DropSpaceCore

struct DownloadHistoryView: View {
    let model: WorkspaceModel
    @State private var source = ""
    @State private var directory = ""
    @State private var name = ""
    @State private var history: [DownloadRecord] = []
    @State private var historyLimit = 50
    @State private var busy = Set<String>()
    @State private var failed = false
    @State private var hasMore = false
    @State private var recoveryError = false
    private var defaultDirectory: String { downloadDirectory(model) }
    var body: some View {
        VStack(spacing: 18) {
            DownloadCard {
                Text(model.ui("DownloadCustom")).font(.system(size: 18, weight: .semibold))
                DownloadField(title: model.ui("DownloadUrl")) {
                    TextField(model.ui("DownloadUrl"), text: $source, prompt: Text(verbatim: "https://…"))
                        .labelsHidden().onSubmit(enqueue).accessibilityIdentifier("DownloadUrl")
                }
                DownloadField(title: model.ui("DownloadSaveTo")) { DownloadFolderField(title: model.ui("DownloadSaveTo"), id: "DownloadSaveTo", path: $directory) }
                DownloadField(title: model.ui("DownloadFileName")) { TextField(model.ui("DownloadAutoName"), text: $name).onSubmit(enqueue).accessibilityIdentifier("DownloadFileName") }
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 8) { start; openFolder(directory) }
                    VStack(alignment: .leading, spacing: 8) { start; openFolder(directory) }
                }
                if failed { Text(model.ui("DownloadError")).foregroundStyle(.red).textSelection(.enabled) }
                if recoveryError {
                    Text(model.ui("DownloadRecoveryWarning")).foregroundStyle(.orange).textSelection(.enabled)
                    Button(model.ui("DownloadRetry"), systemImage: "arrow.clockwise") {
                        change("recover") { await model.downloads?.retryRecovery() }
                    }.disabled(busy.contains("recover")).accessibilityIdentifier("DownloadRetryRecovery")
                }
                if !history.isEmpty {
                    ScrollView { LazyVStack(spacing: 10) { ForEach(history) { task($0) } } }
                        .frame(maxHeight: 600).fixedSize(horizontal: false, vertical: true)
                }
                if hasMore {
                    Button(model.ui("DownloadMoreHistory"), systemImage: "chevron.down") { historyLimit += 50 }
                        .accessibilityIdentifier("DownloadMoreHistory")
                }
            }
            DownloadPreferencesView(model: model)
        }.onAppear { if directory.isEmpty { directory = defaultDirectory } }
            .onChange(of: defaultDirectory) { previous, value in if directory == previous { directory = value } }
            .task(id: model.downloads.map { _ in historyLimit }) {
                guard let downloads = model.downloads else { return }
                for await _ in await downloads.changes() {
                    let page = await downloads.historyPage(limit: historyLimit)
                    guard !Task.isCancelled else { return }
                    history = page.records
                    hasMore = page.hasMore
                    recoveryError = page.recoveryError
                }
            }
    }
    private var start: some View {
        Button(model.ui("DownloadStart"), systemImage: "arrow.down.circle", action: enqueue)
            .disabled(busy.contains("start")).accessibilityIdentifier("DownloadStart")
    }
    private func enqueue() {
        let entered = (source, directory, name)
        change("start") {
            guard let manager = model.downloads, let url = URL(string: entered.0.trimmingCharacters(in: .whitespacesAndNewlines)),
                  entered.1.hasPrefix("/") else { throw DropSpaceError.invalid("Download request") }
            _ = try await manager.add(source: url, directory: URL(fileURLWithPath: entered.1), name: entered.2)
            if entered == (source, directory, name) { source = ""; name = ""; directory = defaultDirectory }
        }
    }
    private func task(_ record: DownloadRecord) -> some View {
        DownloadCard {
            Text(record.destination.lastPathComponent).fontWeight(.semibold).textSelection(.enabled)
            Text(status(record) + " · " + detail(record)).font(.callout).monospacedDigit().foregroundStyle(.secondary)
            if let total = record.total, total > 0 { ProgressView(value: min(Double(total), Double(record.received)), total: Double(total)).accessibilityLabel(record.destination.lastPathComponent) }
            else if record.phase == .completed { ProgressView(value: 1).accessibilityLabel(record.destination.lastPathComponent) }
            else if [.queued, .connecting, .downloading].contains(record.phase) { ProgressView().controlSize(.small).accessibilityLabel(record.destination.lastPathComponent) }
            if record.error != nil { Text(model.ui("DownloadError")).foregroundStyle(.red).font(.callout) }
            if record.cleanupPending == true { Text(model.ui("ModulePendingCleanup")).foregroundStyle(.orange).font(.callout) }
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 8) { actions(record) }
                VStack(alignment: .leading, spacing: 8) { actions(record) }
            }
        }
    }
    @ViewBuilder private func actions(_ record: DownloadRecord) -> some View {
        let id = record.id.uuidString
        switch record.phase {
        case .queued, .connecting, .downloading, .verifying:
            action("DownloadPause", id, "pause") { try await model.downloads?.pause(record.id) }
        case .paused, .failed:
            action(record.phase == .paused ? "DownloadResume" : "DownloadRetry", id,
                   record.phase == .paused ? "play" : "arrow.clockwise") { try await model.downloads?.resume(record.id) }
        default: EmptyView()
        }
        if [.completed, .cancelled].contains(record.phase) {
            action("DownloadRemoveHistory", id, "minus.circle") { try await model.downloads?.removeHistory(record.id) }
        } else { action("DownloadCancel", id, "xmark.circle") { try await model.downloads?.cancel(record.id) } }
        openFolder(record.destination.deletingLastPathComponent().path, record: record)
        if record.cleanupPending == true { action("ModuleRetryCleanup", id, "arrow.clockwise") { try await model.downloads?.retryCleanup(record.id) } }
    }
    private func action(_ key: String, _ id: String, _ icon: String, execute: @escaping @MainActor () async throws -> Void) -> some View {
        Button { change(id, execute) } label: { Label(model.ui(key), systemImage: icon) }.disabled(busy.contains(id)).accessibilityIdentifier(key + "-" + id)
    }
    private func change(_ id: String, _ action: @escaping @MainActor () async throws -> Void) {
        guard busy.insert(id).inserted else { return }; failed = false
        Task { defer { busy.remove(id) }; do { try await action() } catch { failed = true } }
    }
    private func detail(_ item: DownloadRecord) -> String {
        let formatter = FloatingPointFormatStyle<Double>.number.locale(Locale(identifier: model.ui.language))
            .grouping(.never).precision(.fractionLength(2))
        func mib(_ bytes: Int64) -> String { (Double(bytes) / 1_048_576).formatted(formatter) }
        let speed = ((item.bytesPerSecond ?? 0) / 1_048_576).formatted(formatter)
        return mib(item.received) + " / " + (item.total.map { mib($0) + " MiB" } ?? model.ui("DownloadUnknownSize")) + " · " + speed + " MiB/s · " + model.ui("DownloadActiveConnections", String(item.activeConnections ?? 0))
    }
    private func status(_ row: DownloadRecord) -> String {
        if [.queued, .connecting, .downloading].contains(row.phase), let stage = row.stage {
            let suffix = stage.rawValue.prefix(1).uppercased() + stage.rawValue.dropFirst()
            let label = model.ui("DownloadStage" + suffix)
            if stage == .retryWaiting, let attempt = row.attempt { return label + " · " + model.ui("DownloadRetryDetail", String(attempt)) }
            return label
        }
        let value = row.phase
        let suffix = switch value { case .queued: "Queued"; case .connecting: "Resolving"; case .downloading: "DownloadingFile"; case .verifying: "Finalizing"; case .paused: "Paused"; case .completed: "Completed"; case .cancelled: "Cancelled"; case .failed: "Failed" }
        return model.ui("DownloadState" + suffix)
    }
    private func openFolder(_ path: String, record: DownloadRecord? = nil) -> some View {
        let id = "DownloadOpenFolder" + (record.map { "-" + $0.id.uuidString } ?? "")
        return Button(model.ui("DownloadOpenFolder"), systemImage: "folder") {
            change(id) {
                let selection = record?.phase == .completed ? record?.destination.path : nil
                let folder = try await Task.detached(priority: .userInitiated) {
                    guard path.hasPrefix("/"), !path.contains("\0") else { throw DropSpaceError.invalid("Download folder") }
                    let url = URL(fileURLWithPath: path, isDirectory: true)
                    try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
                    return url.path
                }.value
                // Ask Finder to show the directory, never open a typed file as
                // an application. A moved download still has a usable folder.
                let workspace = NSWorkspace.shared
                if let selection, workspace.selectFile(selection, inFileViewerRootedAtPath: "") { return }
                guard workspace.selectFile(nil, inFileViewerRootedAtPath: folder) else {
                    throw DropSpaceError.unavailable("Cannot show the download folder")
                }
            }
        }.disabled(busy.contains(id)).accessibilityIdentifier(id)
    }
}

private struct DownloadPreferencesView: View {
    let model: WorkspaceModel
    @State private var directory = ""
    @State private var dirty = false
    @State private var revision = 0
    private var limits: DownloadLimitEditor { model.downloadLimits }
    var body: some View {
        DownloadCard {
            Text(model.ui("DownloadSettings")).font(.system(size: 18, weight: .semibold))
            DownloadField(title: model.ui("DownloadConcurrentCount")) {
                Picker(model.ui("DownloadConcurrentCount"), selection: controlBinding(get: { limits.concurrent }, set: { limits.queue(concurrent: $0) })) { ForEach(1...3, id: \.self) { Text(String($0)).tag($0) } }
                    .labelsHidden().frame(width: 100, alignment: .leading).accessibilityIdentifier("DownloadConcurrentCount")
            }
            HStack(spacing: 12) {
                Text(model.ui("DownloadConnections")).frame(maxWidth: .infinity, alignment: .leading)
                Toggle(model.ui("DownloadConnectionsAutomatic"), isOn: controlBinding(get: { limits.automatic }, set: limits.setAutomatic))
                    .toggleStyle(.switch)
                    .accessibilityLabel(model.ui("DownloadConnections") + " · " + model.ui("DownloadConnectionsAutomatic"))
                    .accessibilityIdentifier("DownloadConnectionsAutomatic")
            }
            if !limits.automatic {
                DownloadLimitRow(title: model.ui("DownloadConnections"), identifier: "DownloadConnections",
                    value: controlBinding(get: { limits.connections }, set: { limits.queue(connections: $0) }), range: 1...256,
                    editor: limits, showTitle: false)
            }
            Text(model.ui(limits.automatic ? "DownloadConnectionsAutomaticHint" : "DownloadConnectionsHint")).font(.callout).foregroundStyle(.secondary)
            DownloadLimitRow(title: model.ui("DownloadSpeed"), identifier: "DownloadSpeed", value: controlBinding(get: { limits.speed }, set: { limits.queue(speed: $0) }), range: 0...1024, editor: limits)
            Text(limits.speed == 0 ? model.ui("DownloadUnlimited") : "\(limits.speed.formatted(.number.locale(Locale(identifier: model.ui.language)))) MiB/s").foregroundStyle(.secondary)
            DownloadField(title: model.ui("DownloadDefaultDirectory")) {
                DownloadFolderField(title: model.ui("DownloadDefaultDirectory"), id: "DownloadDefaultDirectory",
                    path: controlBinding(get: { directory }, set: { directory = $0; dirty = true; revision += 1 }), commit: saveDirectory)
            }
        }.onAppear { directory = downloadDirectory(model); limits.refresh() }
            .onChange(of: model.settings) { _, _ in limits.refresh(); if !dirty { directory = downloadDirectory(model) } }
            .onChange(of: model.isQuitting) { _, quitting in if quitting { saveDirectory() } }
            .onDisappear { saveDirectory(); limits.commit() }
    }
    private func saveDirectory() {
        guard dirty else { return }; dirty = false; let version = revision, path = directory.trimmingCharacters(in: .whitespacesAndNewlines)
        let save = model.update { $0.defaultDownloadDirectory = path }
        Task { await save.value; if revision == version && !dirty { directory = downloadDirectory(model) } }
    }
}
private struct DownloadLimitRow: View {
    let title: String, identifier: String
    @Binding var value: Int
    let range: ClosedRange<Int>, editor: DownloadLimitEditor
    var showTitle = true
    @State private var dragging = false
    @FocusState private var focused: Bool
    @FocusState private var sliderFocused: Bool
    private func update(_ proposed: Double) {
        guard proposed.isFinite else { return }
        let next = min(range.upperBound, max(range.lowerBound, Int(proposed.rounded(.toNearestOrEven))))
        if value != next { value = next }
    }
    var body: some View {
        DownloadField(title: showTitle ? title : "") {
            HStack(spacing: 12) {
                // Keep one-unit keyboard steps without rendering up to
                // 1,025 tick marks below a 600-point track.
                Slider(value: controlBinding(get: { Double(value) }, set: update),
                       in: Double(range.lowerBound)...Double(range.upperBound), onEditingChanged: { active in
                           guard dragging != active else { return }
                           dragging = active; editor.interaction(active)
                       })
                    .onKeyPress(keys: [.leftArrow, .rightArrow, .upArrow, .downArrow], phases: [.down, .repeat]) { press in
                        let increment = press.key == .rightArrow || press.key == .upArrow
                        update(Double(value + (increment ? 1 : -1)))
                        return .handled
                    }
                    .focused($sliderFocused)
                    .accessibilityLabel(title).accessibilityIdentifier(identifier + "Slider")
                    .accessibilityValue(String(value))
                    .accessibilityAdjustableAction { direction in
                        switch direction {
                        case .increment: update(Double(value + 1))
                        case .decrement: update(Double(value - 1))
                        @unknown default: break
                        }
                    }
                HStack(spacing: 5) {
                    TextField(title, value: $value, format: .number).labelsHidden().focused($focused)
                        .onSubmit(editor.commit).accessibilityIdentifier(identifier)
                    Stepper(title, value: $value, in: range, onEditingChanged: { if !$0 { editor.commit() } })
                        .labelsHidden().accessibilityLabel(title).accessibilityValue(String(value))
                        .accessibilityIdentifier(identifier + "Stepper")
                }.frame(width: 100)
            }
        }.onChange(of: focused) { _, value in if !value { editor.commit() } }
            .onChange(of: sliderFocused) { _, value in if !value { editor.commit() } }
            .onDisappear { if dragging { dragging = false; editor.interaction(false) } }
    }
}
private struct DownloadFolderField: View {
    let title: String, id: String
    @Binding var path: String
    var commit: () -> Void = {}
    @FocusState private var focused: Bool
    @Environment(\.locale) private var locale
    var body: some View {
        HStack(spacing: 8) {
            TextField(title, text: $path).labelsHidden().focused($focused).onSubmit(commit).accessibilityIdentifier(id)
            Button(Localizer(Localizer.match([locale.identifier]))("DownloadChoose"), systemImage: "folder") {
                let panel = NSOpenPanel(); panel.canChooseFiles = false; panel.canChooseDirectories = true; panel.canCreateDirectories = true
                if path.hasPrefix("/") { panel.directoryURL = URL(fileURLWithPath: path) }
                let complete: (NSApplication.ModalResponse) -> Void = { response in if response == .OK, let url = panel.url { path = url.path; commit() } }
                if let window = NSApp.keyWindow { panel.beginSheetModal(for: window, completionHandler: complete) } else { panel.begin(completionHandler: complete) }
            }.accessibilityIdentifier(id + "Choose")
        }.onChange(of: focused) { _, value in if !value { commit() } }
    }
}
private struct DownloadField<Content: View>: View {
    let title: String
    @ViewBuilder var content: () -> Content
    var body: some View { VStack(alignment: .leading, spacing: 4) { if !title.isEmpty { Text(title) }; content() } }
}
private struct DownloadCard<Content: View>: View {
    @ViewBuilder var content: () -> Content
    var body: some View {
        VStack(alignment: .leading, spacing: 12, content: content).padding(16).frame(maxWidth: .infinity, alignment: .leading)
            .background(.quaternary.opacity(0.45), in: RoundedRectangle(cornerRadius: 8))
            .overlay { RoundedRectangle(cornerRadius: 8).stroke(.primary.opacity(0.08), lineWidth: 1) }
    }
}
@MainActor func downloadDirectory(_ model: WorkspaceModel) -> String {
    guard model.settings.defaultDownloadDirectory.isEmpty else { return model.settings.defaultDownloadDirectory }
    let files = FileManager.default
    return (files.urls(for: .downloadsDirectory, in: .userDomainMask).first ??
            files.homeDirectoryForCurrentUser.appendingPathComponent("Downloads")).path
}
