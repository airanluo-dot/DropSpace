import Foundation
import ImageIO
import DropSpaceCore

/// A reference displays a bounded preview. Reads and image decoding never run
/// on the UI thread, and a failed/removed file cannot retain an old preview.
actor ReferencePreview {
    enum Body: Sendable {
        case text(String, code: Bool, truncated: Bool)
        case image(CGImage, naturalSize: CGSize)
    }
    struct Stamp: Equatable, Sendable {
        let url: URL
        let bytes: Int
        let modified: Date?
    }
    static let textBytes = 2 * 1024 * 1024

    func stamp(_ url: URL) throws -> Stamp {
        let values = try url.resourceValues(forKeys: [.fileSizeKey, .contentModificationDateKey, .isRegularFileKey])
        guard values.isRegularFile == true, let bytes = values.fileSize else { throw FileAvailabilityReason.typeChanged }
        return Stamp(url: url, bytes: bytes, modified: values.contentModificationDate)
    }

    func body(_ text: String, code: Bool) -> Body {
        let bytes = text.utf8
        let truncated = bytes.count > Self.textBytes
        return .text(truncated ? Self.prefix(Data(bytes.prefix(Self.textBytes))) : text, code: code, truncated: truncated)
    }

    func read(_ stamp: Stamp, image: Bool) throws -> Body {
        try Task.checkCancellation()
        if image { return try readImage(stamp) }
        let handle = try FileHandle(forReadingFrom: stamp.url)
        defer { try? handle.close() }
        let bytes = try handle.read(upToCount: Self.textBytes) ?? Data()
        try Task.checkCancellation()
        let text: String
        if bytes.starts(with: [0xff, 0xfe]) || bytes.starts(with: [0xfe, 0xff]) {
            guard let value = String(data: bytes, encoding: .utf16) else { throw FileAvailabilityReason.typeChanged }
            text = value
        } else {
            guard !bytes.contains(0) else { throw FileAvailabilityReason.typeChanged }
            text = Self.prefix(bytes.starts(with: [0xef, 0xbb, 0xbf]) ? bytes.dropFirst(3) : bytes)
        }
        let plain = ["txt", "md", "markdown", "log", "csv", "tsv"].contains(stamp.url.pathExtension.lowercased())
        return .text(text, code: !plain, truncated: stamp.bytes > bytes.count)
    }

    private static func prefix(_ data: Data) -> String {
        // Do not display a replacement glyph for a split UTF-8 scalar.
        for n in 0...min(3, data.count) {
            if let value = String(data: data.dropLast(n), encoding: .utf8) { return value }
        }
        return String(decoding: data, as: UTF8.self)
    }

    private func readImage(_ stamp: Stamp) throws -> Body {
        guard stamp.bytes <= ImageRules.maximumEncodedBytes,
              let source = CGImageSourceCreateWithURL(stamp.url as CFURL, nil),
              let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = properties[kCGImagePropertyPixelWidth] as? Int,
              let height = properties[kCGImagePropertyPixelHeight] as? Int,
              width > 0, height > 0, width <= 100_000_000 / height else { throw FileAvailabilityReason.typeChanged }
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: min(4096, max(width, height)),
            kCGImageSourceShouldCacheImmediately: true
        ]
        guard let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary) else {
            throw FileAvailabilityReason.typeChanged
        }
        let rotated = (5...8).contains(properties[kCGImagePropertyOrientation] as? Int ?? 1)
        return .image(image, naturalSize: CGSize(width: rotated ? height : width, height: rotated ? width : height))
    }
}
