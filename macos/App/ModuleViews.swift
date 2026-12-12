import SwiftUI
import DropSpaceCore
import DropSpaceInfrastructure

struct ModuleInventoryView: View {
    let model: WorkspaceModel
    let modules: NativeModules
    @State private var clear: ModuleSnapshot?
    private var ui: Localizer { model.ui }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            SettingsCard {
                VStack(alignment: .leading, spacing: 8) {
                    HStack {
                        Button { modules.refresh() } label: { Label(ui("Mac.ModuleRefresh"), systemImage: "arrow.clockwise") }
                            .disabled(modules.refreshing).accessibilityIdentifier("modules-refresh")
                        if modules.refreshing { ProgressView().controlSize(.small) }
                    }
                    if let error = modules.error {
                        Text(failure(error)).font(.callout).foregroundStyle(.red).textSelection(.enabled)
                    } else if modules.snapshots.isEmpty {
                        Text(ui("Mac.ModuleEmpty")).font(.callout).foregroundStyle(.secondary)
                    }
                }
            }
            ForEach(modules.snapshots, id: \.installation.id) { entry in card(entry) }
        }
        .confirmationDialog(ui("ModuleClearData"), isPresented: controlBinding(get: { clear != nil }, set: { if !$0 { clear = nil } }),
                            presenting: clear) { selected in
            Button(ui("ModuleClearData"), role: .destructive) {
                modules.clearData(selected)
                clear = nil
            }
            Button(ui("CommonCancel"), role: .cancel) { clear = nil }
        } message: { selected in Text(selected.installation.id + "\n\n" + ui("ModuleClearDataConfirm")) }
    }

    private func upgrade(for item: ModuleInstallation) -> OfficialModulePackage? {
        guard !item.hasUnknownDataFormat, let package = modules.packages.first(where: { $0.id == item.id }),
              let offered = ModuleContract.version(package.version) else { return nil }
        if let current = item.version.flatMap({ ModuleContract.version($0) }), !current.lexicographicallyPrecedes(offered) { return nil }
        return package
    }

    private func card(_ snapshot: ModuleSnapshot) -> some View {
        let item = snapshot.installation, manifest = snapshot.manifest
        let package = upgrade(for: item)
        let name = manifest.map { ModuleContract.text($0, $0.name, language: ui.language) } ?? item.id
        let symbol = manifest?.ui.icon == "Document" ? "doc" : manifest?.ui.icon == "Tools" ? "gearshape" : "puzzlepiece.extension"
        return SettingsCard {
            VStack(alignment: .leading, spacing: 8) {
                Label(name, systemImage: symbol).font(.system(size: 16, weight: .semibold))
                if let version = item.version {
                    Text([version, ui(item.enabled ? "ModuleEnabled" : "ModuleDisabled"), ui(runKey(snapshot.state))].joined(separator: " · "))
                        .font(.callout).foregroundStyle(.secondary)
                } else { Text(ui("DlcNotInstalled")).foregroundStyle(.secondary) }
                if let package {
                    let size = ByteCountFormatStyle(style: .file, spellsOutZero: false, locale: Locale(identifier: ui.language)).format(package.bytes)
                    Text(package.version + " · " + ui("DlcDownloadSize", size)).font(.callout).foregroundStyle(.secondary)
                }
                if let progress = snapshot.progress {
                    NativeDownloadProgress(metrics: progress, total: package?.bytes, ui: ui, name: ui("DlcPackageProgress", name))
                } else if item.transaction != .none { Text(ui(transactionKey(item.transaction))) }
                if let code = item.errorCode {
                    Text(failure(code, manifest: manifest)).font(.callout).foregroundStyle(.red).textSelection(.enabled)
                }
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 8) { actions(snapshot, hasUpgrade: package != nil) }
                    VStack(alignment: .leading, spacing: 8) { actions(snapshot, hasUpgrade: package != nil) }
                }
            }
        }
    }

    @ViewBuilder private func actions(_ snapshot: ModuleSnapshot, hasUpgrade: Bool) -> some View {
        let item = snapshot.installation, id = item.id
        let canRetire = !modules.retiring.contains(id)
        let canAct = canRetire && !modules.busy.contains(id)
        let canEnable = canAct && [.none, .pendingCleanup].contains(item.transaction)
        if item.transaction == .downloading { action("DlcCancel", id, enabled: canRetire) { modules.cancelInstall(id) } }
        else if hasUpgrade && !snapshot.retirementOnly {
            action("DlcDownload", id, enabled: canAct && item.transaction == .none) { modules.install(id) }
        }
        if item.version != nil && !snapshot.retirementOnly && !item.pendingUninstall {
            if !item.enabled || snapshot.state == .faulted {
                action(snapshot.state == .faulted ? "DlcRetry" : "ModuleEnable", id, enabled: canEnable) { modules.enable(id) }
            }
            if let manifest = snapshot.manifest, !manifest.ui.settings.isEmpty, snapshot.visible {
                action("PageTitleSettings", id, enabled: canAct) { model.selectModule(manifest, page: nil) }
            }
        }
        if item.enabled || snapshot.state != .stopped { action("ModuleDisable", id, enabled: canRetire) { modules.disable(id) } }
        if item.version != nil || item.transaction != .none { action("DlcDelete", id, enabled: canRetire) { modules.uninstall(id) } }
        if item.transaction == .pendingCleanup { action("ModuleRetryCleanup", id, enabled: canAct) { modules.cleanup(id) } }
        if item.dataVersion > 0 || item.hasUnknownDataFormat {
            action("ModuleClearData", id, enabled: canEnable && !item.enabled && snapshot.state == .stopped) { clear = snapshot }
        }
    }

    private func action(_ key: String, _ id: String, enabled: Bool, execute: @escaping () -> Void) -> some View {
        let symbol = switch key {
        case "DlcCancel": "xmark.circle"
        case "DlcDownload": "arrow.down.circle"
        case "DlcRetry", "ModuleRetryCleanup": "arrow.clockwise"
        case "ModuleEnable": "play"
        case "ModuleDisable": "stop"
        case "PageTitleSettings": "gearshape"
        case "ModuleClearData": "eraser"
        case "DlcDelete": "trash"
        default: "puzzlepiece.extension"
        }
        let role: ButtonRole? = ["DlcDelete", "ModuleClearData"].contains(key) ? .destructive : nil
        return Button(role: role, action: execute) { Label(ui(key), systemImage: symbol) }
            .disabled(!enabled).accessibilityIdentifier(key + "-" + id)
    }
    private func failure(_ code: String, manifest: ModuleManifest? = nil) -> String {
        if code.hasPrefix("HostInterfaceRequired") || code.hasPrefix("RequiredCapabilityMissing") {
            let required = code.hasPrefix("HostInterfaceRequired:") ? code.split(separator: ":").last.flatMap { Int($0) } : nil
            return ui("ModuleHostRequired", String(required ?? manifest?.minimumHostInterface ?? ModuleContract.hostInterface))
        }
        if code == "ModuleStateInvalid" { return ui("Mac.ModuleUnknownData") }
        if code == "ModuleStateRecovered" { return ui("Mac.ModuleStateRecovered") }
        if code == "ModuleDependencyInUse" { return ui("Mac.ModuleDependency") }
        if code == "ModuleCleanupPending" { return ui("ModulePendingCleanup") }
        return ui("DlcOperationFailed")
    }
    private func runKey(_ value: ModuleRunState) -> String {
        switch value { case .running: "ModuleRunning"; case .starting: "ModuleStarting"; case .stopping: "ModuleStopping"; case .stopped: "ModuleStopped"; case .faulted: "DlcOperationFailed" }
    }
    private func transactionKey(_ value: ModuleTransactionState) -> String {
        switch value { case .downloading: "DlcDownloading"; case .preparing: "DlcVerifying"; case .activating: "ModuleStarting"; case .pendingCleanup: "ModulePendingCleanup"; default: "DlcRemoving" }
    }
}

