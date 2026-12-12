import Foundation
import Network
import DropSpaceCore

/// This HTTP listener has no routes in common with LAN transfer or sharing services.
/// It exists only while a pending or paired grant exists.
public actor LocalAgentHost {
    public struct Snapshot: Sendable {
        public let revision: UInt64
        public let bindings: [AgentBinding]
        public let endpoint: String?
        public let error: String?
    }
    public typealias DispatchCommand = @MainActor @Sendable (AgentBinding, AgentCommand, AgentArguments) async throws -> AgentJSON
    private let files: AgentFiles
    private var authorization: AgentAuthorization
    private let dispatch: DispatchCommand
    private let changed: @MainActor @Sendable (Snapshot) -> Void
    private let queue = DispatchQueue(label: "DropSpace.Agent.Listener")
    private var listener: NWListener?
    private var endpoint: String?
    private var expiry: Task<Void, Never>?
    private var pairingAttempts = [ContinuousClock.Instant]()
    private var revision: UInt64 = 0
    private var published: Snapshot?
    private var started = false
    private var error: String?
    private struct Client {
        let connection: NWConnection
        let operation: Task<Void, Never>
        var deadline: Task<Void, Never>
        var binding: UUID?
        var admitted = false
        func cancel() {
            deadline.cancel()
            operation.cancel()
            connection.cancel()
        }
    }
    private var clients: [UUID: Client] = [:]

    public init(directory: URL, changed: @escaping @MainActor @Sendable (Snapshot) -> Void, dispatch: @escaping DispatchCommand) {
        let files = AgentFiles(root: directory)
        self.files = files
        authorization = AgentAuthorization(files: files)
        self.changed = changed
        self.dispatch = dispatch
    }
    public func start() {
        guard !started else { return }
        started = true
        do {
            try authorization.load()
            if FileManager.default.fileExists(atPath: files.root.path) { try files.remove("endpoint.json") }
            try refreshListener()
        } catch { fault("authorization_store_unavailable") }
    }
    public func create(name: String) throws -> AgentInvitation {
        guard started, error == nil else { throw AgentError.unavailable("Agent access unavailable.") }
        do {
            let invitation = try authorization.invite(name: name)
            try refreshListener()
            return invitation
        } catch let error as AgentError where error.code == "invalid_arguments" { throw error }
        catch { fault("authorization_store_unavailable"); throw error }
    }
    public func revoke(_ id: UUID) throws {
        guard started, error != "authorization_store_unavailable" else { throw AgentError.unavailable("Authorization unavailable.") }
        for client in clients.values where client.binding == id { client.cancel() }
        do {
            try authorization.revoke(id)
            try refreshListener()
        } catch { fault("authorization_store_unavailable"); throw error }
    }
    public func stop() async {
        started = false
        let operations = clients.values.map(\.operation)
        retire()
        if !operations.isEmpty {
            let owner = Task { for operation in operations { await operation.value } }
            _ = await NativeRetirementWait.wait(owner, seconds: 5)
        }
    }
    private func publish() {
        let bindings = authorization.bindings
        if let published, published.bindings == bindings, published.endpoint == endpoint, published.error == error { return }
        revision &+= 1
        let current = Snapshot(revision: revision, bindings: bindings, endpoint: endpoint, error: error)
        published = current
        Task { @MainActor [changed] in changed(current) }
    }
    private func fault(_ code: String) {
        error = code
        retire()
    }
    private func retire() {
        expiry?.cancel()
        expiry = nil
        listener?.stateUpdateHandler = nil
        listener?.newConnectionHandler = nil
        listener?.cancel()
        listener = nil
        if endpoint != nil { try? files.remove("endpoint.json") }
        endpoint = nil
        for client in clients.values { client.cancel() }
        publish()
    }
    private func refreshListener() throws {
        expiry?.cancel()
        expiry = nil
        guard !authorization.bindings.isEmpty else { retire(); return }
        if let deadline = authorization.nextExpiry {
            expiry = Task { [weak self] in
                // Re-evaluate after wake or wall-clock changes. No periodic work for paired grants.
                do { try await Task.sleep(for: .seconds(max(0, min(60, deadline.timeIntervalSinceNow)))) }
                catch { return }
                await self?.expire()
            }
        }
        if listener == nil {
            let parameters = NWParameters.tcp
            parameters.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: .any)
            let listener = try NWListener(using: parameters)
            self.listener = listener
            listener.stateUpdateHandler = { [weak self, weak listener] state in
                guard let listener else { return }
                Task { await self?.handle(state, of: listener) }
            }
            listener.newConnectionHandler = { [weak self, weak listener] connection in
                guard let self, let listener else { connection.cancel(); return }
                Task { await self.accept(connection, from: listener) }
            }
            listener.start(queue: queue)
        }
        publish()
    }
    private func expire() {
        guard started, listener != nil else { return }
        do { try authorization.expire(); try refreshListener() }
        catch { fault("authorization_store_unavailable") }
    }
    private func handle(_ state: NWListener.State, of current: NWListener) {
        guard listener === current else { return }
        switch state {
        case .ready:
            guard let port = current.port else { fault("listener_unavailable"); return }
            let origin = "http://127.0.0.1:\(port.rawValue)/"
            let record = AgentJSON.object(["protocolVersion": .int(AgentProtocol.version), "endpoint": .string(origin),
                                           "processId": .int(ProcessInfo.processInfo.processIdentifier)])
            do {
                try files.write(record.encoded(), to: "endpoint.json")
                error = nil
                endpoint = origin
                publish()
            } catch { fault("discovery_unavailable") }
        case .failed, .waiting, .cancelled: fault("listener_unavailable")
        default: break
        }
    }
    private func accept(_ connection: NWConnection, from owner: NWListener) {
        guard listener === owner, clients.count < 16, endpoint != nil,
              case .hostPort(.ipv4(let address), _) = connection.endpoint,
              address.rawValue == IPv4Address.loopback.rawValue else { connection.cancel(); return }
        let id = UUID()
        connection.start(queue: queue)
        let operation = Task { await serve(id, connection: connection) }
        clients[id] = Client(connection: connection, operation: operation, deadline: timeout(id, seconds: 5))
    }
    private func timeout(_ id: UUID, seconds: Int) -> Task<Void, Never> {
        Task { [weak self] in
            do { try await Task.sleep(for: .seconds(seconds)) } catch { return }
            await self?.disconnect(id)
        }
    }
    private func disconnect(_ id: UUID) {
        // Keep this client's request slot until the real handler exits.
        clients[id]?.cancel()
    }
    private func serve(_ id: UUID, connection: NWConnection) async {
        defer {
            clients.removeValue(forKey: id)?.deadline.cancel()
            connection.cancel()
        }
        do {
            let reader = DropLinkHTTPReader(connection: connection)
            let head = try await reader.requestHead()
            try Task.checkCancellation()
            let headers = head.headers
            let headBytes = headers.reduce(0) { $0 + $1.key.utf8.count + $1.value.utf8.count + 4 }
            guard head.path.utf8.count <= 4096, headers.count <= 32, headBytes <= AgentProtocol.maximumHeaderBytes else {
                throw AgentError("invalid_request", "Header limit exceeded.")
            }
            guard let port = listener?.port, headers["host"] == "127.0.0.1:\(port.rawValue)",
                  headers["origin"] == nil, headers["referer"] == nil, !headers.keys.contains(where: { $0.hasPrefix("sec-fetch-") }) else {
                throw AgentError("forbidden_origin", "Local clients only.")
            }
            guard clients.values.filter(\.admitted).count < 4 else { throw AgentError("busy", "Busy.") }
            clients[id]?.admitted = true
            clients[id]?.deadline.cancel()
            clients[id]?.deadline = timeout(id, seconds: 30)
            let result = try await handle(id, head: head, reader: reader, connection: connection)
            try Task.checkCancellation()
            let body: Data
            do { body = try result.encoded(maximumBytes: AgentProtocol.maximumResponseBytes) }
            catch { throw AgentError("response_too_large", "Response limit exceeded.") }
            try await send(body, status: 200, connection: connection)
        } catch where Task.isCancelled { }
        catch {
            let code: String
            switch error {
            case let failure as AgentError: code = failure.code
            case DropSpaceError.limit: code = "body_too_large"
            case DropSpaceError.invalid: code = "invalid_request"
            default: code = "unavailable"
            }
            let status: Int = switch code {
            case "forbidden_origin": 403
            case "unauthorized", "invalid_pairing_key": 401
            case "pairing_rate_limited", "busy": 429
            case "not_found": 404
            case "response_too_large", "body_too_large": 413
            case "unavailable": 503
            default: 400
            }
            if let body = try? AgentJSON.object(["error": .object(["code": .string(code)])]).encoded() {
                try? await send(body, status: status, connection: connection)
            }
        }
    }
    private func handle(_ id: UUID, head: DropLinkHTTPHead, reader: DropLinkHTTPReader, connection: NWConnection) async throws -> AgentJSON {
        let headers = head.headers
        if head.method == "GET", head.path == "/v1/health" {
            return .object(["protocolVersion": .int(AgentProtocol.version), "status": .string("ready")])
        }
        let pairing = head.method == "POST" && head.path == "/v1/pair"
        var binding: AgentBinding?
        if pairing {
            let now = ContinuousClock.now
            pairingAttempts.removeAll { $0.duration(to: now) >= .seconds(60) }
            guard pairingAttempts.count < 10 else { throw AgentError("pairing_rate_limited", "Busy.") }
            pairingAttempts.append(now)
        } else {
            guard let header = headers["authorization"], header.hasPrefix("Bearer ") else { throw AgentError("unauthorized", "Authorization required.") }
            do { binding = try authorization.authorize(String(header.dropFirst(7))) }
            catch { fault("authorization_store_unavailable"); throw error }
            guard let binding else { throw AgentError("unauthorized", "Authorization required.") }
            clients[id]?.binding = binding.id
            publish()
            if head.method == "GET", head.path == "/v1/catalog" { return AgentCommand.catalog }
            guard head.method == "POST", head.path == "/v1/execute" else { throw AgentError("not_found", "Unknown route.") }
        }
        guard headers["content-encoding"] == nil,
              headers["content-type"]?.split(separator: ";").first?.trimmingCharacters(in: .whitespaces).lowercased() == "application/json" else {
            throw AgentError("json_required", "Expected JSON.")
        }
        let bytes = try await reader.readBody(fields: headers, maximum: AgentProtocol.maximumBodyBytes)
        try Task.checkCancellation()
        let input = try AgentProtocol.decode(bytes).fields()
        if pairing {
            guard input.count == 2, let bindingID = input["bindingId"]?.string.flatMap(UUID.init(uuidString:)),
                  let key = input["pairingKey"]?.string else { throw AgentError.invalid("Invalid pairing data.") }
            let bearer: String?
            do { bearer = try authorization.pair(bindingID, key: key); try refreshListener() }
            catch { fault("authorization_store_unavailable"); throw error }
            guard let bearer else { throw AgentError("invalid_pairing_key", "Invalid or expired key.") }
            clients[id]?.binding = bindingID
            return .object(["bindingId": .uuid(bindingID), "bearerToken": .string(bearer), "protocolVersion": .int(AgentProtocol.version)])
        }
        guard let binding, input.count == 2, let name = input["command"]?.string, let parameters = input["arguments"],
              let command = AgentCommand.all[name] else { throw AgentError.unknown }
        let arguments = try command.arguments(parameters)
        // Each connection carries one request. A vanished client must also dismiss native consent.
        connection.receive(minimumIncompleteLength: 1, maximumLength: 1) { [weak self] _, _, _, _ in
            Task { await self?.disconnect(id) }
        }
        let value = try await dispatch(binding, command, arguments)
        return .object(["result": value])
    }
    private func send(_ bytes: Data, status: Int, connection: NWConnection) async throws {
        let head = "HTTP/1.1 \(status) Response\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: \(bytes.count)\r\n" +
            "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nContent-Security-Policy: default-src 'none'; frame-ancestors 'none'\r\nConnection: close\r\n\r\n"
        try await AgentTransport.send(Data(head.utf8) + bytes, to: connection)
    }
}
