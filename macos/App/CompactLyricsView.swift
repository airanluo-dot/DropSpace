import AppKit
import CoreText
import SwiftUI
import DropSpaceCore

/// Two independent, clipped native text rows; playback time is the only marquee clock.
struct CompactLyricsView: View {
    let model: WorkspaceModel
    var vertical = false
    // TimelineView may remount its representable when the schedule pauses.
    // Motion belongs to the lyric presentation, not to that temporary NSView.
    @State private var renderState = CompactLyricRenderState()
    var body: some View {
        let media = model.media.snapshot
        let settings = model.settings.lyrics
        let active = model.island?.snapshot.state == .compact && model.island?.snapshot.content == .music
        let show = !media.isBroadcastOnly && settings.enabled && model.settings.islandActivity.showLyricsInCompact
        let document = show ? model.lyrics?.document : nil
        let current = document?.match?.trackIdentity == media.trackID ? document : nil
        let reduced = model.settings.overlayMotion == .reduced ||
            model.settings.overlayMotion == .system && NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        let running = active && media.playing && current?.lines.isEmpty == false
        let interval = reduced && !settings.wordSyncedHighlighting ? 1.0 / 8 : 1.0 / 30
        TimelineView(.animation(minimumInterval: interval, paused: !running)) { _ in
            let position = media.interpolatedPosition()
            let frame = current.map { LyricsTimeline.frame($0, position: position, delayMilliseconds: settings.delayMilliseconds) }
            let display = current.map { LyricsDisplay.presentation($0, position: position, delay: settings.delayMilliseconds, frame: frame) } ??
                LyricsDisplay.Presentation(lineIndex: nil, waiting: false, interlude: false)
            let line = display.lineIndex.flatMap { current?.lines[$0] }
            let secondary = display.interlude ? "" : LyricsDisplay.compact(line.flatMap {
                LyricsDisplay.secondary($0, target: model.settings.lyricsTranslationTarget.rawValue,
                    enabled: settings.secondaryLyrics, showAI: settings.showAiLyricsLabel)
            } ?? "")
            let size = show ? settings.fontSize : 13
            let small = settings.fontSize * 0.875
            let primary = display.interlude ? "" : LyricsDisplay.compact(line?.text ?? media.displayTitle)
            let original = renderState.primary.measure(primary, size: size)
            let translated = renderState.secondary.measure(secondary, size: small)
            let height = display.interlude ? 28 : max(28, original.height) + translated.height
            CompactLyricText(model: model, state: renderState, input: .init(track: media.trackID, position: position,
                marqueePosition: media.interpolatedMarqueePosition(), playing: media.playing,
                timelineRevision: media.timelineRevision, scrollMode: settings.translationScrollMode,
                line: line, frame: frame, waiting: display.waiting, interlude: display.interlude,
                primary: primary, secondary: secondary, original: original, translated: translated,
                fontSize: size, secondarySize: small,
                delay: settings.delayMilliseconds, wordSynced: show && settings.wordSyncedHighlighting,
                scrolling: show && settings.scrolling && line != nil, reduced: reduced,
                geometrySettled: model.island?.motion.animating != true, active: active, vertical: vertical))
                .frame(maxWidth: vertical ? nil : .infinity, maxHeight: vertical ? .infinity : nil)
                .frame(width: vertical ? height : nil, height: vertical ? nil : height)
        }
    }
}

private struct CompactLyricInput: Equatable {
    var track: String
    var position: Double
    var marqueePosition: Double
    var playing: Bool
    var timelineRevision: UInt64
    var scrollMode: LyricsTranslationScrollMode
    var line: LyricLine?
    var frame: LyricsFrame?
    var waiting: Bool, interlude: Bool
    var primary: String, secondary: String
    var original: CGSize, translated: CGSize
    var fontSize: Double, secondarySize: Double
    var delay: Int
    var wordSynced: Bool, scrolling: Bool, reduced: Bool, geometrySettled: Bool, active: Bool, vertical: Bool
}
private struct CompactLyricText: NSViewRepresentable {
    let model: WorkspaceModel
    let state: CompactLyricRenderState
    let input: CompactLyricInput
    func makeNSView(context: Context) -> CompactLyricTextView { .init(state: state) }
    func updateNSView(_ view: CompactLyricTextView, context: Context) {
        state.updateLayout(input, model: model)
        view.update(input, interludeLabel: model.ui("Mac.Interlude"))
        view.updateGlow(input.active && !input.secondary.isEmpty ? model.island?.glow : nil)
    }
    static func dismantleNSView(_ view: CompactLyricTextView, coordinator: ()) { view.retire() }
}