struct NativeModulePage: View {
    let model: WorkspaceModel
    let modules: NativeModules
    let manifest: ModuleManifest
    let page: ModulePage?
    @State private var values: [String: String] = [:]
    @State private var saved: [String: String]?
    @State private var resultKey: String?
    @State private var failed = false
    @State private var busy = false
    @State private var operation: Task<Void, Never>?
    @State private var generation = UUID()
    @State private var reload = UUID()
    private var worker: Int? {
        modules.active.first { $0.installation.id == manifest.id && $0.installation.version == manifest.version }?.generation
    }
    private var valid: Bool { values.values.allSatisfy { $0.utf16.count <= 4096 } }
    private func text(_ value: ModuleText) -> String { ModuleContract.text(manifest, value, language: model.ui.language) }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 18) {
                Button(model.ui("CommonClose"), systemImage: "xmark", action: model.closeModule)
                Text(text(page?.title ?? manifest.name)).font(.system(size: 28, weight: .semibold))
                if let page { Text(text(page.description)).foregroundStyle(.secondary) }
                if let page, !page.actions.isEmpty {
                    SettingsCard {
                        VStack(alignment: .leading, spacing: 8) {
                            ForEach(page.actions, id: \.id) { action in
                                Button(text(action.label)) {
                                    guard let worker else { return }
                                    perform { runtime in
                                        let reply = try await runtime.invoke(manifest.id, action: action.id, expectedGeneration: worker)
                                        return reply.result["messageKey"]?.string.flatMap { manifest.resources["en-US"]?[$0] != nil ? $0 : nil }
                                    }
                                }.disabled(busy || worker == nil).accessibilityIdentifier("ModuleAction-" + manifest.id + "-" + action.id)
                            }
                        }
                    }
                }
                if !manifest.ui.settings.isEmpty { settings }
                if busy { ProgressView().controlSize(.small) }
                if failed { Text(model.ui("DlcOperationFailed")).foregroundStyle(.red) }
                if let resultKey { Text(text(.init(key: resultKey))).textSelection(.enabled).accessibilityIdentifier("ModuleResult-" + manifest.id) }
            }.frame(maxWidth: 780, alignment: .leading).padding(24).frame(maxWidth: .infinity, alignment: .leading)
        }
        .task(id: (worker.map(String.init) ?? "") + reload.uuidString) {
            generation = UUID()
            operation?.cancel()
            busy = false
            saved = nil
            values = [:]
            failed = false
            resultKey = nil
            guard let worker, !manifest.ui.settings.isEmpty else { return }
            do {
                let stored = try await modules.runtime.readSettings(manifest.id, expectedGeneration: worker)
                try Task.checkCancellation()
                values = stored; saved = stored
            } catch is CancellationError { } catch { if !Task.isCancelled { failed = true } }
        }
        .onDisappear { generation = UUID(); operation?.cancel(); operation = nil }
    }

    @ViewBuilder private var settings: some View {
        SettingsCard {
            VStack(alignment: .leading, spacing: 14) {
                if saved == nil {
                    if failed { Button(model.ui("DlcRetry"), systemImage: "arrow.clockwise") { reload = UUID() } }
                    else { ProgressView().controlSize(.small) }
                } else {
                    ForEach(manifest.ui.settings, id: \.id) { setting in
                        if setting.kind == "boolean" {
                            Toggle(text(setting.label), isOn: controlBinding(get: { values[setting.id] == "true" },
                                set: { values[setting.id] = $0 ? "true" : "false" })).toggleStyle(.switch)
                                .accessibilityIdentifier("ModuleSetting-" + manifest.id + "-" + setting.id)
                        } else {
                            TextField(text(setting.label), text: controlBinding(get: { values[setting.id] ?? "" }, set: { values[setting.id] = $0 }))
                                .accessibilityIdentifier("ModuleSetting-" + manifest.id + "-" + setting.id)
                            if let value = values[setting.id], value.utf16.count > 4096 {
                                Text("\(value.utf16.count) / 4096").font(.caption).foregroundStyle(.red)
                            }
                        }
                    }.disabled(busy)
                    Button(model.ui("ModuleSave"), systemImage: "checkmark") {
                        guard let worker else { return }
                        let current = values
                        perform { runtime in
                            try await runtime.writeSettings(manifest.id, values: current, expectedGeneration: worker)
                            try Task.checkCancellation()
                            saved = current
                            return nil
                        }
                    }.disabled(busy || !valid || values == saved || worker == nil).accessibilityIdentifier("ModuleSave-" + manifest.id)
                }
            }
        }
    }

    private func perform(_ execute: @escaping @MainActor (FeatureModuleRuntime) async throws -> String?) {
        guard !busy else { return }; busy = true; failed = false; resultKey = nil; let run = generation
        operation = Task {
            defer { if generation == run { busy = false; operation = nil } }
            do { let key = try await execute(modules.runtime); try Task.checkCancellation(); if generation == run { resultKey = key } }
            catch is CancellationError {} catch { if generation == run { failed = true } }
        }
    }
}

