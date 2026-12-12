import SwiftUI
import DropSpaceCore
import DropSpacePlatform

/// The independent music window owns its layout and playback controls. This
/// panel uses the same song, delay, role selection and translation as the Island.
struct MusicWindowLyrics: View {
    let model: WorkspaceModel

    var body: some View {
        let media = model.media.snapshot
        if media.title.isEmpty {
            Text(model.ui("MediaNoSession.Text")).foregroundStyle(.secondary)
        } else if model.settings.lyrics.enabled, let service = model.lyrics {
            if service.status == .found, !service.document.lines.isEmpty, service.document.match?.trackIdentity == media.trackID {
                let document = service.document
                VStack(alignment: .leading, spacing: 10) {
                    if !document.hasSynchronizedTiming { Text(model.ui("LyricsUnsynced")).foregroundStyle(.secondary) }
                    if model.settings.lyrics.secondaryLyrics && service.missingTranslation {
                        Text(model.ui("MusicWindowNoTranslation")).foregroundStyle(.secondary)
                    }
                    LyricsFollowList(model: model, document: document, window: true)
                }
            } else {
                Text(model.lyricsStatus(service)).foregroundStyle(.secondary)
            }
        } else { Text(model.ui("MusicWindowLyricsDisabled")).foregroundStyle(.secondary) }
    }
}

extension WorkspaceModel {
    func lyricsStatus(_ service: NativeLyricsService) -> String {
        switch service.status {
        case .disabled: ui("MusicWindowLyricsDisabled")
        case .loading: ui("LyricsLoading")
        case .ambiguous: ui("LyricsAmbiguous")
        case .notFound: ui("LyricsNotFound")
        case .failed: ui("LyricsFailed")
        case .found:
            if service.document.bodyQuality == .confirmedInstrumental { ui("LyricsInstrumental") }
            else if !service.document.hasSynchronizedTiming { ui("LyricsUnsynced") }
            else { "" }
        }
    }
    func lyricsProviderName(_ provider: LyricsProvider) -> String {
        let key: String = switch provider {
        case .netEase: "NetEase"
        case .qqMusic: "QqMusic"
        case .kugou: "Kugou"
        case .lrclib: "Lrclib"
        case .amll: "Amll"
        case .localLrc: "LocalLrc"
        }
        return ui("LyricsProvider" + key)
    }
}

/// Navigation between lines is separate from the high refresh rate word fill.
/// Only the active row keeps the latter clock, even for very long lyrics.
struct LyricsFollowList: View {
    let model: WorkspaceModel
    let document: LyricsDocument
    let window: Bool
    @Environment(\.accessibilityReduceMotion) private var reduced
    @Environment(\.accessibilityReduceTransparency) private var solid
    @Environment(\.appearsActive) private var appearsActive
    @State private var following = true
    @State private var interacting = false
    @State private var idle = false
    @State private var lastInteraction = 0
    private var noMotion: Bool { reduced || model.settings.overlayMotion == .reduced }
    private var settings: LyricsSettings { model.settings.lyrics }
    private var media: MediaSnapshot { model.media.snapshot }

    var body: some View {
        TimelineView(.animation(minimumInterval: 1.0 / 15, paused: !media.playing || !document.hasSynchronizedTiming)) { _ in
            let position = media.interpolatedPosition()
            let presentation = LyricsDisplay.presentation(document, position: position, delay: settings.delayMilliseconds)
            VStack(alignment: .leading, spacing: 8) {
                GeometryReader { geometry in
                    ScrollViewReader { reader in
                        list(presentation, position: position, size: geometry.size)
                            .onChange(of: target(presentation, geometry.size), initial: true) { previous, next in
                                guard next.following, let line = next.index else { return }
                                let animation: Animation? = noMotion || previous == next || previous.track != next.track ? nil : .easeInOut(duration: 0.28)
                                let focus = next.interlude ? LyricRow.interlude : LyricRow.line(line)
                                withAnimation(animation) { reader.scrollTo(focus, anchor: .center) }
                            }
                    }
                }
                if window, settings.showMusicWindowNextLine,
                   let upcoming = LyricsDisplay.nextLine(document, position: position, delay: settings.delayMilliseconds) {
                    Text(model.ui("MediaNextLyricLabel") + " · " + LyricsDisplay.compact(document.lines[upcoming].text))
                        .font(.callout).lineLimit(2).foregroundStyle(.secondary)
                }
            }
        }
        .onChange(of: media.trackID) { _, _ in resumeFollow() }
        .onChange(of: appearsActive) { _, active in if active { resumeFollow() } }
        .task(id: lastInteraction) {
            guard !interacting else { return }
            do {
                try await Task.sleep(for: .seconds(4))
                if window { idle = true }
                try await Task.sleep(for: .seconds(1))
                following = true
            } catch { }
        }
    }
    private struct FollowTarget: Equatable {
        let track: String
        let index: Int?
        let following: Bool
        let interlude: Bool
        let size: CGSize
        let fontSize: Double
        let secondary: Bool
        let translation: String?
    }
    private func target(_ display: LyricsDisplay.Presentation, _ size: CGSize) -> FollowTarget {
        let index = display.lineIndex
        return .init(track: media.trackID, index: index, following: following, interlude: window && display.interlude, size: size,
                     fontSize: settings.fontSize, secondary: settings.secondaryLyrics,
                     translation: index.flatMap { document.lines[$0].secondary })
    }
    private enum LyricRow: Hashable { case line(Int), interlude }

