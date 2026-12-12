import Foundation
import Darwin
import CoreGraphics
import ImageIO
import UniformTypeIdentifiers
import AVFoundation
import DropSpaceCore

/// The caller supplies a validated URL for a stored item. No read command
/// accepts a filesystem path, and no descriptor escapes its single request.
actor AgentStoredContent {
    static let shared = AgentStoredContent()
    private let reader = ReferencePreview()
    private let changed = AgentError("content_changed", "The source changed. Refresh before reading it again.")

    func bytes(_ item: DropItem, at url: URL, args: AgentArguments) throws -> AgentJSON {
        let offset = try args.int("offset", default: 0, range: 0...Int.max)
        let count = try args.int("count", default: 65_536, range: 1...524_288)
        guard item.kind != .folder else { throw AgentError.invalid("A folder is not a byte stream.") }
        try Task.checkCancellation()
        let fd = Darwin.open(url.path, O_RDONLY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK)
        guard fd >= 0 else { throw AgentError("content_unavailable", "The source is unavailable.") }
        defer { Darwin.close(fd) }
        var before = stat()
        guard fstat(fd, &before) == 0, (before.st_mode & S_IFMT) == S_IFREG,
              flock(fd, LOCK_SH | LOCK_NB) == 0 else { throw AgentError("content_unavailable", "The source is busy or unavailable.") }
        let length = Int(before.st_size)
        let modified = Date(timeIntervalSince1970: Double(before.st_mtimespec.tv_sec) + Double(before.st_mtimespec.tv_nsec) / 1_000_000_000)
        if let expected = item.file?.size, expected != before.st_size { throw changed }
        if let expected = item.file?.modifiedAt, abs(expected.timeIntervalSince(modified)) > 0.000_001 { throw changed }
        guard offset <= length else { throw AgentError.invalid("Offset exceeds content length.") }
        let requested = min(count, length - offset)
        var buffer = Data(count: requested)
        try buffer.withUnsafeMutableBytes { target in
            guard let base = target.baseAddress else { return }
            var received = 0
            while received < requested {
                try Task.checkCancellation()
                let amount = pread(fd, base.advanced(by: received), requested - received, off_t(offset + received))
                if amount < 0 && errno == EINTR { continue }
                guard amount > 0 else { throw changed }
                received += amount
            }
        }
        var after = stat(), current = stat()
        guard fstat(fd, &after) == 0, lstat(url.path, &current) == 0,
              current.st_dev == before.st_dev, current.st_ino == before.st_ino, after.st_size == before.st_size,
              after.st_mtimespec.tv_sec == before.st_mtimespec.tv_sec,
              after.st_mtimespec.tv_nsec == before.st_mtimespec.tv_nsec else { throw changed }
        return .object(["id": .uuid(item.id), "revision": .int(item.revision), "offset": .int(offset),
                        "totalBytes": .int(length), "dataBase64": .string(buffer.base64EncodedString()),
                        "modifiedAtUtc": try .value(modified), "eof": .bool(offset + requested == length)])
    }

    func preview(_ item: DropItem, at url: URL?, args: AgentArguments) async throws -> AgentJSON {
        let width = try args.int("width", default: 512, range: 64...2048)
        let page = try args.int("page", default: 1, range: 1...10_000)
        let includeBytes = args.bool("includeBytes")
        var fields: [String: AgentJSON] = ["itemId": .uuid(item.id), "title": .string(item.title),
                                           "bytes": .null, "text": .null, "hasBytes": .bool(false),
                                           "metadata": .object([:])]
        let kind: String
        if let text = item.text {
            let content = await reader.body(text, code: item.kind == .code)
            if case .text(let body, _, _) = content { fields["text"] = .string(body) }
            kind = item.kind == .url ? "Url" : item.kind == .code ? "Code" : "Text"
            fields["mimeType"] = .string("text/plain")
        } else if let url, item.kind != .folder {
            let ext = url.pathExtension.lowercased()
            let type = UTType(filenameExtension: ext)
            if let mime = type?.preferredMIMEType { fields["mimeType"] = .string(mime) }
            if QuickActionRules.isImage(item) || type?.conforms(to: .image) == true {
                kind = "Image"
                guard let source = CGImageSourceCreateWithURL(url as CFURL, nil),
                      let attributes = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
                      let w = attributes[kCGImagePropertyPixelWidth] as? Int, let h = attributes[kCGImagePropertyPixelHeight] as? Int,
                      w > 0, h > 0, w <= 100_000_000 / h else { throw AgentError.unavailable("Invalid image preview.") }
                fields["pixelWidth"] = .int(w); fields["pixelHeight"] = .int(h)
                if includeBytes {
                    let options: [CFString: Any] = [kCGImageSourceCreateThumbnailFromImageAlways: true,
                                                    kCGImageSourceCreateThumbnailWithTransform: true,
                                                    kCGImageSourceThumbnailMaxPixelSize: width]
                    guard let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary) else {
                        throw AgentError.unavailable("Image preview unavailable.")
                    }
                    try attach(image, to: &fields)
                }
            } else if type?.conforms(to: .pdf) == true {
                kind = "Pdf"
                guard let document = CGPDFDocument(url as CFURL), let selected = document.page(at: page) else {
                    throw AgentError.invalid("PDF page unavailable.")
                }
                fields["pageCount"] = .int(document.numberOfPages)
                if includeBytes {
                    let bitmap = try pdfImage(selected, width: width)
                    try attach(bitmap, to: &fields)
                }
            } else if item.canReference || type?.conforms(to: .text) == true {
                let data = try await reader.read(reader.stamp(url), image: false)
                guard case .text(let body, let code, _) = data else { throw AgentError.unavailable("Text preview unavailable.") }
                fields["text"] = .string(body)
                kind = ext == "json" ? "Json" : ["md", "markdown"].contains(ext) ? "Markdown" : code ? "Code" : "Text"
            } else if type?.conforms(to: .audiovisualContent) == true {
                kind = type?.conforms(to: .audio) == true ? "Audio" : "Video"
                if let duration = try? await AVURLAsset(url: url).load(.duration), duration.seconds.isFinite {
                    fields["duration"] = .double(duration.seconds)
                }
            } else { kind = "Unknown" }
        } else { kind = "Unknown" }
        fields["kind"] = .string(kind)
        try Task.checkCancellation()
        return .object(fields)
    }

    private func pdfImage(_ page: CGPDFPage, width: Int) throws -> CGImage {
        let box = page.getBoxRect(.cropBox)
        guard box.width > 0, box.height > 0, box.width.isFinite, box.height.isFinite else {
            throw AgentError.invalid("Invalid PDF page dimensions.")
        }
        let scale = CGFloat(width) / max(box.width, box.height)
        let w = Int(max(1, (box.width * scale).rounded())), h = Int(max(1, (box.height * scale).rounded()))
        guard let context = CGContext(data: nil, width: w, height: h, bitsPerComponent: 8, bytesPerRow: 0,
                                      space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else {
            throw AgentError.unavailable("PDF rendering unavailable.")
        }
        let rect = CGRect(x: 0, y: 0, width: w, height: h)
        context.setFillColor(CGColor(gray: 1, alpha: 1)); context.fill(rect)
        context.concatenate(page.getDrawingTransform(.cropBox, rect: rect, rotate: 0, preserveAspectRatio: true))
        context.drawPDFPage(page)
        guard let result = context.makeImage() else { throw AgentError.unavailable("PDF rendering failed.") }
        return result
    }

    private func attach(_ image: CGImage, to fields: inout [String: AgentJSON]) throws {
        for type in [UTType.png, .jpeg] {
            let data = NSMutableData()
            guard let writer = CGImageDestinationCreateWithData(data, type.identifier as CFString, 1, nil) else { continue }
            CGImageDestinationAddImage(writer, image, [kCGImageDestinationLossyCompressionQuality: 0.78] as CFDictionary)
            if CGImageDestinationFinalize(writer), data.length <= 2_800_000 {
                fields["bytes"] = .string(data.base64EncodedString(options: []))
                fields["mimeType"] = .string(type.preferredMIMEType ?? "application/octet-stream")
                fields["hasBytes"] = .bool(true)
                return
            }
        }
        throw AgentError.unavailable("Use a smaller preview width.")
    }
}
