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
        let active = model.island?.snapshot.state == .compact && model.island?.snapshot.content == .music
        TimelineView(.animation(minimumInterval: 1.0 / 30, paused: !model.media.snapshot.playing || model.media.snapshot.isBroadcastOnly || !active)) { context in
            let media = model.media.snapshot
            let position = media.interpolatedPosition()
            let candidate = model.lyrics?.document
            let document = candidate?.match?.trackIdentity == media.trackID ? candidate! : .init(lines: [], provider: .localLrc)
            let show = !media.isBroadcastOnly && model.settings.lyrics.enabled && model.settings.islandActivity.showLyricsInCompact
            let display = show ? LyricsDisplay.presentation(document, position: position, delay: model.settings.lyrics.delayMilliseconds) :
                LyricsDisplay.Presentation(lineIndex: nil, waiting: false, interlude: false)
            let line = display.lineIndex.map { document.lines[$0] }
            let secondary = display.interlude ? "" : line.flatMap { LyricsDisplay.secondary($0, target: model.settings.lyricsTranslationTarget.rawValue,
                enabled: show && model.settings.lyrics.secondaryLyrics, showAI: model.settings.lyrics.showAiLyricsLabel) } ?? ""
            let size = show ? model.settings.lyrics.fontSize : 13
            let primary = display.interlude ? "" : LyricsDisplay.compact(line?.text ?? media.displayTitle)
            let primaryHeight = max(28, CompactLyricTextView.measure(primary, font: NSFont.systemFont(ofSize: size)).height)
            let secondaryHeight = secondary.isEmpty ? 0 : CompactLyricTextView.measure(LyricsDisplay.compact(secondary),
                font: NSFont.systemFont(ofSize: model.settings.lyrics.fontSize * 0.875)).height
            CompactLyricText(model: model, state: renderState, input: .init(track: media.trackID, position: position,
                marqueePosition: media.interpolatedMarqueePosition(), playing: media.playing,
                timelineRevision: media.timelineRevision, scrollMode: model.settings.lyrics.translationScrollMode,
                line: line, frame: LyricsTimeline.frame(document, position: position, delayMilliseconds: model.settings.lyrics.delayMilliseconds),
                waiting: display.waiting, interlude: display.interlude, primary: primary, secondary: LyricsDisplay.compact(secondary),
                fontSize: size, secondarySize: model.settings.lyrics.fontSize * 0.875,
                delay: model.settings.lyrics.delayMilliseconds, wordSynced: show && model.settings.lyrics.wordSyncedHighlighting,
                scrolling: show && model.settings.lyrics.scrolling,
                reduced: model.settings.overlayMotion == .reduced || model.settings.overlayMotion == .system && NSWorkspace.shared.accessibilityDisplayShouldReduceMotion,
                geometrySettled: model.island?.motion.animating != true, active: active, vertical: vertical))
                .frame(maxWidth: vertical ? nil : .infinity, maxHeight: vertical ? .infinity : nil)
                .frame(width: vertical ? (display.interlude ? 28 : primaryHeight + secondaryHeight) : nil,
                       height: vertical ? nil : (display.interlude ? 28 : primaryHeight + secondaryHeight))
                .help(model.ui(model.settings.lyrics.translationScrollMode == .adaptive ?
                    "Mac.LyricsAdaptiveScrollHelp" : "Mac.LyricsScrollBaseline"))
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
    var frame: LyricsFrame
    var waiting: Bool, interlude: Bool
    var primary: String, secondary: String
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
        view.update(input)
        Task { @MainActor [weak view, weak model] in
            guard let view else { return }
            view.connect(model?.island?.glow)
        }
    }
    static func dismantleNSView(_ view: CompactLyricTextView, coordinator: ()) { view.connect(nil) }
}

