import Foundation
import DropSpaceCore
import DropSpaceInfrastructure

/// Every operation reuses the desktop owner. A request names a peer, an item
/// or an existing session; callers cannot supply endpoints or local paths.
extension AgentCommandHandler {
    func transfer(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        try Task.checkCancellation()
        if command.hasPrefix("shares.") { return try await shareCommand(command, args) }
        guard let devices = model.devices else { throw AgentError.unavailable("Device service unavailable.") }
        let files = devices.fileTransfers
        switch command {
        case "devices.status":
            let channels = try await TransferProjection.channels(devices)
            return .object(["isEnabled": .bool(devices.enabled), "endpoint": devices.endpoint.map { .string($0.absoluteString) } ?? .null,
                "firewallStatus": .null, "unavailableReason": devices.unavailableReason.map(AgentJSON.string) ?? .null,
                "clipboardEnabled": .bool(devices.clipboardEnabled), "channels": channels])
        case "devices.list":
            // Handoff startup owns Keychain recovery. A read-only listing
            // must not activate it when the operator turned handoff off.
            try await devices.refreshPeers()
            return .array(try devices.peers.map(TransferProjection.peer))
        case "devices.discover":
            guard devices.enabled else { throw TransferProjection.disabled }
            let seconds = try args.int("seconds", default: 3, range: 1...10)
            let found = try await devices.discover(seconds: Double(seconds))
            return .array(found.map(TransferProjection.device))
        case "devices.pair":
            guard devices.enabled else { throw TransferProjection.disabled }
            let id = try args.id("deviceId")
            let found = try await devices.discover(seconds: 3)
            guard let device = found.first(where: { $0.id == id }) else { throw AgentError("device_unavailable", "The device was not discovered.") }
            try Task.checkCancellation()
            do { return try await TransferProjection.peer(devices.pair(device)) }
            catch is CancellationError where !Task.isCancelled { return .cancelled }
        case "devices.unpair":
            let id = try args.id("peerId")
            try await devices.refreshPeers()
            guard let peer = devices.peers.first(where: { $0.id == id }) else { throw AgentError("not_found", "Peer not found.") }
            guard try await confirm(command, peer.displayName + "\n" + peer.identityFingerprint) else { return .cancelled }
            try await devices.removePeer(id)
            return .done
        case "transfers.list":
            return TransferProjection.tasks(files.entries)
        case "transfers.history":
            let values = try await devices.transferRepository.recent(offset: args.int("offset", default: 0, range: 0...1_000_000),
                limit: args.int("limit", default: 100, range: 1...500))
            return .array(try values.map(TransferProjection.session))
        case "transfers.cancel":
            let id = try args.id()
            return .object(["taskId": .uuid(id), "cancelRequested": .bool(files.cancel(id)), "tasks": TransferProjection.tasks(files.entries)])
        case "transfers.clear_completed":
            files.clearFinished()
            return .done
        case "transfers.send_items":
            let target = try await transferTarget(devices, args)
            let items = try await transferItems(args)
            guard items.allSatisfy({ $0.file != nil || $0.payloadPath != nil }) else {
                throw AgentError("content_unavailable", "Select readable files or folders.")
            }
            let id = try await devices.sendFiles(items, to: target)
            return .object(["status": .string("started"), "taskId": .uuid(id)])
        case "transfers.send_text":
            let kind: HandoffMessageKind
            switch try args.optionalString("kind", max: 16)?.lowercased() {
            case "text", nil: kind = .text
            case "url": kind = .url
            default: throw AgentError.invalid("Expected Text or Url.")
            }
            let text = try args.string("text", max: 65_536), label = try args.optionalString("label", max: 256)
            let target = try await transferTarget(devices, args)
            let value = try await devices.sendText(text, kind: kind, label: label, to: target)
            return .object(["sessionId": .uuid(value.sessionId), "accepted": .bool(value.accepted),
                            "errorCategory": value.errorCategory.map(AgentJSON.string) ?? .null])
        case "transfers.respond":
            let id = try args.id("sessionId")
            guard case .boolean(let accept) = args["accept"] else { throw AgentError.invalid("Expected a Boolean decision.") }
            guard let session = try await devices.transferRepository.record(id), session.state == .awaitingApproval else {
                throw AgentError("not_pending", "The offer is no longer awaiting approval.")
            }
            if accept {
                let sender = devices.peers.first { $0.id == session.peer }?.displayName ?? session.peer.dropLinkD
                let size = ByteCountFormatStyle(style: .file).locale(Locale(identifier: model.ui.language)).format(session.manifest.totalBytes)
                let details = model.ui("Mac.ReceiveFiles", sender, String(session.manifest.items.count), size, session.destination.path)
                guard try await confirm(command, details + "\n" + id.dropLinkD) else { return .cancelled }
            }
            let applied = try await devices.respond(to: id, accepted: accept)
            return .object(["applied": .bool(applied)])
        case "clipboard.peers":
            return try await TransferProjection.channels(devices)
        case "clipboard.configure_peer":
            guard let mode = TransferProjection.mode(try args.string("mode", max: 64)) else { throw AgentError.invalid("Unknown clipboard mode.") }
            let target = try await transferTarget(devices, args)
            try await setSettings { $0.setClipboardMode(mode, for: target.peer.id) }
            return .done
        case "clipboard.remove_peer":
            let id = try args.id("peerId")
            try await setSettings { $0.setClipboardMode(nil, for: id) }
            return .done
        case "clipboard.send_item":
            guard devices.clipboardEnabled, model.settings.enableCrossDeviceClipboard else {
                throw AgentError("feature_disabled", "Cross-device clipboard is disabled.")
            }
            let target = try await transferTarget(devices, args)
            let item = try await transferItem(args.id("itemId"))
            let response = try await devices.sendClipboard(item, to: target)
            return .object(["accepted": .bool(response.accepted), "errorCategory": response.errorCategory.map(AgentJSON.string) ?? .null])
        default: throw AgentError.unknown
        }
    }

