import AppKit
import SwiftUI
import DropSpaceCore

/// One owned native confirmation at a time. Cancellation removes queued prompts
/// and closes the active panel before resuming its caller.
@MainActor final class NativePairingPrompts: NSObject, NSWindowDelegate {
    private struct Entry {
        let id: UUID
        let identifier: String
        let prompt: DevicePrompt
        let continuation: CheckedContinuation<UUID?, any Error>
    }
    var language = "system"
    var cancelPairing: (@MainActor () -> Void)?
    private var entries: [Entry] = []
    private var panel: NSPanel?
    private var waitingForPeer: UUID?

    func ask(_ offer: PairingOffer, incoming: Bool) async throws -> Bool {
        let remote = incoming ? offer.remoteHello : offer.localHello
        let prompt = DevicePrompt.pair(name: remote.displayName, code: String(format: "%06d", offer.sas), outgoing: !incoming)
        return try await enqueue(prompt, identifier: "DropLinkPairingConfirmation") != nil
    }
    func finishPairing() {
        guard waitingForPeer != nil else { return }
        waitingForPeer = nil
        closePanel()
        present()
    }
    func receive(_ message: HandoffMessage, sender: String) async throws -> Bool {
        let text = message.utf8Payload
        var prefix = text.utf16.prefix(600)
        if let last = prefix.last, (0xD800...0xDBFF).contains(last) { prefix = prefix.dropLast() }
        let preview = String(decoding: prefix, as: UTF16.self) + (prefix.count < text.utf16.count ? "…" : "")
        let prompt = DevicePrompt.handoff(sender: sender, isURL: message.kind == HandoffMessageKind.url.rawValue, preview: preview, bytes: message.byteLength)
        return try await enqueue(prompt, identifier: "DropLinkHandoffConfirmation") != nil
    }
    func choose(_ peers: [DropLinkPeer], clipboard: Bool) async throws -> UUID? {
        guard !peers.isEmpty else { return nil }
        return try await enqueue(.choose(peers, clipboard: clipboard), identifier: "DropLinkHandoffDevice")
    }
    func receiveFiles(_ manifest: TransferManifest, sender: String, destination: URL) async throws -> Bool {
        try await enqueue(.files(sender: sender, manifest: manifest, directory: destination.path), identifier: "DropLinkFileConfirmation") != nil
    }
    func inform(title: String, content: String) async throws {
        _ = try await enqueue(.message(title: title, content: content), identifier: "DropLinkResult")
    }
    private func enqueue(_ prompt: DevicePrompt, identifier: String) async throws -> UUID? {
        try Task.checkCancellation()
        guard entries.count < 16 else { throw DropSpaceError.limit(Localizer(language)("TransferBusyContent")) }
        let id = UUID()
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                entries.append(.init(id: id, identifier: identifier, prompt: prompt, continuation: continuation))
                present()
            }
        } onCancel: { Task { @MainActor [weak self] in self?.finish(id, result: .failure(CancellationError())) } }
    }
    func stop() {
        let pending = entries
        entries.removeAll()
        waitingForPeer = nil
        closePanel()
        for entry in pending { entry.continuation.resume(throwing: CancellationError()) }
    }
    func windowShouldClose(_ sender: NSWindow) -> Bool {
        if sender === panel, let id = waitingForPeer ?? entries.first?.id { finish(id, result: .success(nil)) }
        return false
    }
    private func present() {
        guard panel == nil, let first = entries.first else { return }
        let ui = Localizer(language)
        let panel = NSPanel(contentRect: .init(x: 0, y: 0, width: 460, height: 270), styleMask: [.titled, .closable], backing: .buffered, defer: false)
        panel.title = first.prompt.title(ui)
        panel.isReleasedWhenClosed = false
        panel.hidesOnDeactivate = false
        panel.delegate = self
        panel.identifier = .init(first.identifier)
        let content = NSHostingView(rootView: PairingConfirmationView(prompt: first.prompt, ui: ui, acceptance: first.id, identifier: first.identifier) { [weak self] accepted in
            self?.finish(first.id, result: .success(accepted))
        })
        panel.contentView = content
        panel.setContentSize(content.fittingSize)
        self.panel = panel
        panel.center()
        NSApp.activate()
        panel.makeKeyAndOrderFront(nil)
    }
    private func closePanel() {
        panel?.orderOut(nil)
        panel?.delegate = nil
        panel?.close()
        panel = nil
    }
    private func finish(_ id: UUID, result: Result<UUID?, any Error>) {
        if waitingForPeer == id {
            cancelPairing?()
            finishPairing()
            return
        }
        guard let index = entries.firstIndex(where: { $0.id == id }) else { return }
        let entry = entries.remove(at: index)
        if case .success(.some) = result, entry.prompt.isPairRequest {
            // DropLink v1 asks the receiver only after the local decision.
            // Keep this SAS on screen throughout the remote comparison.
            waitingForPeer = id
        } else if index == 0, waitingForPeer == nil { closePanel() }
        entry.continuation.resume(with: result)
        present()
    }
}

