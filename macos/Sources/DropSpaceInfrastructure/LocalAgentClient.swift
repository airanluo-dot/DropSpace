import Foundation
import Network
import DropSpaceCore

enum AgentTransport {
    static func send(_ data: Data, to connection: NWConnection) async throws {
        try Task.checkCancellation()
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, any Error>) in
            connection.send(content: data, completion: .contentProcessed { error in
                if let error { continuation.resume(throwing: error) }
                else { continuation.resume() }
            })
        }
    }
    static func call(port: UInt16, path: String, token: String?, body: Data?) async throws -> AgentJSON {
        let method = body == nil ? "GET" : "POST"
        var head = "\(method) \(path) HTTP/1.1\r\nHost: 127.0.0.1:\(port)\r\nConnection: close\r\nContent-Type: application/json\r\n"
        if let token { head += "Authorization: Bearer \(token)\r\n" }
        head += "Content-Length: \(body?.count ?? 0)\r\n\r\n"
        let request = Data(head.utf8) + (body ?? Data())
        // Always dial the literal loopback address. No proxies, redirects or caller-supplied hosts.
        let connection = NWConnection(host: .ipv4(.loopback), port: NWEndpoint.Port(rawValue: port)!, using: .tcp)
        connection.start(queue: DispatchQueue(label: "DropSpace.Agent.Client"))
        defer { connection.cancel() }
        let response = try await withThrowingTaskGroup(of: DropLinkHTTPResponse.self) { group in
            group.addTask {
                try await withTaskCancellationHandler {
                    try await send(request, to: connection)
                    return try await DropLinkHTTPReader(connection: connection).response(maximum: AgentProtocol.maximumResponseBytes)
                } onCancel: { connection.cancel() }
            }
            group.addTask { try await Task.sleep(for: .seconds(35)); throw URLError(.timedOut) }
            defer { group.cancelAll() }
            return try await group.next()!
        }
        let object = try AgentJSON.decode(response.body, maximumBytes: AgentProtocol.maximumResponseBytes)
        guard response.status == 200 else {
            let code = object["error"]?["code"]?.string ?? "request_failed"
            guard code.count <= 80, code.utf8.allSatisfy({ (97...122).contains($0) || $0 == 95 }) else {
                throw AgentError.unavailable("Unexpected local response.")
            }
            throw AgentError(code, "Local agent request failed.")
        }
        return object
    }
}

public struct LocalAgentClient: Sendable {
    private let bindingID: UUID
    private let discovery: URL
    private let store = KeychainStore(service: "io.github.airanluo-dot.DropSpace.macOS.Agent")
    private var account: String { bindingID.uuidString + "." + Digests.sha256(Data(discovery.path.utf8)) }
    public init(bindingID: UUID, discovery: URL) {
        self.bindingID = bindingID
        self.discovery = discovery.standardizedFileURL
    }
    private func port() throws -> UInt16 {
        let directory = AgentFiles(root: discovery.deletingLastPathComponent())
        guard discovery.lastPathComponent == "endpoint.json",
              let bytes = try directory.read("endpoint.json", limit: 4096),
              let record = try? AgentProtocol.decode(bytes),
              record["protocolVersion"]?.integer == AgentProtocol.version,
              let raw = record["endpoint"]?.string, let url = URL(string: raw),
              let port = UInt16(exactly: url.port ?? 0), port > 0,
              raw == "http://127.0.0.1:\(port)/" else { throw AgentError.unavailable("Local discovery is unavailable.") }
        return port
    }
    public func pair(key: String) async throws {
        let request = AgentJSON.object(["bindingId": .uuid(bindingID), "pairingKey": .string(key)])
        let result = try await AgentTransport.call(port: port(), path: "/v1/pair", token: nil, body: request.encoded())
        guard result["protocolVersion"]?.integer == AgentProtocol.version,
              result["bindingId"]?.string.flatMap(UUID.init(uuidString:)) == bindingID,
              let token = result["bearerToken"]?.string, AgentProtocol.bindingID(token: token) == bindingID else {
            throw AgentError.unavailable("Pairing could not be verified.")
        }
        try await store.save(Data(token.utf8), account: account)
    }
    private func authorized(_ path: String, body: Data? = nil) async throws -> AgentJSON {
        guard let bytes = try await store.read(account), let token = String(data: bytes, encoding: .utf8),
              AgentProtocol.bindingID(token: token) == bindingID else { throw AgentError("not_paired", "A local pairing is required.") }
        return try await AgentTransport.call(port: port(), path: path, token: token, body: body)
    }
    public func catalog() async throws -> AgentJSON {
        let response = try await authorized("/v1/catalog")
        guard response["protocolVersion"]?.integer == AgentProtocol.version,
              case .array = response["commands"] else { throw AgentError.unavailable("Unexpected catalog.") }
        return response
    }
    public func execute(_ request: AgentJSON) async throws -> AgentJSON {
        try await authorized("/v1/execute", body: request.encoded(maximumBytes: AgentProtocol.maximumBodyBytes))
    }
    #if DEBUG && DROPSPACE_WINDOW_REVIEW
    /// Remove only the fresh synthetic binding, using the same signed helper
    /// that owns the Keychain item. No review path enters normal builds.
    public func removeReviewCredential() async throws {
        let env = ProcessInfo.processInfo.environment
        let profile = discovery.deletingLastPathComponent().deletingLastPathComponent()
        guard env["DROPSPACE_REVIEW_BINDING"] == bindingID.uuidString,
              let directory = env["DROPSPACE_DATA_DIRECTORY"],
              URL(fileURLWithPath: directory).resolvingSymlinksInPath().path == profile.resolvingSymlinksInPath().path,
              profile.lastPathComponent.hasPrefix("DropSpaceReview-"),
              profile.deletingLastPathComponent().resolvingSymlinksInPath().path ==
                FileManager.default.temporaryDirectory.resolvingSymlinksInPath().path,
              discovery.path == profile.appendingPathComponent("Agent/endpoint.json").path else {
            throw AgentError.invalid("Review profile required.")
        }
        try await store.remove(account)
        guard try await store.read(account) == nil else { throw AgentError.unavailable("Cleanup failed.") }
    }
    #endif
}