    private func shareCommand(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        switch command {
        case "shares.list":
            let nearby = await model.shares?.snapshot() ?? .init(revision: 0, items: [])
            let internet = model.internetShares
            await internet?.reload()
            let ids = internet?.records.filter { $0.state == .completed || $0.state == .revokePending }.map { AgentJSON.uuid($0.id) } ?? []
            return .object(["nearby": try TransferProjection.nearby(nearby), "internetConfigured": .bool(internet?.isConfigured == true),
                            "internetShareIds": .array(ids)])
        case "shares.get_nearby":
            let id = try args.id()
            guard let value = await model.shares?.activeShare(id) else { throw AgentError("not_found", "Share not found.") }
            return try TransferProjection.descriptor(value)
        case "shares.create_nearby":
            guard let nearby = model.shares, model.settings.enableNearbySharing else { throw AgentError("feature_disabled", "Nearby sharing is disabled.") }
            let items = try await transferItems(args)
            return try TransferProjection.descriptor(await nearby.createShare(items))
        case "shares.create_internet":
            guard let internet = model.internetShares, model.settings.enableInternetSharing, internet.isConfigured else {
                throw AgentError("feature_disabled", "Internet sharing is disabled or unconfigured.")
            }
            let lifetime = try args.int("lifetimeMinutes", default: 1_440, range: 1...10_080)
            let items = try await transferItems(args)
            return try TransferProjection.descriptor(await internet.createShare(items, lifetime: TimeInterval(lifetime * 60)))
        case "shares.revoke_nearby":
            let id = try args.id()
            guard let shares = model.shares, let entry = await shares.snapshot().items.first(where: { $0.id == id }) else {
                return .object(["revoked": .bool(false)])
            }
            guard try await confirm(command, model.ui("RevokeNearbyLinkContent", entry.displayName)) else { return .cancelled }
            try Task.checkCancellation()
            return .object(["revoked": .bool(await shares.revokeShare(id))])
        case "shares.revoke_internet":
            let id = try args.id()
            let shares = model.internetShares
            await shares?.reload()
            guard let shares, let entry = shares.records.first(where: { $0.id == id }) else { return .object(["revoked": .bool(false)]) }
            guard try await confirm(command, entry.displayName + "\n" + model.ui("RevokeShareContent")) else { return .cancelled }
            try Task.checkCancellation()
            return .object(["revoked": .bool(try await shares.revokeShare(id))])
        default: throw AgentError.unknown
        }
    }

