import AppKit
import ServiceManagement
import SwiftUI
import DropSpaceCore
import DropSpacePlatform

struct GeneralSettings: View {
    let model: WorkspaceModel
    @State private var invalidLimit = false
    @State private var needsLoginApproval = false
    private var config: AppSettings { model.settings }
    private var sharing: Bool { config.enableDeviceHandoff || config.enableCrossDeviceClipboard || config.enableNearbySharing || config.enableInternetSharing }
    var body: some View {
        SettingsGroup(model.ui("ClipboardPrivacySection.Text")) {
            SettingsSwitch(model: model, title: "PauseRecordingTitle.Text", key: \.clipboardPaused, help: "PauseRecordingDescription.Text")
            SettingsSwitch(model: model, title: "CaptureImagesTitle.Text", key: \.captureImages, help: "CaptureImagesDescription.Text")
            if config.captureImages {
                limit("MaxImageMegabytesLabel.Text", \.maxImageBytes, 256)
                limit("MaxImageMegapixelsLabel.Text", \.maxImagePixels, 200, unit: 1_000_000)
            }
            SettingsSwitch(model: model, title: "CaptureFilesTitle.Text", key: \.captureFiles, help: "Mac.Clipboard.Files")
            if config.captureFiles {
                SettingsSwitch(model: model, title: "CaptureFoldersTitle.Text", key: \.captureFolders, help: "CaptureFoldersDescription.Text")
                SettingsValueSlider(title: model.ui("MaxClipboardFileItemsLabel.Text"), model: model,
                                    read: { Double($0.maxClipboardFileItems) }, write: { $0.maxClipboardFileItems = Int($1) },
                                    range: 1...1000, step: 1) { String(Int($0)) }
                limit("MaxClipboardFileMegabytesLabel.Text", \.maxClipboardFileBytes, 1_048_576, logarithmic: true)
                limit("MaxClipboardFileTotalMegabytesLabel.Text", \.maxClipboardFileTotalBytes, 4_194_304, logarithmic: true)
                Text(model.ui("MaxClipboardFileTotalMegabytesDescription.Text")).font(.callout).foregroundStyle(.secondary)
            }
            integer("Mac.Clipboard.TextLimit", \.maxTextCharacters, 1024...16_777_216)
            if let missed = model.clipboard?.missedObservations, missed > 0 {
                Text(model.ui("Mac.Clipboard.Skipped", String(missed))).foregroundStyle(.secondary)
            }
            Label(model.ui("ClipboardPrivacyWarning.Message"), systemImage: "hand.raised").font(.callout).foregroundStyle(.secondary)
        }
        .alert(model.ui("ClipboardLimitInvalidTitle"), isPresented: $invalidLimit) {
            Button(model.ui("CommonClose"), role: .cancel) {}
        } message: { Text(model.ui("ClipboardLimitInvalidContent")) }
        SettingsGroup(model.ui("RetentionSection.Text")) {
            integer("RetentionDaysLabel.Text", \.retentionDays, 1...3650)
            integer("RetentionCountLabel.Text", \.retentionItemCount, 10...100_000)
        }
        appearance
        SettingsGroup(model.ui("QuickActionsSection")) {
            Text(model.ui("QuickActionsDescription")).foregroundStyle(.secondary)
            ForEach(["file", "image", "text", "url"], id: \.self) { profile in
                SettingsCard { QuickActionEditor(model: model, profile: profile) }
            }
            Button(model.ui("ResetAllQuickActions"), systemImage: "arrow.counterclockwise") { model.update { $0.quickActionPreferences = AppSettings().quickActionPreferences } }
                .accessibilityIdentifier("quick-actions-reset-all")
        }
        StoragePreferences(model: model)
    }
    private var appearance: some View {
        SettingsGroup(model.ui("AppearanceSection.Text")) {
            SettingsSwitch(model: model, title: "Mac.StartAtLogin", key: \.startAtLogin)
                .onChange(of: config.startAtLogin, initial: true) { _, _ in refreshLoginApproval() }
                .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
                    refreshLoginApproval()
                }
            if needsLoginApproval {
                Button(model.ui("Mac.SystemSettings"), systemImage: "gearshape") { SMAppService.openSystemSettingsLoginItems() }
            }
            SettingsRow(title: model.ui("LanguageTitle.Text")) {
                Picker(model.ui("LanguageTitle.Text"), selection: model.preference(\.language)) {
                    Text(model.ui("LanguageSystem.Content")).tag("system")
                    ForEach(AppSettings.languages, id: \.self) { code in
                        Text(Locale(identifier: code).localizedString(forIdentifier: code) ?? code).tag(code)
                    }
                }.frame(width: 224, alignment: .trailing).help(model.ui("LanguageDescription.Text"))
            }
            SettingsRow(title: model.ui("ThemeTitle.Text")) {
                Picker(model.ui("ThemeTitle.Text"), selection: model.preference(\.theme)) {
                    Text(model.ui("ThemeSystem.Content")).tag(Theme.system)
                    Text(model.ui("ThemeLight.Content")).tag(Theme.light)
                    Text(model.ui("ThemeDark.Content")).tag(Theme.dark)
                }.frame(width: 224, alignment: .trailing)
            }
            SettingsSwitch(model: model, title: "ShowFileRelaySettingsPage", key: \.showFileRelaySettingsPage)
                .disabled(config.recentFiles.hasEnabledFolders)
            SettingsSwitch(model: model, title: "ShowDeviceSharingSettingsPage", key: \.showDeviceSharingSettingsPage)
                .disabled(sharing)
            SettingsRow(title: model.ui("CloseBehaviorTitle.Text")) {
                Picker(model.ui("CloseBehaviorTitle.Text"), selection: model.preference(\.closeBehavior)) {
                    Text(model.ui("Mac.KeepRunning")).tag(CloseBehavior.hideToMenuBar)
                    Text(model.ui("CloseBehaviorExit.Content")).tag(CloseBehavior.exit)
                }.frame(width: 224, alignment: .trailing)
            }
            SettingsRow(title: model.ui("Mac.LaunchPage")) {
                Picker(model.ui("Mac.LaunchPage"), selection: model.preference(\.launchPage)) {
                    Text(model.ui("NavSpace.Content")).tag("space")
                    Text(model.ui("NavClipboard.Content")).tag("clipboard")
                    Text(model.ui("NavPinned.Content")).tag("pinned")
                    Text(model.ui("NavMusic.Content")).tag("music")
                    Text(model.ui("ItemSourceRecent")).tag("recent")
                }.frame(width: 224, alignment: .trailing)
            }
        }
    }
    private func refreshLoginApproval() {
        needsLoginApproval = SMAppService.mainApp.status == .requiresApproval
    }
    private func integer(_ title: String, _ key: WritableKeyPath<AppSettings, Int>, _ range: ClosedRange<Int>) -> some View {
        SettingsRow(title: model.ui(title)) {
            SettingsNumber(title: model.ui(title), model: model, key: key, range: range)
        }
    }
    private func limit(_ title: String, _ key: WritableKeyPath<AppSettings, Int64>, _ maximum: Double,
                       unit: Double = 1_048_576, logarithmic: Bool = false) -> some View {
        SettingsValueSlider(title: model.ui(title), model: model,
            read: { Double($0[keyPath: key]) / unit }, write: { $0[keyPath: key] = Int64($1 * unit) },
            range: 1...maximum, step: 1, logarithmic: logarithmic, accept: { amount in
                let bytes = Int64(amount * unit)
                if (key == \.maxClipboardFileBytes && bytes > config.maxClipboardFileTotalBytes) ||
                   (key == \.maxClipboardFileTotalBytes && bytes < config.maxClipboardFileBytes) {
                    invalidLimit = true
                    return false
                }
                return true
            }) { Int($0).formatted() }
    }
}

