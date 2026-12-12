import SwiftUI
import AppKit
import DropSpaceCore
import DropSpacePlatform

struct MusicApplicationsView: View {
    let model: WorkspaceModel
    private var sources: [String] {
        let activity = model.settings.islandActivity
        return MediaSourcePolicy.displayed(available: model.media.availablePlayers + activity.accessibilityPlayerIDs + activity.previewPlayerIDs, settings: activity)
    }
    var body: some View {
        SettingsGroup(model.ui("MusicApplications")) {
            Toggle(model.ui("MusicAllApplications"), isOn: controlBinding(
                get: { !MediaSourcePolicy.restricted(model.settings.islandActivity) },
                set: { all in
                    let available = sources
                    model.update { MediaSourcePolicy.setAll(all, available: available, settings: &$0.islandActivity) }
                })).accessibilityIdentifier("music-all-applications")
            Text(model.ui("Mac.MediaApplicationsHelp")).font(.caption).foregroundStyle(.secondary)
            Text(model.ui("Mac.MediaCoverHelp")).font(.caption).foregroundStyle(.secondary)
            if sources.isEmpty { Text(model.ui("MusicApplicationsEmpty")).foregroundStyle(.secondary) }
            ForEach(sources, id: \.self) { source in
                let displayed = sources
                let player = NativeMediaService.players.keys.first { $0.caseInsensitiveCompare(source) == .orderedSame } ?? source
                SettingsCard {
                    VStack(alignment: .leading, spacing: 8) {
                        Toggle(isOn: controlBinding(
                            get: { MediaSourcePolicy.allows(source, settings: model.settings.islandActivity) },
                            set: { selected in
                                model.update {
                                    MediaSourcePolicy.setSelected(source, selected: selected, displayed: displayed, settings: &$0.islandActivity)
                                }
                            })) {
                                MediaApplicationLabel(source: player)
                            }.accessibilityIdentifier("music-source-" + source)
                        if model.media.needsConnection.contains(player) || model.media.controls(for: player) != nil {
                            PlayerConnectionButton(model: model, source: player)
                        }
                        if model.media.previewEligible.contains(player) || model.settings.islandActivity.previewPlayerIDs.contains(player) {
                            let enabled = model.settings.islandActivity.previewPlayerIDs.contains(player)
                            Toggle(model.ui("Mac.PlayerPreview"), isOn: controlBinding(
                                get: { model.settings.islandActivity.previewPlayerIDs.contains(player) },
                                set: { selected in
                                    model.update { settings in
                                        settings.islandActivity.previewPlayerIDs.removeAll { $0 == player }
                                        if selected { settings.islandActivity.previewPlayerIDs.append(player) }
                                    }
                                }))
                                .disabled(!enabled && !model.media.previewEligible.contains(player))
                                .accessibilityIdentifier("music-preview-" + player)
                            Text(model.ui("Mac.PlayerPreviewHelp")).font(.caption).foregroundStyle(.secondary)
                        }
                    }
                }
            }
        }.disabled(model.isQuitting)
    }
}

struct PlayerConnectionButton: View {
    let model: WorkspaceModel
    let source: String
    var component = false
    @State private var confirming = false
    @State private var saving = false

    private var controls: NativeNeteaseControls? { model.media.controls(for: source) }
    private var enabled: Bool { model.settings.islandActivity.accessibilityPlayerIDs.contains(source) }
    private var allowed: Bool {
        let activity = model.settings.islandActivity
        return activity.enableMediaActivity && MediaSourcePolicy.allows(source, settings: activity)
    }
    private var name: String {
        switch source {
        case NativeNeteaseControls.bundleID: model.ui("LyricsProviderNetEase")
        case "com.tencent.QQMusicMac": model.ui("LyricsProviderQqMusic")
        case "com.kugou.mac.Music": model.ui("LyricsProviderKugou")
        default: NativeMediaService.players[source] ?? source
        }
    }
    private var connectTitle: String {
        component ? model.ui("NeteaseEnhancementInstall") : model.ui("Mac.MediaConnectPlayer", name)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if source == NativeNeteaseControls.bundleID && !component {
                Button(model.ui("NeteaseEnhancementTitle"), systemImage: "shippingbox", action: model.openComponentSettings)
            } else if let controls {
                if !allowed { Text(model.ui("Mac.PlayerAccessBlocked")).font(.caption).foregroundStyle(.secondary) }
                if !enabled {
                    Button(connectTitle, systemImage: "link") { confirming = true }
                        .disabled(!allowed || controls.state == .notInstalled)
                        .accessibilityIdentifier("media-enable-" + source)
                } else {
                    if allowed && controls.state == .needsPermission {
                        Button(model.ui("Mac.PlayerAllowAccessibility"), systemImage: "accessibility") { controls.requestPermission() }
                            .accessibilityIdentifier(component ? "netease-request-access" : "media-request-" + source)
                    }
                    Button(model.ui(component ? "NeteaseEnhancementRemove" : "Mac.PlayerDisconnect"), systemImage: "minus.circle") { save(false) }
                        .accessibilityIdentifier("media-disable-" + source)
                }
            } else if allowed && model.media.automationDenied.contains(source) {
                Button {
                    if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Automation") {
                        NSWorkspace.shared.open(url)
                    }
                } label: {
                    Label(name + " · " + model.ui("Mac.SystemSettings"), systemImage: "gearshape")
                }
                .help(model.ui("Mac.MediaAutomationDenied", name))
                .accessibilityIdentifier("media-automation-settings-" + source)
            } else if allowed {
                Button(connectTitle, systemImage: "link") { Task { await model.media.connect(source) } }
                    .accessibilityIdentifier("media-automate-" + source)
            }
        }
        .disabled(saving || model.musicRestart.isRetiring || model.isQuitting)
        .confirmationDialog(connectTitle, isPresented: $confirming, titleVisibility: .visible) {
            Button(connectTitle) { save(true) }
            Button(model.ui("CommonCancel"), role: .cancel) {}
        } message: {
            Text(model.ui("Mac.PlayerConnectionHelp") + "\n\n" + model.ui("Mac.MediaCoverHelp"))
        }
    }

    private func save(_ enabled: Bool) {
        saving = true
        Task {
            defer { saving = false }
            await model.update { MediaSourcePolicy.setAccessibility(source, enabled: enabled, settings: &$0.islandActivity) }.value
            guard enabled, let controls, controls.connected, !model.isQuitting else { return }
            await controls.refresh()
            if controls.state == .needsPermission { controls.requestPermission() }
        }
    }
}

private struct MediaApplicationLabel: View {
    let source: String
    @State private var name = ""
    @State private var icon: NSImage?
    var body: some View {
        HStack(spacing: 12) {
            if let icon { Image(nsImage: icon).resizable().frame(width: 28, height: 28).accessibilityHidden(true) }
            VStack(alignment: .leading, spacing: 2) {
                Text(name.isEmpty ? source : name)
                Text(source).font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
            }
        }.task(id: source) {
            name = NativeMediaService.players[source] ?? source
            if let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: source) {
                name = Bundle(url: url)?.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String ?? name
                icon = NSWorkspace.shared.icon(forFile: url.path)
            } else { icon = nil }
        }
    }
}
