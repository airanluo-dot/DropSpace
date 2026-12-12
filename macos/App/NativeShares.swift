import AppKit
import SwiftUI
import Observation
import Network
import CoreImage
import UniformTypeIdentifiers
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

extension WorkspaceModel {
    /// Resolve all selected objects before creating either type of share.
    /// An unavailable item must never silently reduce a multi-item selection.
    func shareSources(_ items: [DropItem]) async throws -> [ShareSource] {
        var inputs: [ShareSourceInput] = []
        for item in items {
            try Task.checkCancellation()
            if item.file != nil {
                let url = try await checkedContentURL(item)
                inputs.append(item.kind == .folder ? .folder(url) : .file(url))
            } else if item.payloadPath != nil {
                let url = try await checkedContentURL(item)
                let mime = UTType(filenameExtension: url.pathExtension)?.preferredMIMEType ?? "application/octet-stream"
                inputs.append(.payload(url, name: item.title, mime: mime))
            } else if item.text != nil {
                guard let text = try await fullItem(item).text else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
                inputs.append(.text(text, name: item.title, isURL: item.kind == .url))
            } else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
        }
        // Nearby serves the checked reference. Internet Share computes the
        // manifest hash while copying that same snapshot into private staging.
        return try await ShareSourcePreparation().prepare(inputs, includeHash: false)
    }
    func copyShare(_ value: ShareDescriptor) async throws {
        let title = ui(value.isEncrypted ? "InternetSharingTitle.Text" : "NearbyLinkLabel")
        try await copyNow([.init(source: .space, kind: .url, title: title, text: value.url.absoluteString)])
    }
}

@MainActor @Observable final class NativeShares {
    var showsPanel = false {
        didSet { if !showsPanel { select(nil) } }
    }
    private(set) var items: [NearbyShareSummary] = []
    private(set) var selected: UUID?
    private(set) var descriptor: ShareDescriptor?
    private(set) var creating = false
    var feedbackKey: String?
    var error: String?
    var showsQR = false
    private weak var model: WorkspaceModel?
    private let server: NearbyShareServer
    private let monitor = NWPathMonitor()
    private let addresses = DropLinkNetworkObserver()
    private var sawInitialPath = false
    private var observation: Task<Void, Never>?
    private var creation: Task<Void, Never>?
    private var actions: [UUID: Task<Void, Never>] = [:]
    private var stopped = false

    init(model: WorkspaceModel) throws {
        self.model = model
        server = try NearbyShareServer { try DropLinkNetworkInterface.preferred().address }
        monitor.pathUpdateHandler = { [weak self] _ in Task { @MainActor [weak self] in
            guard let self, !self.stopped else { return }
            if !self.sawInitialPath { self.sawInitialPath = true; return }
            self.networkChanged()
        } }
        monitor.start(queue: DispatchQueue(label: "DropSpace.NearbyShare.Network"))
        addresses.start { [weak self] in self?.networkChanged() }
        observation = Task { [weak self, server] in
            for await snapshot in await server.snapshots() {
                guard !Task.isCancelled else { return }
                self?.apply(snapshot)
            }
        }
    }
    private func networkChanged() {
        guard !items.isEmpty || creating else { return }
        run { owner in await owner.server.networkChanged() }
    }
    private func apply(_ snapshot: NearbyShareSnapshot) {
        items = snapshot.items
        if let selected, !items.contains(where: { $0.id == selected }) {
            select(nil)
            feedbackKey = "NearbyLinkUnavailable"
        }
    }
    func snapshot() async -> NearbyShareSnapshot { await server.snapshot() }
    func activeShare(_ id: UUID) async -> ShareDescriptor? { await server.descriptor(id) }
    func select(_ id: UUID?) {
        selected = id; descriptor = nil; showsQR = false; feedbackKey = nil; error = nil
        guard let id else { return }
        run { owner in
            let value = await owner.server.descriptor(id)
            guard owner.selected == id else { return }
            owner.descriptor = value
            if value == nil { owner.feedbackKey = "NearbyLinkUnavailable" }
        }
    }

