import AppKit
import SwiftUI
import DropSpaceCore

struct DeviceSettingsView: View {
    @Bindable var model: WorkspaceModel

    var body: some View {
        SettingsGroup(model.ui("DevicesSharingSection.Text")) {
            SettingsCard {
                VStack(alignment: .leading, spacing: 12) {
                    toggle("DeviceHandoff", model.settings.enableDeviceHandoff, detail: "Mac.HandoffNetwork") { enabled in
                        model.update {
                            $0.enableDeviceHandoff = enabled
                            if !enabled { $0.enableCrossDeviceClipboard = false }
                        }
                    }
                    .disabled(model.devices?.changing != false)
                    // The persisted switch only changes after Keychain and
                    // Bonjour finish. Show the first start while they run.
                    if let devices = model.devices, model.settings.enableDeviceHandoff || devices.changing {
                        Divider()
                        DeviceConnectionControls(model: model, devices: devices)
                    }
                }
            }
            SettingsCard {
                VStack(alignment: .leading, spacing: 12) {
                    toggle("CrossDeviceClipboard", model.settings.enableCrossDeviceClipboard) { enabled in
                        model.update {
                            $0.enableCrossDeviceClipboard = enabled
                            if enabled { $0.enableDeviceHandoff = true }
                        }
                    }
                    .disabled(model.devices?.changing != false)
                    Divider()
                    HStack(spacing: 16) {
                        labels("DefaultClipboardSyncMode", detail: "DefaultClipboardSyncModeDescription.Text")
                        ClipboardModePicker(ui: model.ui, title: model.ui("DefaultClipboardSyncModeTitle.Text"),
                            selection: controlBinding(get: { model.settings.defaultClipboardSyncMode },
                                               set: { value in model.update { $0.defaultClipboardSyncMode = value } }))
                            .accessibilityHint(model.ui("DefaultClipboardSyncModeDescription.Text"))
                            .accessibilityIdentifier("DefaultClipboardSyncModeCombo")
                    }
                    if let devices = model.devices { DevicePeerControls(model: model, devices: devices) }
                }
            }
            if let devices = model.devices, !devices.receivedTransfers.isEmpty {
                SettingsCard {
                    DisclosureGroup(model.ui("FileTransfersTitle")) {
                        LazyVStack(alignment: .leading, spacing: 10) { TransferInbox(devices: devices, ui: model.ui) }
                            .padding(.top, 10)
                    }
                }
            }
            SettingsCard {
                VStack(alignment: .leading, spacing: 10) {
                    toggle("NearbySharing", model.settings.enableNearbySharing) { enabled in
                        model.update { $0.enableNearbySharing = enabled }
                    }
                    .disabled(model.shares == nil)
                    if let shares = model.shares {
                        Button(model.ui("ManageNearbyLinksLabel.Text"), systemImage: "link") {
                            model.openMainWindow?(); shares.showsPanel = true
                        }
                        .accessibilityIdentifier("ManageNearbyLinks")
                        .accessibilityHint(model.ui(model.settings.enableNearbySharing ? "NearbyLinksLifetime" : "NearbyLinksDisabled"))
                    }
                }
            }
            SettingsCard {
                VStack(alignment: .leading, spacing: 10) {
                    toggle("InternetSharing", model.settings.enableInternetSharing) { enabled in
                        model.update { $0.enableInternetSharing = enabled }
                    }
                    .disabled(model.internetShares == nil)
                    if let shares = model.internetShares {
                        InternetBackendSettings(model: model, shares: shares)
                        Button(model.ui("Mac.InternetManage"), systemImage: "lock.shield") {
                            model.openMainWindow?(); shares.showsPanel = true
                        }
                        .accessibilityIdentifier("ManageInternetLinks")
                    }
                }
            }
        }
        .onChange(of: model.devices?.error) { previous, current in
            if current == nil, model.error == previous { model.error = nil }
        }
    }

    private func labels(_ prefix: String, detail: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(model.ui(prefix + "Title.Text")).fontWeight(.semibold)
            Text(model.ui(detail)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }.frame(maxWidth: .infinity, alignment: .leading)
            .accessibilityHidden(true)
    }
    private func toggle(_ prefix: String, _ value: Bool, detail: String? = nil, change: @escaping @MainActor @Sendable (Bool) -> Void) -> some View {
        let detail = detail ?? prefix + "Description.Text"
        return HStack(spacing: 24) {
            labels(prefix, detail: detail)
            Toggle(model.ui(prefix + "Title.Text"), isOn: controlBinding(get: { value }, set: change))
                .labelsHidden().toggleStyle(.switch).accessibilityIdentifier(prefix + "Toggle")
                .accessibilityHint(model.ui(detail))
        }
    }
}

