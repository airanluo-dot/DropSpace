import Foundation

public struct ImageDetails: Codable, Equatable, Sendable {
    public let width: Int64
    public let height: Int64
    public let bytes: Int64
    public init(width: Int64, height: Int64, bytes: Int64) {
        self.width = width
        self.height = height
        self.bytes = bytes
    }
}

public struct ItemCursor: Sendable, Equatable {
    public let rank: Int
    public let timestamp: Double
    public let id: UUID
    public init(rank: Int, timestamp: Double, id: UUID) {
        self.rank = rank
        self.timestamp = timestamp
        self.id = id
    }
}

public struct ItemPage: Sendable {
    public let items: [DropItem]
    public let nextCursor: ItemCursor?
    public let fullyPinnedBatches: Set<UUID>
    public init(items: [DropItem], nextCursor: ItemCursor?, fullyPinnedBatches: Set<UUID> = []) {
        self.items = items
        self.nextCursor = nextCursor
        self.fullyPinnedBatches = fullyPinnedBatches
    }
}

public struct ClipboardClearRequest: Sendable, Identifiable {
    public let id = UUID()
    public let range: ClipboardClearRange
    public let ids: [UUID]
    public var count: Int { ids.count }
    public var rangeResource: String {
        switch range {
        case .lastHour: "ClearRangeLastHour"
        case .today: "ClearRangeToday"
        case .all: "ClearRangeAll"
        }
    }
    public init(range: ClipboardClearRange, ids: [UUID]) {
        self.range = range
        self.ids = ids
    }
}

extension DropItem {
    public var sourceResource: String {
        if let recent, recent.isOutput { return recent.isPartial ? "ItemSourcePartialOutput" : "ItemSourceOutput" }
        switch source {
        case .space: return "ItemSourceSpace"
        case .clipboard: return "ItemSourceClipboard"
        case .recent: return "ItemSourceRecent"
        }
    }
    public var statusResource: String? {
        switch status {
        case .available: source == .recent ? "ItemStatusCurrent" : nil
        case .missing: "ItemStatusMissing"
        case .unavailable: "ItemStatusUnavailable"
        case .processing: recent == nil && source != .recent ? "ItemStatusProcessing" : "ItemStatusWaiting"
        case .error: "ItemStatusError"
        }
    }

    public var canOpen: Bool { status == .available && (file != nil || kind == .url) }
    public var canCopy: Bool { status == .available && kind != .unknown }
    public var canLocate: Bool { file != nil && payloadPath == nil && (status == .missing || status == .unavailable) }
    public var canReference: Bool {
        if [.text, .code, .color, .image].contains(kind) { return true }
        guard kind == .file, let file else { return false }
        return QuickActionRules.isImage(self) || Self.textExtensions.contains(URL(fileURLWithPath: file.path).pathExtension.lowercased())
    }
    private static let textExtensions: Set<String> = [
        "txt", "log", "csv", "tsv", "xml", "yaml", "yml", "ini", "cfg", "conf", "env", "cs",
        "cpp", "c", "h", "hpp", "js", "mjs", "ts", "tsx", "jsx", "java", "kt", "swift", "rs",
        "go", "py", "rb", "php", "sh", "ps1", "sql", "html", "css", "json", "md", "markdown",
        "tex", "toml", "m", "mm", "zsh", "bash"
    ]

    public var previewText: String { previewText(in: .autoupdatingCurrent) }

    public func previewText(in locale: Locale) -> String {
        if let file { return file.path }
        if let image {
            let size = image.bytes.formatted(.byteCount(style: .file).locale(locale))
            return "\(image.width) × \(image.height) · \(size)"
        }
        guard let text else { return "" }
        if deferredTextLength != nil { return text }
        return ContentRules.preview(text, isURL: kind == .url)
    }

    /// The first line is already visible as the card title. Keep the stored
    /// preview intact for actions and views that display it on its own.
    public func cardSubtitle(in locale: Locale = .autoupdatingCurrent) -> String {
        let preview = previewText(in: locale)
        guard preview != title else { return "" }
        guard kind == .text || kind == .code, preview.hasPrefix(title) else { return preview }
        let body = preview.dropFirst(title.count)
        guard body.first?.isWhitespace == true else { return preview }
        return String(body.drop(while: \.isWhitespace))
    }

    /// Cards keep every QR-eligible string intact. Larger bodies are stored once
    /// outside the card so scrolling, pinning and list refresh never copy them.
    public func asCard() -> Self {
        guard deferredTextLength == nil, let text, text.utf8.count > ImageRules.maximumQRBytes else { return self }
        var result = self
        result.text = previewText
        result.deferredTextLength = text.utf16.count
        return result
    }
}

public enum ItemSelection {
    public static func supportsCopy(_ items: [DropItem]) -> Bool {
        guard !items.isEmpty, items.allSatisfy(\.canCopy) else { return false }
        return items.count == 1 || items.allSatisfy { $0.file != nil } || items.allSatisfy { $0.text != nil }
    }
    public static func resolves(_ clicked: DropItem, selected: [DropItem]) -> [DropItem] {
        selected.contains { $0.id == clicked.id } ? selected : [clicked]
    }
}