    func create(_ items: [DropItem]) {
        guard !stopped, creation == nil, !creating, let model else { return }
        showsPanel = true
        select(nil)
        guard model.settings.enableNearbySharing else { return }
        creation = Task { [weak self] in
            guard let self else { return }
            defer { creation = nil }
            do {
                let result = try await createShare(items)
                guard showsPanel else { return }
                select(result.id)
                feedbackKey = "ShareReadyTitle"
            } catch is CancellationError { feedbackKey = "ActionCancelled" }
            catch { self.error = error.localizedDescription }
        }
    }
    func createShare(_ items: [DropItem]) async throws -> ShareDescriptor {
        guard !stopped, let model else { throw CancellationError() }
        guard !creating else { throw DropSpaceError.unavailable(model.ui("TransferBusyContent")) }
        guard model.settings.enableNearbySharing else { throw DropSpaceError.unavailable(model.ui("NearbyLinksDisabled")) }
        creating = true
        defer { creating = false }
        let sources = try await model.shareSources(items)
        try Task.checkCancellation()
        guard !stopped, model.settings.enableNearbySharing else { throw CancellationError() }
        let value = try await server.create(sources)
        if Task.isCancelled || stopped {
            _ = await server.revoke(value.id)
            throw CancellationError()
        }
        apply(await server.snapshot())
        return value
    }
    func cancelCreation() { creation?.cancel() }
    func copy() {
        guard let selected else { return }
        run { owner in
            guard let model = owner.model, let value = await owner.server.descriptor(selected), owner.selected == selected else {
                owner.feedbackKey = "NearbyLinkUnavailable"
                return
            }
            do {
                try await model.copyShare(value)
                let active = await owner.server.descriptor(selected) != nil
                if owner.selected == selected { owner.feedbackKey = active ? "ItemCopied" : "NearbyLinkUnavailable" }
            } catch is CancellationError {} catch { owner.error = error.localizedDescription }
        }
    }
    func toggleQR() {
        if showsQR { showsQR = false; return }
        guard let selected else { return }
        run { owner in
            let value = await owner.server.descriptor(selected)
            guard owner.selected == selected else { return }
            owner.descriptor = value
            owner.showsQR = value != nil
            if value == nil { owner.feedbackKey = "NearbyLinkUnavailable" }
        }
    }
    func revoke(_ id: UUID) {
        run { owner in
            let revoked = await owner.revokeShare(id)
            guard owner.selected == nil || owner.selected == id else { return }
            owner.select(nil)
            owner.feedbackKey = revoked ? "RevokeNearbyLinkCompleted" : "NearbyLinkUnavailable"
        }
    }
    func revokeShare(_ id: UUID) async -> Bool { await server.revoke(id) }
    private func run(_ operation: @escaping @MainActor (NativeShares) async -> Void) {
        guard !stopped else { return }
        let id = UUID()
        actions[id] = Task { [weak self] in
            guard let self else { return }
            await operation(self)
            actions[id] = nil
        }
    }
    func shutdown() async -> Bool {
        stopped = true
        monitor.cancel(); monitor.pathUpdateHandler = nil; addresses.stop()
        creation?.cancel(); await creation?.value
        observation?.cancel(); await observation?.value; observation = nil
        let owned = Array(actions.values)
        for task in owned { task.cancel() }
        for task in owned { await task.value }
        select(nil)
        items.removeAll()
        return await server.stop()
    }
}

struct NearbySharesButton: View {
    @Bindable var shares: NativeShares
    let model: WorkspaceModel
    var body: some View {
        Button(model.ui("ManageNearbyLinksLabel.Text"), systemImage: "link") { shares.showsPanel = true }
            .accessibilityIdentifier("NearbySharesButton")
            .sheet(isPresented: $shares.showsPanel) { NearbySharesView(shares: shares, model: model) }
    }
}

