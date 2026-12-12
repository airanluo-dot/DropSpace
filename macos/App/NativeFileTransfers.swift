import AppKit
import SwiftUI
import Observation
import Network
import DropSpaceCore
import DropSpaceInfrastructure

@MainActor @Observable final class NativeFileTransfers {
    enum Stage: Int, Sendable { case preparing, waiting, sending, finalizing, cancelling, completed, cancelled, unknownCancellation, failed }
    struct Entry: Identifiable, Sendable {
        let id: UUID, name: String, peerName: String
        var revision: Int
        var stage: Stage = .preparing
        var bytes: Int64 = 0, total: Int64 = 0
        var settled = false, mayHaveReachedPeer = false
        var messageKey: String?, completedPaths: [String] = []
        var canCancel: Bool { !settled && ![.finalizing, .cancelling].contains(stage) }
        var stageKey: String {
            if let messageKey { return messageKey }
            switch stage {
            case .preparing: return "FileTransferPreparing"
            case .waiting: return "FileTransferWaitingForApproval"
            case .sending: return "FileTransferSending"
            case .finalizing: return "FileTransferFinalizing"
            case .cancelling: return "FileTransferCanceling"
            case .completed: return "TransferSentTitle"
            case .cancelled: return "FileTransferCanceled"
            case .unknownCancellation: return "FileTransferCanceledOutcomeUnknown"
            case .failed: return "FileTransferFailed"
            }
        }
    }
    private struct Context {
        let client: DropLinkTransferClient, peer: DropLinkPeer, sources: [URL]
        var endpoint: URL
        var prepared: PreparedTransfer?
    }
    private(set) var entries: [Entry] = []
    var showsPanel = false
    private var jobs: [UUID: Task<Void, Never>] = [:]
    private var contexts: [UUID: Context] = [:]
    private var revision = 0
    private var finished: [UUID] = []
    var activeCount: Int { entries.filter { !$0.settled }.count }