@MainActor private final class CompactRowMeasurement {
    private var text = ""
    private var fontSize = 0.0
    private var extent = CGSize.zero

    func measure(_ value: String, size: Double) -> CGSize {
        if text != value || fontSize != size {
            text = value; fontSize = size
            extent = value.isEmpty ? .zero : (value as NSString).size(withAttributes: [.font: NSFont.systemFont(ofSize: size)])
        }
        return extent
    }
}

@MainActor private final class CompactLyricRenderState {
    let primary = CompactRowMeasurement(), secondary = CompactRowMeasurement()
    let identity = UUID()
    var primaryOffset = 0.0, secondaryOffset = 0.0
    var measuredLine: LyricLine?
    var measuredTrack = ""
    var measuredFont = 0.0
    var measuredVertical = false
    var measuredText = ""
    var wordWidths: [(start: Double, end: Double)] = []
    var secondarySession = LyricsMarqueeSession()
    var adaptiveSession = LyricsAdaptiveScrollSession()
    var timelineRevision: UInt64?
    var scrollMode: LyricsTranslationScrollMode?
    var lastMarqueePosition = 0.0
    var interludeOpacity = 0.0
    var previousTick = ProcessInfo.processInfo.systemUptime

    private struct LayoutKey: Equatable {
        let track: String
        let start: Double?
        let primary: String
        let secondary: String
        let interlude: Bool
    }
    private var layoutKey: LayoutKey?
    private var pendingLayout: Task<Void, Never>?

    /// Keep layout changes independent of word progress and player polling.
    /// The render state survives an NSView remount on play/pause. Updates in
    /// the same main actor turn share one geometry calculation.
    func updateLayout(_ input: CompactLyricInput, model: WorkspaceModel) {
        guard input.active else { return }
        let key = LayoutKey(track: input.track, start: input.line?.start, primary: input.primary,
                            secondary: input.secondary, interlude: input.interlude)
        guard key != layoutKey else { return }
        layoutKey = key
        guard pendingLayout == nil else { return }
        pendingLayout = Task { @MainActor [weak self, weak model] in
            guard let self else { return }
            pendingLayout = nil
            guard let island = model?.island, island.snapshot.state == .compact,
                  island.snapshot.content == .music else { return }
            island.updateLayout()
        }
    }
}

