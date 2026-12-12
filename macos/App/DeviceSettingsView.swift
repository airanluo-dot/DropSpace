import SwiftUI
import DropSpaceCore

struct DeviceSettingsView: View {
    @Bindable var model: WorkspaceModel

    var body: some View {
        SettingsGroup(model.ui("DevicesSharingSection.Text")) {
            SettingsCard {
                VStack(alignment: .leading, spacing: 12) {
                    toggle("DeviceHandoff", model.settings.enableDeviceHandoff) { enabled in
                        model.update {
                            $0.enableDeviceHandoff = enabled
                            if !enabled { $0.enableCrossDeviceClipboard = false }
                        }
                    }
                    if let devices = model.devices, model.settings.enableDeviceHandoff {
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
                    Divider()
                    HStack(spacing: 16) {
                        labels("DefaultClipboardSyncMode")
                        ClipboardModePicker(ui: model.ui, title: model.ui("DefaultClipboardSyncModeTitle.Text"),
                            selection: controlBinding(get: { model.settings.defaultClipboardSyncMode },
                                               set: { value in model.update { $0.defaultClipboardSyncMode = value } }))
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
                    if let shares = model.shares {
                        Button(model.ui("ManageNearbyLinksLabel.Text")) { model.openMainWindow?(); shares.showsPanel = true }
                    }
                }
            }
            SettingsCard {
                VStack(alignment: .leading, spacing: 10) {
                    toggle("InternetSharing", model.settings.enableInternetSharing) { enabled in
                        model.update { $0.enableInternetSharing = enabled }
                    }
                    if let shares = model.internetShares {
                        InternetBackendSettings(model: model, shares: shares)
                        Button(model.ui("Mac.InternetManage")) { model.openMainWindow?(); shares.showsPanel = true }
                    }
                }
            }
        }
    }

    private func labels(_ prefix: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(model.ui(prefix + "Title.Text")).fontWeight(.semibold)
            Text(model.ui(prefix + "Description.Text")).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }.frame(maxWidth: .infinity, alignment: .leading)
    }
    private func toggle(_ prefix: String, _ value: Bool, change: @escaping @MainActor @Sendable (Bool) -> Void) -> some View {
        HStack(spacing: 24) {
            labels(prefix)
            Toggle(model.ui(prefix + "Title.Text"), isOn: controlBinding(get: { value }, set: change))
                .labelsHidden().toggleStyle(.switch).accessibilityIdentifier(prefix + "Toggle")
        }
    }
}

private struct DeviceConnectionControls: View {
    let model: WorkspaceModel
    @Bindable var devices: NativeDevices
    var body: some View {
        if devices.changing { ProgressView(model.ui("DeviceServiceStarting")).controlSize(.small) }
        if let issue = devices.unavailableReason {
            HStack {
                Text(model.ui("DeviceServiceUnavailable", issue)).foregroundStyle(.red).textSelection(.enabled)
                Spacer()
                Button(model.ui("DownloadRetry")) { devices.retryConnection() }.disabled(devices.changing)
                    .accessibilityIdentifier("RetryDeviceHandoff")
            }
            Text(model.ui("Mac.LocalNetworkAccess")).font(.caption).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        if let endpoint = devices.endpoint {
            Label(endpoint.absoluteString, systemImage: "network").font(.caption.monospaced())
                .textSelection(.enabled).accessibilityIdentifier("DropLinkEndpoint")
        }
        if let fingerprint = devices.fingerprint {
            DisclosureGroup(model.ui("Mac.DeviceFingerprint")) {
                Text(fingerprint).font(.caption.monospaced()).textSelection(.enabled)
            }
        }
        if let error = devices.error { Text(error).foregroundStyle(.red).textSelection(.enabled) }
        if devices.enabled {
            Text(model.ui("Mac.PairInstructions")).font(.caption).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 8) {
                Button(model.ui("RefreshDevicesButton.Content")) { devices.discover() }
                    .disabled(devices.discovering || devices.pairing).accessibilityIdentifier("RefreshDevicesButton")
                Button(model.ui("PairDeviceButton.Content")) { devices.pairSelected() }
                    .disabled(devices.selected == nil || devices.discovering || devices.pairing)
                    .accessibilityIdentifier("PairDeviceButton")
                if devices.discovering || devices.pairing || devices.sending > 0 {
                    ProgressView().controlSize(.small)
                    Button(model.ui("CommonCancel")) { devices.cancelOperations() }
                }
            }
            if let paired = devices.pairedName {
                Label(model.ui("PairedDevice", paired), systemImage: "checkmark.circle")
            } else if devices.searched && !devices.discovering {
                Text(devices.devices.isEmpty ? model.ui("NoDevicesFound") : model.ui("DevicesFound", String(devices.devices.count)))
                    .foregroundStyle(.secondary)
            }
            if !devices.devices.isEmpty {
                List(selection: $devices.selected) {
                    ForEach(devices.devices) { device in
                        HStack(spacing: 8) {
                            Label(device.displayName, systemImage: device.platform.deviceSymbol)
                            Text(device.platform.deviceName).foregroundStyle(.secondary)
                            if devices.peers.contains(where: { device.matches($0) }) {
                                Image(systemName: "checkmark.circle").accessibilityLabel(model.ui("Mac.PeerPaired"))
                            }
                        }.tag(device.id)
                    }
                }
                .frame(height: min(180, CGFloat(devices.devices.count) * 32 + 16)).listStyle(.plain)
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
                Button(model.ui("CommonClose")) { devices.clearClipboardStatus() }
            }
        }
        ForEach(devices.peers) { peer in
            Divider()
            HStack(spacing: 12) {
                Image(systemName: peer.platform.deviceSymbol)
                VStack(alignment: .leading, spacing: 2) {
                    Text(peer.displayName).lineLimit(2).help(peer.displayName)
                    Text(peer.platform.deviceName + " · " + model.ui(peer.trustState == .trusted ? "Mac.PeerPaired" : "Mac.PeerPending"))
                        .font(.caption).foregroundStyle(.secondary)
                }.frame(maxWidth: .infinity, alignment: .leading)
                if peer.trustState == .trusted {
                    ClipboardModePicker(ui: model.ui, title: peer.displayName + " · " + model.ui("CrossDeviceClipboardTitle.Text"),
                        selection: controlBinding(get: { model.settings.clipboardMode(for: peer.id) },
                            set: { mode in model.update { $0.setClipboardMode(mode, for: peer.id) } }))
                        .accessibilityIdentifier("ClipboardPeerMode-" + peer.id.dropLinkN)
                }
                Button(model.ui("Mac.UnpairDevice")) { removing = peer }.accessibilityIdentifier("Unpair-" + peer.id.dropLinkN)
            }
        }
        .confirmationDialog(model.ui("Mac.UnpairTitle", removing?.displayName ?? ""),
            isPresented: controlBinding(get: { removing != nil }, set: { if !$0 { removing = nil } }),
            titleVisibility: .visible, presenting: removing) { peer in
                Button(model.ui("Mac.UnpairDevice"), role: .destructive) { devices.unpair(peer) }
                Button(model.ui("CommonCancel"), role: .cancel) {}
            }
    }
}

private struct InternetBackendSettings: View {
    let model: WorkspaceModel
    let shares: NativeInternetShares
    @State private var draft = ""
    private var normalized: String { draft.trimmingCharacters(in: .whitespacesAndNewlines) }
    private var valid: Bool { normalized.isEmpty || ShareServiceAddress.parse(normalized) != nil }
    var body: some View {
        if shares.externallyConfigured {
            if let host = shares.backendURL?.host {
                Label(model.ui("Mac.BackendEnvironment", host), systemImage: "lock")
            } else {
                Text(model.ui("Mac.InternetBackendMissing")).foregroundStyle(.secondary)
            }
        } else {
            HStack {
                TextField(model.ui("Mac.BackendOrigin"), text: $draft, prompt: Text("https://share.example.org"))
                    .textFieldStyle(.roundedBorder).autocorrectionDisabled()
                    .accessibilityIdentifier("InternetShareBackend")
                Button(model.ui("ModuleSave")) {
                    let origin = normalized.isEmpty ? nil : normalized
                    model.update { $0.internetShareBackendURL = origin }
                }
                .disabled(!valid || normalized == (model.settings.internetShareBackendURL ?? "") || shares.creating)
                .accessibilityIdentifier("SaveInternetShareBackend")
            }
            .onChange(of: model.settings.internetShareBackendURL, initial: true) { _, value in draft = value ?? "" }
            if !valid { Text(model.ui("Mac.BackendInvalid")).foregroundStyle(.red).font(.caption) }
            Text(model.ui("Mac.ShareSetup")).foregroundStyle(.secondary).font(.caption).fixedSize(horizontal: false, vertical: true)
        }
    }
}