private final class CompactLyricRenderState {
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
    static func measure(_ text: String, font: NSFont) -> CGSize {
        (text as NSString).size(withAttributes: [.font: font])
    }
    func connect(_ glow: IslandGlow?) {
        if translation.glow !== glow { translation.glow?.unregister(translation); translation.glow = glow }
        glow?.register(translation)
    }
    func update(_ value: CompactLyricInput) {
        if input?.primary != value.primary || input?.secondary != value.secondary ||
            input?.vertical != value.vertical || input?.fontSize != value.fontSize || input?.secondarySize != value.secondarySize {
            let font = NSFont.systemFont(ofSize: value.fontSize), subfont = NSFont.systemFont(ofSize: value.secondarySize)
            let first = Self.measure(value.primary, font: font), second = Self.measure(value.secondary, font: subfont)
            column = value.vertical ? VerticalLyricRun.layout(value.primary, font: font) : nil
            secondaryColumn = value.vertical ? VerticalLyricRun.layout(value.secondary, font: subfont) : nil
            primaryWidth = (column?.length ?? first.width) + 4
            primaryHeight = max(28, first.height)
            secondaryWidth = (secondaryColumn?.length ?? second.width) + 4
            secondaryHeight = value.secondary.isEmpty ? 0 : second.height
            rtl = VerticalText.rightToLeft(value.primary)
            secondaryRTL = VerticalText.rightToLeft(value.secondary)
            setAccessibilityLabel(value.primary + (value.secondary.isEmpty ? "" : "\n" + value.secondary))
        }
        input = value
        let now = ProcessInfo.processInfo.systemUptime, elapsed = now - previousTick; previousTick = now
        let amount = !value.playing || value.reduced ? 1 : min(1, max(0, elapsed / 0.167))
        interludeOpacity += min(amount, max(-amount, (value.interlude ? 1 : 0) - interludeOpacity))
        recalculate()
    }
    override func layout() { super.layout(); recalculate() }
    override func viewDidMoveToWindow() { super.viewDidMoveToWindow(); recalculate() }
    override func viewDidChangeBackingProperties() { super.viewDidChangeBackingProperties(); if let input { update(input) } }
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
            if let index = input.frame.wordIndex, state.wordWidths.indices.contains(index) {
                let word = state.wordWidths[index]
                highlighted = word.start + (word.end - word.start) * input.frame.wordProgress
            }
        }
        let pixelWidth = ((input.vertical ? bounds.height : bounds.width) * scale).rounded() / scale
        func viewport(_ width: Double) -> Double { width <= pixelWidth + 0.5 / max(1, scale) ? max(width, pixelWidth) : pixelWidth }
        if state.timelineRevision != input.timelineRevision || state.scrollMode != input.scrollMode {
            state.timelineRevision = input.timelineRevision; state.scrollMode = input.scrollMode
            state.lastMarqueePosition = input.marqueePosition
            secondarySession.reset(); state.adaptiveSession.reset()
        } else { state.lastMarqueePosition = max(state.lastMarqueePosition, input.marqueePosition) }
        if !input.scrolling || input.reduced || !input.active || beforeLine {
            primaryOffset = 0; secondaryOffset = 0; secondarySession.reset(); state.adaptiveSession.reset()
        }
        else if input.interlude { /* Retain the line's layout while its text is hidden. */ }
        else if input.geometrySettled {
            if !input.waiting, let line = input.line {
                primaryOffset = LyricsDisplay.primaryOffset(line: line, position: input.position, delay: input.delay,
                    wordSynced: input.wordSynced, highlightWidth: highlighted, textWidth: primaryWidth, viewportWidth: viewport(primaryWidth))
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
        } else {
            if primaryWidth <= viewport(primaryWidth) { primaryOffset = 0 }
            if secondaryWidth <= viewport(secondaryWidth) { secondaryOffset = 0 }
        }
        translation.frame = input.vertical ?
            .init(x: 0, y: max(0, (bounds.height - secondaryWidth) / 2), width: secondaryHeight, height: min(bounds.height, secondaryWidth)) :
            .init(x: max(0, (bounds.width - secondaryWidth) / 2), y: primaryHeight, width: min(bounds.width, secondaryWidth), height: secondaryHeight)
        translation.track = input.track; translation.start = input.line?.start ?? 0
        translation.text = input.line?.secondary ?? ""; translation.origin = input.line?.translationOrigin ?? .none
        translation.compact = true; translation.active = !input.secondary.isEmpty && interludeOpacity < 0.99
        translation.alphaValue = 1 - interludeOpacity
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
        needsDisplay = true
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
        let textSize = Self.measure(input.primary, font: font)
        func start(_ width: CGFloat, _ offset: CGFloat, _ rtl: Bool) -> CGFloat {
            let extra = bounds.width - width
            return extra >= 0 ? extra / 2 : rtl ? extra + offset : -offset
        }
        let x = start(primaryWidth, primaryOffset, rtl)
        let point = CGPoint(x: 2 + x, y: max(0, (primaryHeight - textSize.height) / 2))
        let alpha = 1 - interludeOpacity
        func drawText(_ text: String, font: NSFont, color: NSColor, at point: CGPoint) {
            (text as NSString).draw(at: point, withAttributes: [.font: font, .foregroundColor: color])
        }
        // Semantic secondary colors already contain opacity. Apply the transition
        // to the drawing context so it does not erase their contrast distinction.
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current?.cgContext.setAlpha(alpha)
        if let column {
            let main = CGRect(x: secondaryHeight, y: 0, width: primaryHeight, height: bounds.height)
            column.draw(in: main, offset: primaryOffset, color: .secondaryLabelColor)
            column.draw(in: main, offset: primaryOffset, color: .labelColor, highlight: highlighted)
            secondaryColumn?.draw(in: .init(x: 0, y: 0, width: secondaryHeight, height: bounds.height),
                                  offset: secondaryOffset, color: .secondaryLabelColor)
        } else {
            drawText(input.primary, font: font, color: .secondaryLabelColor, at: point)
            NSGraphicsContext.saveGraphicsState()
            NSBezierPath(rect: .init(x: rtl ? x + primaryWidth - highlighted : x, y: 0,
                                     width: max(0, highlighted), height: primaryHeight)).addClip()
            drawText(input.primary, font: font, color: .labelColor, at: point)
            NSGraphicsContext.restoreGraphicsState()
            drawText(input.secondary, font: .systemFont(ofSize: input.secondarySize), color: .secondaryLabelColor,
                     at: .init(x: 2 + start(secondaryWidth, secondaryOffset, secondaryRTL), y: primaryHeight))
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