private final class CompactLyricTextView: NSView {
    private let state: CompactLyricRenderState
    private var input: CompactLyricInput?
    private var primaryOffset: Double { get { state.primaryOffset } set { state.primaryOffset = newValue } }
    private var secondaryOffset: Double { get { state.secondaryOffset } set { state.secondaryOffset = newValue } }
    private var secondarySession: LyricsMarqueeSession { get { state.secondarySession } set { state.secondarySession = newValue } }
    private var interludeOpacity: Double { get { state.interludeOpacity } set { state.interludeOpacity = newValue } }
    private var previousTick: Double { get { state.previousTick } set { state.previousTick = newValue } }
    private var highlighted = 0.0
    private var column: VerticalLyricRun?, secondaryColumn: VerticalLyricRun?
    private var rtl = false, secondaryRTL = false
    private var primaryWidth = 0.0, secondaryWidth = 0.0, primaryHeight = 28.0, secondaryHeight = 0.0
    #if DEBUG
    private var tracedAt = 0.0
    private var tracedPlaying: Bool?
    private let trace = ProcessInfo.processInfo.environment["DROPSPACE_VALIDATION_LYRICS_TRACE"] == "1"
    #endif
    private let translation = GlowTranslationView()
    private var connection: Task<Void, Never>?
    private weak var desiredGlow: IslandGlow?
    private var markerChanged = false
    private var interludeLabel = ""
    private var lastPaint: Paint?
    private var fittedWidth: Double?
    private var fittedPrimary: FittedRow?, fittedSecondary: FittedRow?
    private struct FittedRow {
        let text: String
        let length: Double
        let column: VerticalLyricRun?
    }
    private struct Paint: Equatable {
        var bounds: CGRect
        var highlight: Double
        var primaryOffset: Double, secondaryOffset: Double
        var opacity: Double, phase: Double
    }
    override var isFlipped: Bool { true }
    override var isOpaque: Bool { false }
    override func hitTest(_ point: NSPoint) -> NSView? { nil }
    init(state: CompactLyricRenderState) {
        self.state = state
        super.init(frame: .zero)
        wantsLayer = true; layer?.masksToBounds = true
        addSubview(translation); setAccessibilityElement(true); setAccessibilityRole(.staticText)
        #if DEBUG
        if trace { NSLog("DropSpaceLyrics view_created state=%@", state.identity.uuidString) }
        #endif
    }
    required init?(coder: NSCoder) { fatalError("init(coder:) is not used") }
    func updateGlow(_ glow: IslandGlow?) {
        let refresh = markerChanged && glow != nil
        markerChanged = false
        guard desiredGlow !== glow || refresh else { return }
        desiredGlow = glow
        connection?.cancel()
        connection = Task { @MainActor [weak self, weak glow] in
            guard let self, !Task.isCancelled else { return }
            if translation.glow !== glow {
                translation.glow?.unregister(translation)
                translation.glow = glow
                glow?.register(translation)
            } else { glow?.refresh() }
            connection = nil
        }
    }
    func retire() {
        connection?.cancel(); connection = nil; desiredGlow = nil
        translation.glow?.unregister(translation); translation.glow = nil
    }
    func update(_ value: CompactLyricInput, interludeLabel: String) {
        markerChanged = input?.secondary != value.secondary || input?.line?.secondary != value.line?.secondary ||
            input?.track != value.track ||
            input?.line?.start != value.line?.start || input?.line?.translationOrigin != value.line?.translationOrigin ||
            input?.playing != value.playing || input?.active != value.active
        if input?.primary != value.primary || input?.secondary != value.secondary ||
            input?.interlude != value.interlude || self.interludeLabel != interludeLabel {
            self.interludeLabel = interludeLabel
            let spoken = value.interlude ? interludeLabel :
                [value.primary, value.secondary].filter { !$0.isEmpty }.joined(separator: "\n")
            // Keep the complete lines available when either the vertical
            // viewport or the camera shoulder displays only part of a row.
            toolTip = spoken.isEmpty ? nil : spoken
            setAccessibilityValue(spoken)
        }
        if input?.primary != value.primary || input?.secondary != value.secondary ||
            input?.vertical != value.vertical || input?.fontSize != value.fontSize || input?.secondarySize != value.secondarySize {
            let font = NSFont.systemFont(ofSize: value.fontSize), subfont = NSFont.systemFont(ofSize: value.secondarySize)
            let first = value.original, second = value.translated
            column = value.vertical ? VerticalLyricRun.layout(value.primary, font: font) : nil
            secondaryColumn = value.vertical ? VerticalLyricRun.layout(value.secondary, font: subfont) : nil
            primaryWidth = Double(column?.length ?? first.width) + 4
            primaryHeight = max(28, first.height)
            secondaryWidth = Double(secondaryColumn?.length ?? second.width) + 4
            secondaryHeight = value.secondary.isEmpty ? 0 : second.height
            rtl = VerticalText.rightToLeft(value.primary)
            secondaryRTL = VerticalText.rightToLeft(value.secondary)
            lastPaint = nil; fittedWidth = nil
            fittedPrimary = nil; fittedSecondary = nil
        }
        input = value
        let now = ProcessInfo.processInfo.systemUptime, elapsed = now - previousTick; previousTick = now
        let amount = !value.playing || value.reduced ? 1 : min(1, max(0, elapsed / 0.167))
        interludeOpacity += min(amount, max(-amount, (value.interlude ? 1 : 0) - interludeOpacity))
        // A newly mounted camera-side panel can still have zero bounds on
        // its first update. Keep the marker identity independent of layout.
        if markerChanged {
            translation.track = value.track; translation.start = value.line?.start ?? 0
            translation.text = value.line?.secondary ?? ""; translation.origin = value.line?.translationOrigin ?? .none
            translation.compact = true
        }
        let visible = value.active && !value.secondary.isEmpty && interludeOpacity < 0.99
        if translation.active != visible { translation.active = visible; markerChanged = true }
        if translation.alphaValue != 1 - interludeOpacity { translation.alphaValue = 1 - interludeOpacity }
        recalculate()
    }
    override func layout() { super.layout(); recalculate() }
    override func viewDidMoveToWindow() { super.viewDidMoveToWindow(); recalculate() }
    override func viewDidChangeBackingProperties() { super.viewDidChangeBackingProperties(); lastPaint = nil; recalculate() }
    override func viewDidChangeEffectiveAppearance() { super.viewDidChangeEffectiveAppearance(); needsDisplay = true }
    private func recalculate() {
        guard let input, let window, bounds.width > 0, bounds.height > 0 else { return }
        let scale = window.backingScaleFactor
        if state.measuredTrack != input.track || state.measuredFont != input.fontSize ||
            state.measuredVertical != input.vertical || state.measuredText != input.primary ||
            state.measuredLine?.start != input.line?.start || state.measuredLine?.text != input.line?.text ||
            state.measuredLine?.words != input.line?.words {
            state.measuredLine = input.line; state.measuredTrack = input.track; state.measuredFont = input.fontSize
            state.measuredVertical = input.vertical; state.measuredText = input.primary
            primaryOffset = 0
            state.wordWidths = input.line.map { Self.wordWidths($0, size: input.fontSize, column: column) } ?? []
        }
        highlighted = primaryWidth
        let effective = input.position + Double(min(30000, max(-30000, input.delay))) / 1000
        let beforeLine = input.waiting && effective < (input.line?.start ?? 0)
        if beforeLine { highlighted = 0 }
        if input.wordSynced, !input.waiting, !state.wordWidths.isEmpty {
            highlighted = 0
            if let frame = input.frame, let index = frame.wordIndex, state.wordWidths.indices.contains(index) {
                let word = state.wordWidths[index]
                highlighted = word.start + (word.end - word.start) * frame.wordProgress
            }
        }
        let pixelWidth = Double(((input.vertical ? bounds.height : bounds.width) * scale).rounded() / scale)
        let fixedWidth: Double? = input.geometrySettled && (!input.scrolling || input.reduced) ? pixelWidth : nil
        if fixedWidth != fittedWidth {
            fittedWidth = fixedWidth
            fittedPrimary = nil; fittedSecondary = nil; lastPaint = nil
            if let fixedWidth {
                if primaryWidth > fixedWidth {
                    fittedPrimary = Self.fit(input.primary, size: input.fontSize, width: fixedWidth, vertical: input.vertical)
                }
                if secondaryWidth > fixedWidth {
                    fittedSecondary = Self.fit(input.secondary, size: input.secondarySize, width: fixedWidth, vertical: input.vertical)
                }
            }
        }
        func viewport(_ width: Double) -> Double { width <= pixelWidth + 0.5 / max(1, Double(scale)) ? max(width, pixelWidth) : pixelWidth }
        if state.timelineRevision != input.timelineRevision || state.scrollMode != input.scrollMode {
            state.timelineRevision = input.timelineRevision; state.scrollMode = input.scrollMode
            state.lastMarqueePosition = input.marqueePosition
            secondarySession.reset(); state.adaptiveSession.reset()
        } else { state.lastMarqueePosition = max(state.lastMarqueePosition, input.marqueePosition) }
        if !input.geometrySettled || input.waiting {
            primaryOffset = min(primaryOffset, max(0, primaryWidth - viewport(primaryWidth)))
            secondaryOffset = min(secondaryOffset, max(0, secondaryWidth - viewport(secondaryWidth)))
        }
        if !input.scrolling || input.reduced || !input.active || beforeLine {
            primaryOffset = 0; secondaryOffset = 0; secondarySession.reset(); state.adaptiveSession.reset()
        }
        else if input.interlude { /* Retain the line's layout while its text is hidden. */ }
        else if input.geometrySettled {
            if !input.waiting, let line = input.line {
                primaryOffset = LyricsDisplay.primaryOffset(line: line, position: input.position, delay: input.delay,
                    wordSynced: input.wordSynced && !state.wordWidths.isEmpty, highlightWidth: highlighted, textWidth: primaryWidth, viewportWidth: viewport(primaryWidth))
            }
            let layout = LyricsMarqueeLayout(track: input.track, text: input.secondary, start: input.line?.start ?? 0,
                fontSize: input.secondarySize, scale: scale, textWidth: secondaryWidth, viewportWidth: viewport(secondaryWidth),
                enabled: input.scrolling, reduced: input.reduced)
            if input.scrollMode == .adaptive, let line = input.line, line.timeBasis == .timed, line.end > line.start {
                secondaryOffset = state.adaptiveSession.update(layout, lineEnd: line.end,
                    position: effective, timelineRevision: input.timelineRevision).offset
            } else {
                secondaryOffset = secondarySession.update(layout, position: state.lastMarqueePosition)
            }
        }
        let markerFrame: CGRect = input.vertical ?
            .init(x: 0, y: max(0, (bounds.height - secondaryWidth) / 2), width: secondaryHeight, height: min(bounds.height, secondaryWidth)) :
            .init(x: max(0, (bounds.width - secondaryWidth) / 2), y: primaryHeight, width: min(bounds.width, secondaryWidth), height: secondaryHeight)
        if translation.frame != markerFrame { translation.frame = markerFrame }
        #if DEBUG
        let now = ProcessInfo.processInfo.systemUptime
        if trace, input.active, now - tracedAt >= 1 || tracedPlaying != input.playing {
            tracedAt = now; tracedPlaying = input.playing
            NSLog("DropSpaceLyrics position=%.3f marqueePosition=%.3f playing=%d waiting=%d interlude=%d settled=%d viewport=%.2f primaryWidth=%.2f secondaryWidth=%.2f primaryOffset=%.2f secondaryOffset=%.2f highlight=%.2f revision=%llu adaptive=%d",
                input.position, input.marqueePosition, input.playing ? 1 : 0, input.waiting ? 1 : 0, input.interlude ? 1 : 0, input.geometrySettled ? 1 : 0,
                pixelWidth, primaryWidth, secondaryWidth, primaryOffset, secondaryOffset, highlighted, input.timelineRevision,
                input.scrollMode == .adaptive && input.line?.timeBasis == .timed ? 1 : 0)
        }
        #endif
        let paint = Paint(bounds: bounds, highlight: highlighted, primaryOffset: primaryOffset, secondaryOffset: secondaryOffset,
                          opacity: interludeOpacity, phase: interludeOpacity > 0 && !input.reduced ? input.position : 0)
        if paint != lastPaint { lastPaint = paint; needsDisplay = true }
    }
    /// Static text must end at a grapheme boundary, including flags, combining
    /// marks and family emoji. VoiceOver receives the original complete row.
    private static func fit(_ text: String, size: Double, width: Double, vertical: Bool) -> FittedRow? {
        guard !text.isEmpty else { return nil }
        let font = NSFont.systemFont(ofSize: size)
        func measure(_ value: String) -> Double {
            Double(vertical ? VerticalLyricRun.advance(of: value, font: font) : (value as NSString).size(withAttributes: [.font: font]).width)
        }
        var low = 0, high = text.count
        while low < high {
            let mid = (low + high + 1) / 2
            if measure(String(text.prefix(mid)) + "…") <= width - 4 { low = mid }
            else { high = mid - 1 }
        }
        let fitted = String(text.prefix(low)) + "…"
        return FittedRow(text: fitted, length: measure(fitted) + 4,
                         column: vertical ? VerticalLyricRun.layout(fitted, font: font) : nil)
    }

