import Foundation

/// One output sample per display point. Only a system window's alpha plane is
/// consulted. Rows start at the top in ScreenCaptureKit, at the bottom in AppKit.
public struct IslandContour: Sendable {
    public let source: CGRect
    private let housing: IslandHousing
    private let camera: Range<Int>
    private let unit: Int

    public init?(housing: IslandHousing) {
        guard housing.pill else { return nil }
        let screen = housing.screen, rect = housing.camera
        let unit = Int(rect.height.rounded(.up))
        let middle = Int((rect.midX - screen.minX).rounded())
        let half = min(middle - 12, Int(screen.width) - middle - 12, max(380, unit * 12))
        let height = min(Int(screen.height * 0.45), unit * 9)
        guard half > Int(rect.width / 2) + unit, height >= unit, unit >= 8 else { return nil }
        self.source = CGRect(x: middle - half, y: 0, width: 2 * half, height: height)
        self.unit = unit
        let origin = screen.minX + CGFloat(middle - half)
        self.camera = Int(floor(rect.minX - origin))..<Int(ceil(rect.maxX - origin))
        self.housing = housing
    }

    /// Follow connected opaque material beyond the camera on each side. A
    /// clear camera cut-out is legal. Isolated status items and a completely
    /// opaque window host are not evidence of a system island.
    public func bounds(alpha: (Int, Int) -> UInt8) -> CGRect? {
        let width = Int(source.width), height = Int(source.height)
        let start = unit / 3, end = unit * 4 / 5, step = max(1, unit / 9)
        func filled(_ x: Int) -> Bool {
            var count = 0
            for y in stride(from: start, through: end, by: step) where alpha(x, y) >= 144 {
                count += 1
                if count == 3 { return true }
            }
            return false
        }
        func edge(from first: Int, direction: Int) -> Int {
            var x = first, last = first - direction
            while x >= 0, x < width {
                if filled(x) { last = x }
                else if abs(x - last) > 3 { break }
                x += direction
            }
            return last
        }
        let left = edge(from: camera.lowerBound - 1, direction: -1)
        let right = edge(from: camera.upperBound, direction: 1)
        let span = right - left + 1
        guard span >= camera.count + unit / 2, left > 0, right < width - 1 else { return nil }

        // Follow the lower edge of an expanded activity. Three columns prevent
        // a single separator or a camera hole from breaking its silhouette.
        let middle = (left + right) / 2
        let probes = [(left + camera.lowerBound) / 2, middle, (right + camera.upperBound) / 2]
        func hasMaterial(at y: Int) -> Bool {
            probes.contains { alpha($0, y) >= 144 }
        }
        guard let top = (0...end).first(where: hasMaterial(at:)) else { return nil }
        var bottom = end
        for y in end..<height {
            if hasMaterial(at: y) { bottom = y }
            else if y - bottom > 3 { break }
        }
        let screen = housing.screen
        let box = CGRect(x: screen.minX + source.minX + CGFloat(left),
                         y: screen.maxY - CGFloat(bottom + 1),
                         width: CGFloat(span), height: CGFloat(bottom - top + 1))
        return housing.isAdjacent(box) ? box : nil
    }
}
