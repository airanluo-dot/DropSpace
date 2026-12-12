// Standalone opt-in review. Not part of the app or a SwiftPM product.
import CryptoKit
import Darwin
import Foundation
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

private enum ReviewFailure: Error {
    case isolation, identities, certificatePin, approvals, trust, handoff, persistedContent, cleanup
}

// Keep the app's SQLite trust transitions, but never access a login Keychain.
// Both profiles and both in-memory stores die with this review.
private actor ReviewSecrets: DropLinkSecretStorage {
    private var entries: [String: Data] = [:]
    func read(_ account: String) -> Data? { entries[account] }
    func save(_ data: Data, account: String) { entries[account] = data }
    func remove(_ account: String) { entries[account] = nil }
    var empty: Bool { entries.isEmpty }
}

// The two user decisions are scripted. The actual pairing client derives its
// own SAS before invoking the first one. Neither the code nor keys are logged.
private actor ReviewConsent {
    private var pending: (session: UUID, code: Int)?
    private(set) var confirmed = false

    func initiate(_ offer: PairingOffer) -> Bool {
        guard pending == nil, !confirmed, (0...999_999).contains(offer.sas) else { return false }
        pending = (offer.sessionId, offer.sas)
        return true
    }

    func accept(_ offer: PairingOffer, from sender: DropLinkIdentity) -> Bool {
        guard pending?.session == offer.sessionId, pending?.code == offer.sas,
              offer.remoteHello.deviceId == sender.deviceID, offer.remoteHello.platform == .macOS,
              offer.remoteHello.identityFingerprint == sender.fingerprint else { return false }
        pending = nil
        confirmed = true
        return true
    }
}

private struct ReviewEndpoint: Sendable {
    static let capabilities: PeerCapabilities = [.handoffText, .handoffURL]
    let identity: DropLinkIdentity
    let peers: DropLinkPeerStore
    private let folder: URL
    private let secrets: ReviewSecrets
    private let pairing: DropLinkPairingHost
    private let server: DropLinkHTTPServer

    init(_ identity: DropLinkIdentity, root: URL, sender: DropLinkIdentity,
         approve: @escaping DropLinkPairingHost.Approval) throws {
        let folder = root.appendingPathComponent(identity.deviceID.uuidString)
        let secrets = ReviewSecrets()
        let peers = try DropLinkPeerStore(directory: folder, keychain: secrets)
        let workspace = try ItemStore(directory: folder)
        let pairing = DropLinkPairingHost(identity: identity, capabilities: Self.capabilities, peers: peers, approve: approve)
        let auth = DropLinkAuthenticator { try await peers.secretForTrustedPeer($0) }
        let handoff = DropLinkHandoffHost { admitted in
            guard admitted.message.senderDeviceId == sender.deviceID else { return false }
            let item = try FileIntake.handoff(admitted, settings: AppSettings())
            try await workspace.insert([item])
            return true
        }
        self.identity = identity
        self.folder = folder
        self.secrets = secrets
        self.peers = peers
        self.pairing = pairing
        server = DropLinkHTTPServer(identity: identity, admit: { try await auth.admit($0, address: $1) }, handler: { request in
            if request.head.method == "POST", request.head.path == DropLinkRoute.handoffText {
                return try await handoff.handle(request)
            }
            return try await pairing.handle(request)
        })
    }

    func start() async throws -> URL {
        let url = try await server.start(address: "127.0.0.1")
        guard url.scheme == "https", url.host == "127.0.0.1", url.port != nil else { throw ReviewFailure.isolation }
        await pairing.setEndpoint(url)
        return url
    }

    func stop() async {
        await server.stop()
        await pairing.shutdown()
    }

    func verifySaved(_ expected: String, kind: ItemKind) async throws {
        // Reopen SQLite and resolve the card through the same lazy read as the UI.
        let reopened = try ItemStore(directory: folder)
        let cards = try await reopened.cards(.init()).items
        guard cards.count == 1, let card = cards.first, card.kind == kind, card.source == .space,
              card.batchAcquisition == "device-handoff" else { throw ReviewFailure.persistedContent }
        let record = try await reopened.expanded(card)
        guard record.text?.utf8.elementsEqual(expected.utf8) == true else { throw ReviewFailure.persistedContent }
    }

