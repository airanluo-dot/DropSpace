import Foundation
import Observation
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

/// One native listener and Bonjour registration per enabled device service.
/// The persisted switch expresses intent even while the Mac is offline.
@MainActor @Observable final class NativeDevices {
    private(set) var enabled = false
    private(set) var changing = false
    private(set) var discovering = false
    private(set) var pairing = false
    private(set) var sending = 0
    private(set) var searched = false
    private(set) var discoveryFailed = false
    private(set) var clipboardStatus: String?
    private(set) var devices: [DropLinkDevice] = []
    private(set) var peers: [DropLinkPeer] = []
    private(set) var endpoint: URL?
    private(set) var fingerprint: String?
    private(set) var pairedName: String?
    private(set) var unavailableReason: String?
    private(set) var error: String? { didSet { if let error { onError?(error) } } }
    var onError: (@MainActor (String) -> Void)?
    var selected: UUID?
    let prompts = NativePairingPrompts()
    let fileTransfers = NativeFileTransfers()
    private(set) var receivedTransfers: [DropLinkTransferRecord] = []
    private(set) var hasOlderTransfers = false
    private(set) var loadingTransfers = false
    var activeReceives: Int { receivedTransfers.filter { !$0.state.isTerminal }.count }
    var onReceive: (@MainActor (AdmittedHandoffMessage) async throws -> Void)?
    var onPaired: (@MainActor (DropLinkPeer) -> Void)?
    var onUnpaired: (@MainActor (UUID) -> Void)?
    var advertisedName: String? { enabled ? identity?.displayName : nil }
    var handoffRequested: Bool { settings.enableDeviceHandoff && !stopped }
    var clipboardEnabled: Bool { enabled && settings.enableCrossDeviceClipboard }

    private let clipboard: CrossDeviceClipboardService
    private let clipboardBrowser: DropLinkBonjourBrowser
    private let identities: DropLinkIdentityStore
    private let peerStore: DropLinkPeerStore
    private let registration = DropLinkBonjourRegistration()
    private let browser = DropLinkBonjourBrowser()
    private let networkChanges = DropLinkNetworkObserver()
    private let lifecycle = DownloadPermitPool(limit: 1)
    private var boundNetwork: DropLinkNetworkInterface?
    private var settings = AppSettings()
    private var identity: DropLinkIdentity?
    private var host: DropLinkPairingHost?
    private var server: DropLinkHTTPServer?
    private var transferHost: DropLinkTransferHost?
    private let transferDirectory: URL
    let receiveDestination: URL
    let transferRepository: DropLinkTransferRepository
    private var observation: Task<Void, Never>?
    private let resolveReference: @MainActor (DropItem) async throws -> URL
    private var jobs: [UUID: Task<Void, Never>] = [:]
    private var pairingTask: Task<DropLinkPeer, any Error>?
    private struct OutgoingRequest {
        let cancel: @MainActor () -> Void
        let finish: @MainActor () async -> Void
    }
    private var requests: [UUID: OutgoingRequest] = [:]
    private var operations = Set<UUID>()
    private var clipboardOperations = Set<UUID>()
    private var reconnect: Task<Void, Never>?
    private var listenerID = UUID()
    private var stopped = false
    private var retiring = false
    private let loopbackValidation: Bool
    private var ui: Localizer { Localizer(prompts.language) }
    private let capabilities: PeerCapabilities = [.handoffFiles, .handoffFolders, .handoffText, .handoffURL, .clipboardText, .clipboardURL, .clipboardImage, .nearbyBrowserShare]

