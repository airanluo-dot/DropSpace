import Foundation

/// Compact content is authored once in reading order. A and C are accessories,
/// B is the primary content. The camera changes their placement, never their roles.
public enum IslandContentSlot: CaseIterable, Sendable { case leading, primary, trailing }
public enum IslandCompactRegion: Sendable { case row, column, left, center, right }

extension IslandCameraLayout {
    public func slots(in region: IslandCompactRegion) -> [IslandContentSlot] {
        switch (self, region) {
        case (_, .row), (_, .column): IslandContentSlot.allCases
        case (.sideBySide, .left): [.leading, .trailing]
        case (.sideBySide, .right): [.primary]
        case (.sideBySide, .center): []
        case (.layered, .left): [.leading]
        case (.layered, .center): [.primary]
        case (.layered, .right): [.trailing]
        }
    }

    public static let sideInset: CGFloat = 18
    public static let centerInset: CGFloat = 8
    /// Width of both shoulders together, before the live camera reservation.
    /// In the layered layout the primary row can also use that reservation.
    public func width(forPrimary width: CGFloat, minimumSide: CGFloat = 0) -> CGFloat {
        switch self {
        case .sideBySide: 2 * max(minimumSide, width + Self.sideInset + 2)
        case .layered: 2 * IslandExclusion.accessoryWidth + width + Self.centerInset
        }
    }
}

/// The same top anchor is used by compact, expanded and drag layouts. Using
/// the resting radius keeps a lyric change or a file drop from shifting it.
public struct IslandViewport: Equatable, Sendable {
    public let workArea: CGRect
    public let gap: CGFloat

    public init(workArea: CGRect, compactScale: Double, backingScale: CGFloat) {
        self.workArea = workArea
        let edge = min(workArea.width, workArea.height)
        let radius = IslandGeometry.compact(.idle).radius * compactScale
        // The geometric mean gives larger workspaces more air without letting
        // the margin grow as fast as the resolution. Align to a backing pixel.
        let spacing = min(sqrt(edge * radius) / 8, radius * 1.5, edge / 16)
        gap = (spacing * backingScale).rounded() / backingScale
    }

    public func anchor(below exclusion: IslandExclusion?) -> CGPoint {
        if let exclusion {
            return CGPoint(x: exclusion.reserved.midX, y: min(workArea.maxY, exclusion.expandedTop))
        }
        return CGPoint(x: workArea.midX, y: workArea.maxY - gap)
    }

    public func contentSize(below exclusion: IslandExclusion?) -> CGSize {
        CGSize(width: max(1, workArea.width - 2 * gap),
               height: max(1, anchor(below: exclusion).y - workArea.minY - gap))
    }
}

/// All inputs use AppKit global points. Neither the display origin nor the camera
/// is assumed to be at a particular position on the main display.
public struct IslandHousing: Equatable, Sendable {
    public let screen: CGRect
    public let camera: CGRect
    public let pill: Bool

    public init?(screen: CGRect, topInset: CGFloat, left: CGRect?, right: CGRect?) {
        guard topInset > 0, let left, let right,
              left.maxX > screen.minX, left.maxX < right.minX, right.minX < screen.maxX,
              left.maxY > screen.maxY - topInset, right.maxY > screen.maxY - topInset else { return nil }
        self.screen = screen
        let width = right.minX - left.maxX
        // The auxiliary rectangles describe a narrow suspended camera on newer
        // displays, or the wider housing that meets the top of a notched screen.
        pill = width < topInset * 3
        camera = CGRect(x: left.maxX, y: screen.maxY - topInset, width: width, height: topInset)
    }

    public var top: CGFloat { screen.maxY - (pill ? camera.height * 6.5 / 40 : 0) }

    /// A system surface can extend on one side only (for example a status dot).
    /// Do not interpret a full-display menu-bar host or a menu anywhere else as
    /// the dimensions of the active island.
    public func isAdjacent(_ frame: CGRect) -> Bool {
        guard frame.width > 1, frame.height > 1,
              frame.width < screen.width * 0.75, frame.height < screen.height * 0.75,
              frame.intersects(screen), frame.maxY >= camera.minY,
              frame.minY < screen.maxY, frame.minY >= screen.midY else { return false }
        return frame.intersects(camera.insetBy(dx: -camera.height * 0.75, dy: 0))
    }