private struct NearbySharesView: View {
    @Bindable var shares: NativeShares
    let model: WorkspaceModel
    @State private var revokeTarget: NearbyShareSummary?
    private var ui: Localizer { model.ui }
    var body: some View {
        ShareSheet(ui: ui, title: ui("NearbyLinksTitle"), symbol: "wifi", feedback: shares.feedbackKey, error: shares.error,
                   close: { shares.showsPanel = false }) {
            Text(ui("NearbyShareReady"))
            Text(ui("NearbyLinksLifetime")).font(.caption).foregroundStyle(.secondary)
            if !model.settings.enableNearbySharing {
                Text(ui("NearbyLinksDisabled")).foregroundStyle(.secondary)
                Button(ui("DevicesSharingSection.Text") + "…", systemImage: "gearshape") {
                    shares.showsPanel = false
                    model.settingsSection = "Devices"
                    model.openSettings?()
                }
            }
            if shares.creating {
                HStack {
                    ProgressView().controlSize(.small)
                    Text(ui("FileTransferPreparing"))
                    Button(ui("CommonCancel"), systemImage: "xmark.circle") { shares.cancelCreation() }
                }
            }
            if shares.items.isEmpty {
                if !shares.creating { Text(ui("NearbyLinksEmpty")).foregroundStyle(.secondary) }
            } else {
                List(selection: controlBinding(get: { shares.selected }, set: shares.select)) {
                    ForEach(shares.items) { item in
                        ShareRow(ui: ui, name: item.displayName, count: item.itemCount, bytes: item.totalBytes,
                                 expires: item.expiresAt).tag(item.id)
                    }
                }.frame(height: min(180, CGFloat(shares.items.count) * 60 + 18)).accessibilityIdentifier("NearbySharesList")
            }
            if let descriptor = shares.descriptor {
                ShareLinkActions(ui: ui, descriptor: descriptor, showsQR: shares.showsQR,
                    copy: shares.copy, toggleQR: shares.toggleQR,
                    revoke: { revokeTarget = shares.items.first { $0.id == descriptor.id } })
            }
        }
        .confirmationDialog(ui("RevokeNearbyLinkTitle"), isPresented: controlBinding(
            get: { revokeTarget != nil }, set: { if !$0 { revokeTarget = nil } }
        ), presenting: revokeTarget) { target in
            Button(ui("RevokeShareButton"), role: .destructive) { shares.revoke(target.id) }
        } message: { target in Text(ui("RevokeNearbyLinkContent", target.displayName)) }
    }
}

struct ShareSheet<Content: View>: View {
    let ui: Localizer
    let title: String
    let symbol: String
    let feedback: String?
    let error: String?
    let close: () -> Void
    @ViewBuilder let content: () -> Content
    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Label(title, systemImage: symbol).font(.title2.bold())
            ScrollView {
                VStack(alignment: .leading, spacing: 12) { content() }.frame(maxWidth: .infinity, alignment: .leading)
            }.frame(minHeight: 160, maxHeight: max(160, min(480, (NSScreen.main?.visibleFrame.height ?? 800) - 220)))
            if let error { Text(verbatim: error).foregroundStyle(.red).textSelection(.enabled).lineLimit(3).help(error) }
            HStack {
                if let feedback {
                    Text(ui(feedback)).accessibilityIdentifier("NearbyShareFeedback")
                }
                Spacer()
                Button(ui("CommonClose"), action: close).keyboardShortcut(.cancelAction)
            }
        }.padding(24).frame(width: 550)
            .labelStyle(.titleAndIcon).buttonStyle(.automatic)
    }
}