    init(directory: URL, validationNamespace: String?, capture: ClipboardCapture, payloads: PayloadStore,
         resolveReference: @escaping @MainActor (DropItem) async throws -> URL) throws {
        self.resolveReference = resolveReference
        #if DEBUG
        loopbackValidation = validationNamespace != nil && ProcessInfo.processInfo.environment["DROPSPACE_DROPLINK_LOOPBACK_VALIDATION"] == "1"
        receiveDestination = validationNamespace != nil ? directory.appendingPathComponent("Received") : FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Downloads/DropSpace")
        #else
        loopbackValidation = false
        receiveDestination = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Downloads/DropSpace")
        #endif
        transferDirectory = directory
        transferRepository = try DropLinkTransferRepository(directory: directory)
        let service = validationNamespace.map { "io.github.airanluo-dot.DropSpace.validation." + Digests.sha256(Data($0.utf8)) } ?? "io.github.airanluo-dot.DropSpace.macOS"
        let keychain = KeychainStore(service: service)
        identities = DropLinkIdentityStore(keychain: keychain)
        peerStore = try DropLinkPeerStore(directory: directory, keychain: keychain)
        let clipboardBrowser = DropLinkBonjourBrowser()
        self.clipboardBrowser = clipboardBrowser
        clipboard = try CrossDeviceClipboardService(capture: capture, payloads: payloads, peers: peerStore,
            discover: { seconds in try await clipboardBrowser.discover(seconds: seconds) })
        prompts.cancelPairing = { [weak self] in self?.pairingTask?.cancel() }
        registration.onFailure = { [weak self] code in
            guard let self, enabled else { return }
            listenerFailed(id: listenerID, reason: "Bonjour (\(code))")
        }
    }

    func configure(_ value: AppSettings) async throws {
        let permit = try await lifecycle.acquire()
        do {
            guard !stopped else { throw CancellationError() }
            let firstStart = observation == nil
            let wasRequested = settings.enableDeviceHandoff
            let clipboardChanged = value.enableCrossDeviceClipboard != settings.enableCrossDeviceClipboard ||
                value.clipboardPeerModes != settings.clipboardPeerModes || value.language != settings.language
            if clipboardChanged { clipboardStatus = nil }
            settings = value
            prompts.language = value.language
            if firstStart {
                await startObservingTransfers()
                await clipboard.setFailureHandler { [weak self] message in await self?.clipboardFailed(message) }
                if !value.enableDeviceHandoff { try await refreshPeers() }
            }
            if !value.enableDeviceHandoff {
                networkChanges.stop()
                reconnect?.cancel()
                if enabled || wasRequested { await disconnect(endingTransfers: true) }
                unavailableReason = nil
            } else if enabled {
                if clipboardChanged {
                    if !value.enableCrossDeviceClipboard {
                        // Retire both a menu picker and a send already awaiting
                        // an HTTP response. File and text handoffs stay live.
                        for id in clipboardOperations {
                            jobs[id]?.cancel()
                            requests[id]?.cancel()
                        }
                    }
                    try await clipboard.configure(value, identity: identity)
                }
            } else if firstStart || !wasRequested {
                if !loopbackValidation { networkChanges.start { [weak self] in self?.networkChanged() } }
                await connect(reconcile: true)
            }
            if firstStart && !enabled { try await transferService().retryCleanup() }
            await lifecycle.release(permit)
        } catch {
            await lifecycle.release(permit)
            throw error
        }
    }

