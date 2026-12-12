import Foundation
import DropSpaceCore

public struct AgentBinding: Sendable, Codable, Identifiable, Equatable {
    public let id: UUID
    public let name: String
    public let createdAt: Date
    public fileprivate(set) var expiresAt: Date?
    public fileprivate(set) var pairedAt: Date?
    public fileprivate(set) var lastUsedAt: Date?
    public var paired: Bool { pairedAt != nil }
}

/// Returned only to the local UI that initiated pairing. Never serialized into settings.
public struct AgentInvitation: Sendable, Identifiable {
    public let id: UUID
    public let expiresAt: Date
    public let key: String
}

/// Confined to LocalAgentHost. No await between checking a secret, consuming it and
/// durably replacing its digest. The bearer itself is stored by the client in Keychain.
struct AgentAuthorization {
    private struct Grant: Codable {
        var binding: AgentBinding
        var digest: String
    }
    private struct Document: Codable {
        let version: Int
        var grants: [Grant]
    }
    private let files: AgentFiles
    private var grants = [Grant]()
    var bindings: [AgentBinding] { grants.map(\.binding) }
    var nextExpiry: Date? { grants.compactMap(\.binding.expiresAt).min() }
    init(files: AgentFiles) { self.files = files }

    mutating func load(now: Date = Date()) throws {
        guard FileManager.default.fileExists(atPath: files.root.path) else { return }
        let revoked = try files.read("revoked.json").map { try JSONDecoder().decode(UUID.self, from: $0) }
        guard let bytes = try files.read("bindings.json") else { return }
        let document = try JSONDecoder().decode(Document.self, from: bytes)
        var ids = Set<UUID>()
        guard document.version == 1, document.grants.count <= 32, document.grants.allSatisfy({ grant in
            let b = grant.binding
            guard ids.insert(b.id).inserted, Self.validName(b.name),
                  grant.digest.utf8.count == 64, grant.digest.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }) else { return false }
            if b.paired { return b.expiresAt == nil }
            guard let expiry = b.expiresAt, b.lastUsedAt == nil else { return false }
            return expiry > b.createdAt && expiry <= b.createdAt.addingTimeInterval(1800)
        }) else { throw AgentError.unavailable("Invalid local authorization data.") }
        grants = document.grants.filter { $0.binding.id != revoked && ($0.binding.expiresAt ?? .distantFuture) > now }
        if grants.count != document.grants.count || revoked != nil { try persist() }
    }
    mutating func invite(name: String, now: Date = Date()) throws -> AgentInvitation {
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard Self.validName(trimmed) else { throw AgentError.invalid("Invalid agent name.") }
        try expire(now: now)
        guard grants.count < 32 else { throw AgentError.invalid("All 32 bindings are in use.") }
        let key = Self.secret(), id = UUID(), expires = now.addingTimeInterval(1800)
        let binding = AgentBinding(id: id, name: trimmed, createdAt: now, expiresAt: expires)
        try files.prepare()
        grants.append(Grant(binding: binding, digest: Self.digest(key)))
        try persist()
        return AgentInvitation(id: id, expiresAt: expires, key: key)
    }
    mutating func pair(_ id: UUID, key: String, now: Date = Date()) throws -> String? {
        guard AgentProtocol.isSecret(key), let index = matching(id, key), let expiry = grants[index].binding.expiresAt,
              expiry > now else { return nil }
        let bearer = "ds1." + id.uuidString.replacingOccurrences(of: "-", with: "").lowercased() + "." + Self.secret()
        grants[index].digest = Self.digest(bearer)
        grants[index].binding.expiresAt = nil
        grants[index].binding.pairedAt = now
        try persist()
        return bearer
    }
    mutating func authorize(_ token: String, now: Date = Date()) throws -> AgentBinding? {
        guard let id = AgentProtocol.bindingID(token: token),
              let index = matching(id, token), grants[index].binding.paired else { return nil }
        if now.timeIntervalSince(grants[index].binding.lastUsedAt ?? .distantPast) >= 60 {
            grants[index].binding.lastUsedAt = now
            try persist()
        }
        return grants[index].binding
    }
    mutating func expire(now: Date = Date()) throws {
        let previous = grants.count
        grants.removeAll { ($0.binding.expiresAt ?? .distantFuture) <= now }
        if grants.count != previous { try persist() }
    }
    mutating func revoke(_ id: UUID) throws {
        guard let index = grants.firstIndex(where: { $0.binding.id == id }) else { return }
        grants.remove(at: index)
        // Only one revoke can be in progress. A failed write faults this instance until
        // restart. If replacement fails after this journal, load filters out the old ID.
        try files.write(JSONEncoder().encode(id), to: "revoked.json")
        try persist()
    }
    private func persist() throws {
        try files.write(JSONEncoder().encode(Document(version: 1, grants: grants)), to: "bindings.json")
        try files.remove("revoked.json")
    }
    private func matching(_ id: UUID, _ secret: String) -> Int? {
        let index = grants.firstIndex { $0.binding.id == id }
        let expected = index.map { grants[$0].digest } ?? String(repeating: "0", count: 64)
        let actual = Self.digest(secret)
        let mismatch = zip(expected.utf8, actual.utf8).reduce(UInt8.zero) { $0 | ($1.0 ^ $1.1) }
        return mismatch == 0 ? index : nil
    }
    private static func validName(_ name: String) -> Bool {
        (1...80).contains(name.utf16.count) && !name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty &&
            name.rangeOfCharacter(from: .controlCharacters) == nil
    }
    private static func secret() -> String {
        var generator = SystemRandomNumberGenerator()
        return Data((0..<32).map { _ in UInt8.random(in: .min ... .max, using: &generator) }).base64EncodedString()
            .replacingOccurrences(of: "=", with: "").replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_")
    }
    private static func digest(_ value: String) -> String { Digests.sha256(Data(value.utf8)) }
}
