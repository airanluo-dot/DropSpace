import AppKit
import Observation
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

@MainActor @Observable final class NativeAgentAccess {
    private(set) var snapshot: LocalAgentHost.Snapshot?
    @ObservationIgnored private var host: LocalAgentHost?

    func start(model: WorkspaceModel) async {
        guard host == nil else { return }
        let server = LocalAgentHost(directory: model.paths.root.appendingPathComponent("Agent")) { [weak self] state in
            guard let self, state.revision > (snapshot?.revision ?? 0) else { return }
            snapshot = state
        } dispatch: { [weak model] binding, command, args in
            guard let model, model.ready, !model.isQuitting, model.settings.privacyChoicesCompleted else {
                throw AgentError.unavailable("Waiting for startup.")
            }
            return try await AgentCommandHandler(model: model, binding: binding).execute(command, args)
        }
        host = server
        await server.start()
    }
    func create(name: String) async throws -> AgentInvitation {
        guard let host else { throw AgentError.unavailable("Waiting for startup.") }
        return try await host.create(name: name)
    }
    func revoke(_ id: UUID) async throws {
        guard let host else { throw AgentError.unavailable("Waiting for startup.") }
        try await host.revoke(id)
    }
    func stop() async {
        let server = host
        host = nil
        await server?.stop()
    }
}

@MainActor final class AgentCommandHandler {
    let model: WorkspaceModel
    let binding: AgentBinding
    private var alert: NSAlert?

    init(model: WorkspaceModel, binding: AgentBinding) {
        self.model = model
        self.binding = binding
    }

    func execute(_ command: AgentCommand, _ arguments: AgentArguments) async throws -> AgentJSON {
        try Task.checkCancellation()
        switch command.domain {
        case .windows: return try await windows(command.name, arguments)
        case .content: return try await content(command.name, arguments)
        case .settings: return try await settings(command.name, arguments)
        case .lyrics: return try await lyrics(command.name, arguments)
        case .media: return try await media(command.name, arguments)
        case .packages: return try await packages(command.name, arguments)
        case .transfer: return try await transfer(command.name, arguments)
        }
    }

    func confirm(_ command: String, _ details: String) async throws -> Bool {
        guard !model.isQuitting else { throw CancellationError() }
        model.openMainWindow?()
        await Task.yield()
        try Task.checkCancellation()
        guard let window = model.workspaceWindow,
              window.attachedSheet == nil else { throw AgentError("busy", "Finish the open dialog first.") }
        let request = NSAlert()
        request.alertStyle = .warning
        request.messageText = model.ui("AgentConfirmTitle")
        request.informativeText = "\(binding.name) · \(command)\n\n" + String(details.prefix(2_048))
        request.addButton(withTitle: model.ui("Cancel"))
        request.addButton(withTitle: model.ui("AgentConfirmAllow"))
        alert = request
        defer { alert = nil }
        return try await withTaskCancellationHandler {
            try Task.checkCancellation()
            let answer = await request.beginSheetModal(for: window)
            try Task.checkCancellation()
            return !model.isQuitting && answer == .alertSecondButtonReturn
        } onCancel: {
            Task { @MainActor [weak self] in
                if let sheet = self?.alert?.window, let parent = sheet.sheetParent {
                    parent.endSheet(sheet, returnCode: .abort)
                }
            }
        }
    }

    func setSettings(_ change: (inout AppSettings) -> Void) async throws {
        try Task.checkCancellation()
        guard !model.isQuitting else { throw CancellationError() }
        try await model.updateChecked(change)
    }
}