    func unpair(_ peer: UUID) async throws {
        try await peers.remove(peer)
        guard try await peers.peers().isEmpty, try await peers.pendingCleanupCount() == 0,
              await secrets.empty else { throw ReviewFailure.cleanup }
    }
}

@main private enum ReviewDropLink {
    static func main() async {
        do {
            let root = URL(fileURLWithPath: FileManager.default.currentDirectoryPath, isDirectory: true)
            guard root.lastPathComponent.hasPrefix("DropSpaceLink-") else { throw ReviewFailure.isolation }
            let a = try DropLinkIdentity.create(name: "Review A"), b = try DropLinkIdentity.create(name: "Review B")
            guard a.deviceID != b.deviceID, a.fingerprint != b.fingerprint else { throw ReviewFailure.identities }
            let consent = ReviewConsent()
            let left = try ReviewEndpoint(a, root: root, sender: b) { _ in false }
            let right = try ReviewEndpoint(b, root: root, sender: a) { await consent.accept($0, from: a) }
            do { try await exchange(left, right, consent) }
            catch {
                await left.stop()
                await right.stop()
                throw error
            }
            await left.stop()
            await right.stop()
            print("OK DropLink on 127.0.0.1, two pinned TLS identities, matching SAS and keys, text and URL saved, both peers removed")
        } catch let failure as ReviewFailure {
            print("DropLink review failed at \(failure)")
            exit(1)
        } catch {
            print("DropLink review failed (\(type(of: error))) \(error.localizedDescription)")
            exit(1)
        }
    }

    private static func exchange(_ left: ReviewEndpoint, _ right: ReviewEndpoint, _ consent: ReviewConsent) async throws {
        let leftURL = try await left.start()
        let rightURL = try await right.start()
        let client = DropLinkPairingClient(identity: left.identity, peers: left.peers)
        let remote = try await client.device(endpoint: rightURL, fingerprint: right.identity.fingerprint)
        let reverse = DropLinkPairingClient(identity: right.identity, peers: right.peers)
        let local = try await reverse.device(endpoint: leftURL, fingerprint: left.identity.fingerprint)
        guard remote.id == right.identity.deviceID, local.id == left.identity.deviceID,
              remote.platform == .macOS, local.platform == .macOS else { throw ReviewFailure.identities }

        // A valid HTTPS connection to B must fail with A's certificate pin.
        let mismatch = try DropLinkHTTPClient(endpoint: rightURL, fingerprint: left.identity.fingerprint)
        if (try? await mismatch.send(method: "GET", path: DropLinkRoute.device)) != nil { throw ReviewFailure.certificatePin }

        let peerB = try await client.pair(endpoint: rightURL, fingerprint: remote.identityFingerprint,
                expectedDevice: remote.id, capabilities: ReviewEndpoint.capabilities) { await consent.initiate($0) }
        guard await consent.confirmed else { throw ReviewFailure.approvals }
        guard let peerA = try await right.peers.peers().first, remote.matches(peerB), local.matches(peerA),
              let keyB = try await left.peers.secretForTrustedPeer(peerB.id),
              let keyA = try await right.peers.secretForTrustedPeer(peerA.id),
              keyA.bitCount == 256, keyA == keyB else { throw ReviewFailure.trust }

        // Cross the 64 KiB body-buffer threshold and the workspace card preview limit.
        let note = String(repeating: "DropSpace · 设备交接\n", count: 3_500) + "End"
        let forward = try await DropLinkHandoffClient(identity: left.identity, peers: left.peers)
            .send(peer: peerB, endpoint: rightURL, kind: .text, payload: note)
        guard forward.accepted else { throw ReviewFailure.handoff }
        try await right.verifySaved(note, kind: .text)

        // The URL is a handoff payload only. Nothing opens or fetches it.
        let link = "https://127.0.0.1/review?item=42#retained"
        let reply = try await DropLinkHandoffClient(identity: right.identity, peers: right.peers)
            .send(peer: peerA, endpoint: leftURL, kind: .url, payload: link)
        guard reply.accepted else { throw ReviewFailure.handoff }
        try await left.verifySaved(link, kind: .url)
        try await left.unpair(peerB.id)
        try await right.unpair(peerA.id)
    }
}