    private func transferTarget(_ devices: NativeDevices, _ args: AgentArguments) async throws -> NativeDevices.Target {
        guard devices.enabled else { throw TransferProjection.disabled }
        let id = try args.id("peerId")
        try await devices.discover(seconds: 3)
        try Task.checkCancellation()
        guard let target = devices.reachable.first(where: { $0.peer.id == id }) else {
            throw AgentError("peer_unavailable", "The peer must be paired, trusted and discoverable.")
        }
        return target
    }
    private func transferItems(_ args: AgentArguments) async throws -> [DropItem] {
        var seen = Set<UUID>(), items: [DropItem] = []
        for id in try args.ids("itemIds", maxCount: 100) where seen.insert(id).inserted {
            items.append(try await transferItem(id))
        }
        try Task.checkCancellation()
        return items
    }
    private func transferItem(_ id: UUID) async throws -> DropItem {
        try Task.checkCancellation()
        guard let item = try await model.store?.item(id) else { throw AgentError("not_found", "Item not found.") }
        guard item.status == .available else { throw AgentError("content_unavailable", "An item is unavailable.") }
        return item
    }
}

/// AppAgentDispatcher serializes enums as Windows names and properties as
/// camelCase. DropLink's on-the-wire Codable models use numeric enums.
private enum TransferProjection {
    static let disabled = AgentError("feature_disabled", "Device handoff is disabled.")
    static let modes: [ClipboardSyncMode: String] = [.off: "Off", .manual: "Manual", .textAndURL: "AutomaticTextAndUrl", .textURLAndImage: "AutomaticTextUrlAndImage"]
    static func mode(_ raw: String) -> ClipboardSyncMode? {
        modes.first { $0.value.caseInsensitiveCompare(raw) == .orderedSame }?.key
    }
    private static func capabilities(_ value: PeerCapabilities) -> AgentJSON {
        let known: [(PeerCapabilities, String)] = [
            (.handoffFiles, "HandoffFiles"), (.handoffFolders, "HandoffFolders"), (.handoffText, "HandoffText"), (.handoffURL, "HandoffUrl"),
            (.clipboardText, "ClipboardText"), (.clipboardURL, "ClipboardUrl"), (.clipboardImage, "ClipboardImage"), (.nearbyBrowserShare, "NearbyBrowserShare")]
        let flags = known.compactMap { value.contains($0.0) ? $0.1 : nil }
        return .string(flags.isEmpty ? "None" : flags.joined(separator: ", "))
    }
    private static func platform(_ value: DevicePlatform) -> AgentJSON {
        switch value {
        case .macOS: .string("MacOS")
        case .iOS: .string("IOS")
        case .iPadOS: .string("IPadOS")
        case .unknown: .string("Unknown")
        default: .string(value.deviceName)
        }
    }
    static func peer(_ peer: DropLinkPeer) throws -> AgentJSON {
        let states = ["Unknown", "PairingPending", "Trusted", "UnpairPending", "Blocked"]
        return .object(["id": .uuid(peer.id), "displayName": .string(peer.displayName), "platform": platform(peer.platform),
            "identityFingerprint": .string(peer.identityFingerprint), "capabilities": capabilities(peer.capabilities),
            "trustState": .string(states[peer.trustState.rawValue]), "createdAtUtc": try .value(peer.createdAtUtc),
            "lastSeenAtUtc": try .value(peer.lastSeenAtUtc)])
    }
    static func device(_ device: DropLinkDevice) -> AgentJSON {
        .object(["protocol": .object(["major": .int(device.protocol.major), "minor": .int(device.protocol.minor)]),
            "deviceId": .uuid(device.id), "displayName": .string(device.displayName), "platform": platform(device.platform),
            "identityFingerprint": .string(device.identityFingerprint), "capabilities": capabilities(device.capabilities),
            "endpoint": .string(device.endpoint.absoluteString)])
    }
    @MainActor static func channels(_ devices: NativeDevices) async throws -> AgentJSON {
        let channels = await devices.clipboardChannels()
        return .array(try channels.map { target, mode in
            .object(["peer": try peer(target.peer), "endpoint": .string(target.endpoint.absoluteString), "mode": .string(modes[mode] ?? "Off")])
        })
    }
    static func session(_ record: DropLinkTransferRecord) throws -> AgentJSON {
        let states = ["Offered", "AwaitingApproval", "Accepted", "Transferring", "Verifying", "Completed", "Rejected", "Cancelled", "Failed"]
        return .object(["id": .uuid(record.id), "direction": .string("Receive"), "mode": .string("Handoff"), "peerId": .uuid(record.peer),
            "state": .string(states[record.state.rawValue - 1]), "createdAtUtc": try .value(record.createdAt),
            "completedAtUtc": try .value(record.completedAt), "itemCount": .int(record.manifest.items.count),
            "totalBytes": .int(record.manifest.totalBytes), "transferredBytes": .int(record.transferredBytes),
            "errorCategory": record.errorCategory.map(AgentJSON.string) ?? .null])
    }
    static func tasks(_ entries: [NativeFileTransfers.Entry]) -> AgentJSON {
        let stages = ["Preparing", "WaitingForApproval", "Sending", "Finalizing", "Cancelling", "Completed", "Cancelled", "CancelledOutcomeUnknown", "Failed"]
        let reasons = ["TransferPreparationLimitContent": "PreparationLimit", "FileTransferRejected": "Rejected",
                       "FileTransferApprovalTimeout": "ApprovalTimeout", "FileTransferNetworkError": "Network",
                       "Mac.TransferExpired": "Network", "FileTransferSourceError": "Source"]
        return .array(entries.map { entry in
            let reason = reasons[entry.stageKey] ?? (entry.stage == .failed ? "Unknown" : "None")
            return .object(["id": .uuid(entry.id), "revision": .int(entry.revision), "displayName": .string(entry.name),
                "peerDisplayName": .string(entry.peerName), "stage": .string(stages[entry.stage.rawValue]),
                "transferredBytes": .int(entry.bytes), "totalBytes": entry.stage == .preparing ? .null : .int(entry.total),
                "failureReason": .string(reason), "canCancel": .bool(entry.canCancel), "isSettled": .bool(entry.settled),
                "mayHaveReachedPeer": .bool(entry.mayHaveReachedPeer)])
        })
    }
    static func nearby(_ value: NearbyShareSnapshot) throws -> AgentJSON {
        let items: [AgentJSON] = try value.items.map {
            .object(["shareId": .uuid($0.id), "displayName": .string($0.displayName), "itemCount": .int($0.itemCount),
                "totalBytes": .int($0.totalBytes), "expiresAtUtc": try .value($0.expiresAt)])
        }
        return .object(["revision": .int(value.revision), "items": .array(items)])
    }
    /// Only explicit creation and nearby lookup return a user-facing link.
    /// Neither list nor status can serialize revoke handles or backend sessions.
    static func descriptor(_ value: ShareDescriptor) throws -> AgentJSON {
        .object(["shareId": .uuid(value.id), "url": .string(value.url.absoluteString), "expiresAtUtc": try .value(value.expiresAt),
            "itemCount": .int(value.itemCount), "totalBytes": .int(value.totalBytes), "isEncrypted": .bool(value.isEncrypted),
            "keyFragment": value.url.fragment.map { .string("#" + $0) } ?? .null])
    }
}
