import AppKit
import CoreText
import SwiftUI
import DropSpaceCore

/// Shaped once per string and font size. Extents, scroll and both text layers
/// share one set of advances, including surrogate pairs and combining marks.
@MainActor final class VerticalLyricRun {
    private struct Fragment {
        let segment: VerticalText.Segment
        let top: CGFloat, size: CGSize
        let line: CTLine?
        var length: CGFloat { segment.upright ? size.height : size.width }
        var cross: CGFloat { segment.upright ? size.width : size.height }
    }
    private static let cache: NSCache<NSString, VerticalLyricRun> = {
        let cache = NSCache<NSString, VerticalLyricRun>()
        cache.countLimit = 24
        cache.totalCostLimit = 24_576
        return cache
    }()
    private let font: NSFont
    private var fragments: [Fragment] = []
    private(set) var length: CGFloat = 0
    private(set) var width: CGFloat = 0
    let reversed: Bool

    static func layout(_ text: String, font: NSFont) -> VerticalLyricRun {
        let key = "\(font.fontName)@\(font.pointSize):\(text)" as NSString
        if let item = cache.object(forKey: key) { return item }
        let result = VerticalLyricRun(text, font: font)
        cache.setObject(result, forKey: key, cost: text.utf16.count)
        return result
    }
    static func advance(of text: String, font: NSFont) -> CGFloat { layout(text, font: font).length }
    private init(_ text: String, font: NSFont) {
        self.font = font
        let segments = VerticalText.segments(text)
        reversed = VerticalText.rightToLeft(text)
        fragments.reserveCapacity(segments.count)
        for segment in segments {
            let value = NSAttributedString(string: segment.text, attributes: [.font: font])
            let fragment = Fragment(segment: segment, top: length, size: value.size(),
                                    line: segment.upright ? nil : CTLineCreateWithAttributedString(value))
            length += fragment.length
            width = max(width, fragment.cross)
            fragments.append(fragment)
        }
    }

    func prefix(_ utf16Index: Int) -> Double {
        var lower = 0, upper = fragments.count
        while lower < upper {
            let middle = (lower + upper) / 2
            if NSMaxRange(fragments[middle].segment.range) < utf16Index { lower = middle + 1 }
            else { upper = middle }
        }
        guard lower < fragments.count else { return length }
        let fragment = fragments[lower]
        let range = fragment.segment.range
        if utf16Index >= NSMaxRange(range) { return fragment.top + fragment.length }
        guard let line = fragment.line, utf16Index > range.location else { return fragment.top }
        let start = CTLineGetOffsetForStringIndex(line, 0, nil)
        let end = CTLineGetOffsetForStringIndex(line, utf16Index - range.location, nil)
        return fragment.top + min(fragment.length, abs(end - start))
    }

    func draw(in rect: CGRect, offset: Double = 0, color: NSColor, highlight: Double? = nil) {
        guard let context = NSGraphicsContext.current?.cgContext, !rect.isEmpty else { return }
        let overflow = max(0, length + 4 - rect.height)
        let shift = min(overflow, max(0, offset))
        let origin = overflow == 0 ? rect.midY - length * 0.5 : rect.minY + 2 - (reversed ? overflow - shift : shift)
        context.saveGState()
        defer { context.restoreGState() }
        context.clip(to: rect)
        if let highlight {
            let extent = min(length, max(0, highlight - 2))
            context.clip(to: CGRect(x: rect.minX, y: origin + (reversed ? length - extent : 0), width: rect.width, height: extent))
        }
        let attributes: [NSAttributedString.Key: Any] = [.font: font, .foregroundColor: color]
        for fragment in fragments {
            // Keep an RTL run anchored at its logical beginning even when
            // emoji or upright glyphs divide it into several fragments.
            let y = origin + (reversed ? length - fragment.top - fragment.length : fragment.top)
            if y >= rect.maxY {
                if reversed { continue }
                break
            }
            if y + fragment.length < rect.minY {
                if reversed { break }
                continue
            }
            let text = fragment.segment.text as NSString
            if fragment.segment.upright {
                text.draw(at: CGPoint(x: rect.midX - fragment.cross / 2, y: y), withAttributes: attributes)
            } else {
                // Drawing takes place inside a flipped NSView.
                context.saveGState()
                context.translateBy(x: rect.midX + fragment.cross / 2, y: y)
                context.rotate(by: .pi / 2)
                text.draw(at: .zero, withAttributes: attributes)
                context.restoreGState()
            }
        }
    }
}

/// Compact non-lyric labels use the same vertical typography. Ellipsize only
/// at a grapheme boundary and leave the full value available to VoiceOver.
struct IslandColumnLabel: NSViewRepresentable {
    let text: String
    var size: CGFloat = 13
    func makeNSView(context: Context) -> ColumnView { ColumnView() }
    func updateNSView(_ view: ColumnView, context: Context) {
        view.value = text
        view.size = size
        view.toolTip = text
        view.setAccessibilityLabel(text)
        view.needsDisplay = true
    }
    final class ColumnView: NSView {
        var value = ""
        var size: CGFloat = 13
        override var isFlipped: Bool { true }
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
        override func draw(_ dirtyRect: NSRect) {
            let font = NSFont.systemFont(ofSize: size, weight: .medium)
            var run = VerticalLyricRun.layout(String(value.prefix(256)), font: font)
            if run.length > bounds.height, !value.isEmpty {
                var low = 0, high = min(256, value.count)
                while low < high {
                    let mid = (low + high + 1) / 2
                    if VerticalLyricRun.advance(of: String(value.prefix(mid)) + "…", font: font) <= bounds.height - 4 { low = mid }
                    else { high = mid - 1 }
                }
                run = VerticalLyricRun.layout(String(value.prefix(low)) + "…", font: font)
            }
            run.draw(in: bounds, color: .labelColor)
        }
    }
}