    /// Wait for the system's grouped IPv4 changes to settle. A new address
    /// replaces the previous listener; unrelated changes leave transfers alone.
    private func networkChanged() {
        guard settings.enableDeviceHandoff, !stopped else { return }
        scheduleReconnect(force: false)
    }
    func retryConnection() { scheduleReconnect(force: true) }
    private func scheduleReconnect(force: Bool) {
        reconnect?.cancel()
        reconnect = Task { [weak self] in
            if !force {
                do { try await Task.sleep(for: .milliseconds(350)) } catch { return }
            }
            guard let self, let permit = try? await lifecycle.acquire() else { return }
            if !Task.isCancelled, settings.enableDeviceHandoff, !stopped,
               force || !enabled || (try? DropLinkNetworkInterface.preferred()) != boundNetwork {
                await disconnect(endingTransfers: false)
                await connect(reconcile: force)
            }
            await lifecycle.release(permit)
        }
    }
    private func listenerFailed(id: UUID, reason: String) {
        guard id == listenerID, !retiring, !stopped else { return }
        unavailableReason = reason
        enabled = false
        // Do not spin on denied Local Network access. The next network event
        // or an explicit retry creates a new listener.
        Task { [weak self] in
            guard let self, let permit = try? await lifecycle.acquire() else { return }
            if listenerID == id { await disconnect(endingTransfers: false) }
            await lifecycle.release(permit)
        }
    }
    private func connect(reconcile: Bool) async {
        changing = true
        unavailableReason = nil
        defer { changing = false }
        do {
            if reconcile { try await refreshPeers(reconcile: true) }
            let network = loopbackValidation ? nil : try DropLinkNetworkInterface.preferred()
            let identity = try await identities.getOrCreate(name: Host.current().localizedName ?? "Mac")
            let host = DropLinkPairingHost(identity: identity, capabilities: capabilities, peers: peerStore) { [weak self] offer in
                guard let self, await self.enabled else { throw CancellationError() }
                return try await self.prompts.ask(offer, incoming: true)
            }
            let auth = DropLinkAuthenticator { [peerStore] in try await peerStore.secretForTrustedPeer($0) }
            let transfers = try transferService()
            try await transfers.start()
            let handoff = DropLinkHandoffHost { [weak self] message in
                guard let self, await self.enabled else { throw CancellationError() }
                return try await self.receive(message)
            }
            let id = UUID()
            listenerID = id
            let server = DropLinkHTTPServer(identity: identity, admit: { try await auth.admit($0, address: $1) }, handler: { [weak self] request in
                if request.head.path.lowercased().hasPrefix("/v1/transfers/") { return try await transfers.handle(request) }
                let route = request.head.path.trimmingCharacters(in: CharacterSet(charactersIn: "/")).lowercased()
                if request.head.method == "POST", route == "v1/handoff/text" { return try await handoff.handle(request) }
                if request.head.method == "POST", route == "v1/clipboard" {
                    let receiver = await self?.clipboard.receiver()
                    return try await DropLinkClipboardHost(receive: receiver).handle(request)
                }
                let response = try await host.handle(request)
                if route == "v1/pairing/confirm", !Task.isCancelled { await self?.reloadPeers() }
                return response
            }, onInvalidated: { [weak self] reason in await self?.listenerFailed(id: id, reason: reason) })
            self.identity = identity
            self.host = host
            self.server = server
            let endpoint = try await server.start(address: network?.address ?? "127.0.0.1")
            await host.setEndpoint(endpoint)
            if let network {
                try await registration.publish(.init(deviceID: identity.deviceID, name: identity.displayName, platform: .macOS,
                    capabilities: capabilities, fingerprint: identity.fingerprint, endpoint: endpoint), interface: network)
            }
            try Task.checkCancellation()
            guard !stopped, unavailableReason == nil else { throw CancellationError() }
            try await clipboard.configure(settings, identity: identity)
            self.endpoint = endpoint
            boundNetwork = network
            fingerprint = identity.fingerprint
            enabled = true
            error = nil
        } catch {
            if !(error is CancellationError) { unavailableReason = error.localizedDescription }
            await disconnect(endingTransfers: false)
        }
    }

