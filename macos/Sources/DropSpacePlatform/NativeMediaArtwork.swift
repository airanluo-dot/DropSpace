import Foundation
import CoreGraphics
import ImageIO
import UniformTypeIdentifiers
import DropSpaceCore

struct NativeMediaArtwork: Sendable {
    let data: Data
    let palette: MediaArtworkPalette?

    /// Decode once off the main actor. The music window keeps up to 1,024 real
    /// source pixels, while smaller thumbnails retain their native resolution.
    static func decode(_ bytes: Data) -> NativeMediaArtwork? {
        guard !bytes.isEmpty, bytes.count <= 4 * 1024 * 1024,
              let source = CGImageSourceCreateWithData(bytes as CFData, [kCGImageSourceShouldCache: false] as CFDictionary),
              let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = (properties[kCGImagePropertyPixelWidth] as? NSNumber)?.doubleValue,
              let height = (properties[kCGImagePropertyPixelHeight] as? NSNumber)?.doubleValue,
              width.isFinite, height.isFinite, width > 0, height > 0, width <= 8192, height <= 8192, width * height <= 16_000_000,
              let thumbnail = CGImageSourceCreateThumbnailAtIndex(source, 0, [
                kCGImageSourceCreateThumbnailFromImageAlways: true,
                kCGImageSourceCreateThumbnailWithTransform: true,
                kCGImageSourceThumbnailMaxPixelSize: min(1024, Int(max(width, height))),
                kCGImageSourceShouldCacheImmediately: true] as CFDictionary) else { return nil }
        let output = NSMutableData()
        guard let destination = CGImageDestinationCreateWithData(output, UTType.png.identifier as CFString, 1, nil) else { return nil }
        CGImageDestinationAddImage(destination, thumbnail, nil)
        guard CGImageDestinationFinalize(destination) else { return nil }
        return .init(data: output as Data, palette: sample(thumbnail))
    }

    private static func sample(_ image: CGImage) -> MediaArtworkPalette? {
        let side = 32
        var pixels = [UInt8](repeating: 0, count: side * side * 4)
        let rendered = pixels.withUnsafeMutableBytes { storage -> Bool in
            guard let space = CGColorSpace(name: CGColorSpace.sRGB),
                  let context = CGContext(data: storage.baseAddress, width: side, height: side, bitsPerComponent: 8,
                    bytesPerRow: side * 4, space: space, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue |
                        CGBitmapInfo.byteOrder32Big.rawValue) else { return false }
            context.interpolationQuality = .medium
            context.draw(image, in: CGRect(x: 0, y: 0, width: side, height: side))
            return true
        }
        return rendered ? MediaArtworkPalette(premultipliedRGBA: pixels, side: side) : nil
    }
}

#if DEBUG && DROPSPACE_WINDOW_REVIEW
extension NativeMediaArtwork {
    /// Original sunset illustration. It exercises the same decoder and color
    /// sampler as an album cover, without any file or network dependencies.
    static func reviewCover() -> NativeMediaArtwork? {
        guard let space = CGColorSpace(name: CGColorSpace.sRGB),
              let canvas = CGContext(data: nil, width: 768, height: 768, bitsPerComponent: 8, bytesPerRow: 0,
                  space: space, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        let sky = [CGColor(red: 1.0, green: 0.44, blue: 0.23, alpha: 1),
                   CGColor(red: 0.99, green: 0.33, blue: 0.42, alpha: 1),
                   CGColor(red: 0.42, green: 0.22, blue: 0.55, alpha: 1),
                   CGColor(red: 0.15, green: 0.17, blue: 0.38, alpha: 1)]
        guard let sunset = CGGradient(colorsSpace: space, colors: sky as CFArray, locations: [0, 0.28, 0.68, 1]) else { return nil }
        canvas.drawLinearGradient(sunset, start: CGPoint(x: 384, y: 302), end: CGPoint(x: 384, y: 768),
            options: [.drawsBeforeStartLocation])
        canvas.setFillColor(red: 1, green: 0.89, blue: 0.63, alpha: 1)
        canvas.fillEllipse(in: CGRect(x: 254, y: 247, width: 260, height: 260))
        for row in 0..<11 {
            let level = CGFloat(row) / 10
            canvas.setFillColor(red: 0.21 - level * 0.17, green: 0.57 - level * 0.44, blue: 0.66 - level * 0.42, alpha: 1)
            canvas.beginPath()
            canvas.move(to: .zero)
            for x in stride(from: 0, through: 768, by: 3) {
                let a = CGFloat(x) / 768
                let wave = sin(a * 7.4 + level * 21) + sin(a * 11.1 - level * 15) * 0.45
                let y = 310 - level * 270 + wave * (2 + level * 32)
                canvas.addLine(to: CGPoint(x: CGFloat(x), y: y))
            }
            canvas.addLine(to: CGPoint(x: 768, y: 0))
            canvas.closePath()
            canvas.fillPath()
        }
        canvas.setLineCap(.round)
        for index in 0..<16 {
            let t = CGFloat(index)
            let x = 384 + sin(t * 4.1) * (16 + t * 2)
            let half = 98 - t * 6
            let y = 302 - t * 8.4
            canvas.setStrokeColor(red: 1, green: 0.81, blue: 0.53, alpha: 0.88 - t * 0.04)
            canvas.setLineWidth(5 - t * 0.16)
            canvas.move(to: CGPoint(x: x - half, y: y))
            canvas.addLine(to: CGPoint(x: x + half, y: y))
            canvas.strokePath()
        }
        let bytes = NSMutableData()
        guard let image = canvas.makeImage(),
              let target = CGImageDestinationCreateWithData(bytes, UTType.png.identifier as CFString, 1, nil) else { return nil }
        CGImageDestinationAddImage(target, image, nil)
        guard CGImageDestinationFinalize(target) else { return nil }
        return decode(bytes as Data)
    }
}
#endif