    func start(client: DropLinkTransferClient, peer: DropLinkPeer, endpoint: URL, sources: [URL], name: String) throws -> UUID {
        guard activeCount < 2 else { throw DropSpaceError.limit("Transfer capacity") }
        let id = UUID()
        contexts[id] = .init(client: client, peer: peer, sources: sources, endpoint: endpoint)
        revision += 1
        entries.insert(.init(id: id, name: name, peerName: peer.displayName, revision: revision), at: 0)
        showsPanel = true
        jobs[id] = Task { await execute(id, resume: false) }
        return id
    }
    func resumablePeer(_ id: UUID) -> UUID? {
        guard entries.contains(where: { $0.id == id && $0.settled && $0.stage == .failed }),
              let context = contexts[id], context.prepared != nil else { return nil }
        return context.peer.id
    }
    func resume(_ id: UUID, peer: DropLinkPeer, endpoint: URL) throws {
        guard resumablePeer(id) == peer.id, contexts[id]?.peer.identityFingerprint == peer.identityFingerprint,
              activeCount < 2 else { throw DropSpaceError.unavailable("Transfer cannot be resumed") }
        // A re-discovered peer may listen at a different address or port.
        // A replacement identity cannot inherit the old source selection.
        contexts[id]?.endpoint = endpoint
        finished.removeAll { $0 == id }
        update(id) { $0.settled = false; $0.stage = .waiting; $0.messageKey = nil }
        jobs[id] = Task { await execute(id, resume: true) }
    }
    @discardableResult func cancel(_ id: UUID) -> Bool {
        guard entries.first(where: { $0.id == id })?.canCancel == true else { return false }
        update(id) { $0.stage = .cancelling }
        jobs[id]?.cancel()
        return true
    }
    func forget(peer: UUID) {
        for (id, context) in contexts where context.peer.id == peer {
            cancel(id)
            contexts[id] = nil
        }
    }
    func shutdown() async {
        let owned = Array(jobs.values)
        for task in owned { task.cancel() }
        for task in owned { await task.value }
    }
    func clearFinished() {
        let ids = Set(finished)
        entries.removeAll { ids.contains($0.id) }
        for id in ids { contexts[id] = nil }
        finished.removeAll()
    }
    private func execute(_ id: UUID, resume: Bool) async {
        guard var context = contexts[id] else {
            settle(id, canResume: false)
            return
        }
        var canResume = false
        defer { settle(id, canResume: canResume) }
        do {
            if context.prepared == nil {
                context.prepared = try await TransferSourcePreparation().prepare(context.sources, filenames: context.peer.platform == .windows ? .windows : .macOS)
                try Task.checkCancellation()
                contexts[id] = context
            }
            guard let prepared = context.prepared else { throw DropSpaceError.invalid("Transfer preparation") }
            let result = try await context.client.send(peer: context.peer, endpoint: context.endpoint, prepared: prepared, resume: resume) {
                [weak self] progress in await self?.progress(id, progress)
            }
            update(id) {
                $0.completedPaths = result.completedRelativePaths
                $0.stage = result.state == .completed ? .completed : result.state == .cancelled ? .cancelled : .failed
                if result.state == .completed { $0.bytes = $0.total }
                if result.state == .rejected { $0.messageKey = "FileTransferRejected" }
                else if result.errorCategory == "approval-timeout" { $0.messageKey = "FileTransferApprovalTimeout" }
            }
        } catch is CancellationError {
            update(id) { $0.stage = $0.mayHaveReachedPeer ? .unknownCancellation : .cancelled }
        } catch {
            let key: String
            switch error {
            case DropLinkTransferFailure.expired: key = "Mac.TransferExpired"
            case let failure as DropLinkTransferFailure:
                if case .remoteStatus(let code) = failure { canResume = code == 429 || code >= 500 }
                key = "FileTransferNetworkError"
            case is NWError, is URLError:
                canResume = true
                key = "FileTransferNetworkError"
            case DropSpaceError.limit: key = "TransferPreparationLimitContent"
            case is POSIXError, is CocoaError, DropSpaceError.invalid: key = "FileTransferSourceError"
            default: key = "FileTransferFailed"
            }
            update(id) { $0.stage = .failed; $0.messageKey = key }
        }
    }
    private func settle(_ id: UUID, canResume: Bool) {
        update(id) {
            if $0.stage == .cancelling { $0.stage = $0.mayHaveReachedPeer ? .unknownCancellation : .cancelled }
            $0.settled = true
        }
        jobs[id] = nil
        if !canResume { contexts[id] = nil }
        finished.append(id)
        // Keep the ten most recently settled operations, even if the oldest
        // operation took longest to finish.
        if finished.count > 10 {
            let oldest = finished.removeFirst()
            entries.removeAll { $0.id == oldest }
            contexts[oldest] = nil
        }
        entries.sort { !$0.settled && $1.settled }
    }
    private func progress(_ id: UUID, _ value: DropLinkTransferProgress) {
        update(id) {
            guard !$0.settled, $0.stage != .cancelling else { return }
            if value.stage != .preparing { $0.mayHaveReachedPeer = true }
            $0.total = max($0.total, value.totalBytes)
            $0.bytes = max($0.bytes, min($0.total, value.transferredBytes))
            switch value.stage {
            case .preparing: $0.stage = .preparing
            case .waitingForApproval: $0.stage = .waiting
            case .transferring: $0.stage = .sending
            case .finalizing: $0.stage = .finalizing
            }
        }
    }
    private func update(_ id: UUID, _ mutation: (inout Entry) -> Void) {
        guard let index = entries.firstIndex(where: { $0.id == id }) else { return }
        revision += 1
        entries[index].revision = revision
        mutation(&entries[index])
    }
}