private enum DevicePrompt {
    case pair(name: String, code: String, outgoing: Bool)
    case handoff(sender: String, isURL: Bool, preview: String, bytes: Int64)
    case files(sender: String, manifest: TransferManifest, directory: String)
    case choose([DropLinkPeer], clipboard: Bool)
    case message(title: String, content: String)
    func title(_ ui: Localizer) -> String {
        switch self {
        case .pair(let name, _, _): ui("PairingSasTitleWithDevice", name)
        case .handoff: ui("IncomingHandoffTitle")
        case .files: ui("IncomingTransferTitle")
        case .choose(_, let clipboard): ui(clipboard ? "Mac.SendToClipboard" : "SelectDeviceTitle")
        case .message(let title, _): title
        }
    }
    var isPairRequest: Bool {
        if case .pair(_, _, true) = self { return true }
        return false
    }
    var confirm: String {
        switch self {
        case .pair(_, _, let outgoing): outgoing ? "Mac.SendPairRequest" : "PairingSasConfirm"
        case .handoff, .files: "IncomingTransferAccept"
        case .choose: "SendToDeviceAction.Text"
        case .message: "CommonClose"
        }
    }
    var cancel: String? {
        switch self {
        case .pair, .choose: "CommonCancel"
        case .handoff, .files: "IncomingTransferReject"
        case .message: nil
        }
    }
}

private struct PairingConfirmationView: View {
    let prompt: DevicePrompt
    let ui: Localizer
    let acceptance: UUID
    let identifier: String
    let decide: (UUID?) -> Void
    @State private var selected: UUID?
    @State private var waiting = false

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            Text(prompt.title(ui)).font(.title2.weight(.semibold)).fixedSize(horizontal: false, vertical: true)
            details.accessibilityIdentifier(identifier + "Content")
            HStack {
                if waiting {
                    ProgressView().controlSize(.small)
                    Text(ui("Mac.WaitingForPeer")).font(.callout)
                }
                Spacer()
                if let key = prompt.cancel {
                    Button(ui(key)) { decide(nil) }.keyboardShortcut(.cancelAction).accessibilityIdentifier(identifier + "Cancel")
                }
                if prompt.cancel == nil {
                    Button(ui(prompt.confirm)) { decide(nil) }
                        .keyboardShortcut(.cancelAction)
                        .accessibilityIdentifier(identifier + "Confirm")
                } else if !waiting {
                    Button(ui(prompt.confirm)) {
                        waiting = prompt.isPairRequest
                        if case .choose(let choices, _) = prompt { decide(selected ?? choices.first?.id) }
                        else { decide(acceptance) }
                    }
                    .buttonStyle(.borderedProminent)
                    .accessibilityIdentifier(identifier + "Confirm")
                }
            }
        }.padding(24).frame(width: 460)
    }

    @ViewBuilder private var details: some View {
        switch prompt {
        case .pair(_, let code, let outgoing):
            VStack(spacing: 14) {
                Text(code).font(.system(size: 34, weight: .semibold, design: .monospaced)).tracking(6)
                    .accessibilityLabel(ui("PairingSasTitle"))
                    .accessibilityValue(code.map(String.init).joined(separator: " "))
                    .accessibilityIdentifier("DropLinkPairingCode")
                    .frame(maxWidth: .infinity).padding(.vertical, 14)
                    .background(.quaternary, in: RoundedRectangle(cornerRadius: 12))
                Text(ui(outgoing ? "Mac.PairStartHint" : "Mac.PairHint")).fixedSize(horizontal: false, vertical: true)
            }
        case .handoff(let sender, let isURL, let preview, let bytes):
            let text = ui("IncomingHandoffContent", sender, ui(isURL ? "HandoffUrlKind" : "HandoffTextKind"), preview, String(bytes))
            message(text)
        case .files(let sender, let manifest, let directory):
            let format = ByteCountFormatStyle(style: .file).locale(Locale(identifier: ui.language))
            VStack(alignment: .leading, spacing: 12) {
                Text(ui("Mac.ReceiveFiles", sender, String(manifest.items.count), format.format(manifest.totalBytes), directory))
                    .fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
                List(manifest.items, id: \.id) { item in
                    HStack(alignment: .firstTextBaseline) {
                        Text(item.relativePath).lineLimit(2).truncationMode(.middle).help(item.relativePath)
                        Spacer()
                        Text(format.format(item.size)).font(.caption).foregroundStyle(.secondary)
                    }
                }.frame(height: min(230, CGFloat(manifest.items.count) * 42 + 16))
            }
        case .choose(let choices, _):
            Picker(ui("SelectDeviceTitle"), selection: controlBinding(get: { selected ?? choices[0].id }, set: { selected = $0 })) {
                ForEach(choices) { peer in
                    Label(peer.selectionLabel, systemImage: peer.platform.deviceSymbol).tag(peer.id)
                }
            }.labelsHidden().accessibilityIdentifier("HandoffPeerChoice")
        case .message(_, let content):
            message(content)
        }
    }
    private func message(_ text: String) -> some View {
        ScrollView {
            Text(verbatim: text).textSelection(.enabled).fixedSize(horizontal: false, vertical: true).frame(maxWidth: .infinity, alignment: .leading)
        }.frame(height: text.utf16.count > 300 ? 220 : 112)
    }
}

extension DropLinkPeer {
    // Two computers may advertise the same display name. Use a short part of
    // their public fingerprints consistently in Settings and the send picker.
    var identitySummary: String { platform.deviceName + " · " + identityFingerprint.prefix(8) }
    var selectionLabel: String { displayName + " · " + identitySummary }
}

extension DevicePlatform {
    var deviceName: String {
        switch self {
        case .macOS: "macOS"
        case .windows: "Windows"
        case .iOS: "iOS"
        case .iPadOS: "iPadOS"
        case .android: "Android"
        case .linux: "Linux"
        case .unknown: "DropSpace"
        }
    }
    var deviceSymbol: String {
        switch self {
        case .macOS, .linux: "desktopcomputer"
        case .iOS: "iphone"
        case .android: "smartphone"
        case .iPadOS: "ipad"
        case .windows: "pc"
        case .unknown: "questionmark.circle"
        }
    }
}
