import SwiftUI
import AppKit
import UserNotifications
import DropSpaceCore
import DropSpacePlatform

struct SettingsView: View {
    @Bindable var model: WorkspaceModel
    static let allPages = ["General", "Island", "Shortcuts", "Relay", "Agents", "Widgets", "DLC", "Downloads",
                           "SystemActivities", "Devices", "Updates", "About"]
    @State private var explicit = Set<String>()
    private var section: String { model.settingsSection }
    private var categories: [String] { Self.allPages.filter { $0 == section || explicit.contains($0) || visible($0) } }
    private func visible(_ page: String) -> Bool {
        switch page {
        case "Relay": model.settings.showFileRelaySettingsPage
        case "Devices": model.settings.showDeviceSharingSettingsPage
        default: true
        }
    }
    var body: some View {
        VStack(spacing: 0) {
            SettingsError(model: model).padding(.horizontal, 24)
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    switch section {
                    case "Island": IslandSettings(model: model)
                    case "Shortcuts": ShortcutSettings(model: model)
                    case "Relay": FileRelaySettingsView(model: model)
                    case "Agents": AgentConnectionsView(model: model)
                    case "Widgets": WidgetEditor(model: model)
                    case "Downloads": DownloadHistoryView(model: model)
                    case "SystemActivities": activities
                    case "Devices": DeviceSettingsView(model: model)
                    case "Updates": MacUpdateSettingsView(model: model)
                    case "DLC": components
                    case "About": about
                    default: GeneralSettings(model: model)
                    }
                }
                .frame(maxWidth: 780, alignment: .leading).padding(24)
                .frame(maxWidth: .infinity, alignment: section == "About" ? .center : .leading)
            }
            .defaultScrollAnchor(section == "About" ? .center : .top, for: .alignment)
            .id(section)
        }
        .background {
            SettingsNavigation(model: model, categories: categories, selection: $model.settingsSection)
                .frame(width: 0, height: 0)
        }
        .onKeyPress(keys: [.tab]) { press in
            guard press.modifiers == .control || press.modifiers == [.control, .shift] else { return .ignored }
            model.settingsSection = SettingsNavigation.adjacent(to: section, in: categories, backwards: press.modifiers.contains(.shift))
            return .handled
        }
        .onChange(of: section, initial: true) { _, value in
            if !visible(value) { explicit.insert(value) }
        }
        .onChange(of: model.settings.showFileRelaySettingsPage) { _, _ in explicit.remove("Relay") }
        .onChange(of: model.settings.showDeviceSharingSettingsPage) { _, _ in explicit.remove("Devices") }
        .onDisappear {
            explicit.removeAll()
            if !visible(section) { model.settingsSection = "General" }
        }
        .environment(\.locale, Locale(identifier: model.ui.language))
        .navigationTitle("DropSpace · " + model.ui("NavSettings.Content"))
    }
    private var activities: some View {
        SettingsGroup(model.ui("SettingsPageSystemActivities")) {
            SettingsSwitch(model: model, title: "Mac.Activities.Notifications", key: \.systemActivities.showApplicationNotifications)
            if model.settings.systemActivities.showApplicationNotifications {
                SettingsCard {
                    VStack(alignment: .leading, spacing: 6) {
                        LabeledContent(model.ui("Mac.Activities.Permission"), value: notificationPermissionLabel)
                        if let error = model.activities.error { Text(error).foregroundStyle(.red) }
                        if let url = URL(string: "x-apple.systempreferences:com.apple.Notifications-Settings.extension") {
                            Link(model.ui("Mac.SystemSettings"), destination: url)
                        }
                    }
                }
            }
            BannerSettings(model: model)
            SettingsSwitch(model: model, title: "ActivitiesVolume", key: \.systemActivities.showVolumeChanges)
            if model.settings.systemActivities.showVolumeChanges {
                if let current = model.activities.volume.current {
                    LabeledContent(model.ui("ActivityVolume"), value: current.muted ? model.ui("ActivityMuted") : "\(current.percent)%")
                }
                if model.activities.volume.unavailableReason != nil { Text(model.ui("MusicWindowVolumeUnavailable")).foregroundStyle(.secondary) }
            }
        }.onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            if model.settings.systemActivities.showApplicationNotifications {
                Task { await model.activities.configure(model.settings.systemActivities) }
            }
        }
    }
    private var notificationPermissionLabel: String {
        switch model.activities.notificationAuthorization {
        case .authorized: model.ui("Mac.Activities.Allowed")
        case .provisional: model.ui("Mac.Activities.Quiet")
        case .denied: model.ui("Mac.Activities.Denied")
        case .notDetermined: model.ui("Mac.Activities.NotRequested")
        default: model.ui("StorageUnavailable")
        }
    }
    @ViewBuilder private var components: some View {
        SettingsGroup(model.ui("DlcTitle")) {
            Text(model.ui("DlcDescription")).foregroundStyle(.secondary)
            NeteaseControlsView(model: model)
            if let models = model.aiModels { AIModelComponents(models: models, model: model) }
            if let modules = model.modules { ModuleInventoryView(model: model, modules: modules) }
        }
    }
    private var about: some View {
        VStack(spacing: 12) {
            Button { model.island?.showReleaseHistory() } label: {
                Image(nsImage: NSApp.applicationIconImage).resizable().scaledToFit().frame(width: 112, height: 112)
            }.buttonStyle(.plain).accessibilityIdentifier("AboutReleaseHistory")
                .accessibilityLabel(model.ui("AboutReleaseHistoryHint")).help(model.ui("AboutReleaseHistoryHint"))
            Text(Baseline.display).font(.system(size: 28, weight: .semibold)).textSelection(.enabled)
            Button(model.ui("ViewReleaseNotesButton.Content"), systemImage: "clock.arrow.circlepath") {
                model.island?.showReleaseHistory()
            }
            .accessibilityIdentifier("AboutReleaseHistoryButton")
            Link(destination: URL(string: "https://github.com/airanluo-dot/DropSpace")!) {
                Label("GitHub", systemImage: "arrow.up.forward.square")
            }
        }.frame(maxWidth: .infinity).padding(.vertical, 32)
    }
}

