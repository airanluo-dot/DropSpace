import SwiftUI
import AppKit
import DropSpaceCore
import DropSpacePlatform

struct MusicWindowView: View {
    let model: WorkspaceModel
    let presentation: MusicWindowPresentation
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.accessibilityReduceTransparency) private var opaque
    @Environment(\.colorSchemeContrast) private var contrast

    private var media: MediaSnapshot { model.media.snapshot }
    private var reduced: Bool {
        model.settings.overlayMotion == .reduced || model.settings.overlayMotion == .system && reduceMotion
    }
    private var animated: Bool { presentation.active && !reduced && !opaque && contrast == .standard }
    private var message: String? {
        if let key = presentation.status { return model.ui(key) }
        if let error = model.media.error { return error }
        if media.hasSession && !media.canSeek && model.settings.islandActivity.showProgress {
            return model.ui(media.positionEstimated ? "MediaEstimatedTimeline" : "MusicWindowSeekUnavailable")
        }
        return nil
    }

    var body: some View {
        GeometryReader { viewport in
            let actual = viewport.size
            let minimum = MusicWindowLayout.minimumBody
            if actual.width < minimum.width || actual.height < minimum.height {
                let size = CGSize(width: max(minimum.width, actual.width), height: max(minimum.height, actual.height))
                ScrollView([.horizontal, .vertical]) { composition(size) }
            } else {
                composition(actual)
            }
        }
        .background {
            MusicWindowBackground(model: model, animated: animated, plain: opaque || contrast == .increased)
                .ignoresSafeArea()
        }
        .accessibilityIdentifier("MusicWindowRoot")
        .foregroundStyle(.white)
        .tint(.white)
        .preferredColorScheme(.dark)
        .onAppear { presentation.backgroundReady = true }
        .onDisappear { presentation.backgroundReady = false }
        .onChange(of: animated, initial: true) { _, active in
            presentation.backgroundAnimated = active
            model.spectrum.setMusicWindow(active: active)
        }
        .onChange(of: model.ui.language) { _, _ in model.musicWindow.refreshTitle() }
        .onChange(of: media.trackID) { _, _ in presentation.status = nil }
    }

    private func composition(_ size: CGSize) -> some View {
        let layout = MusicWindowLayout(size: size, lyricsVisible: presentation.lyricsVisible,
            idle: presentation.idle, playing: media.playing, hasStatus: message != nil,
            showArtwork: model.settings.islandActivity.showArtwork, showProgress: model.settings.islandActivity.showProgress)
        let motion: Animation? = reduced || !presentation.active ? nil : .timingCurve(0.2, 0.85, 0.28, 1, duration: 0.48)
        return ZStack(alignment: .topLeading) {
            if presentation.lyricsVisible && presentation.active {
                MusicWindowLyrics(model: model)
                    .accessibilityIdentifier("MusicWindowLyricsContent")
                    .placed(in: layout.lyrics)
                    .transition(reduced ? .identity : .asymmetric(
                        insertion: .opacity.animation(.easeInOut(duration: 0.24).delay(0.13)),
                        removal: .opacity.animation(.easeOut(duration: 0.16))))
            }
            if model.settings.islandActivity.showArtwork {
                cover(side: layout.cover.width, radius: layout.coverRadius)
                    .scaleEffect(layout.coverScale)
                    .placed(in: layout.cover)
            }
            metadata(layout).placed(in: layout.metadata)
            MusicWindowControls(model: model, presentation: presentation, layout: layout, message: message, reduced: reduced)
                .opacity(layout.controlsVisible ? 1 : 0)
                .allowsHitTesting(layout.controlsVisible)
                .accessibilityHidden(!layout.controlsVisible)
                .placed(in: layout.controls)
        }
        .frame(width: size.width, height: size.height, alignment: .topLeading)
        .clipped()
        .animation(motion, value: layout.portrait)
        .animation(motion, value: layout.controlsVisible)
        .animation(motion, value: layout.coverScale)
        .animation(motion, value: presentation.lyricsVisible)
        .onChange(of: layout.portrait, initial: true) { _, portrait in
            presentation.portrait = portrait
            presentation.interact()
        }
    }

    private func cover(side: CGFloat, radius: CGFloat) -> some View {
        ZStack {
            RoundedRectangle(cornerRadius: radius, style: .continuous).fill(.white.opacity(0.10))
            if let image = model.media.coverImage {
                Image(nsImage: image).resizable().scaledToFill()
                    .frame(width: side, height: side)
                    .id(media.trackID)
            } else {
                VStack(spacing: 12) {
                    Image(systemName: "music.note").font(.system(size: min(48, side * 0.42)))
                    if side >= 140 {
                        Text(model.ui("MusicWindowNoArtwork")).font(.callout).multilineTextAlignment(.center)
                    }
                }.opacity(0.66)
            }
        }
        .frame(width: side, height: side)
        .clipShape(RoundedRectangle(cornerRadius: radius, style: .continuous))
        .shadow(color: .black.opacity(0.22), radius: min(side * 0.07, 22), y: min(side * 0.04, 14))
        .animation(reduced ? nil : .easeInOut(duration: 0.28), value: media.trackID)
        .accessibilityIdentifier("MusicWindowArtwork")
        .accessibilityHidden(true)
    }

    private func metadata(_ layout: MusicWindowLayout) -> some View {
        let title = media.hasSession ? media.displayTitle : model.ui("MediaNoSession.Text")
        let parts = [media.artist, media.album, media.title.isEmpty ? "" : media.sourceName]
        let details = parts.filter { !$0.isEmpty }.joined(separator: " · ")
        return VStack(alignment: .leading, spacing: 3) {
            HStack(spacing: 8) {
                Text(title).font(.system(size: layout.titleSize, weight: .semibold))
                    .lineLimit(media.hasSession ? 1 : 2).minimumScaleFactor(0.76)
                    .frame(maxWidth: .infinity, alignment: .leading).help(title)
                SpectrumView(model: model, active: presentation.active, island: false, width: 33)
            }
            if !details.isEmpty {
                Text(details).font(.system(size: layout.artistSize)).lineLimit(1).opacity(0.72).help(details)
            }
        }.frame(maxWidth: .infinity, alignment: .leading)
    }
}

