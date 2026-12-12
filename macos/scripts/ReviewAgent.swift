#if DEBUG && DROPSPACE_WINDOW_REVIEW
import Foundation
import DropSpaceCore
import DropSpaceInfrastructure

/// One explicit review of the signed helper, Keychain and real loopback host in
/// the existing synthetic app session. No key, endpoint or response is logged.
@MainActor enum ReviewAgent {
    private enum Failure: Error {
        case isolation, create, listener, helper, pair, status, navigation, permission, revocation, cleanup
    }

    static func run(_ model: WorkspaceModel) async throws -> String {
        let access = model.agentAccess
        let root = model.paths.root
        let endpoint = root.appendingPathComponent("Agent/endpoint.json")
        let helper = Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/DropSpaceAgentClient")
        guard Bundle.main.bundleIdentifier == "io.github.airanluo-dot.DropSpace.WindowReview",
              ProcessInfo.processInfo.environment["DROPSPACE_DATA_DIRECTORY"] == root.path,
              root.lastPathComponent.hasPrefix("DropSpaceReview-"),
              root.deletingLastPathComponent().resolvingSymlinksInPath().path ==
                FileManager.default.temporaryDirectory.resolvingSymlinksInPath().path,
              model.ready, model.settings.clipboardPaused, model.settings.privacyChoicesCompleted,
              access.snapshot?.bindings.isEmpty == true, access.snapshot?.endpoint == nil,
              !FileManager.default.fileExists(atPath: endpoint.path),
              AgentProtocol.skillURL != nil, FileManager.default.isExecutableFile(atPath: helper.path)
        else { throw Failure.isolation }

        guard let first = try? await access.create(name: "Review") else { throw Failure.create }
        let client = Client(id: first.id, helper: helper, endpoint: endpoint)
        var other: UUID?
        var failure: Failure?
        do {
            for _ in 0..<60 {
                if access.snapshot?.endpoint != nil { break }
                try await Task.sleep(for: .milliseconds(50))
            }
            guard let address = access.snapshot?.endpoint, address.hasPrefix("http://127.0.0.1:") else { throw Failure.listener }
            let paired = try await client.call("pair", input: .object(["pairingKey": .string(first.key)]))
            guard paired["status"]?.string == "paired" else { throw Failure.pair }
            // A different process must retrieve the credential and use /v1/catalog.
            let status = try await client.call("status")
            guard status["status"]?.string == "authorized" else { throw Failure.status }

            let navigation = try await client.execute("windows.navigate", ["section": .string("Recent")])
            guard navigation["result"] == .done, model.section == "recent" else { throw Failure.navigation }
            let localOnly = AgentJSON.object(["systemActivities": .object(["mirrorVisibleBanners": .bool(false)])])
            let denied = try await client.execute("settings.patch", ["patch": localOnly])
            guard denied["error"]?["code"]?.string == "invalid_arguments" else { throw Failure.permission }

            // Keep the endpoint alive so a failed request must be a genuine
            // authorization rejection, not a missing discovery file.
            other = try await access.create(name: "Review listener").id
            try await access.revoke(first.id)
            let rejected = try await client.call("status")
            guard access.snapshot?.endpoint == address,
                  rejected["error"]?["code"]?.string == "unauthorized" else { throw Failure.revocation }
        } catch { failure = error as? Failure ?? .helper }

        // Clean up the same identifiers on success or failure. No broad Keychain
        // query, clipboard write, permission approval or service fallback.
        let cleaned = try? await client.call("review-cleanup")
        try? await access.revoke(first.id)
        if let other { try? await access.revoke(other) }
        if let failure { throw failure }
        guard cleaned == .done, !FileManager.default.fileExists(atPath: endpoint.path) else { throw Failure.cleanup }
        return "Agent helper paired, authorized, navigated to Recent, rejected local permission edits and rejected a revoked binding. Temporary credential removed.\n"
    }

    private struct Client: Sendable {
        let id: UUID
        let helper: URL
        let endpoint: URL

        func execute(_ name: String, _ arguments: [String: AgentJSON]) async throws -> AgentJSON {
            try await call("execute", input: .object(["command": .string(name), "arguments": .object(arguments)]))
        }

        func call(_ action: String, input: AgentJSON? = nil) async throws -> AgentJSON {
            // The host dispatches on the main actor. Never block that actor on
            // a child process or a full pipe.
            try await Task.detached {
                let process = Process()
                let stdin = Pipe(), stdout = Pipe()
                process.executableURL = helper
                process.arguments = [action] + AgentProtocol.helperOptions(for: id, endpointFile: endpoint)
                if action == "review-cleanup" {
                    var environment = ProcessInfo.processInfo.environment
                    environment["DROPSPACE_REVIEW_BINDING"] = id.uuidString
                    process.environment = environment
                }
                process.standardInput = stdin
                process.standardOutput = stdout
                process.standardError = FileHandle.nullDevice
                try process.run()
                let timeout = Task {
                    try await Task.sleep(for: .seconds(12))
                    if process.isRunning { process.terminate() }
                }
                defer { timeout.cancel() }
                if let input { try stdin.fileHandleForWriting.write(contentsOf: input.encoded()) }
                try stdin.fileHandleForWriting.close()
                guard let response = try stdout.fileHandleForReading.readToEnd() else { throw Failure.helper }
                process.waitUntilExit()
                let result = try AgentProtocol.decode(response)
                guard process.terminationReason == .exit,
                      process.terminationStatus == (result["error"] == nil ? 0 : 1) else { throw Failure.helper }
                return result
            }.value
        }
    }
}
#endif