struct FileTransfersButton: View {
    @Bindable var devices: NativeDevices
    let ui: Localizer
    var body: some View {
        @Bindable var transfers = devices.fileTransfers
        let count = transfers.activeCount + devices.activeReceives
        Button { transfers.showsPanel.toggle() } label: {
            Label(ui("FileTransfersTitle") + (count == 0 ? "" : " (\(count))"), systemImage: "arrow.up.arrow.down")
        }
        .accessibilityIdentifier("FileTransfersButton")
        .popover(isPresented: $transfers.showsPanel) { FileTransfersView(devices: devices, ui: ui) }
    }
}

private struct FileTransfersView: View {
    let devices: NativeDevices
    let ui: Localizer
    @State private var receiving = false
    private var transfers: NativeFileTransfers { devices.fileTransfers }
    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text(ui("FileTransfersTitle")).font(.headline)
                Spacer()
                let count = transfers.activeCount + devices.activeReceives
                if count > 0 { Text(ui("FileTransfersActiveCount", String(count))).font(.caption).foregroundStyle(.secondary) }
            }
            Text(ui("FileTransfersContinue")).font(.caption).foregroundStyle(.secondary)
            Picker(ui("FileTransfersTitle"), selection: $receiving) {
                Text(ui("Mac.Outgoing")).tag(false)
                Text(ui("Mac.Incoming")).tag(true)
            }.pickerStyle(.segmented).labelsHidden()
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 12) {
                    if receiving {
                        TransferInbox(devices: devices, ui: ui)
                    } else {
                        if transfers.entries.isEmpty { Text(ui("FileTransfersEmpty")).foregroundStyle(.secondary) }
                        ForEach(transfers.entries) { entry in
                            VStack(alignment: .leading, spacing: 6) {
                                Label(entry.name, systemImage: "square.and.arrow.up").fontWeight(.semibold).lineLimit(2).help(entry.name)
                                Text(ui("FileTransferTarget", entry.peerName)).foregroundStyle(.secondary)
                                Text(ui(entry.stageKey)).accessibilityIdentifier("FileTransferStage-" + entry.id.dropLinkN)
                                TransferProgress(ui: ui, current: entry.bytes, total: entry.total, pending: !entry.settled)
                                if !entry.completedPaths.isEmpty {
                                    DisclosureGroup(ui("Mac.SavedItems", String(entry.completedPaths.count))) {
                                        Text(entry.completedPaths.joined(separator: "\n")).font(.caption).textSelection(.enabled)
                                    }
                                }
                                if entry.canCancel {
                                    Button(ui("CommonCancel"), systemImage: "xmark.circle") { transfers.cancel(entry.id) }
                                        .accessibilityLabel(ui("FileTransferCancelAutomationName", entry.name, entry.peerName))
                                }
                                if transfers.resumablePeer(entry.id) != nil {
                                    Button(ui("DownloadResume"), systemImage: "play") { devices.resumeTransfer(entry.id) }
                                        .disabled(!devices.enabled || devices.discovering || transfers.activeCount + devices.sending >= 2)
                                        .accessibilityIdentifier("ResumeTransfer-" + entry.id.dropLinkN)
                                        .accessibilityLabel(ui("DownloadResume") + " · " + entry.name + " · " + entry.peerName)
                                    if !devices.enabled {
                                        Text(ui(devices.handoffRequested ? "Mac.LocalNetworkAccess" : "DevicesDisabledContent"))
                                            .font(.caption).foregroundStyle(.secondary)
                                    }
                                }
                            }.frame(maxWidth: .infinity, alignment: .leading)
                            Divider()
                        }
                    }
                }
            }.frame(maxHeight: 380)
            HStack {
                if !receiving {
                    Button(ui("FileTransfersClearCompleted"), systemImage: "eraser") { transfers.clearFinished() }.disabled(!transfers.entries.contains(where: \.settled))
                }
                Spacer()
                Button(ui("CommonClose")) { transfers.showsPanel = false }.keyboardShortcut(.cancelAction)
            }
        }.padding(20).frame(width: 420)
        .labelStyle(.titleAndIcon).buttonStyle(.automatic)
        .onAppear { receiving = transfers.activeCount == 0 && (devices.activeReceives > 0 || transfers.entries.isEmpty && !devices.receivedTransfers.isEmpty) }
        .onChange(of: transfers.activeCount) { old, new in if new > old { receiving = false } }
    }
}

