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
    private var animated: Bool {
        presentation.active && media.hasSession && !media.isBroadcastOnly && !reduced && !opaque && contrast == .standard
    }
    private var message: String? {
        if let key = presentation.status { return model.ui(key) }
        if let error = model.media.error { return error }
        if media.isBroadcastOnly { return model.ui("Mac.PlayerReadOnly") }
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
            MusicWindowBackground(model: model, animated: animated, highContrast: contrast == .increased)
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
                Group {
                    if media.title.isEmpty || media.isBroadcastOnly {
                        MusicWindowSources(model: model)
                    } else {
                        MusicWindowLyrics(model: model)
                    }
                }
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
                MusicWindowPlaceholder(side: side)
            }
        }
        .frame(width: side, height: side)
        .clipShape(RoundedRectangle(cornerRadius: radius, style: .continuous))
        .overlay { RoundedRectangle(cornerRadius: radius, style: .continuous).strokeBorder(.white.opacity(0.12)) }
        .shadow(color: .black.opacity(0.22), radius: min(side * 0.07, 22), y: min(side * 0.04, 14))
        .animation(reduced ? nil : .easeInOut(duration: 0.28), value: media.trackID)
        .accessibilityIdentifier("MusicWindowArtwork")
        .accessibilityHidden(true)
    }

    private func metadata(_ layout: MusicWindowLayout) -> some View {
        let title = media.hasSession ? media.displayTitle : model.ui("MusicWindowTitle")
        let parts = [media.artist, media.album, media.title.isEmpty ? "" : media.sourceName]
        let details = media.hasSession ? parts.filter { !$0.isEmpty }.joined(separator: " · ")
            : presentation.lyricsVisible ? "DropSpace" : model.ui("MediaNoSession.Text")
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
    let highContrast: Bool
    @State private var anchor = ProcessInfo.processInfo.systemUptime
    @State private var offset = 0.0

    private var speed: Double { animated ? (model.media.snapshot.playing ? 0.45 : 0.09) : 0 }
    var body: some View {
        ZStack {
            let palette = model.media.artworkPalette
            // A reduced-motion or opaque window still reflects the recording.
            // These sRGB stops are fully opaque and need no animated render pass.
            LinearGradient(colors: staticColors(palette), startPoint: .topLeading, endPoint: .bottomTrailing)
            if animated {
                let stops = palette?.mesh.map(\.color) ?? Self.defaultColors
                let identity = model.media.snapshot.trackID + (palette == nil ? "0" : "1")
                TimelineView(.animation(minimumInterval: speed > 0.1 ? 1.0 / 30 : 1.0 / 12)) { _ in
                    let t = offset + (ProcessInfo.processInfo.systemUptime - anchor) * speed
                    let pulse = model.spectrum.backgroundEnergy
                    MeshGradient(width: 4, height: 4, points: Self.points(time: t, pulse: pulse), colors: stops)
                        .saturation(1.3).scaleEffect(1.16 + 0.12 * pulse)
                        .overlay(.black.opacity(0.55))
                }
                .id(identity)
                .transition(.opacity)
                .animation(animated ? .easeInOut(duration: 0.55) : nil, value: identity)
                if palette == nil {
                    RadialGradient(colors: [Color(red: 0.37, green: 0.32, blue: 0.64).opacity(0.36), .clear],
                        center: UnitPoint(x: 0.21, y: 0.20), startRadius: 0, endRadius: 620)
                }
            }
        }
        .clipped().allowsHitTesting(false).accessibilityHidden(true)
        .onChange(of: speed) { old, _ in
            let now = ProcessInfo.processInfo.systemUptime
            offset += (now - anchor) * old; anchor = now
        }
    }

    private func staticColors(_ palette: MediaArtworkPalette?) -> [Color] {
        let colors = palette.map { [$0.mesh[1], $0.mesh[6], $0.mesh[10], $0.mesh[15]] } ??
            [ArtworkColor(120, 103, 188), ArtworkColor(78, 81, 152), ArtworkColor(44, 68, 122), ArtworkColor(14, 29, 66)]
        let opacity = highContrast ? 0.19 : 0.36
        return colors.map { color in
            Color(.sRGB, red: 0.04 + opacity * Double(color.red) / 255,
                  green: 0.04 + opacity * Double(color.green) / 255,
                  blue: 0.06 + opacity * Double(color.blue) / 255)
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

/// Empty artwork has its own graphic, independent of the recording. It never
/// supplies a synthetic palette or spectrum to the live playback session.
private struct MusicWindowPlaceholder: View {
    let side: CGFloat
    var body: some View {
        ZStack {
            LinearGradient(colors: [
                Color(red: 0.45, green: 0.40, blue: 0.70),
                Color(red: 0.24, green: 0.25, blue: 0.48),
                Color(red: 0.12, green: 0.25, blue: 0.35)
            ], startPoint: .topLeading, endPoint: .bottomTrailing)
            Circle().fill(.black.opacity(0.18)).padding(side * 0.085)
            ForEach(0..<5) { index in
                Circle().stroke(.white.opacity(0.12), lineWidth: max(0.6, side * 0.003))
                    .padding(side * (0.086 + CGFloat(index) * 0.037))
            }
            Circle().fill(.white.opacity(0.13)).padding(side * 0.298)
            Image(systemName: "music.note").font(.system(size: side * 0.22, weight: .semibold))
                .shadow(color: .black.opacity(0.2), radius: side * 0.018, y: side * 0.01)
        }
    }
}

/// A window opened before playback is an entry point, including when the
/// user has explicitly deselected every player. Discovery never starts a player.
private struct MusicWindowSources: View {
    let model: WorkspaceModel
    private struct Player: Identifiable {
        let id: String
        let name: String
        let url: URL
        let icon: NSImage
    }
    @State private var players: [Player] = []
    @State private var openFailure = false
    private var activity: IslandActivitySettings { model.settings.islandActivity }
    private var descriptionKey: String {
        let session = model.media.snapshot
        if session.isBroadcastOnly { return "Mac.PlayerPreviewHelp" }
        if session.hasSession {
            return model.media.controls(for: session.sourceID) == nil ? "Mac.MediaTimelineUnavailable" : "Mac.PlayerMenuControlsAvailable"
        }
        return activity.enableMediaActivity ? "MediaNoSession.Text" : "Mac.PlayerAccessBlocked"
    }

    var body: some View {
        ViewThatFits(in: .vertical) {
            VStack(alignment: .leading, spacing: 18) {
                VStack(alignment: .leading, spacing: 7) {
                    Text(model.ui("MusicApplications")).font(.system(size: 24, weight: .semibold))
                    Text(model.ui(descriptionKey))
                        .font(.system(size: 15)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
                if !activity.enableMediaActivity {
                    Button(model.ui("MusicEnabled")) { model.update { $0.islandActivity.enableMediaActivity = true } }
                        .controlSize(.large)
                } else if !players.isEmpty {
                    VStack(spacing: 0) {
                        ForEach(players) { player in
                            if player.id != players.first?.id { Divider().padding(.leading, 64) }
                            row(player)
                        }
                    }
                    .background(.white.opacity(0.075), in: RoundedRectangle(cornerRadius: 14, style: .continuous))
                    .overlay { RoundedRectangle(cornerRadius: 14, style: .continuous).strokeBorder(.white.opacity(0.10)) }
                }
                if openFailure { Text(model.ui("Mac.PlayerControlFailure")).font(.callout).foregroundStyle(.secondary) }
                settings
            }
            .frame(maxWidth: 380, alignment: .leading)
            .fixedSize(horizontal: false, vertical: true)
            settings
        }
        .task(id: model.media.availablePlayers) {
            let workspace = NSWorkspace.shared
            players = NativeMediaService.players.keys.sorted().compactMap { source in
                guard let url = workspace.urlForApplication(withBundleIdentifier: source) else { return nil }
                let name = source == "com.apple.Music" ? "Apple Music" :
                    Bundle(url: url)?.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String ??
                    NativeMediaService.players[source] ?? source
                return Player(id: source, name: name, url: url, icon: workspace.icon(forFile: url.path))
            }
        }
    }

    private var settings: some View {
        Button { model.navigate(to: "music") } label: {
            Label(model.ui("Mac.MusicSettings"), systemImage: "slider.horizontal.3")
                .font(.system(size: 14, weight: .medium)).padding(.vertical, 4)
        }
        .buttonStyle(.link)
        .accessibilityIdentifier("MusicWindowSettings")
    }

    private func row(_ player: Player) -> some View {
        HStack(spacing: 12) {
            Image(nsImage: player.icon).resizable().frame(width: 36, height: 36).accessibilityHidden(true)
            if model.media.needsConnection.contains(player.id) {
                PlayerConnectionButton(model: model, source: player.id)
                Spacer(minLength: 0)
            } else {
                Text(player.name).font(.system(size: 16, weight: .medium)).lineLimit(1)
                Spacer(minLength: 4)
                if MediaSourcePolicy.allows(player.id, settings: activity) {
                    Button(model.ui("OpenItemButton.Content")) { open(player) }
                        .accessibilityLabel(model.ui("Mac.PlayerOpen", player.name))
                } else {
                    Button(model.ui("ModuleEnable")) {
                        model.update {
                            MediaSourcePolicy.setSelected(player.id, selected: true,
                                displayed: players.map(\.id), settings: &$0.islandActivity)
                        }
                    }.accessibilityLabel(model.ui("ModuleEnable") + " " + player.name)
                }
            }
        }
        .controlSize(.regular)
        .padding(.horizontal, 16).padding(.vertical, 12)
        .disabled(model.isQuitting || model.musicRestart.isRetiring)
        .accessibilityIdentifier("MusicWindowPlayer-" + player.id)
    }

    private func open(_ player: Player) {
        openFailure = false
        Task {
            do { _ = try await NSWorkspace.shared.openApplication(at: player.url, configuration: .init()) }
            catch { openFailure = true }
        }
    }
}
