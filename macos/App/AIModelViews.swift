import SwiftUI
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

/// The consent sheet, the Music pane and the Agent must quote the same
/// complete model and license sizes, even when rounded GB look identical.
func aiModelSize(_ bytes: Int64, ui: Localizer) -> String {
    let locale = Locale(identifier: ui.language)
    let gigabytes = (Double(bytes) / 1e9).formatted(.number.precision(.fractionLength(2)).locale(locale))
    return ui("DlcSizeFormat", gigabytes, bytes.formatted(.number.locale(locale)))
}

func aiModelMemoryRequirement(_ model: AIModelDescriptor, ui: Localizer) -> String {
    let key = ProcessInfo.processInfo.physicalMemory < model.startupMemoryBytes ? "Mac.AI.MemoryTooSmall" : "Mac.AI.MemoryRequired"
    return ui(key, String(model.startupMemoryBytes >> 30))
}

func aiModelDownloadConfirmation(_ model: AIModelDescriptor, size: String, ui: Localizer) -> String {
    ui("DlcDownloadConfirm", model.name, size) + "\n" + aiModelMemoryRequirement(model, ui: ui) +
        "\n\n" + ui("DlcSource", AIModelCatalog.releaseBase)
}

struct AIModelComponents: View {
    let models: NativeAIModels
    let model: WorkspaceModel
    @State private var refreshing = false
    var body: some View {
        HStack {
            Button(model.ui("DlcRefresh"), systemImage: "arrow.clockwise") { Task { await refresh() } }
                .disabled(refreshing).accessibilityIdentifier("DlcRefresh")
            if refreshing { ProgressView().controlSize(.small).accessibilityLabel(model.ui("DlcChecking")) }
        }.task { await refresh() }
        packages(installed: true)
        packages(installed: false)
    }
    private func refresh() async {
        guard !refreshing else { return }
        refreshing = true
        defer { refreshing = false }
        await models.refresh()
    }
    private func packages(installed: Bool) -> some View {
        let items = models.catalog.filter { (models.inventory[$0.id]?.installed == true) == installed }
        return Section(model.ui(installed ? "DlcInstalled" : "DlcAvailable")) {
            if items.isEmpty {
                Text(model.ui(installed ? "DlcEmptyInstalled" : "DlcEmptyAvailable")).foregroundStyle(.secondary)
            }
            ForEach(items) { component in
                SettingsCard { ModelComponent(model: model, models: models, descriptor: component) }
            }
        }
    }
}

