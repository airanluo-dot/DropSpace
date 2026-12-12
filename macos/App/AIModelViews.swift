import SwiftUI
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

struct AIModelComponents: View {
    let models: NativeAIModels
    let model: WorkspaceModel
    var body: some View {
        Group {
            Section {
                Text(model.ui("DlcDescription")).foregroundStyle(.secondary)
                Button(model.ui("DlcRefresh")) { Task { await models.refresh() } }
            }
            packages(installed: true)
            packages(installed: false)
        }.task { await models.refresh() }
    }
    private func packages(installed: Bool) -> some View {
        let items = models.catalog.filter { (models.inventory[$0.id]?.installed == true) == installed }
        return Section(model.ui(installed ? "DlcInstalled" : "DlcAvailable")) {
            if items.isEmpty {
                Text(model.ui(installed ? "DlcEmptyInstalled" : "DlcEmptyAvailable")).foregroundStyle(.secondary)
            }
            ForEach(items) { component in
                ModelComponent(model: model, models: models, descriptor: component)
            }
        }
    }
}

private struct ModelComponent: View {
    let model: WorkspaceModel
    let models: NativeAIModels
    let descriptor: AIModelDescriptor
    @State private var operation: Operation?
    @State private var cancelling = false
    @State private var removed = false
    private enum Operation: String, Identifiable {
        case install, repair, remove
        var id: String { rawValue }
    }
    private var id: String { descriptor.id }
    private var inventory: AIModelInspection? { models.inventory[id] }
    private var active: Bool { models.running.contains(id) }
    private var selected: Bool { model.settings.lyrics.aiModelID == id }
    private var bytes: Int64 { inventory?.artifactBytes ?? 0 }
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
                    Toggle(model.ui("ModuleEnabled"), isOn: Binding(get: { inventory.enabled }, set: { enabled in
                        Task { await models.setEnabled(id, enabled) }
                    })).disabled(active)
                }
            }
            Text(model.ui(id == "hy-mt2-7b-q8-plain-beta" ? "DlcLargeModelPurpose" : "DlcModelPurpose"))
            HStack {
                Text(model.ui("DlcDownloadSize", count(descriptor.fullsize)))
                if bytes > 0 { Text(model.ui("DlcInstalledSize", count(bytes))) }
            }.font(.caption).foregroundStyle(.secondary)
            status
            controls
            ForEach(descriptor.licenseFiles, id: \.self) { name in
                if let asset = models.store.catalog.licenses(descriptor).first(where: { $0.name == name }) {
                    Link(name, destination: asset.url).font(.caption)
                }
            }
        }
        .padding(.vertical, 8)
        .alert(item: $operation) { choice in
            switch choice {
            case .remove:
                let message = model.ui("DlcDeleteConfirm", descriptor.name)
                return Alert(title: Text(model.ui("DlcDelete")), message: Text(message), primaryButton: .destructive(Text(model.ui("DlcDelete"))) {
                    Task { await models.remove(id); removed = models.failures[id] == nil }
                }, secondaryButton: .cancel(Text(model.ui("CommonCancel"))))
            case .install, .repair:
                let message = model.ui("DlcDownloadConfirm", descriptor.name, count(descriptor.fullsize)) +
                    "\n" + model.ui("DlcSource", "github.com/airanluo-dot/DropSpace")
                let action = model.ui(choice == .repair ? "Mac.LyricsVerifyRepair" : "DlcDownload")
                return Alert(title: Text(model.ui("AiLyricsConfirmTitle")), message: Text(message), primaryButton: .default(Text(action)) {
                    removed = false; models.install(id)
                }, secondaryButton: .cancel(Text(model.ui("CommonCancel"))))
            }
        }
        .onChange(of: model.isQuitting) { _, quitting in if quitting { operation = nil } }
    }
    @ViewBuilder private var status: some View {
        if active {
            if let progress = models.progress[id] {
                ProgressView(value: Double(progress.received), total: Double(max(1, progress.total)))
                    .accessibilityLabel(model.ui("DlcPackageProgress", descriptor.name))
                Text(model.ui(cancelling ? "DlcCanceling" : phase(progress.phase)) +
                    " · " + count(progress.received) + " / " + count(progress.total)).font(.caption)
            } else { ProgressView(model.ui("DlcChecking")).controlSize(.small) }
        } else if let failure = models.failures[id] {
            Text(failure).foregroundStyle(.red).textSelection(.enabled)
        } else if inventory == nil {
            ProgressView(model.ui("DlcChecking")).controlSize(.small)
        } else if inventory?.pendingCleanup == true {
            Text(model.ui("DlcDeleteFailed")).foregroundStyle(.orange)
        } else if isInstalled {
            Text(model.ui(inventory?.enabled == true ? "AiLyricsReady" : "Mac.ModelDisabled")).font(.caption)
        } else if bytes > 0 {
            Text(model.ui("DlcIncomplete")).font(.caption).foregroundStyle(.secondary)
        } else if removed { Text(model.ui("AiLyricsModelDeleted")).font(.caption) }
    }
    private var controls: some View {
        HStack {
            if active {
                Button(model.ui("DlcCancel")) {
                    cancelling = true
                    Task { await models.cancel(id); cancelling = false }
                }.disabled(cancelling)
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
    private func phase(_ phase: AIModelProgress.Phase) -> String {
        switch phase {
        case .checking: "DlcChecking"
        case .downloading: "DlcDownloading"
        case .verifying, .merging, .publishing: "DlcVerifying"
        case .completed: "AiLyricsDownloadComplete"
        }
    }
}