    func discover() {
        run(operation: true) { owner in _ = try await owner.discover(seconds: 3) }
    }
    @discardableResult func discover(seconds: Double) async throws -> [DropLinkDevice] {
        guard enabled, let identity else { throw DropSpaceError.unavailable(ui("DevicesDisabledContent")) }
        guard !discovering else { throw DropSpaceError.unavailable(ui("TransferBusyContent")) }
        discovering = true
        pairedName = nil
        defer { discovering = false }
        let found: [DropLinkDevice]
        do { found = try await browser.discover(seconds: seconds) }
        catch is CancellationError { throw CancellationError() }
        catch {
            // A failed refresh (including privacy denial) invalidates the
            // previous selection. Never offer to pair at a stale address.
            devices.removeAll()
            selected = nil
            searched = false
            discoveryFailed = true
            throw error
        }
        try Task.checkCancellation()
        guard enabled else { throw CancellationError() }
        devices = found.filter { $0.id != identity.deviceID }
        searched = true
        discoveryFailed = false
        if !devices.contains(where: { $0.id == selected }) { selected = nil }
        try await refreshPeers()
        error = nil
        return devices
    }
    func pairSelected() {
        guard let device = devices.first(where: { $0.id == selected }) else { return }
        run(operation: true) { owner in _ = try await owner.pair(device) }
    }
    func pair(_ device: DropLinkDevice) async throws -> DropLinkPeer {
        guard !pairing, enabled, let identity else { throw DropSpaceError.unavailable(ui("DeviceServiceStarting")) }
        try Task.checkCancellation()
        pairing = true
        defer { pairing = false; pairingTask = nil; prompts.finishPairing() }
        let client = DropLinkPairingClient(identity: identity, peers: peerStore)
        let task = Task { [capabilities, prompts] in
            try await client.pair(endpoint: device.endpoint, fingerprint: device.identityFingerprint, expectedDevice: device.id,
                                  capabilities: capabilities) { offer in
                try await prompts.ask(offer, incoming: false)
            }
        }
        pairingTask = task
        let peer = try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
        try await refreshPeers()
        onPaired?(peer)
        pairedName = peer.displayName
        selected = nil
        error = nil
        return peer
    }
    func unpair(_ peer: DropLinkPeer) {
        run { owner in try await owner.removePeer(peer.id) }
    }
    func removePeer(_ id: UUID) async throws {
        try Task.checkCancellation()
        try await peerStore.remove(id)
        fileTransfers.forget(peer: id)
        await transferHost?.cancelIncoming(from: id)
        try await refreshPeers()
        onUnpaired?(id)
        pairedName = nil
    }
    private func clipboardFailed(_ message: String) { clipboardStatus = message }
    func clearClipboardStatus() { clipboardStatus = nil }
    private func receive(_ admitted: AdmittedHandoffMessage) async throws -> Bool {
        guard let onReceive else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
        let message = admitted.message
        let sender = peers.first { $0.id == message.senderDeviceId }?.displayName ?? message.senderDisplayName
        guard try await prompts.receive(message, sender: sender) else { return false }
        try Task.checkCancellation()
        guard enabled, try await peerStore.secretForTrustedPeer(message.senderDeviceId) != nil else { throw CancellationError() }
        try await onReceive(admitted)
        return true
    }
    private func requestFiles(_ offer: IncomingTransferOffer) async throws -> Bool {
        guard handoffRequested else { return false }
        let sender = peers.first { $0.id == offer.peerID }?.displayName ?? offer.peerID.dropLinkD
        guard try await prompts.receiveFiles(offer.manifest, sender: sender, destination: receiveDestination) else { return false }
        try Task.checkCancellation()
        return handoffRequested && peers.contains { $0.id == offer.peerID && $0.trustState == .trusted }
    }