private struct DeviceConnectionControls: View {
    let model: WorkspaceModel
    @Bindable var devices: NativeDevices
    var body: some View {
        if devices.changing {
            ProgressView(model.ui("DeviceServiceStarting")).controlSize(.small)
                .accessibilityIdentifier("DropLinkStarting")
        } else if !devices.enabled {
            HStack {
                if let issue = devices.unavailableReason {
                    Text(model.ui("DeviceServiceUnavailable", issue)).foregroundStyle(.red).textSelection(.enabled)
                }
                Spacer()
                Button(model.ui("DownloadRetry"), systemImage: "arrow.clockwise") { devices.retryConnection() }
                    .accessibilityIdentifier("RetryDeviceHandoff")
            }
            networkHelp
        } else {
            if let name = devices.advertisedName {
                Label(model.ui("Mac.DiscoverableAs", name), systemImage: "network")
                    .textSelection(.enabled).accessibilityIdentifier("DropLinkAdvertisedName")
            }
            if let endpoint = devices.endpoint {
                Text(endpoint.absoluteString).font(.caption.monospaced())
                    .textSelection(.enabled).accessibilityIdentifier("DropLinkEndpoint")
            }
            if let fingerprint = devices.fingerprint {
                DisclosureGroup(model.ui("Mac.DeviceFingerprint")) {
                    Text(fingerprint).font(.caption.monospaced()).textSelection(.enabled)
                }
            }
            Text(model.ui("Mac.PairInstructions")).font(.caption).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 8) {
                Button(model.ui("RefreshDevicesButton.Content"), systemImage: "arrow.clockwise") { devices.discover() }
                    .disabled(devices.discovering || devices.pairing).accessibilityIdentifier("RefreshDevicesButton")
                Button(model.ui("PairDeviceButton.Content"), systemImage: "link.badge.plus") { devices.pairSelected() }
                    .disabled(devices.selected == nil || devices.discovering || devices.pairing)
                    .accessibilityIdentifier("PairDeviceButton")
                if devices.discovering || devices.pairing || devices.sending > 0 {
                    ProgressView().controlSize(.small)
                    Button(model.ui("CommonCancel"), systemImage: "xmark.circle") { devices.cancelOperations() }
                        .accessibilityIdentifier("DropLinkCancelOperations")
                }
            }
            if let paired = devices.pairedName {
                Label(model.ui("PairedDevice", paired), systemImage: "checkmark.circle")
            } else if devices.searched && !devices.discovering {
                Text(devices.devices.isEmpty ? model.ui("NoDevicesFound") : model.ui("DevicesFound", String(devices.devices.count)))
                    .foregroundStyle(.secondary)
            }
            if !devices.discovering && ((devices.searched && devices.devices.isEmpty) || devices.discoveryFailed) {
                networkHelp
            }
            if !devices.devices.isEmpty {
                List(selection: $devices.selected) {
                    ForEach(devices.devices) { device in
                        HStack(spacing: 8) {
                            Label(device.displayName, systemImage: device.platform.deviceSymbol).lineLimit(1)
                            Text(device.platform.deviceName).foregroundStyle(.secondary).fixedSize()
                            Text(device.identityFingerprint.prefix(8)).font(.caption.monospaced())
                                .foregroundStyle(.secondary).fixedSize().help(device.identityFingerprint)
                            if devices.peers.contains(where: { device.matches($0) }) {
                                Image(systemName: "checkmark.circle").accessibilityLabel(model.ui("Mac.PeerPaired"))
                            }
                        }
                        .accessibilityElement(children: .combine)
                        .accessibilityIdentifier("DiscoveredDevice-" + device.id.dropLinkN)
                        .tag(device.id)
                    }
                }
                .frame(height: min(180, CGFloat(devices.devices.count) * 32 + 16)).listStyle(.plain)
                .accessibilityIdentifier("DiscoveredDevicesList")
            }
        }
    }
    private var networkHelp: some View {
        HStack(spacing: 12) {
            Text(model.ui("Mac.LocalNetworkAccess")).font(.caption).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            if let settings = NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.apple.systempreferences") {
                Button(model.ui("Mac.SystemSettings"), systemImage: "gearshape") { NSWorkspace.shared.open(settings) }
                    .controlSize(.small).accessibilityIdentifier("OpenLocalNetworkSettings")
            }
        }
    }
}

private struct ClipboardModePicker: View {
    let ui: Localizer
    let title: String
    @Binding var selection: ClipboardSyncMode
    var body: some View {
        Picker(title, selection: $selection) {
            Text(ui("ClipboardSyncModeOff.Content")).tag(ClipboardSyncMode.off)
            Text(ui("ClipboardSyncModeManual.Content")).tag(ClipboardSyncMode.manual)
            Text(ui("ClipboardSyncModeTextUrl.Content")).tag(ClipboardSyncMode.textAndURL)
            Text(ui("ClipboardSyncModeTextUrlImage.Content")).tag(ClipboardSyncMode.textURLAndImage)
        }.labelsHidden().frame(maxWidth: 220)
    }
}