private struct ModelComponent: View {
    let model: WorkspaceModel
    let models: NativeAIModels
    let descriptor: AIModelDescriptor
    @State private var operation: Operation?
    @State private var removed = false
    private enum Operation: String, Identifiable {
        case install, repair, remove
        var id: String { rawValue }
    }
    private var id: String { descriptor.id }
    private var inventory: AIModelInspection? { models.inventory[id] }
    private var active: Bool {
        models.running.contains(id) || models.cancelling.contains(id) || models.removing.contains(id) || models.cleaning.contains(id)
    }
    private var selected: Bool { model.settings.lyrics.aiModelID == id }
    private var downloadBytes: Int64 { models.store.catalog.downloadBytes(descriptor) }
    private var isInstalled: Bool { inventory?.installed == true }
    private var installedSize: String { inventory.map { aiModelSize($0.artifactBytes, ui: model.ui) } ?? model.ui("DlcUnknownSize") }
    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text(descriptor.name).font(.headline)
                if selected { Label(model.ui("AiLyricsModel"), systemImage: "checkmark.circle.fill").foregroundStyle(.tint) }
                Spacer()
                if isInstalled, let inventory {
                    Toggle(model.ui("ModuleEnabled"), isOn: controlBinding(get: { inventory.enabled }, set: { enabled in
                        Task { await models.setEnabled(id, enabled) }
                    })).toggleStyle(.switch).disabled(active)
                        .accessibilityLabel(model.ui("DlcPackageAction", model.ui("ModuleEnabled"), descriptor.name))
                        .accessibilityIdentifier("DlcEnabled-" + id)
                }
            }
            Text(model.ui(id == "hy-mt2-7b-q8-plain-beta" ? "DlcLargeModelPurpose" : "DlcModelPurpose"))
            VStack(alignment: .leading, spacing: 3) {
                Text(model.ui("DlcInstalledSize", installedSize))
                Text(model.ui("DlcDownloadSize", aiModelSize(downloadBytes, ui: model.ui)))
            }.font(.caption).monospacedDigit().foregroundStyle(.secondary).textSelection(.enabled)
            AIModelStatus(model: model, models: models, descriptor: descriptor, removed: removed)
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 8) { controls }
                VStack(alignment: .leading, spacing: 8) { controls }
            }
            ForEach(descriptor.licenseFiles, id: \.self) { name in
                if let asset = models.store.catalog.licenses(descriptor).first(where: { $0.name == name }) {
                    Link(destination: asset.url) { Label(name, systemImage: "doc.text") }.font(.caption)
                }
            }
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel(descriptor.name).accessibilityIdentifier("DlcPackage-" + id)
        .alert(item: $operation) { choice in
            switch choice {
            case .remove:
                var message = model.ui("DlcDeleteConfirm", descriptor.name)
                if selected && model.settings.lyrics.aiTranslationEnabled { message += "\n\n" + model.ui("DlcDeleteEnabledModel") }
                return Alert(title: Text(model.ui("DlcDelete")), message: Text(message), primaryButton: .destructive(Text(model.ui("DlcDelete"))) {
                    Task { await models.remove(id); removed = models.failures[id] == nil }
                }, secondaryButton: .cancel(Text(model.ui("CommonCancel"))))
            case .install, .repair:
                let message = aiModelDownloadConfirmation(descriptor, size: aiModelSize(downloadBytes, ui: model.ui), ui: model.ui)
                let action = model.ui(choice == .repair ? "Mac.LyricsVerifyRepair" : "DlcDownload")
                return Alert(title: Text(model.ui("AiLyricsConfirmTitle")), message: Text(message), primaryButton: .default(Text(action)) {
                    removed = false; models.install(id)
                }, secondaryButton: .cancel(Text(model.ui("CommonCancel"))))
            }
        }
        .onChange(of: model.isQuitting) { _, quitting in if quitting { operation = nil } }
    }
    @ViewBuilder private var controls: some View {
        if active {
            if models.running.contains(id) || models.cancelling.contains(id) {
                action("DlcCancel", "xmark.circle") { Task { await models.cancel(id) } }
                    .disabled(models.cancelling.contains(id))
            }
        } else if inventory?.pendingCleanup == true {
            action("DlcRetry", "arrow.clockwise") { Task { await models.retryCleanup(id) } }
        } else {
            if isInstalled, !selected {
                action("Mac.LyricsUseModel", "checkmark.circle") { model.update { $0.lyrics.aiModelID = id } }
                    .disabled(inventory?.enabled != true)
            }
            if let failure = models.failedActions[id] {
                action("DlcRetry", "arrow.clockwise") {
                    switch failure {
                    case "Download": operation = isInstalled ? .repair : .install
                    case "Delete": operation = .remove
                    default: Task { await models.refresh(id) }
                    }
                }
            } else if isInstalled {
                action("Mac.LyricsVerifyRepair", "wrench.and.screwdriver") { operation = .repair }
            } else {
                let resume = inventory?.hasArtifacts == true || models.cancelled.contains(id)
                action(resume ? "DlcResume" : "DlcDownload", resume ? "play" : "arrow.down.circle") { operation = .install }
                    .disabled(inventory == nil)
            }
            if inventory?.hasArtifacts == true, models.failedActions[id] != "Delete" {
                action("DlcDelete", "trash", role: .destructive) { operation = .remove }
            }
        }
    }

    private func action(_ key: String, _ symbol: String, role: ButtonRole? = nil, perform: @escaping () -> Void) -> some View {
        let title = model.ui(key)
        return Button(role: role, action: perform) { Label(title, systemImage: symbol) }
            .accessibilityLabel(model.ui("DlcPackageAction", title, descriptor.name))
            .accessibilityIdentifier(key + "-" + id)
    }
}