struct TransferInbox: View {
    let devices: NativeDevices
    let ui: Localizer
    var body: some View {
        if devices.receivedTransfers.isEmpty { Text(ui("FileTransfersEmpty")).foregroundStyle(.secondary) }
        ForEach(devices.receivedTransfers) { transfer in
            ReceivedTransferRow(devices: devices, transfer: transfer, ui: ui)
            Divider()
        }
        if devices.hasOlderTransfers {
            Button(ui("ReleaseHistoryLoadMore"), systemImage: "chevron.down") { Task { await devices.refreshTransfers(more: true) } }.disabled(devices.loadingTransfers)
        }
    }
}
private struct ReceivedTransferRow: View {
    let devices: NativeDevices
    let transfer: DropLinkTransferRecord
    let ui: Localizer
    private var stage: String {
        switch transfer.state {
        case .offered, .awaitingApproval: "Mac.AwaitingLocalApproval"
        case .accepted, .transferring: "Mac.Receiving"
        case .verifying: "Mac.Verifying"
        case .completed: "Mac.Received"
        case .rejected: "Mac.Declined"
        case .cancelled: "FileTransferCanceled"
        case .failed: "FileTransferFailed"
        }
    }
    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            let name = transfer.manifest.items.map(\.displayName).joined(separator: ", ")
            Label(name, systemImage: "square.and.arrow.down").fontWeight(.semibold).lineLimit(2).help(name)
            let peer = devices.peers.first { $0.id == transfer.peer }?.displayName ?? transfer.peer.dropLinkD
            let date = transfer.createdAt.formatted(.dateTime.year().month().day().hour().minute().locale(Locale(identifier: ui.language)))
            Text("\(peer) · \(date)").font(.caption).foregroundStyle(.secondary)
            Text(ui(stage)).accessibilityIdentifier("ReceiveStage-" + transfer.id.dropLinkN)
            TransferProgress(ui: ui, current: transfer.transferredBytes, total: transfer.manifest.totalBytes, pending: !transfer.state.isTerminal)
            if !transfer.completedPaths.isEmpty {
                DisclosureGroup(ui("Mac.SavedItems", String(transfer.completedPaths.count))) {
                    Text(transfer.completedPaths.joined(separator: "\n")).font(.caption).textSelection(.enabled)
                }
                Button(ui("ShowInFolderMenuItem.Text"), systemImage: "folder") {
                    let files = transfer.completedPaths.map { transfer.destination.appendingPathComponent($0) }
                    NSWorkspace.shared.activateFileViewerSelecting(files)
                }.accessibilityIdentifier("RevealReceive-" + transfer.id.dropLinkN)
            }
            if devices.handoffRequested && !transfer.state.isTerminal && transfer.state != .verifying {
                Button(ui("CommonCancel"), systemImage: "xmark.circle") { devices.cancelReceive(transfer.id) }
                    .accessibilityIdentifier("CancelReceive-" + transfer.id.dropLinkN)
            }
            if transfer.pendingCleanup, transfer.state.isTerminal, let error = transfer.cleanupError {
                Text(error).font(.caption).foregroundStyle(.secondary)
                Button(ui("ModuleRetryCleanup"), systemImage: "arrow.clockwise") { devices.retryTransferCleanup() }
            }
        }.frame(maxWidth: .infinity, alignment: .leading)
    }
}

struct TransferProgress: View {
    let ui: Localizer
    let current: Int64
    let total: Int64
    let pending: Bool
    var body: some View {
        if total > 0 {
            let format = ByteCountFormatStyle(style: .file).locale(Locale(identifier: ui.language))
            if pending { ProgressView(value: Double(current), total: Double(total)) }
            Text(ui("FileTransferByteProgress", format.format(current), format.format(total))).font(.caption.monospacedDigit()).foregroundStyle(.secondary)
        } else if pending { ProgressView().controlSize(.small) }
    }
}