extension WorkspaceModel {
    func preference<T>(_ key: WritableKeyPath<AppSettings, T>) -> Binding<T> {
        controlBinding(get: { self.settings[keyPath: key] }, set: { value in self.update { $0[keyPath: key] = value } })
    }
}

struct SettingsSwitch: View {
    let model: WorkspaceModel
    let title: String
    let key: WritableKeyPath<AppSettings, Bool>
    var help: String? = nil
    var body: some View {
        SettingsCard {
            Toggle(isOn: model.preference(key)) {
                SettingsSwitchLabel(model: model, title: title, help: help)
            }.toggleStyle(.switch).accessibilityIdentifier(title)
        }
    }
}

struct SettingsSwitchLabel: View {
    let model: WorkspaceModel
    let title: String
    let help: String?
    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(model.ui(title))
            if let help { Text(model.ui(help)).font(.callout).foregroundStyle(.secondary) }
        }.frame(maxWidth: .infinity, alignment: .leading).fixedSize(horizontal: false, vertical: true)
    }
}

private struct BannerSettings: View {
    let model: WorkspaceModel
    @State private var confirm = false
    private var enabled: Bool { model.settings.systemActivities.mirrorVisibleBanners }
    private var mirror: NativeBannerMirror { model.activities.bannerMirror }

    var body: some View {
        SettingsCard {
            VStack(alignment: .leading, spacing: 8) {
                Toggle(isOn: controlBinding(get: { enabled }, set: { value in
                    if value { confirm = true }
                    else { model.update { $0.systemActivities.mirrorVisibleBanners = false } }
                })) {
                    SettingsSwitchLabel(model: model, title: "Mac.Banners.Title", help: "Mac.Banners.Help")
                }.toggleStyle(.switch).accessibilityIdentifier("mirror-visible-notification-banners")
                if enabled {
                    switch mirror.status {
                    case .permission:
                        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
                            Link(model.ui("Mac.Banners.Permission"), destination: url)
                        }
                    case .waiting: Text(model.ui("Mac.Banners.Waiting")).foregroundStyle(.secondary)
                    case .paused: Text(model.ui("Mac.Banners.Paused")).foregroundStyle(.secondary)
                    case .listening: Label(model.ui("Mac.Banners.Active"), systemImage: "checkmark.circle").foregroundStyle(.secondary)
                    case .off: EmptyView()
                    }
                }
            }
        }
        .alert(model.ui("Mac.Banners.Title"), isPresented: $confirm) {
            Button(model.ui("CommonCancel"), role: .cancel) {}
            Button(model.ui("Mac.Banners.Enable")) {
                mirror.requestPermission()
                model.update { $0.systemActivities.mirrorVisibleBanners = true }
            }
        } message: {
            Text(model.ui("Mac.Banners.Help"))
        }
    }
}
