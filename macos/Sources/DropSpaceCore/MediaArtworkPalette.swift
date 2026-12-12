import Foundation

public struct ArtworkColor: Equatable, Sendable {
    public let red: UInt8
    public let green: UInt8
    public let blue: UInt8
    public init(_ red: UInt8, _ green: UInt8, _ blue: UInt8) {
        self.red = red; self.green = green; self.blue = blue
    }

    /// Keep the cover's hue while making the meter legible on the actual material.
    public func forTheme(dark: Bool) -> Self {
        func linear(_ channel: UInt8) -> Double {
            let s = Double(channel) / 255
            return s <= 0.04045 ? s / 12.92 : pow((s + 0.055) / 1.055, 2.4)
        }
        let r = linear(red), g = linear(green), b = linear(blue)
        let luminance = 0.2126 * r + 0.7152 * g + 0.0722 * b
        let target = dark ? max(0.20, luminance) : min(0.22, luminance)
        if target == luminance { return self }
        let gain = luminance == 0 ? 1 : min(target / luminance, 1 / max(r, g, b))
        let raised = luminance * gain
        let white = dark && raised < target ? (target - raised) / (1 - raised) : 0
        func channel(_ value: Double) -> UInt8 {
            let rgb = value * gain + (1 - value * gain) * white
            let gamma = rgb <= 0.0031308 ? 12.92 * rgb : 1.055 * pow(rgb, 1 / 2.4) - 0.055
            return UInt8(clamping: Int((gamma * 255).rounded(.toNearestOrEven)))
        }
        return Self(channel(r), channel(g), channel(b))
    }
}

/// One pass over a small downsample produces the Island accent and the window's
/// 4×4 mesh. Black borders don't outvote related shades of a chromatic accent.
public struct MediaArtworkPalette: Equatable, Sendable {
    public let accent: ArtworkColor
    public let mesh: [ArtworkColor]

    private struct Bucket {
        var weight = 0, red = 0, green = 0, blue = 0
        mutating func add(_ r: Int, _ g: Int, _ b: Int, weight: Int) {
            self.weight += weight
            red += r * weight; green += g * weight; blue += b * weight
        }
        var color: ArtworkColor? {
            guard weight > 0 else { return nil }
            return ArtworkColor(UInt8(red / weight), UInt8(green / weight), UInt8(blue / weight))
        }
    }

    public init?(premultipliedRGBA pixels: [UInt8], side: Int) {
        guard (4...128).contains(side), pixels.count == side * side * 4 else { return nil }
        var hues = [Bucket](repeating: .init(), count: 18)
        var grays = [Bucket](repeating: .init(), count: 8)
        var tiles = [Bucket](repeating: .init(), count: 16)
        var coverage = 0, chromatic = 0
        for pixel in 0..<(side * side) {
            let i = pixel * 4, alpha = Int(pixels[i + 3])
            if alpha == 0 { continue }
            func component(_ offset: Int) -> Int { min(255, Int(pixels[i + offset]) * 255 / alpha) }
            let r = component(0), g = component(1), b = component(2)
            let brightest = max(r, g, b), chroma = brightest - min(r, g, b)
            coverage += alpha
            let column = pixel % side * 4 / side, row = pixel / side * 4 / side
            tiles[row * 4 + column].add(r, g, b, weight: alpha * (64 + chroma))
            grays[(r + 2 * g + b) >> 7].add(r, g, b, weight: alpha)
            if chroma < 24 || chroma * 5 < brightest { continue }
            let hue: Double
            if brightest == r { hue = Double(g - b) / Double(chroma) }
            else if brightest == g { hue = 2 + Double(b - r) / Double(chroma) }
            else { hue = 4 + Double(r - g) / Double(chroma) }
            let band = (Int(floor(hue * 3 + 0.5)) + hues.count) % hues.count
            hues[band].add(r, g, b, weight: (alpha * chroma + 254) / 255)
            chromatic += alpha
        }
        let palette = chromatic * 100 >= coverage * 3 ? hues : grays
        guard let selected = palette.max(by: { $0.weight < $1.weight })?.color else { return nil }
        accent = selected
        mesh = tiles.map { $0.color ?? selected }
    }
}
