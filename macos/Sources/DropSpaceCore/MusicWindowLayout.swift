import Foundation

/// Point geometry shared by the cover, split and compact-header arrangements.
/// The title bar and the work-area floor belong to the native window.
public struct MusicWindowLayout: Equatable, Sendable {
    public static let minimumBody = CGSize(width: 320, height: 360)
    public let portrait: Bool
    public let controlsVisible: Bool
    public let cover: CGRect
    public let metadata: CGRect
    public let controls: CGRect
    public let lyrics: CGRect
    public let spacer: CGFloat
    public let titleSize: CGFloat
    public let artistSize: CGFloat
    public let coverRadius: CGFloat
    public let coverScale: CGFloat

    public init(size: CGSize, lyricsVisible: Bool, idle: Bool, playing: Bool, hasStatus: Bool,
                showArtwork: Bool, showProgress: Bool) {
        let w = max(Self.minimumBody.width, size.width), h = max(Self.minimumBody.height, size.height)
        portrait = w < 660 || w < h * 1.22
        let header = portrait && lyricsVisible
        controlsVisible = !header || !idle
        let spread = portrait ? w : min(w, h * 2.5)
        let inset = min(64, max(16, min(spread, h) * 0.048))
        let left = (w - spread) / 2 + inset
        let inner = spread - 2 * inset
        let gap = min(24, max(8, h * 0.022))
        titleSize = header ? 21 : min(28, max(20, h * 0.036))
        artistSize = header ? 16 : min(19, max(15, h * 0.025))
        coverRadius = header ? 9 : 12
        coverScale = header || playing ? 1 : 0.74
        spacer = min(32, max(0, (h - 400) * 0.08)) / 4

        // Fixed-size controls keep usable targets even at the window minimum.
        let controlHeight = (showProgress ? 48.0 : 0) + 58 + 40 + 44 + (hasStatus ? 20 : 0) + 4 * spacer
        let bottomY = h - inset - controlHeight
        if header {
            let side = showArtwork ? min(76, max(48, inner * 0.16)) : 0
            let textGap = showArtwork ? min(22, max(12, inset * 0.6)) : 0
            let headerHeight = max(55, side)
            cover = CGRect(x: left, y: inset + (headerHeight - side) / 2, width: side, height: side)
            metadata = CGRect(x: cover.maxX + textGap, y: inset + (headerHeight - 55) / 2,
                              width: inner - side - textGap, height: 55)
            let lyricsY = inset + headerHeight + gap
            let lyricsBottom = controlsVisible ? bottomY - gap : h - inset
            lyrics = CGRect(x: left, y: lyricsY, width: inner, height: max(1, lyricsBottom - lyricsY))
            controls = CGRect(x: left, y: controlsVisible ? bottomY : h + gap, width: inner, height: controlHeight)
        } else {
            let split = !portrait && lyricsVisible
            let width = split ? spread * 0.4 : min(inner, h * 0.78)
            let x = split ? left : (w - width) / 2
            let textHeight = ceil((titleSize + artistSize) * 1.4 + 3)
            let room = max(0, bottomY - textHeight - 2 * gap - inset)
            let side = showArtwork ? min(width, room) : 0
            let y = inset + (room - side) / 2
            let textY = showArtwork && (split || portrait) ? inset + room + gap : y + side + gap
            cover = CGRect(x: x + (width - side) / 2, y: y, width: side, height: side)
            metadata = CGRect(x: x, y: textY, width: width, height: textHeight)
            controls = CGRect(x: x, y: metadata.maxY + gap, width: width, height: controlHeight)
            let lyricsX = portrait ? left : left + spread * 0.40 + min(72, max(24, spread * 0.035))
            lyrics = CGRect(x: lyricsX, y: inset, width: left + inner - lyricsX, height: h - inset * 2)
        }
    }
}
