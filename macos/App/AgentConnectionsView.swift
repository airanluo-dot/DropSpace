import AppKit
import SwiftUI
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

struct AgentConnectionsView: View {
    let model: WorkspaceModel
    @State private var name = ""
    @State private var working = false
    @State private var message: String?
    @State private var failure: String?
    @State private var invitation: AgentInvitation?
    private var state: LocalAgentHost.Snapshot? { model.agentAccess.snapshot }
    private var bindings: [AgentBinding] { state?.bindings ?? [] }
    private var helper: URL { Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/DropSpaceAgentClient") }
    private var endpointFile: URL { model.paths.root.appendingPathComponent("Agent/endpoint.json") }
    private var label: String { name.trimmingCharacters(in: .whitespacesAndNewlines) }
    private var canCreate: Bool {
        !working && !label.isEmpty && label.utf16.count <= 80 && state != nil && state?.error == nil && bindings.count < 32
    }

    var body: some View {
        SettingsGroup(model.ui("AgentConnectionsTitle")) {
            Text(model.ui("AgentConnectionsDescription"))
            SettingsCard {
                VStack(alignment: .leading, spacing: 10) {
                    Label(model.ui("AgentAccessDescription"), systemImage: "lock.shield")
                    HStack {
                        TextField(model.ui("AgentNameLabel"), text: $name, prompt: Text(model.ui("AgentNamePlaceholder")))
                            .textFieldStyle(.roundedBorder)
                            .onSubmit { if canCreate { create() } }
                            .accessibilityIdentifier("agent-name")
                        Button(model.ui("AgentCreateKey"), systemImage: "key", action: create)
                            .disabled(!canCreate)
                            .accessibilityIdentifier("agent-create")
                    }
                    if let invitation {
                        Text(model.ui("AgentInvitationReady", invitation.expiresAt.formatted(date: .omitted, time: .shortened)))
                        Button(model.ui("AgentCopyInstallPrompt"), systemImage: "doc.on.doc") { copy(invitation) }
                            .disabled(state?.endpoint == nil || working)
                            .accessibilityIdentifier("agent-copy-setup")
                    }
                    if let message { Text(message).foregroundStyle(.secondary) }
                    if let failure { Text(failure).foregroundStyle(.red) }
                    if let error = state?.error {
                        Text(model.ui("AgentServiceError", error)).foregroundStyle(.red)
                    } else if let endpoint = state?.endpoint {
                        Text(model.ui("AgentListening", endpoint)).foregroundStyle(.secondary)
                    } else if bindings.isEmpty {
                        Text(model.ui("AgentInactive")).foregroundStyle(.secondary)
                    } else { ProgressView().controlSize(.small) }
                }.fixedSize(horizontal: false, vertical: true)
            }
            Text(model.ui("AgentRevocationDescription")).font(.callout).foregroundStyle(.secondary)
            ForEach(bindings) { binding in row(binding) }
        }
        .onChange(of: bindings) { _, value in
            if let invitation, !value.contains(where: { $0.id == invitation.id && !$0.paired }) {
                self.invitation = nil
                message = nil
            }
        }
        .onDisappear { invitation = nil; message = nil }
    }

    private func row(_ binding: AgentBinding) -> some View {
        SettingsCard {
            HStack(spacing: 12) {
                VStack(alignment: .leading, spacing: 4) {
                    Text(binding.name).fontWeight(.medium).lineLimit(2).help(binding.name)
                    Text(model.ui(binding.paired ? "AgentPaired" : "AgentPending"))
                    let date = binding.lastUsedAt ?? binding.pairedAt ?? binding.createdAt
                    Text(model.ui("AgentLastActivity", date.formatted(date: .abbreviated, time: .shortened)))
                        .font(.caption).foregroundStyle(.secondary)
                }
                Spacer()
                if binding.paired {
                    Button(model.ui("Mac.Agent.CopyMCP"), systemImage: "doc.on.doc") { copyConfiguration(binding.id) }
                        .disabled(working || state?.endpoint == nil)
                        .accessibilityLabel(model.ui("Mac.Agent.CopyMCP") + " · " + binding.name)
                        .accessibilityIdentifier("agent-copy-mcp-" + binding.id.uuidString)
                }
                Button(role: .destructive) {
                    perform {
                        try await model.agentAccess.revoke(binding.id)
                        if invitation?.id == binding.id { invitation = nil }
                        message = model.ui("AgentRevoked")
                    }
                } label: {
                    Label(model.ui("AgentRevoke"), systemImage: "xmark.shield")
                }.disabled(working)
                    .accessibilityLabel(model.ui("AgentRevoke") + " · " + binding.name)
                    .accessibilityIdentifier("agent-revoke-" + binding.id.uuidString)
            }
        }
    }

    private func perform(_ operation: @escaping @MainActor () async throws -> Void) {
        guard !working else { return }
        working = true
        message = nil
        failure = nil
        Task {
            defer { working = false }
            do { try await operation() }
            catch { failure = model.ui("AgentOperationFailed", error.localizedDescription) }
        }
    }
    private func create() {
        let requestedName = label
        perform {
            guard AgentProtocol.skillURL != nil, FileManager.default.isExecutableFile(atPath: helper.path) else {
                throw DropSpaceError.unavailable(model.ui("Mac.Agent.HelperUnavailable"))
            }
            invitation = try await model.agentAccess.create(name: requestedName)
            name = ""
        }
    }
    private func copyConfiguration(_ id: UUID) {
        perform {
            guard let clipboard = model.clipboard, FileManager.default.isExecutableFile(atPath: helper.path) else {
                throw DropSpaceError.unavailable(model.ui("Mac.Agent.HelperUnavailable"))
            }
            let config = AgentProtocol.mcpConfiguration(for: id, executable: helper, endpointFile: endpointFile)
            try clipboard.copySensitive(String(decoding: config.encoded(), as: UTF8.self))
            message = model.ui("Mac.Agent.MCPCopied")
        }
    }
    private func copy(_ item: AgentInvitation) {
        perform {
            guard Date() < item.expiresAt, let skill = AgentProtocol.skillURL, let clipboard = model.clipboard,
                  bindings.contains(where: { $0.id == item.id && !$0.paired }) else {
                throw DropSpaceError.unavailable(model.ui("AgentInvitationExpired"))
            }
            // Keep all executable arguments structured and separate from the secret.
            let options = AgentProtocol.helperOptions(for: item.id, endpointFile: endpointFile)
            let arguments = try String(decoding: JSONEncoder().encode(options), as: UTF8.self)
            let prompt = """
            Read \(String(reflecting: skill.path)). Install this local skill if supported.
            Use \(String(reflecting: helper.path)) with action pair followed by these arguments \(arguments).
            Pass {"pairingKey":"\(item.key)"} only through the helper's UTF-8 stdin. Let it manage the credential.
            Verify with action status and the same arguments. Report only the connection result.
            """
            try clipboard.copySensitive(prompt)
            message = model.ui("AgentPromptCopied")
        }
    }
}
