import Foundation

public struct MacRelease: Decodable, Sendable, Identifiable {
    public let tag: String
    public let date: String?
    private let english: [String]
    private let simplified: [String]
    private let traditional: [String]
    private enum CodingKeys: String, CodingKey {
        case tag, date, english = "en", simplified = "zh-CN", traditional = "zh-TW"
    }
    public var id: String { tag }
    public var preview: Bool { tag.contains("-preview.") }
    public var beta: Bool { tag.contains("-beta.") }
    public var displayVersion: String {
        tag.replacingOccurrences(of: "macos-", with: "").replacingOccurrences(of: "-beta.", with: " Beta ")
            .replacingOccurrences(of: "-preview.", with: " Preview ")
    }
    public func notes(_ language: String) -> [String] {
        switch language { case "zh-CN": simplified; case "zh-TW": traditional; default: english }
    }
    public func published(_ language: String) -> String? {
        guard let parts = date?.split(separator: "-").compactMap({ Int($0) }), parts.count == 3 else { return nil }
        // A release day is a calendar date. Construct it locally to avoid
        // shifting a UTC midnight into yesterday in the western hemisphere.
        let calendar = Calendar(identifier: .gregorian)
        guard let day = calendar.date(from: DateComponents(year: parts[0], month: parts[1], day: parts[2], hour: 12)) else { return nil }
        return day.formatted(.dateTime.locale(Locale(identifier: language)).year().month(.wide).day())
    }
}

public enum MacReleaseHistory {
    private static func load<T: Decodable>(_ file: String) -> [T] {
        guard let url = Bundle.module.url(forResource: file, withExtension: "json", subdirectory: "Resources"),
              let data = try? Data(contentsOf: url) else { return [] }
        return (try? JSONDecoder().decode([T].self, from: data)) ?? []
    }
    private static let releases: [MacRelease] = load("release-history")
    private static let gradients: [[String]] = load("text-gradients")
    public static func entries(channel: UpdateChannel) -> [MacRelease] {
        releases.filter { $0.tag.hasPrefix("macos-v") && (channel == .beta || !$0.beta && !$0.preview) }
    }
    public static func gradient(_ key: String) -> [UInt32] {
        guard !gradients.isEmpty else { return [] }
        let index = key.utf8.reduce(UInt32(2166136261)) { ($0 ^ UInt32($1)) &* 16777619 }
        return gradients[Int(index) % gradients.count].compactMap { UInt32($0.dropFirst(), radix: 16) }
    }
}
