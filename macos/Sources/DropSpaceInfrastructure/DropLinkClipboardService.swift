import Foundation
import DropSpaceCore

/// Only the authenticated route can construct an admitted clipboard event.
/// The capture layer can then commit it without rehashing images on MainActor.
public struct AdmittedClipboardEvent: Sendable {
    public let envelope: ClipboardEnvelope
    fileprivate init(_ envelope: ClipboardEnvelope) { self.envelope = envelope }
}
public struct DropLinkClipboardHost: Sendable {
    private let receive: (@Sendable (AdmittedClipboardEvent) async throws -> Void)?
    public init(receive: (@Sendable (AdmittedClipboardEvent) async throws -> Void)?) { self.receive = receive }
    public func handle(_ request: DropLinkHTTPRequest) async throws -> DropLinkHTTPResponse {
        guard let peer = request.peerID else { return .init(status: 401) }
        let value: ClipboardSyncRequest
        do { value = try DropLinkClipboardJSON.decode(ClipboardSyncRequest.self, from: request.body) }
        catch { return .init(status: 400) }
        guard value.peerId == peer else { return .init(status: 401) }
        func response(_ category: String?, status: Int = 200) throws -> DropLinkHTTPResponse {
            .init(status: status, body: try DropLinkClipboardJSON.encode(ClipboardSyncResponse(accepted: category == nil, errorCategory: category)))
        }
        do {
            guard let envelope = value.envelope else { return try response("clipboard-invalid", status: 400) }
            try ClipboardEnvelopePolicy.validate(envelope)
            guard envelope.originDeviceId == peer else { return try response("origin-device-mismatch", status: 400) }
            guard let receive else { throw ClipboardReceiveError.unavailable }
            try Task.checkCancellation(); try await receive(AdmittedClipboardEvent(envelope)); return try response(nil)
        } catch is CancellationError { throw CancellationError() }
        catch ClipboardReceiveError.unavailable { return try response("clipboard-receiver-unavailable") }
        catch ClipboardReceiveError.paused { return try response("clipboard-paused") }
        catch { return try response("clipboard-invalid", status: 400) }
    }
}
/// The per-peer request nonce is unique, but the large base64 body is identical.
public struct DropLinkClipboardClient: Sendable {
    private let identity: DropLinkIdentity
    private let peers: DropLinkPeerStore
    public init(identity: DropLinkIdentity, peers: DropLinkPeerStore) { self.identity = identity; self.peers = peers }
    public struct PreparedEvent: Sendable {
        fileprivate let body: DropLinkRequestBody
        fileprivate let origin: UUID
    }
    public func prepare(_ envelope: ClipboardEnvelope) throws -> PreparedEvent {
        guard envelope.originDeviceId == identity.deviceID else { throw DropSpaceError.unavailable("Clipboard sender identity") }
        let bytes = try DropLinkClipboardJSON.encode(ClipboardSyncRequest(peer: identity.deviceID, envelope: envelope))
        return PreparedEvent(body: .init(bytes), origin: identity.deviceID)
    }
    public func send(peer: DropLinkPeer, endpoint: URL, envelope: ClipboardEnvelope) async throws -> ClipboardSyncResponse {
        try await send(peer: peer, endpoint: endpoint, prepared: prepare(envelope))
    }
    public func send(peer: DropLinkPeer, endpoint: URL, prepared: PreparedEvent) async throws -> ClipboardSyncResponse {
        guard prepared.origin == identity.deviceID else { throw DropSpaceError.invalid("Clipboard sender identity") }
        let response = try await DropLinkHTTPClient(endpoint: endpoint, fingerprint: peer.identityFingerprint)
            .sendAuthenticated(identity: identity, peers: peers, peer: peer, method: "POST", path: DropLinkRoute.clipboard, body: prepared.body)
        guard response.status == 200 else { throw DropSpaceError.unavailable("Clipboard sync HTTP \(response.status)") }
        return try DropLinkClipboardJSON.decode(ClipboardSyncResponse.self, from: response.body)
    }
}
