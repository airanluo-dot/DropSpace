import AppKit
import SwiftUI
import DropSpaceCore

/// TextKit shapes the complete line once at the proposed width. The foreground
/// advances through the actual wrapped glyphs, including RTL runs and ligatures.
struct LyricWordFill: NSViewRepresentable {
    let line: LyricLine
    let pointSize: CGFloat
    var timed = false
    var beforeLine = false
    var wordIndex: Int?
    var progress = 0.0
    var foreground: NSColor = .white

    func makeNSView(context: Context) -> Canvas { Canvas(frame: .zero) }
    func updateNSView(_ view: Canvas, context: Context) { view.update(self) }
    func sizeThatFits(_ proposal: ProposedViewSize, nsView: Canvas, context: Context) -> CGSize? {
        guard let width = proposal.width, width.isFinite, width > 0 else { return nil }
        return nsView.measure(width)
    }

    final class Canvas: NSView {
        private struct Glyph {
            let rect: NSRect
            let rtl: Bool
        }
        private let text = NSTextStorage(string: "")
        private let layoutManager = NSLayoutManager()
        private let container = NSTextContainer(size: .zero)
        private var line: LyricLine?
        private var fontSize: CGFloat = 0
        private var foreground = NSColor.white
        private var ranges: [NSRange] = []
        private var word: Int?
        private var progress: CGFloat = 0
        private var dimmed = false
        private var width: CGFloat = 0
        private var height: CGFloat = 0
        private var completed: [NSRect] = []
        private var highlighted: [Glyph] = []
        private var wordWidth: CGFloat = 0
        private var needsMeasurement = true

        override init(frame frameRect: NSRect) {
            super.init(frame: frameRect)
            container.lineFragmentPadding = 0
            container.lineBreakMode = .byWordWrapping
            text.addLayoutManager(layoutManager)
            layoutManager.addTextContainer(container)
        }
        required init?(coder: NSCoder) { nil }
        override var isFlipped: Bool { true }
        override func viewDidChangeEffectiveAppearance() { super.viewDidChangeEffectiveAppearance(); needsDisplay = true }
        override func hitTest(_ point: NSPoint) -> NSView? { nil }

        func update(_ input: LyricWordFill) {
            if line?.text != input.line.text || fontSize != input.pointSize || line?.words != input.line.words ||
                foreground != input.foreground {
                line = input.line
                fontSize = input.pointSize
                foreground = input.foreground
                ranges = LyricsDisplay.wordTextRanges(input.line)
                text.setAttributedString(.init(string: input.line.text, attributes: [
                    .font: NSFont.systemFont(ofSize: fontSize, weight: .semibold), .foregroundColor: foreground,
                    .kern: fontSize * 0.012
                ]))
                width = 0
                needsMeasurement = true
                invalidateIntrinsicContentSize()
            }
            let timed = input.timed && !ranges.isEmpty
            let active = timed ? input.wordIndex : nil
            if active != word { word = active; needsMeasurement = true }
            dimmed = timed || input.beforeLine
            progress = CGFloat(input.progress)
            needsDisplay = true
        }

        func measure(_ proposedWidth: CGFloat) -> CGSize {
            if width != proposedWidth {
                width = proposedWidth
                container.containerSize = NSSize(width: width, height: .greatestFiniteMagnitude)
                layoutManager.ensureLayout(for: container)
                height = ceil(layoutManager.usedRect(for: container).maxY)
                needsMeasurement = true
            }
            return .init(width: width, height: max(height, fontSize))
        }

        private func measureWord() {
            needsMeasurement = false
            completed.removeAll(keepingCapacity: true)
            highlighted.removeAll(keepingCapacity: true)
            wordWidth = 0
            guard let word, ranges.indices.contains(word) else { return }
            let range = layoutManager.glyphRange(forCharacterRange: ranges[word], actualCharacterRange: nil)
            if range.location > 0 {
                layoutManager.enumerateEnclosingRects(forGlyphRange: .init(location: 0, length: range.location),
                    withinSelectedGlyphRange: .init(location: NSNotFound, length: 0), in: container) { [self] rect, _ in
                        completed.append(rect)
                    }
            }
            for index in range.location..<NSMaxRange(range) {
                let single = NSRange(location: index, length: 1)
                var level: UInt8 = 0
                _ = layoutManager.getGlyphs(in: single, glyphs: nil, properties: nil, characterIndexes: nil, bidiLevels: &level)
                let bounds = layoutManager.boundingRect(forGlyphRange: single, in: container)
                if bounds.width > 0 {
                    wordWidth += bounds.width
                    highlighted.append(Glyph(rect: bounds, rtl: level & 1 != 0))
                }
            }
        }
        override func draw(_ dirtyRect: NSRect) {
            guard bounds.width > 0, let context = NSGraphicsContext.current?.cgContext else { return }
            _ = measure(bounds.width)
            let all = layoutManager.glyphRange(for: container)
            context.saveGState()
            if dimmed { context.setAlpha(0.45) }
            layoutManager.drawGlyphs(forGlyphRange: all, at: .zero)
            context.restoreGState()
            guard dimmed, word != nil else { return }
            if needsMeasurement { measureWord() }
            context.saveGState()
            context.beginPath()
            for rect in completed { context.addRect(rect) }
            var remaining = wordWidth * progress
            for glyph in highlighted {
                guard remaining > 0 else { break }
                var rect = glyph.rect
                rect.size.width = min(rect.width, remaining)
                if glyph.rtl { rect.origin.x = glyph.rect.maxX - rect.width }
                context.addRect(rect)
                remaining -= glyph.rect.width
            }
            context.clip()
            layoutManager.drawGlyphs(forGlyphRange: all, at: .zero)
            context.restoreGState()
        }
    }
}