    struct Target: Sendable {
        let peer: DropLinkPeer
        let endpoint: URL
    }
    var reachable: [Target] {
        peers.compactMap { peer in
            guard let device = devices.first(where: { $0.matches(peer) }) else { return nil }
            return Target(peer: peer, endpoint: device.endpoint)
        }
    }
    func clipboardChannels() async -> [(Target, ClipboardSyncMode)] {
        guard clipboardEnabled else { return [] }
        var endpoints = await clipboard.channelEndpoints()
        for target in reachable { endpoints[target.peer.id] = target.endpoint }
        return peers.compactMap { peer in
            guard peer.trustState == .trusted, let endpoint = endpoints[peer.id],
                  let mode = settings.clipboardPeerModes.first(where: { UUID(uuidString: $0.key) == peer.id })?.value else { return nil }
            return (Target(peer: peer, endpoint: endpoint), mode)
        }
    }
    func resolve(_ peerID: UUID) async throws -> Target {
        try await discover(seconds: 3)
        guard let target = reachable.first(where: { $0.peer.id == peerID }) else { throw DropSpaceError.unavailable(ui("Mac.DeviceOffline")) }
        return target
    }
    func canSendToClipboard(_ item: DropItem) -> Bool {
        clipboardEnabled && item.status == .available && item.file == nil &&
            (item.text != nil || item.kind == .image && item.payloadPath != nil)
    }
    func send(_ item: DropItem, selection: [DropItem] = [], clipboardOnly: Bool = false) {
        guard enabled else { error = ui(settings.enableDeviceHandoff ? "Mac.DeviceOffline" : "DevicesDisabledContent"); return }
        let selected = selection.isEmpty ? [item] : selection
        let required: PeerCapabilities
        if clipboardOnly {
            guard canSendToClipboard(item) else { error = ui("NetworkActionSetupRequired"); return }
            required = item.text == nil ? .clipboardImage : item.kind == .url ? .clipboardURL : .clipboardText
        } else if selected.allSatisfy({ $0.file != nil }) {
            required = selected.contains(where: { $0.kind == .folder }) ? [.handoffFiles, .handoffFolders] : [.handoffFiles]
        } else if selected.count > 1 { error = ui("Mac.MixedHandoff"); return }
        else if item.text != nil { required = item.kind == .url ? .handoffURL : .handoffText }
        else if item.kind == .image, item.payloadPath != nil {
            guard clipboardEnabled else { error = ui("Mac.ManualImageSetup"); return }
            required = .clipboardImage
        } else { error = ui("ActionUnavailable"); return }
        // In DropLink v1 an image without a backing file is a clipboard
        // operation. Tell the user before choosing the destination.
        let usesClipboard = clipboardOnly || required == .clipboardImage
        run(operation: true, clipboard: usesClipboard) { owner in
            guard owner.peers.contains(where: { $0.trustState == .trusted }) else {
                try await owner.prompts.inform(title: owner.ui("NoPairedDevicesTitle"), content: owner.ui("Mac.PairInstructions"))
                return
            }
            try await owner.discover(seconds: 3)
            let targets = owner.reachable.filter { $0.peer.capabilities.isSuperset(of: required) }
            guard !targets.isEmpty else {
                let paired = owner.peers.contains { $0.trustState == .trusted }
                try await owner.prompts.inform(title: owner.ui(paired ? "TransferUnavailableTitle" : "NoPairedDevicesTitle"),
                    content: owner.ui(paired ? "Mac.DeviceOffline" : "Mac.PairInstructions"))
                return
            }
            guard let id = try await owner.prompts.choose(targets.map(\.peer), clipboard: usesClipboard),
                  let target = targets.first(where: { $0.peer.id == id }) else { return }
            try Task.checkCancellation()
            if item.file != nil {
                _ = try await owner.sendFiles(selected, to: target)
                return
            }
            let accepted: Bool, failure: String
            if !usesClipboard, let text = item.text {
                let result = try await owner.sendText(text, kind: item.kind == .url ? .url : .text, label: item.title, to: target)
                accepted = result.accepted
                failure = result.errorCategory == "rejected" ? "FileTransferRejected" : "ActionUnavailable"
            } else {
                let result = try await owner.sendClipboard(item, to: target)
                accepted = result.accepted
                failure = result.failureMessageKey
            }
            try await owner.prompts.inform(title: owner.ui(accepted ? "TransferSentTitle" : "TransferUnavailableTitle"),
                                            content: owner.ui(accepted ? "TransferSentContent" : failure))
        }
    }

