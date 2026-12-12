import Foundation

/// Use the application's bounded, duplicate-preserving JSON codec at the local API boundary.
public typealias AgentJSON = ModuleJSON

public struct AgentError: LocalizedError, Sendable {
    public let code: String
    public let message: String
    public var errorDescription: String? { message }
    public init(_ code: String, _ message: String) { self.code = code; self.message = message }
    public static let unknown = Self("unknown_command", "Unknown command.")
    public static func invalid(_ reason: String) -> Self { .init("invalid_arguments", reason) }
    public static func unavailable(_ reason: String) -> Self { .init("action_unavailable", reason) }
}

public extension ModuleJSON {
    static var done: Self { .object(["status": .string("completed")]) }
    static var requested: Self { .object(["status": .string("requested")]) }
    static var cancelled: Self { .object(["status": .string("cancelled")]) }
    static func object(_ fields: [String: Self]) -> Self {
        .object(fields.map { ModuleJSONMember($0.key, $0.value) }.sorted { $0.name < $1.name })
    }
    static func bool(_ value: Bool) -> Self { .boolean(value) }
    static func int<T: BinaryInteger>(_ value: T) -> Self { .number(String(value)) }
    static func double(_ value: Double) -> Self { value.isFinite ? .number(String(value)) : .null }
    static func uuid(_ value: UUID) -> Self { .string(value.uuidString.lowercased()) }
    /// Pass only public data projections here. Session credentials never enter a response.
    static func value<T: Encodable>(_ value: T) throws -> Self {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        return try decode(encoder.encode(value), maximumBytes: AgentProtocol.maximumResponseBytes)
    }
    func fields() throws -> [String: Self] {
        guard case .object(let members) = self else { throw AgentError.invalid("Expected an object.") }
        var result = [String: Self]()
        for pair in members {
            guard result.updateValue(pair.value, forKey: pair.name) == nil else {
                throw AgentError.invalid("Duplicate properties are not accepted.")
            }
        }
        return result
    }
}

public struct AgentArguments: Sendable {
    private let values: [String: AgentJSON]
    public init(_ values: [String: AgentJSON]) { self.values = values }
    public subscript(_ key: String) -> AgentJSON? { values[key] }
    public func string(_ key: String, max: Int = 32_768) throws -> String {
        guard let value = values[key]?.string, value.utf16.count <= max else {
            throw AgentError.invalid("Missing or oversized string: " + key)
        }
        return value
    }
    public func optionalString(_ key: String, max: Int = 32_768) throws -> String? {
        try values[key] == nil ? nil : string(key, max: max)
    }
    public func id(_ key: String = "id") throws -> UUID {
        guard let value = try UUID(uuidString: string(key, max: 40)) else { throw AgentError.invalid("Invalid identifier.") }
        return value
    }
    public func bool(_ key: String, default fallback: Bool = false) -> Bool {
        if case .boolean(let value) = values[key] { return value }
        return fallback
    }
    public func int(_ key: String, default fallback: Int? = nil, range: ClosedRange<Int> = Int.min...Int.max) throws -> Int {
        guard let value = values[key]?.integer ?? fallback, range.contains(value) else {
            throw AgentError.invalid("Integer outside its allowed range: " + key)
        }
        return value
    }
    public func double(_ key: String, default fallback: Double? = nil, range: ClosedRange<Double>? = nil) throws -> Double {
        let result: Double?
        if case .number(let raw) = values[key] { result = Double(raw) } else { result = fallback }
        guard let value = result, value.isFinite, range?.contains(value) != false else {
            throw AgentError.invalid("Number outside its allowed range: " + key)
        }
        return value
    }
    public func strings(_ key: String, maxCount: Int = 100, maxLength: Int = 32_768) throws -> [String] {
        guard case .array(let entries) = values[key], (1...maxCount).contains(entries.count) else {
            throw AgentError.invalid("Invalid list length: " + key)
        }
        return try entries.map {
            guard let value = $0.string, value.utf16.count <= maxLength else { throw AgentError.invalid("Invalid list entry.") }
            return value
        }
    }
    public func ids(_ key: String, maxCount: Int = 100) throws -> [UUID] {
        try strings(key, maxCount: maxCount, maxLength: 40).map {
            guard let id = UUID(uuidString: $0) else { throw AgentError.invalid("Invalid identifier.") }
            return id
        }
    }
}

public enum AgentProtocol {
    public static let version = 1
    public static let maximumBodyBytes = 1_048_576
    public static let maximumResponseBytes = 4_194_304
    public static let maximumHeaderBytes = 16_384

    public static func decode(_ data: Data) throws -> AgentJSON {
        let value = try AgentJSON.decode(data, maximumBytes: maximumBodyBytes)
        func validate(_ node: AgentJSON, level: Int) throws {
            guard level <= 32 else { throw AgentError.invalid("Request nesting limit exceeded.") }
            switch node {
            case .object(let pairs):
                var keys = Set<String>()
                for pair in pairs {
                    guard keys.insert(pair.name).inserted else { throw AgentError.invalid("Duplicate property.") }
                    try validate(pair.value, level: level + 1)
                }
            case .array(let entries): for item in entries { try validate(item, level: level + 1) }
            default: break
            }
        }
        try validate(value, level: 0)
        return value
    }
}

extension AgentProtocol {
    public static func isSecret(_ value: String) -> Bool {
        value.utf8.count == 43 && value.utf8.allSatisfy {
            (48...57).contains($0) || (65...90).contains($0) || (97...122).contains($0) || $0 == 45 || $0 == 95
        }
    }
    public static func bindingID(token: String) -> UUID? {
        guard token.utf8.count == 80 else { return nil }
        let parts = token.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 3, parts[0] == "ds1", parts[1].utf8.count == 32, isSecret(String(parts[2])) else { return nil }
        let raw = Array(parts[1].utf8)
        var bytes = [UInt8]()
        for (index, value) in raw.enumerated() {
            if index == 8 || index == 12 || index == 16 || index == 20 { bytes.append(45) }
            bytes.append(value)
        }
        return UUID(uuidString: String(decoding: bytes, as: UTF8.self))
    }
}

extension AgentProtocol {
    public static func helperOptions(for id: UUID, endpointFile: URL) -> [String] {
        ["--binding-id", id.uuidString, "--endpoint-file", endpointFile.standardizedFileURL.path]
    }

    /// Shared by the native paired-device row and the command line. Credentials
    /// stay in Keychain and the client resolves the current port at connection time.
    public static func mcpConfiguration(for id: UUID, executable: URL, endpointFile: URL) -> AgentJSON {
        let args = ["mcp"] + helperOptions(for: id, endpointFile: endpointFile)
        let server = AgentJSON.object(["command": .string(executable.path), "args": .array(args.map(AgentJSON.string))])
        return .object(["mcpServers": .object(["dropspace": server])])
    }

    public static var skillURL: URL? {
        Bundle.module.url(forResource: "SKILL", withExtension: "md", subdirectory: "Resources/Agent/dropspace-agent")
    }
}