private struct DevicePeerControls: View {
    let model: WorkspaceModel
    let devices: NativeDevices
    @State private var removing: DropLinkPeer?
    var body: some View {
        if let status = devices.clipboardStatus {
            HStack {
                Text(status).font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
                Button(model.ui("CommonClose"), systemImage: "xmark") { devices.clearClipboardStatus() }
            }
        }
        if !devices.peers.isEmpty {
            VStack(alignment: .leading, spacing: 12) {
                ForEach(devices.peers) { peer in
                    Divider()
                    HStack(spacing: 12) {
                        Image(systemName: peer.platform.deviceSymbol).accessibilityHidden(true)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(peer.displayName).lineLimit(2).help(peer.displayName)
                            Text(peer.identitySummary + " · " + model.ui(peer.trustState == .trusted ? "Mac.PeerPaired" : "Mac.PeerPending"))
                                .font(.caption).foregroundStyle(.secondary).help(peer.identityFingerprint)
                        }.frame(maxWidth: .infinity, alignment: .leading)
                            .accessibilityElement(children: .combine)
                        if peer.trustState == .trusted {
                            ClipboardModePicker(ui: model.ui, title: peer.selectionLabel + " · " + model.ui("CrossDeviceClipboardTitle.Text"),
                                selection: controlBinding(get: { model.settings.clipboardMode(for: peer.id) },
                                    set: { mode in model.update { $0.setClipboardMode(mode, for: peer.id) } }))
                                .accessibilityIdentifier("ClipboardPeerMode-" + peer.id.dropLinkN)
                        }
                        Button(model.ui("Mac.UnpairDevice"), systemImage: "minus.circle") { removing = peer }
                            .accessibilityLabel(model.ui("Mac.UnpairDevice") + " · " + peer.selectionLabel)
                            .accessibilityIdentifier("Unpair-" + peer.id.dropLinkN)
                    }
                }
            }
            .confirmationDialog(model.ui("Mac.UnpairTitle", removing?.displayName ?? ""),
                isPresented: controlBinding(get: { removing != nil }, set: { if !$0 { removing = nil } }),
                titleVisibility: .visible, presenting: removing) { peer in
                    Button(model.ui("Mac.UnpairDevice"), role: .destructive) { devices.unpair(peer) }
                    Button(model.ui("CommonCancel"), role: .cancel) {}
                } message: { peer in Text(peer.identitySummary) }
        }
    }
}

private struct InternetBackendSettings: View {
    let model: WorkspaceModel
    let shares: NativeInternetShares
    @State private var draft = ""
    private var normalized: String { draft.trimmingCharacters(in: .whitespacesAndNewlines) }
    private var valid: Bool { normalized.isEmpty || ShareServiceAddress.parse(normalized) != nil }
    private var canSave: Bool {
        valid && normalized != (model.settings.internetShareBackendURL ?? "") && !shares.creating && !model.savingSettings
    }
    private func save() {
        guard canSave else { return }
        let origin = normalized.isEmpty ? nil : normalized
        model.update { $0.internetShareBackendURL = origin }
    }
    var body: some View {
        if shares.externallyConfigured {
            if let host = shares.backendURL?.host {
                Label(model.ui("Mac.BackendEnvironment", host), systemImage: "lock")
            } else {
                Text(model.ui("Mac.InternetBackendMissing")).foregroundStyle(.secondary)
            }
        } else {
            HStack {
                Text(model.ui("Mac.BackendOrigin")).accessibilityHidden(true)
                TextField(model.ui("Mac.BackendOrigin"), text: $draft, prompt: Text("https://share.example.org"))
                    .labelsHidden().textFieldStyle(.roundedBorder).autocorrectionDisabled()
                    .onSubmit(save)
                    .accessibilityIdentifier("InternetShareBackend")
                    .accessibilityHint(model.ui(valid ? "Mac.ShareSetup" : "Mac.BackendInvalid"))
                Button(model.ui("ModuleSave"), action: save)
                    .disabled(!canSave).accessibilityIdentifier("SaveInternetShareBackend")
            }
            .onChange(of: model.settings.internetShareBackendURL, initial: true) { _, value in draft = value ?? "" }
            Text(model.ui(valid ? "Mac.ShareSetup" : "Mac.BackendInvalid"))
                .foregroundStyle(valid ? Color.secondary : Color.red).font(.caption).fixedSize(horizontal: false, vertical: true)
        }
    }
}