struct ModuleIslandStrip: View {
    let model: WorkspaceModel
    let modules: NativeModules
    var body: some View {
        ScrollView(.horizontal) {
            HStack(spacing: 8) { ForEach(modules.contributions, id: \.installation.id) { snapshot in
                if let manifest = snapshot.manifest, let content = snapshot.island {
                    ModuleIslandChip(model: model, modules: modules, manifest: manifest, content: content, generation: snapshot.generation)
                        .id(content.expiresAt)
                }
            } }
        }.scrollIndicators(.hidden).frame(maxHeight: 24).padding(.horizontal, 22).padding(.bottom, 2)
    }
}
private struct ModuleIslandChip: View {
    let model: WorkspaceModel, modules: NativeModules, manifest: ModuleManifest, content: ModuleIslandContent
    let generation: Int
    @State private var open = false
    @State private var busy = false
    @State private var failed = false
    @State private var resultKey: String?
    @State private var operation: Task<Void, Never>?
    private func text(_ value: ModuleText) -> String { ModuleContract.text(manifest, value, language: model.ui.language) }
    var body: some View {
        Button(text(content.compact)) { open = true }.font(.system(size: 11)).lineLimit(1).frame(maxWidth: 300)
            .accessibilityLabel(text(manifest.name) + " · " + text(content.expanded))
            .popover(isPresented: $open) {
                VStack(alignment: .leading, spacing: 10) {
                    Text(text(manifest.name)).fontWeight(.semibold)
                    Text(text(content.expanded))
                    if failed { Text(model.ui("DlcOperationFailed")).foregroundStyle(.red) }
                    if let resultKey { Text(text(.init(key: resultKey))).textSelection(.enabled) }
                    ForEach(content.actions, id: \.id) { action in
                        Button(text(action.label)) {
                            guard content.expiresAt > Date(), !busy else { return }
                            busy = true; failed = false; resultKey = nil
                            operation = Task {
                                defer { busy = false }
                                do {
                                    let reply = try await modules.runtime.invoke(manifest.id, action: action.id, expectedGeneration: generation)
                                    try Task.checkCancellation()
                                    if let key = reply.result["messageKey"]?.string, manifest.resources["en-US"]?[key] != nil { resultKey = key }
                                } catch is CancellationError {} catch { if !Task.isCancelled { failed = true } }
                            }
                        }.disabled(busy)
                    }
                }.padding(16).frame(maxWidth: 360)
            }.onDisappear { open = false; operation?.cancel(); operation = nil }
    }
}