    private func beginSend(to target: Target, requires capability: PeerCapabilities) throws -> DropLinkIdentity {
        try Task.checkCancellation()
        guard enabled, let identity else { throw DropSpaceError.unavailable(ui("DevicesDisabledContent")) }
        guard sending + fileTransfers.activeCount < 2 else { throw DropSpaceError.unavailable(ui("TransferBusyContent")) }
        guard target.peer.capabilities.isSuperset(of: capability) else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
        sending += 1
        return identity
    }
    func sendFiles(_ items: [DropItem], to target: Target) async throws -> UUID {
        let required: PeerCapabilities = items.contains { $0.kind == .folder } ? [.handoffFiles, .handoffFolders] : [.handoffFiles]
        let identity = try beginSend(to: target, requires: required)
        defer { sending -= 1 }
        var urls: [URL] = []
        for item in items {
            try Task.checkCancellation()
            guard item.file != nil || item.payloadPath != nil else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
            urls.append(try await resolveReference(item))
        }
        try Task.checkCancellation()
        guard enabled else { throw CancellationError() }
        let name = items.map(\.title).joined(separator: ", ")
        return try fileTransfers.start(client: .init(identity: identity, peers: peerStore), peer: target.peer,
                                       endpoint: target.endpoint, sources: urls, name: name)
    }
    func sendText(_ text: String, kind: HandoffMessageKind, label: String?, to target: Target) async throws -> HandoffMessageResponse {
        let identity = try beginSend(to: target, requires: kind == .url ? .handoffURL : .handoffText)
        defer { sending -= 1 }
        let client = DropLinkHandoffClient(identity: identity, peers: peerStore)
        return try await request {
            try await client.send(peer: target.peer, endpoint: target.endpoint, kind: kind,
                                  payload: kind == .url ? text.trimmingCharacters(in: .whitespacesAndNewlines) : text, label: label)
        }
    }
    func sendClipboard(_ item: DropItem, to target: Target) async throws -> ClipboardSyncResponse {
        let capability: PeerCapabilities = item.text != nil ? (item.kind == .url ? .clipboardURL : .clipboardText) : .clipboardImage
        _ = try beginSend(to: target, requires: capability)
        defer { sending -= 1 }
        guard clipboardEnabled else { throw DropSpaceError.unavailable(ui("NetworkActionSetupRequired")) }
        if item.payloadPath != nil { _ = try await resolveReference(item) }
        try Task.checkCancellation()
        guard clipboardEnabled else { throw CancellationError() }
        return try await request(clipboard: true) { [clipboard] in
            try await clipboard.sendManual(peer: target.peer, endpoint: target.endpoint, item: item)
        }
    }
    /// Agent calls and menu actions share the listener lifetime. Turning it
    /// off cancels both, including an outstanding send to a remote prompt.
    private func request<T: Sendable>(clipboard: Bool = false, _ operation: @escaping @Sendable () async throws -> T) async throws -> T {
        let id = UUID()
        let task = Task { try await operation() }
        if clipboard { clipboardOperations.insert(id) }
        requests[id] = .init(cancel: { task.cancel() }, finish: { _ = await task.result })
        defer { requests[id] = nil; clipboardOperations.remove(id) }
        return try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
    }
    func resumeTransfer(_ id: UUID) {
        guard let peerID = fileTransfers.resumablePeer(id) else { return }
        run(operation: true) { owner in
            let target = try await owner.resolve(peerID)
            guard owner.enabled, owner.fileTransfers.activeCount + owner.sending < 2 else { throw DropSpaceError.unavailable(owner.ui("TransferBusyContent")) }
            try owner.fileTransfers.resume(id, peer: target.peer, endpoint: target.endpoint)
        }
    }
    func reloadPeers() { run { try await $0.refreshPeers() } }
    func refreshPeers(reconcile: Bool = false) async throws {
        // Recovery reads every protected secret. Discovery uses persisted
        // metadata, with current Keychain trust checked at authentication.
        if reconcile { try await peerStore.recover() }
        peers = try await peerStore.peers()
    }
    func cancelOperations() {
        for id in operations { jobs[id]?.cancel() }
        pairingTask?.cancel()
        for request in requests.values { request.cancel() }
        browser.stop()
    }
    private func startObservingTransfers() async {
        let updates = await transferRepository.changes()
        await refreshTransfers()
        observation = Task { [weak self] in
            for await record in updates {
                guard let self, !Task.isCancelled else { return }
                if let index = receivedTransfers.firstIndex(where: { $0.id == record.id }) {
                    receivedTransfers[index] = record
                } else {
                    receivedTransfers.insert(record, at: 0)
                    receivedTransfers.sort { $0.createdAt > $1.createdAt }
                }
            }
        }
    }
    func refreshTransfers(more: Bool = false) async {
        guard !loadingTransfers else { return }
        loadingTransfers = true
        defer { loadingTransfers = false }
        do {
            let offset = more ? receivedTransfers.count : 0
            let records = try await transferRepository.recent(offset: offset, limit: 101)
            let combined = (more ? receivedTransfers : []) + Array(records.prefix(100))
            var ids = Set<UUID>()
            receivedTransfers = combined.filter { ids.insert($0.id).inserted }
            hasOlderTransfers = records.count > 100
        } catch { self.error = error.localizedDescription }
    }
    func respond(to session: UUID, accepted: Bool) async throws -> Bool {
        try Task.checkCancellation()
        guard enabled, let transferHost else { return false }
        return try await transferHost.respond(to: session, accepted: accepted)
    }
    func cancelReceive(_ session: UUID) {
        run { owner in _ = try await owner.transferHost?.cancelIncoming(session) }
    }
    private func transferService() throws -> DropLinkTransferHost {
        if let transferHost { return transferHost }
        let service = try DropLinkTransferHost(directory: transferDirectory, destination: receiveDestination, repository: transferRepository) { [weak self] offer in
            guard let self else { throw CancellationError() }
            return try await self.requestFiles(offer)
        }
        transferHost = service
        return service
    }
    func retryTransferCleanup() {
        run { owner in try await owner.transferService().retryCleanup() }
    }
    func shutdown() async {
        stopped = true
        networkChanges.stop()
        reconnect?.cancel()
        registration.stop()
        prompts.stop()
        guard let permit = try? await lifecycle.acquire() else { return }
        await disconnect(endingTransfers: true)
        observation?.cancel()
        await observation?.value
        observation = nil
        await clipboard.shutdown()
        await lifecycle.release(permit)
    }
    private func disconnect(endingTransfers: Bool) async {
        retiring = true
        defer { retiring = false }
        listenerID = UUID()
        enabled = false
        pairingTask?.cancel()
        let activeRequests = Array(requests.values)
        for request in activeRequests { request.cancel() }
        registration.stop(); browser.stop(); clipboardBrowser.stop()
        for job in jobs.values { job.cancel() }
        // A listener address change does not end an approved file transfer.
        // The receive host owns the prompt, checked fragments and expiry.
        // Outbound clients own independent connections. A connection loss
        // preserves the prepared snapshot for Resume at the new endpoint.
        if endingTransfers {
            prompts.stop()
            await fileTransfers.shutdown()
            await transferHost?.stop()
        }
        await server?.stop()
        await host?.shutdown()
        _ = await pairingTask?.result
        for request in activeRequests { await request.finish() }
        try? await clipboard.configure(AppSettings(), identity: nil)
        let owned = Array(jobs.values)
        for job in owned { await job.value }
        server = nil; host = nil; endpoint = nil; fingerprint = nil; boundNetwork = nil; identity = nil
        devices.removeAll(); selected = nil; searched = false; discoveryFailed = false; pairedName = nil; clipboardStatus = nil
    }
    private func run(operation: Bool = false, clipboard: Bool = false, _ action: @escaping @MainActor (NativeDevices) async throws -> Void) {
        guard !stopped, !retiring else { return }
        let id = UUID()
        if operation { operations.insert(id) }
        if clipboard { clipboardOperations.insert(id) }
        jobs[id] = Task { [weak self] in
            guard let self else { return }
            defer { jobs[id] = nil; operations.remove(id); clipboardOperations.remove(id) }
            do { try await action(self) }
            catch is CancellationError {}
            catch { self.error = error.localizedDescription }
        }
    }
}

extension WorkspaceModel {
    func sendToPeerClipboard(_ item: DropItem) {
        Task {
            do {
                let value = try await fullItem(item)
                guard !isQuitting, let devices else { return }
                devices.send(value, clipboardOnly: true)
            } catch is CancellationError {}
            catch { self.error = error.localizedDescription }
        }
    }
}
