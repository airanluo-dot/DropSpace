import Foundation

/// Native equivalents of Windows ContentClassifier and SearchNormalizer.
public enum ContentRules {
    public static func normalizedBody(_ value: String) throws -> String {
        let value = value.replacingOccurrences(of:"\r\n",with:"\n")
        guard !value.trimmingCharacters(in:.whitespacesAndNewlines).isEmpty else { throw DropSpaceError.invalid("Clipboard text cannot be empty") }; return value
    }
    public static func classify(_ value: String) -> ItemKind {
        if actionableURL(value) != nil { return .url }
        let value = value.trimmingCharacters(in:.whitespacesAndNewlines)
        let component = #"(?:25[0-5]|2[0-4]\d|1?\d?\d)"#
        if value.range(of:#"^#(?:[0-9A-Fa-f]{3}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$"#,options:.regularExpression) != nil || value.range(of:"^rgba?\\(\\s*"+component+"\\s*,\\s*"+component+"\\s*,\\s*"+component+#"(?:\s*,\s*(?:0|1|0?\.\d+))?\s*\)$"#,options:[.regularExpression,.caseInsensitive]) != nil { return .color }
        if (value.hasPrefix("{") && value.hasSuffix("}") || value.hasPrefix("[") && value.hasSuffix("]")),let data = value.data(using:.utf8),(try? JSONSerialization.jsonObject(with:data)) != nil { return .code }
        var signals = 0
        for token in ["=>", "{", "}", ";", "public ", "private ", "class ", "const ", "function ", "import ", "SELECT "] where value.contains(token) {
            signals += 1
            if signals == 2 { return .code }
        }
        if value.contains("\n"), value.range(of: #"(?m)^(?: {2,}|\t)\S"#, options: .regularExpression) != nil { return .code }
        return .text
    }
    public static func actionableURL(_ value: String) -> URL? {
        let value = value.trimmingCharacters(in: .whitespacesAndNewlines)
        guard value.prefix(4).lowercased() == "http", !value.contains(where: { $0.isWhitespace }),
              let url = URL(string: value), ["http", "https"].contains(url.scheme?.lowercased() ?? ""),
              let host = url.host, !host.isEmpty else { return nil }
        return url
    }
    public static func title(_ normalized: String) -> String {
        if let host = actionableURL(normalized)?.host { return utf16Prefix(host,maximum:160) }
        let end = normalized.utf8.firstIndex(of: 10) ?? normalized.endIndex
        let line = normalized.unicodeScalars[..<end].drop(while: { $0.properties.isWhitespace })
        guard let last = line.lastIndex(where: { !$0.properties.isWhitespace }) else { return "Text" }
        let first = String(line[...last].prefix(161))
        if first.utf16.count <= 160 { return first }
        return utf16Prefix(first,maximum:159) + "…"
    }
    public static func preview(_ text: String, isURL: Bool = false) -> String {
        // Link fragments can be encrypted share keys. Keep the original for
        // explicit actions; never place credentials or a fragment in a card.
        let body: String
        if isURL {
            guard let url = actionableURL(text), var components = URLComponents(url: url, resolvingAgainstBaseURL: false) else { return "" }
            components.user = nil; components.password = nil; components.fragment = nil
            body = components.string ?? url.host ?? ""
        } else { body = text }
        let trimmed = body.unicodeScalars.drop(while: { $0.properties.isWhitespace })
        let prefix = String(trimmed.prefix(221)).replacingOccurrences(of: "\r", with: " ").replacingOccurrences(of: "\n", with: " ")
        return prefix.utf16.count <= 220
            ? prefix.trimmingCharacters(in: .whitespacesAndNewlines)
            : utf16Prefix(prefix, maximum: 219) + "…"
    }

    public static func normalizeSearch(_ value: String) -> String {
        let scalars = value.decomposedStringWithCompatibilityMapping.unicodeScalars
        var result = String.UnicodeScalarView(), pendingSpace = false
        result.reserveCapacity(min(65_536, value.utf8.count))
        for rune in scalars {
            // Directory components and suffixes are mostly ASCII even in a
            // multilingual title. Normalize them without Unicode property lookups.
            if rune.isASCII {
                let byte = UInt8(rune.value)
                if byte == 32 || (9...13).contains(byte) { pendingSpace = !result.isEmpty; continue }
                if pendingSpace { result.append(" "); pendingSpace = false }
                result.append((65...90).contains(byte) ? Unicode.Scalar(byte + 32) : rune)
            } else {
                if rune.properties.generalCategory == .nonspacingMark || rune.properties.generalCategory == .spacingMark { continue }
                if CharacterSet.whitespacesAndNewlines.contains(rune) { pendingSpace = !result.isEmpty; continue }
                if pendingSpace { result.append(" "); pendingSpace = false }
                if rune.properties.isUppercase { result.append(contentsOf: String(rune).lowercased().unicodeScalars) }
                else { result.append(rune) }
            }
        }
        return String(result).precomposedStringWithCanonicalMapping
    }
    public static func searchText(title: String, body: String?) -> String {
        let maximum = 65_536
        let source = body ?? ""
        // Cut only at a normalization boundary. Leading whitespace, combining
        // marks and decomposed Hangul must not shorten or corrupt the index.
        if source.utf8.count > maximum {
            let scalars = source.unicodeScalars
            var end = scalars.index(scalars.startIndex, offsetBy: maximum + maximum / 8, limitedBy: scalars.endIndex) ?? scalars.endIndex
            while end < scalars.endIndex {
                let scalar = scalars[end]
                if scalar.isASCII || scalar.properties.isWhitespace || (0x4e00...0x9fff).contains(scalar.value) {
                    let prefix = normalizeSearch(title + " " + String(scalars[..<end]))
                    if prefix.utf16.count >= maximum { return utf16Prefix(prefix, maximum: maximum) }
                    break
                }
                end = scalars.index(after: end)
            }
        }
        return utf16Prefix(normalizeSearch(title + " " + source), maximum: maximum)
    }
    private static func utf16Prefix(_ value: String,maximum: Int) -> String {
        if value.utf8.count <= maximum { return value }
        var result = String.UnicodeScalarView(),length = 0
        for scalar in value.unicodeScalars { let size = scalar.value > 0xffff ? 2 : 1; if length + size > maximum { break }; result.append(scalar); length += size }
        return String(result)
    }
}