    /// Insert the dots as a scroll target in their own right. Computing the
    /// visible row index lazily keeps all song lines stable across the gap.
    private struct LyricRows: RandomAccessCollection {
        let lineCount: Int
        let gap: Int?
        var startIndex: Int { 0 }
        var endIndex: Int { lineCount + (gap == nil ? 0 : 1) }
        subscript(index: Int) -> LyricRow {
            guard let gap, index >= gap else { return .line(index) }
            return index == gap ? .interlude : .line(index - 1)
        }
    }

    private func list(_ display: LyricsDisplay.Presentation, position: Double, size: CGSize) -> some View {
        let gap = window && display.interlude ? display.lineIndex.map { display.beforeLine ? $0 : $0 + 1 } : nil
        let rows = LyricRows(lineCount: document.lines.count, gap: gap)
        return ScrollView {
            LazyVStack(alignment: .leading, spacing: window ? 18 : 8) {
                ForEach(rows, id: \.self) { item in
                    switch item {
                    case .interlude: interlude(position)
                    case .line(let index): row(index, active: index == display.lineIndex, display: display)
                    }
                }
            }
            .padding(.horizontal, window ? 8 : 4)
            .padding(.vertical, window ? size.height * 0.43 : 8)
        }
        // With a mouse connected macOS can override .hidden. Keep native
        // wheel, trackpad and keyboard scrolling in the full-window view.
        .scrollIndicators(window ? .never : .automatic)
        .onScrollPhaseChange { previous, phase in
            switch phase {
            case .tracking, .interacting, .decelerating:
                following = false; idle = false; interacting = true; lastInteraction += 1
            case .idle where previous != .animating && interacting:
                interacting = false; lastInteraction += 1
            default: break
            }
        }
        .mask {
            if window, !solid {
                LinearGradient(stops: [.init(color: .clear, location: 0), .init(color: .white, location: 0.11),
                    .init(color: .white, location: 0.89), .init(color: .clear, location: 1)], startPoint: .top, endPoint: .bottom)
            } else { Rectangle().fill(.white) }
        }
    }
    private func interlude(_ position: Double) -> some View {
        HStack(spacing: 7) {
            ForEach(0..<3, id: \.self) { index in
                Circle().frame(width: 7, height: 7).opacity(noMotion ? 0.65 : 0.55 + 0.35 * sin(position * .pi - Double(index) * 0.5))
            }
        }.padding(.vertical, 8).accessibilityHidden(true)
    }
    private func row(_ index: Int, active: Bool, display: LyricsDisplay.Presentation) -> some View {
        let line = document.lines[index]
        let secondary = LyricsDisplay.secondary(line, target: model.settings.lyricsTranslationTarget.rawValue,
            enabled: settings.secondaryLyrics, showAI: settings.showAiLyricsLabel)
        let distance = display.interlude || display.lineIndex == nil ? 1 : abs(index - (display.lineIndex ?? 0))
        let blur = idle && !solid && distance > 0 ? min(7, 0.9 + Double(distance) * 1.15) : 0
        let opacity: Double = window ? distance == 0 ? 1 : idle ? 0.50 : 0.66 : active ? 1 : 0.58
        let originalSize = window ? min(46, max(28, settings.fontSize * 1.6)) : settings.fontSize
        let translatedSize = window ? min(30, max(18, settings.fontSize * 0.875 * 1.4)) : settings.fontSize * 0.875
        let start = max(0, line.start - Double(settings.delayMilliseconds) / 1000)
        let seekable = media.canSeek && !media.positionEstimated && document.hasSynchronizedTiming && line.timeBasis != .untimed &&
            start <= media.duration && !model.musicRestart.isRetiring
        let track = media.trackID
        return Button {
            resumeFollow()
            Task {
                do { try await model.media.command(.seek(start), expectedTrackIdentity: track) }
                catch is CancellationError { }
                catch { if model.media.snapshot.trackID == track { model.error = model.ui("MediaControlFailed") } }
            }
        } label: {
            VStack(alignment: .leading, spacing: window ? 6 : 2) {
                if active && !display.waiting && settings.wordSyncedHighlighting && !line.words.isEmpty {
                    TimelineView(.animation(minimumInterval: 1.0 / 60, paused: !media.playing)) { _ in
                        let frame = LyricsTimeline.frame(document, position: media.interpolatedPosition(), delayMilliseconds: settings.delayMilliseconds)
                        LyricWordFill(line: line, pointSize: originalSize, timed: frame.lineIndex == index,
                                      wordIndex: frame.wordIndex, progress: frame.wordProgress,
                                      foreground: window ? .white : .labelColor)
                    }
                } else if window {
                    LyricWordFill(line: line, pointSize: originalSize, beforeLine: active && display.beforeLine)
                } else {
                    Text(line.text).font(.system(size: originalSize, weight: active ? .semibold : .regular))
                }
                if let secondary {
                    Text(secondary).font(.system(size: translatedSize)).opacity(0.76)
                }
            }.frame(maxWidth: .infinity, alignment: .leading)
                .multilineTextAlignment(.leading).fixedSize(horizontal: false, vertical: true)
                .contentShape(Rectangle())
        }.buttonStyle(LyricRowButtonStyle())
            .disabled(!seekable)
            .accessibilityLabel(line.text + (secondary.map { "\n" + $0 } ?? ""))
            .accessibilityHint(seekable ? model.ui("MediaSeek.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name") : model.ui("MusicWindowSeekUnavailable"))
            .opacity(opacity).blur(radius: blur)
            .animation(noMotion ? nil : .easeInOut(duration: 0.3), value: blur)
            .animation(noMotion ? nil : .easeInOut(duration: 0.25), value: opacity)
    }
    private func resumeFollow() {
        following = true; interacting = false; idle = false; lastInteraction += 1
    }
}

/// Unseekable recordings still need the normal lyric contrast and word mask.
private struct LyricRowButtonStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label.opacity(configuration.isPressed ? 0.78 : 1)
    }
}