/// One model lifecycle for the component manager and the inline Music controls.
struct AIModelStatus: View {
    let model: WorkspaceModel
    let models: NativeAIModels
    let descriptor: AIModelDescriptor
    var removed = false
    var translation: NativeLyricsService?
    private var id: String { descriptor.id }

    var body: some View {
        let insufficient = ProcessInfo.processInfo.physicalMemory < descriptor.startupMemoryBytes
        Label(aiModelMemoryRequirement(descriptor, ui: model.ui),
              systemImage: insufficient ? "exclamationmark.triangle" : "memorychip")
            .font(.caption).foregroundStyle(insufficient ? Color.orange : .secondary)
        if models.cleaning.contains(id) {
            ProgressView(model.ui("ModulePendingCleanup")).controlSize(.small)
        } else if models.removing.contains(id) {
            ProgressView(model.ui("DlcRemoving")).controlSize(.small)
        } else if models.cancelling.contains(id) {
            ProgressView(model.ui("DlcCanceling")).controlSize(.small)
        } else if models.running.contains(id) {
            if let progress = models.progress[id] {
                if let metrics = progress.metrics {
                    NativeDownloadProgress(metrics: metrics, total: progress.total, ui: model.ui,
                                           name: model.ui("DlcPackageProgress", descriptor.name))
                } else {
                    ProgressView(value: Double(progress.received), total: Double(max(1, progress.total)))
                        .accessibilityLabel(model.ui("DlcPackageProgress", descriptor.name))
                    Text(model.ui(phase(progress.phase)) + " · " + count(progress.received) + " / " + count(progress.total))
                        .font(.caption).monospacedDigit()
                }
            } else { ProgressView(model.ui("DlcChecking")).controlSize(.small) }
        } else if let failure = models.failures[id] {
            Text(model.ui(failureKey)).foregroundStyle(.red)
            Text(failure).font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
        } else if let inventory = models.inventory[id] {
            if inventory.pendingCleanup {
                Text(model.ui("DlcDeleteFailed")).foregroundStyle(.orange)
            } else if inventory.installed {
                Text(model.ui(inventory.enabled ? (translation == nil ? "DlcReady" : translationKey) : "Mac.ModelDisabled"))
            } else if models.cancelled.contains(id) {
                Text(model.ui("DlcCanceled")).foregroundStyle(.secondary)
            } else if inventory.hasArtifacts {
                Text(model.ui("DlcIncomplete")).foregroundStyle(.secondary)
            } else { Text(model.ui(removed ? "AiLyricsModelDeleted" : (translation == nil ? "DlcNotInstalled" : "AiLyricsNeedsDownload"))) }
        } else { ProgressView(model.ui("DlcChecking")).controlSize(.small) }
    }

    private var translationKey: String {
        guard let translation, model.settings.lyrics.aiTranslationEnabled else { return "AiLyricsReady" }
        if translation.translationPaused { return "AiLyricsTranslationPaused" }
        switch translation.translationState {
        case .ready: return "AiLyricsReady"
        case .translating: return "AiLyricsTranslating"
        case .completed: return "AiLyricsTranslationComplete"
        case .resourcesUnavailable: return "AiLyricsResourcesUnavailable"
        case .unavailable: return "AiLyricsTemporarilyUnavailable"
        }
    }
    private var failureKey: String {
        switch models.failedActions[id] {
        case "Download": "DlcDownloadFailed"
        case "Delete": "DlcDeleteFailed"
        default: "DlcInspectFailed"
        }
    }
    private func count(_ bytes: Int64) -> String {
        ByteCountFormatStyle(style: .file, spellsOutZero: false, locale: Locale(identifier: model.ui.language)).format(bytes)
    }
    private func phase(_ phase: AIModelProgress.Phase) -> String {
        switch phase {
        case .checking: "DlcChecking"
        case .downloading: "DlcDownloading"
        case .verifying, .merging, .publishing: "DlcVerifying"
        case .completed: "AiLyricsDownloadComplete"
        }
    }
}
