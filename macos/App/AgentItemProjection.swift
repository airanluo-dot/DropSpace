import Foundation
import DropSpaceCore
import DropSpaceInfrastructure

// Agent responses follow the Windows wire contract. In particular a macOS
// relocation bookmark is private app state, never part of a file descriptor.
extension ItemStore {
    func agentQuery(_ args: AgentArguments) throws -> AgentJSON {
        func filter<T: CaseIterable>(_ name: String) throws -> T? {
            guard let key = try args.optionalString(name, max: 32) else { return nil }
            guard let result = T.allCases.first(where: { String(describing: $0).caseInsensitiveCompare(key) == .orderedSame }) else {
                throw AgentError.invalid("Unknown " + name + " filter.")
            }
            return result
        }
        var query = ItemQuery(pinnedOnly: args.bool("pinnedOnly"), text: try args.optionalString("search", max: 4096) ?? "")
        query.source = try filter("source")
        query.status = try filter("status")
        query.kind = try filter("kind")
        query.limit = try args.int("limit", default: 100, range: 1...250)
        let offset = try args.int("offset", default: 0, range: 0...100_000)
        let page = try cards(query, skipping: offset)
        let records = try page.items.map { item -> AgentJSON in
            try Task.checkCancellation()
            var fields = try item.agentFields()
            if item.kind == .url {
                fields["textSummary"] = .string(item.previewText)
            } else if item.text != nil {
                let prefix = try inlineSegment(item, offset: 0, count: 500)
                fields["textSummary"] = .string(prefix.text)
            } else { fields["textSummary"] = .null }
            return .object(fields)
        }
        return .array(records)
    }

    func agentItem(_ id: UUID) throws -> AgentJSON {
        guard let item = try card(id) else { throw AgentError("not_found", "The content record does not exist.") }
        var fields = try item.agentFields()
        fields["fingerprint"] = item.fingerprint.map(AgentJSON.string) ?? .null
        fields["searchText"] = try indexedSearchText(id).map(AgentJSON.string) ?? .null
        fields["text"] = .null; fields["url"] = .null
        if item.text != nil {
            let segment = try inlineSegment(item, offset: 0, count: 65_536)
            let value = segment.text
            let subtype: String = switch item.kind {
            case .code: "Code"
            case .url: "Url"
            case .color: "Color"
            default: "Plain"
            }
            fields["text"] = .object(["inlineText": .string(value), "characterCount": .int(segment.total),
                                     "detectedSubtype": .string(subtype), "languageHint": .null])
            if item.kind == .url, segment.eof, let url = ContentRules.actionableURL(value) {
                fields["url"] = .object(["normalizedUrl": .string(url.absoluteString), "displayUrl": .string(item.previewText),
                                         "host": .string(url.host ?? ""), "scheme": .string(url.scheme ?? "")])
            }
        }
        if let image = item.image {
            let ext = item.payloadPath.map { URL(fileURLWithPath: $0).pathExtension.lowercased() } ?? ""
            let mime = ["jpg":"jpeg", "tif":"tiff"][ext] ?? ext
            fields["image"] = .object(["pixelWidth": .int(image.width), "pixelHeight": .int(image.height),
                                       "encodedBytes": .int(image.bytes), "mimeType": .string("image/" + mime)])
        } else { fields["image"] = .null }
        if let batch = item.batchID {
            fields["batch"] = .object(["id": .uuid(batch), "index": .int(item.batchIndex ?? 0),
                                       "count": .int(item.batchCount ?? 1), "acquisition": item.batchAcquisition.map(AgentJSON.string) ?? .null])
        }
        return .object(fields)
    }

    func agentInlinePage(_ item: DropItem, _ args: AgentArguments, asBytes: Bool) throws -> AgentJSON {
        let offset = try args.int("offset", default: 0, range: 0...Int(Int32.max))
        let count = try args.int("count", default: 65_536, range: 1...(asBytes ? 524_288 : 65_536))
        let part = try inlineSegment(item, offset: offset, count: count, asBytes: asBytes)
        var fields: [String: AgentJSON] = ["id": .uuid(item.id), "revision": .int(item.revision),
                                            "offset": .int(offset), "eof": .bool(part.eof)]
        if asBytes {
            fields["totalBytes"] = .int(part.total)
            fields["dataBase64"] = .string(part.bytes.base64EncodedString())
        } else {
            fields["totalCharacters"] = .int(part.total)
            fields["text"] = .string(part.text)
        }
        return .object(fields)
    }
}

private extension DropItem {
    func agentFields() throws -> [String: AgentJSON] {
        func stamp(_ value: Date?) throws -> AgentJSON {
            guard let value else { return .null }
            return try .value(value)
        }
        var fields: [String: AgentJSON] = [
            "id": .uuid(id), "title": .string(title), "isPinned": .bool(isPinned), "revision": .int(revision),
            "source": .string(String(describing: source).capitalized), "kind": .string(String(describing: kind).capitalized),
            "status": .string(String(describing: status).capitalized),
            "createdAtUtc": try stamp(createdAt), "lastUsedAtUtc": try stamp(lastUsedAt)
        ]
        if let file {
            let suffix = URL(fileURLWithPath: file.path).pathExtension
            var metadata: [String: AgentJSON] = [
                "originalPath": .string(file.path), "normalizedPath": .string(file.pathKey),
                "entryKind": .string(kind == .folder ? "Folder" : "File"),
                "extension": suffix.isEmpty ? .null : .string("." + suffix),
                "knownModifiedAtUtc": try stamp(file.modifiedAt), "lastCheckedAtUtc": try stamp(file.lastCheckedAt)
            ]
            metadata["knownSize"] = file.size.map { .int($0) } ?? .null
            metadata["availabilityReason"] = file.availabilityReason.map { .string($0.rawValue) } ?? .null
            fields["file"] = .object(metadata)
        } else { fields["file"] = .null }
        if let recent { fields["recent"] = try .value(recent) }
        else { fields["recent"] = .null }
        return fields
    }
}
