import SwiftUI
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

struct AIModelComponents: View {
    let models: NativeAIModels
    let model: WorkspaceModel
    var body: some View {
        Button(model.ui("DlcRefresh")) { Task { await models.refresh() } }
            .task { await models.refresh() }
        packages(installed: true)
        packages(installed: false)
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
    private var active: Bool { models.running.contains(id) || models.cancelling.contains(id) || models.removing.contains(id) }
    private var selected: Bool { model.settings.lyrics.aiModelID == id }
    private var bytes: Int64 { inventory?.artifactBytes ?? 0 }
    private var downloadBytes: Int64 { models.store.catalog.downloadBytes(descriptor) }
    private var isInstalled: Bool { inventory?.installed == true }
    private func count(_ bytes: Int64) -> String {
        ByteCountFormatStyle(style: .file, spellsOutZero: false, locale: Locale(identifier: model.ui.language)).format(bytes)
    }
    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text(descriptor.name).font(.headline)
                if selected { Label(model.ui("AiLyricsModel"), systemImage: "checkmark.circle.fill").foregroundStyle(.tint) }
                Spacer()
                if isInstalled, let inventory {
                    Toggle(model.ui("ModuleEnabled"), isOn: controlBinding(get: { inventory.enabled }, set: { enabled in
                        Task { await models.setEnabled(id, enabled) }
                    })).disabled(active)
                }
            }
            Text(model.ui(id == "hy-mt2-7b-q8-plain-beta" ? "DlcLargeModelPurpose" : "DlcModelPurpose"))
            HStack {
                Text(model.ui("DlcDownloadSize", count(downloadBytes)))
                if bytes > 0 { Text(model.ui("DlcInstalledSize", count(bytes))) }
            }.font(.caption).foregroundStyle(.secondary)
            AIModelStatus(model: model, models: models, descriptor: descriptor, removed: removed)
            controls
            ForEach(descriptor.licenseFiles, id: \.self) { name in
                if let asset = models.store.catalog.licenses(descriptor).first(where: { $0.name == name }) {
                    Link(name, destination: asset.url).font(.caption)
                }
            }
        }
        .alert(item: $operation) { choice in
            switch choice {
            case .remove:
                var message = model.ui("DlcDeleteConfirm", descriptor.name)
                if selected && model.settings.lyrics.aiTranslationEnabled { message += "\n\n" + model.ui("DlcDeleteEnabledModel") }
                return Alert(title: Text(model.ui("DlcDelete")), message: Text(message), primaryButton: .destructive(Text(model.ui("DlcDelete"))) {
                    Task { await models.remove(id); removed = models.failures[id] == nil }
                }, secondaryButton: .cancel(Text(model.ui("CommonCancel"))))
            case .install, .repair:
                let message = model.ui("DlcDownloadConfirm", descriptor.name, count(downloadBytes)) +
                    "\n" + model.ui("DlcSource", "github.com/airanluo-dot/DropSpace")
                let action = model.ui(choice == .repair ? "Mac.LyricsVerifyRepair" : "DlcDownload")
                return Alert(title: Text(model.ui("AiLyricsConfirmTitle")), message: Text(message), primaryButton: .default(Text(action)) {
                    removed = false; models.install(id)
                }, secondaryButton: .cancel(Text(model.ui("CommonCancel"))))
            }
        }
        .onChange(of: model.isQuitting) { _, quitting in if quitting { operation = nil } }
    }
    private var controls: some View {
        HStack {
            if active {
                if !models.removing.contains(id) {
                    Button(model.ui("DlcCancel")) { Task { await models.cancel(id) } }
                        .disabled(models.cancelling.contains(id))
                }
            } else if inventory?.pendingCleanup == true {
                Button(model.ui("DlcRetry")) { Task { await models.retryCleanup() } }
            } else {
                if isInstalled {
                    if !selected {
                        Button(model.ui("Mac.LyricsUseModel")) { model.update { $0.lyrics.aiModelID = id } }
                            .disabled(inventory?.enabled != true)
                    }
                    Button(model.ui("Mac.LyricsVerifyRepair")) { operation = .repair }
                } else {
                    Button(model.ui(bytes > 0 ? "DlcResume" : "DlcDownload")) { operation = .install }
                        .disabled(inventory == nil)
                }
                if bytes > 0 {
                    Button(model.ui("DlcDelete"), role: .destructive) { operation = .remove }
                }
            }
        }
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
        if models.removing.contains(id) {
            ProgressView(model.ui("DlcRemoving")).controlSize(.small)
        } else if models.cancelling.contains(id) {
            ProgressView(model.ui("DlcCanceling")).controlSize(.small)
        } else if models.running.contains(id) {
            if let progress = models.progress[id] {
                if let metrics = progress.metrics {
                    NativeDownloadProgress(metrics: metrics, total: progress.total, ui: model.ui)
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
                Text(model.ui(inventory.enabled ? translationKey : "Mac.ModelDisabled"))
            } else if models.cancelled.contains(id) {
                Text(model.ui("DlcCanceled")).foregroundStyle(.secondary)
            } else if inventory.artifactBytes > 0 {
                Text(model.ui("DlcIncomplete")).foregroundStyle(.secondary)
            } else { Text(model.ui(removed ? "AiLyricsModelDeleted" : "AiLyricsNeedsDownload")) }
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