private extension View {
    func placed(in rect: CGRect) -> some View {
        frame(width: rect.width, height: rect.height).position(x: rect.midX, y: rect.midY)
    }
}

/// Native mesh, driven by the selected artwork and the shared process-tap
/// envelope. A paused recording has slower ambient motion. A hidden or reduced-
/// motion window does not request its own animation frames or audio lease.
private struct MusicWindowBackground: View {
    let model: WorkspaceModel
    let animated: Bool
    let plain: Bool
    @State private var anchor = ProcessInfo.processInfo.systemUptime
    @State private var offset = 0.0

    private var speed: Double { animated ? (model.media.snapshot.playing ? 0.45 : 0.09) : 0 }
    var body: some View {
        ZStack {
            Color(.sRGB, red: 0.094, green: 0.098, blue: 0.118)
            if !plain {
                let palette = model.media.artworkPalette
                let stops = palette?.mesh.map(\.color) ?? Self.defaultColors
                let identity = model.media.snapshot.trackID + (palette == nil ? "0" : "1")
                TimelineView(.animation(minimumInterval: speed > 0.1 ? 1.0 / 30 : 1.0 / 12, paused: !animated)) { _ in
                    let t = offset + (ProcessInfo.processInfo.systemUptime - anchor) * speed
                    let pulse = animated ? model.spectrum.backgroundEnergy : 0
                    MeshGradient(width: 4, height: 4, points: Self.points(time: t, pulse: pulse), colors: stops)
                        .saturation(1.3).scaleEffect(1.16 + 0.12 * pulse)
                        .overlay(.black.opacity(0.46))
                }
                .id(identity)
                .transition(.opacity)
                .animation(animated ? .easeInOut(duration: 0.55) : nil, value: identity)
            }
        }
        .clipped().allowsHitTesting(false).accessibilityHidden(true)
        .onChange(of: speed) { old, _ in
            let now = ProcessInfo.processInfo.systemUptime
            offset += (now - anchor) * old; anchor = now
        }
    }

    private static var defaultColors: [Color] {
        let colors: [Color] = [
            Color(red: 0.29, green: 0.29, blue: 0.44), Color(red: 0.26, green: 0.25, blue: 0.48),
            Color(red: 0.10, green: 0.23, blue: 0.32), Color(red: 0.21, green: 0.15, blue: 0.31)
        ]
        return (0..<16).map { colors[($0 + $0 / 4) % 4] }
    }
    private static func points(time: Double, pulse: Double) -> [SIMD2<Float>] {
        (0..<16).map { index in
            let x = index % 4, y = index / 4
            let phase = Double(index) * 1.7
            let amplitude = 0.092 + 0.038 * pulse
            let dx = x == 0 || x == 3 ? 0 : sin(time + phase) * amplitude
            let dy = y == 0 || y == 3 ? 0 : cos(time * 0.83 + phase) * amplitude
            return SIMD2(Float(Double(x) / 3 + dx), Float(Double(y) / 3 + dy))
        }
    }
}