private struct StoragePreferences: View {
    let model: WorkspaceModel
    @State private var request: ClipboardClearRequest?
    @State private var bytes: Int64?
    @State private var unavailable = false
    @State private var checking = false
    private var title: String {
        guard let request, request.count > 0 else { return model.ui("ClearNothingTitle") }
        return model.ui("ClearConfirmTitle", model.ui(request.rangeResource))
    }
    var body: some View {
        SettingsGroup(model.ui("LocalDataSection.Text")) {
            SettingsCard {
                VStack(alignment: .leading, spacing: 8) {
                    if let bytes {
                        Text(model.ui("StorageSummary", ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)))
                    } else { Text(model.ui(unavailable ? "StorageUnavailable" : "StorageCalculating")) }
                    Text(model.paths.root.path).font(.caption).textSelection(.enabled)
                    Button(model.ui("Mac.OpenData"), systemImage: "folder") { NSWorkspace.shared.open(model.paths.root) }
                }
            }
            Text(model.ui("ClearHistoryDescription.Text")).foregroundStyle(.secondary)
            HStack {
                clearButton(.lastHour, "ClearLastHourButton.Content")
                clearButton(.today, "ClearTodayButton.Content")
                clearButton(.all, "ClearAllButton.Content")
                if model.undoReceipt != nil { Button(model.ui("UndoButton.Content"), systemImage: "arrow.uturn.backward") { model.undo() } }
            }.disabled(checking)
        }
        .task(id: model.undoReceipt?.id) {
            do {
                bytes = try await SettingsStorage.shared.size(of: model.paths.root)
                unavailable = false
            } catch is CancellationError {} catch { bytes = nil; unavailable = true }
        }
        .alert(title, isPresented: controlBinding(get: { request != nil }, set: { if !$0 { request = nil } }), presenting: request) { result in
            if result.count > 0 {
                Button(model.ui("ClearConfirmButton"), role: .destructive) { model.clearClipboard(result) }
                Button(model.ui("CommonCancel"), role: .cancel) {}
            } else { Button(model.ui("CommonClose"), role: .cancel) {} }
        } message: { result in
            Text(result.count > 0 ? model.ui("ClearConfirmContent", String(result.count)) : model.ui("ClearNothingContent"))
        }
    }
    private func clearButton(_ range: ClipboardClearRange, _ key: String) -> some View {
        Button(model.ui(key), role: .destructive) {
            checking = true
            Task {
                defer { checking = false }
                do { request = try await model.prepareClear(range) }
                catch { model.error = error.localizedDescription }
            }
        }
    }
}
private struct QuickActionEditor: View {
    let model: WorkspaceModel
    let profile: String
    private var preference: QuickActionPreference { model.settings.quickActionPreferences[profile] ?? .init() }
    private var title: String {
        let keys = ["file": "QuickActionFiles", "image": "QuickActionImages", "text": "QuickActionText", "url": "QuickActionUrls"]
        return model.ui(keys[profile] ?? "QuickActionsSection")
    }
    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text(title).fontWeight(.medium)
                Spacer()
                Toggle(model.ui("QuickActionAutomatic"), isOn: controlBinding(get: { preference.automatic }, set: { automatic in
                    model.update {
                        if automatic { $0.quickActionPreferences[profile] = .init() }
                        else { $0.quickActionPreferences[profile, default: .init()].automatic = false }
                    }
                })).toggleStyle(.switch).accessibilityIdentifier("quick-actions-automatic-" + profile)
            }
            if !preference.automatic {
                HStack(alignment: .top, spacing: 8) {
                    ForEach(0..<3, id: \.self) { index in
                        slot(index)
                    }
                }
                Button(model.ui("ResetQuickActions"), systemImage: "arrow.counterclockwise") { model.update { $0.quickActionPreferences[profile] = .init() } }
                    .accessibilityIdentifier("quick-actions-reset-" + profile)
            }
        }
    }
    private func slot(_ index: Int) -> some View {
        let selected = preference.actions.indices.contains(index) ? preference.actions[index] : nil
        let title = model.ui("QuickActionSlot", String(index + 1))
        return VStack(alignment: .leading, spacing: 4) {
            Text(title).font(.callout).foregroundStyle(.secondary)
            Picker(title, selection: controlBinding(get: { selected }, set: { value in
                model.update { settings in
                    var current = settings.quickActionPreferences[profile, default: .init()]
                    while current.actions.count < 3 { current.actions.append(nil) }
                    current.actions[index] = value
                    settings.quickActionPreferences[profile] = current
                }
            })) {
                Text(model.ui("QuickActionNone")).tag(nil as QuickAction?)
                ForEach(QuickActionRules.registeredLocalActions, id: \.self) { action in
                    Label(model.ui(action.labelResource), systemImage: action.symbol).tag(Optional(action))
                        .disabled(action != selected && preference.actions.contains(action))
                }
                if let selected, !QuickActionRules.registeredLocalActions.contains(selected) {
                    Label(model.ui(selected.labelResource), systemImage: selected.symbol).tag(Optional(selected))
                }
            }.labelsHidden()
                .accessibilityIdentifier("quick-actions-\(profile)-\(index)")
        }.frame(maxWidth: .infinity, alignment: .leading)
    }
}