    private static func wordWidths(_ line: LyricLine, size: Double, column: VerticalLyricRun?) -> [(start: Double, end: Double)] {
        guard !line.words.isEmpty else { return [] }
        // Shape the entire row once, preserving kerning and punctuation. Use
        // compact text for both layout and UTF-16 ranges, including CRLF.
        var compact = line
        compact.text = LyricsDisplay.compact(line.text)
        compact.words = line.words.map { LyricWord(LyricsDisplay.compact($0.text), start: $0.start, end: $0.end) }
        if let column {
            return LyricsDisplay.wordTextRanges(compact).map { (column.prefix($0.location) + 2, column.prefix(NSMaxRange($0)) + 2) }
        }
        let attributed = NSAttributedString(string: compact.text, attributes: [.font: NSFont.systemFont(ofSize: size)])
        let shaped = CTLineCreateWithAttributedString(attributed)
        let origin = CTLineGetOffsetForStringIndex(shaped, 0, nil)
        return LyricsDisplay.wordTextRanges(compact).map { range in
            let start = CTLineGetOffsetForStringIndex(shaped, range.location, nil)
            let end = CTLineGetOffsetForStringIndex(shaped, NSMaxRange(range), nil)
            return (abs(start - origin) + 2, abs(end - origin) + 2)
        }
    }
    override func draw(_ dirtyRect: NSRect) {
        guard let input else { return }
        NSGraphicsContext.saveGraphicsState(); defer { NSGraphicsContext.restoreGraphicsState() }
        NSBezierPath(rect: bounds).addClip()
        let font = NSFont.systemFont(ofSize: input.fontSize)
        let textSize = input.original
        func start(_ width: CGFloat, _ offset: CGFloat, _ rtl: Bool) -> CGFloat {
            let extra = bounds.width - width
            return extra >= 0 ? extra / 2 : rtl ? extra + offset : -offset
        }
        let text = fittedPrimary?.text ?? input.primary
        let secondary = fittedSecondary?.text ?? input.secondary
        let displayed: Double = fittedPrimary?.length ?? primaryWidth
        let displayedSecondary: Double = fittedSecondary?.length ?? secondaryWidth
        let highlight: Double = min(highlighted, displayed)
        let x = start(displayed, primaryOffset, rtl)
        let point = CGPoint(x: 2 + x, y: max(0, (primaryHeight - textSize.height) / 2))
        let alpha = 1 - interludeOpacity
        func drawText(_ text: String, font: NSFont, color: NSColor, at point: CGPoint) {
            (text as NSString).draw(at: point, withAttributes: [.font: font, .foregroundColor: color])
        }
        // Semantic secondary colors already contain opacity. Apply the transition
        // to the drawing context so it does not erase their contrast distinction.
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current?.cgContext.setAlpha(alpha)
        if let column = fittedPrimary?.column ?? column {
            let main = CGRect(x: secondaryHeight, y: 0, width: primaryHeight, height: bounds.height)
            if highlight < displayed { column.draw(in: main, offset: primaryOffset, color: .secondaryLabelColor) }
            if highlight > 0 { column.draw(in: main, offset: primaryOffset, color: .labelColor, highlight: highlight) }
            (fittedSecondary?.column ?? secondaryColumn)?.draw(in: .init(x: 0, y: 0, width: secondaryHeight, height: bounds.height),
                                  offset: secondaryOffset, color: .secondaryLabelColor)
        } else {
            if highlight < displayed { drawText(text, font: font, color: .secondaryLabelColor, at: point) }
            if highlight > 0 {
                NSGraphicsContext.saveGraphicsState()
                let clipStart: CGFloat = rtl ? x + CGFloat(displayed - highlight) : x
                NSBezierPath(rect: NSRect(x: clipStart, y: 0, width: CGFloat(highlight), height: CGFloat(primaryHeight))).addClip()
                drawText(text, font: font, color: .labelColor, at: point)
                NSGraphicsContext.restoreGraphicsState()
            }
            drawText(secondary, font: .systemFont(ofSize: input.secondarySize), color: .secondaryLabelColor,
                     at: .init(x: 2 + start(displayedSecondary, secondaryOffset, secondaryRTL), y: primaryHeight))
        }
        NSGraphicsContext.restoreGraphicsState()
        if interludeOpacity > 0 {
            let center = CGPoint(x: bounds.midX, y: bounds.midY)
            for index in 0..<3 {
                let opacity = input.reduced ? 0.65 : 0.55 + 0.35 * sin(input.position * .pi - Double(index) * 0.5)
                NSColor.labelColor.withAlphaComponent(interludeOpacity * opacity).setFill()
                let offset = Double(index - 1) * 9
                NSBezierPath(ovalIn: .init(x: center.x + (input.vertical ? 0 : offset) - 2,
                                           y: center.y + (input.vertical ? offset : 0) - 2, width: 4, height: 4)).fill()
            }
        }
    }
}