struct ShareRow: View {
    let ui: Localizer
    let name: String
    let count: Int
    let bytes: Int64
    let expires: Date
    var body: some View {
        let locale = Locale(identifier: ui.language)
        let size = ByteCountFormatStyle(style: .file).locale(locale).format(bytes)
        let date = expires.formatted(.dateTime.year().month().day().hour().minute().locale(locale))
        VStack(alignment: .leading, spacing: 4) {
            Text(name).fontWeight(.medium).lineLimit(1).truncationMode(.middle).help(name)
            Text(ui("NearbyLinksSummary", String(count), size) + " · " + ui("ShareExpires", date))
                .font(.caption).foregroundStyle(.secondary)
        }.padding(.vertical, 4)
    }
}

struct ShareLinkActions: View {
    let ui: Localizer
    let descriptor: ShareDescriptor
    let showsQR: Bool
    let copy: () -> Void
    let toggleQR: () -> Void
    let revoke: () -> Void
    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(verbatim: descriptor.url.absoluteString).font(.callout.monospaced()).textSelection(.enabled)
                .accessibilityIdentifier(descriptor.isEncrypted ? "InternetShareURL" : "NearbyShareURL")
            ViewThatFits(in: .horizontal) {
                HStack {
                    copyButton.fixedSize()
                    qrButton.fixedSize()
                    Spacer()
                    revokeButton.fixedSize()
                }
                VStack(alignment: .leading, spacing: 8) {
                    copyButton
                    qrButton
                    revokeButton
                }
            }
            if showsQR {
                NearbyShareQR(value: descriptor.url.absoluteString, failureText: ui("Mac.ShareQRFailed"))
                    .id(descriptor.id)
                    .frame(width: 240, height: 240).frame(maxWidth: .infinity)
                    .accessibilityLabel(ui(descriptor.isEncrypted ? "Mac.SecureQR" : "NearbyLinkQrAutomationName"))
            }
        }.padding(12).background(.quaternary.opacity(0.5), in: RoundedRectangle(cornerRadius: 12))
    }

    private var copyButton: some View {
        Button(ui("CopyShareLink"), systemImage: "doc.on.doc", action: copy)
            .buttonStyle(.borderedProminent)
            .accessibilityIdentifier(descriptor.isEncrypted ? "CopyInternetShare" : "CopyNearbyShare")
    }
    private var qrButton: some View {
        Button(ui(showsQR ? "Mac.HideQR" : "OpenShareQr"), systemImage: showsQR ? "eye.slash" : "qrcode", action: toggleQR)
    }
    private var revokeButton: some View {
        Button(ui("RevokeShareButton"), role: .destructive, action: revoke)
            .accessibilityIdentifier(descriptor.isEncrypted ? "RevokeInternetShare" : "RevokeNearbyShare")
    }
}

struct NearbyShareQR: View {
    let value: String
    let failureText: String
    @State private var image: NSImage?
    @State private var rendering = true
    var body: some View {
        Group {
            if let image {
                Image(nsImage: image).interpolation(.none).resizable().scaledToFit().padding(16).background(.white)
            } else if rendering {
                ProgressView().controlSize(.small)
            } else { Text(failureText).foregroundStyle(.red) }
        }.task(id: value) {
            let bytes = await ShareQRRenderer.shared.render(value)
            guard !Task.isCancelled else { return }
            image = bytes.flatMap { NSImage(data: $0) }
            rendering = false
        }
    }
}

private actor ShareQRRenderer {
    static let shared = ShareQRRenderer()
    private lazy var context = CIContext(options: [.cacheIntermediates: false])
    func render(_ link: String) -> Data? {
        guard !Task.isCancelled, let filter = CIFilter(name: "CIQRCodeGenerator") else { return nil }
        filter.setValue(Data(link.utf8), forKey: "inputMessage")
        filter.setValue("Q", forKey: "inputCorrectionLevel")
        guard let output = filter.outputImage, let space = CGColorSpace(name: CGColorSpace.sRGB) else { return nil }
        return context.pngRepresentation(of: output, format: .RGBA8, colorSpace: space, options: [:])
    }
}