    /// The active area is the union of the housing, the exposed system frames
    /// and any estimated space needed when the OS publishes only a host window.
    public func exclusion(systemFrames: [CGRect], playing: Bool, receivingInput: Bool,
                          powerBanner: Bool, extra: CGFloat, contour: CGRect? = nil) -> IslandExclusion {
        var occupied = camera
        var edge = top
        if let contour, isAdjacent(contour), contour.minX <= camera.minX, contour.maxX >= camera.maxX {
            occupied = occupied.union(contour.intersection(screen))
            // The measured upper edge can differ across display scales and
            // system versions. Status icons next to the camera lack this span.
            if pill && contour.maxY >= camera.midY { edge = min(screen.maxY, contour.maxY) }
        }
        for frame in systemFrames where isAdjacent(frame) {
            occupied = occupied.union(frame.intersection(screen))
        }
        if pill {
            let unit = camera.height
            // The system recording indicator can be composited outside any
            // public window. On a 40 pt menu bar it has been observed up to
            // 76.5 pt from the camera centre. Allow that on either side even
            // with no screen access. See docs/beta2/ISLAND.md.
            let idle = max(unit * 0.65, unit * 77 / 40 - camera.width / 2)
            let compactActivity: CGFloat = playing ? unit * 1.5 : 0
            let sensorActivity: CGFloat = receivingInput ? unit * 1.8 : 0
            let banner: CGFloat = powerBanner ? unit * 3 : 0
            let margin = max(idle, compactActivity, sensorActivity, banner)
            var minimum = camera.insetBy(dx: -margin, dy: 0)
            if powerBanner { minimum = minimum.union(minimum.offsetBy(dx: 0, dy: -unit * 1.5)) }
            occupied = occupied.union(minimum)
        }
        let padding = camera.height * 0.15 + max(0, extra)
        // NSWindow can round each child frame independently. Round the shared
        // reservation outwards first, including its lower hit-test boundary.
        let bounds = occupied.insetBy(dx: -padding, dy: 0).integral.intersection(screen)
        return IslandExclusion(screen: screen, top: edge, bandHeight: edge - camera.minY,
                               reserved: bounds)
    }
}

public struct IslandExclusion: Equatable, Sendable {
    public let screen: CGRect
    public let top: CGFloat
    public let bandHeight: CGFloat
    public let reserved: CGRect

    public var expandedTop: CGFloat { min(reserved.minY, top) }
    public var availableSide: CGFloat {
        max(0, min(reserved.minX - screen.minX, screen.maxX - reserved.maxX) - bandHeight / 3)
    }
    /// Expanded and vertical content continues below the system area. Keep
    /// one control on each shoulder using the very same hit boundaries.
    public var header: IslandWingFrames? {
        guard availableSide >= 42 else { return nil }
        let side = min(availableSide, max(42, bandHeight * 1.5))
        return frames(contentWidth: side * 2, height: bandHeight)
    }
    /// The wider of the two accessories is the six-bar meter. Keep both
    /// columns equal so that the text below the camera stays on its axis.
    public static let accessoryWidth: CGFloat = 39 + 2 * 12
    private func columnWidth(_ scale: CGFloat) -> CGFloat {
        min(availableSide, max(42, ceil(Self.accessoryWidth * scale)))
    }
    public func compact(_ content: IslandGeometry, scale: Double, layout: IslandCameraLayout = .sideBySide) -> IslandGeometry? {
        // If macOS expands a card all the way across the usable area, move
        // below it. Never squeeze an actionable control into the camera gap.
        guard availableSide >= 42 else { return nil }
        // Trim the floating capsule's vertical padding to the camera band.
        let restingHeight = IslandGeometry.compact(.idle).height
        let trim = min(restingHeight / 5, max(0, restingHeight - bandHeight))
        if layout == .layered {
            let column = columnWidth(scale)
            let width = min(reserved.width + 2 * availableSide,
                            max(reserved.width + 2 * column, ceil(content.width * scale)))
            let height = top - expandedTop + (content.height - restingHeight / 5) * scale
            return IslandGeometry(width: width, height: height, radius: min(height / 2, column))
        }
        let side = min(availableSide, max(42, (content.width * scale / 2).rounded(.up)))
        let height = max(bandHeight, (content.height - trim) * scale)
        return IslandGeometry(width: reserved.width + 2 * side, height: height, radius: min(height / 2, side))
    }
    /// Only side content participates in the width spring. A newly enlarged
    /// reservation immediately moves both sides outward at their current width.
    public func frames(contentWidth: CGFloat, height: CGFloat, layout: IslandCameraLayout = .sideBySide,
                       scale: CGFloat = 1) -> IslandWingFrames {
        let outside = min(availableSide, max(0, contentWidth * 0.5))
        let body = CGRect(x: reserved.minX - outside, y: top - height, width: 2 * outside + reserved.width, height: height)
        let wing = layout == .layered ? min(outside, columnWidth(scale)) : outside
        // Clip to the live bottom edge even while the spring is catching up
        // with a newly expanded system surface. The upper centre has no input view.
        let center = layout == .layered && body.minY < expandedTop
            ? CGRect(x: body.minX + wing, y: body.minY, width: body.width - 2 * wing, height: expandedTop - body.minY)
            : nil
        return IslandWingFrames(body: body,
            left: CGRect(x: body.minX, y: body.minY, width: wing, height: height),
            right: CGRect(x: reserved.maxX + (outside - wing), y: body.minY, width: wing, height: height),
            center: center)
    }
}

public struct IslandWingFrames: Equatable, Sendable {
    public let body: CGRect
    public let left: CGRect
    public let right: CGRect
    public let center: CGRect?
}
