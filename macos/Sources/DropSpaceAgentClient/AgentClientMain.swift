import Foundation
import DropSpaceCore
import DropSpaceInfrastructure

/// Both command-line and MCP clients use the same restricted local transport and Keychain item.
/// Pairing material is read only from stdin. It is never printed, even on a failed exchange.
@main enum AgentClientMain {
    static func main() async {
        do {
            let args = Array(CommandLine.arguments.dropFirst())
            if args == ["--version"] { print(Baseline.display); return }
            guard let action = args.first, ["pair", "status", "catalog", "execute", "mcp", "mcp-config"].contains(action) else {
                throw AgentError.invalid("Expected an action.")
            }
            var options = [String: String]()
            for index in stride(from: 1, to: args.count, by: 2) {
                guard index + 1 < args.count, ["--binding-id", "--endpoint-file"].contains(args[index]),
                      options.updateValue(args[index + 1], forKey: args[index]) == nil else {
                    throw AgentError.invalid("Invalid option.")
                }
            }
            guard let id = options["--binding-id"].flatMap(UUID.init(uuidString:)) else {
                throw AgentError.invalid("Expected a binding ID.")
            }
            let file = options["--endpoint-file"].map { URL(fileURLWithPath: $0) }
                ?? StoragePaths().root.appendingPathComponent("Agent/endpoint.json")
            let client = LocalAgentClient(bindingID: id, discovery: file)
            let response: AgentJSON
            switch action {
            case "pair":
                let input = try AgentProtocol.decode(readInput()).fields()
                guard input.count == 1, let key = input["pairingKey"]?.string else { throw AgentError.invalid("Invalid invitation.") }
                try await client.pair(key: key)
                response = .object(["status": .string("paired"), "bindingId": .uuid(id)])
            case "status":
                _ = try await client.catalog()
                response = .object(["status": .string("authorized"), "bindingId": .uuid(id)])
            case "catalog":
                response = try await client.catalog()
            case "execute":
                response = try await client.execute(AgentProtocol.decode(readInput()))
            case "mcp":
                let bridge = AgentMCP(client: client)
                try await bridge.run()
                return
            default:
                let executable = Bundle.main.executableURL?.path ?? CommandLine.arguments[0]
                let arguments = ["mcp", "--binding-id", id.uuidString, "--endpoint-file", file.path]
                let server = AgentJSON.object(["command": .string(executable), "args": .array(arguments.map(AgentJSON.string))])
                response = .object(["mcpServers": .object(["dropspace": server])])
            }
            try write(response)
        } catch {
            let code = (error as? AgentError)?.code ?? "unavailable"
            try? write(.object(["error": .object(["code": .string(code)])]))
            exit(EXIT_FAILURE)
        }
    }
    private static func readInput() throws -> Data {
        var result = Data()
        while let bytes = try FileHandle.standardInput.read(upToCount: 16_384), !bytes.isEmpty {
            result.append(bytes)
            guard result.count <= AgentProtocol.maximumBodyBytes else { throw AgentError("body_too_large", "Input is too large.") }
        }
        return result
    }
    static func write(_ response: AgentJSON) throws {
        // Tool responses may include both a JSON string and a structured representation.
        var data = try response.encoded(maximumBytes: 4 * AgentProtocol.maximumResponseBytes)
        data.append(10)
        try FileHandle.standardOutput.write(contentsOf: data)
    }
}
