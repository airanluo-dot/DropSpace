import SwiftUI
import DropSpaceCore
import DropSpacePlatform

struct MusicWindowControls: View {
    let model: WorkspaceModel
    let presentation: MusicWindowPresentation
    let layout: MusicWindowLayout
    let message: String?
    let reduced: Bool
    @State private var changingTranslation = false
    private var media: MediaSnapshot { model.media.snapshot }
    var body: some View {
        VStack(spacing: 0) {
            if model.settings.islandActivity.showProgress {
                MusicWindowTimeline(model: model, presentation: presentation, visible: layout.controlsVisible)
                    .frame(height: 48)
            }
            transport.padding(.top, layout.spacer)
            MusicWindowVolume(model: model, presentation: presentation)
                .frame(height: 40).padding(.top, layout.spacer)
            actions.frame(height: 44).padding(.top, 2 * layout.spacer)
            if let message {
                Text(message).font(.system(size: 12)).lineLimit(1).opacity(0.8)
                    .frame(maxWidth: .infinity, alignment: .leading).frame(height: 20).help(message)
            }
        }
    }
    private var transport: some View {
        HStack(spacing: min(26, max(6, (layout.controls.width - 204) / 2))) {
            Button { presentation.request(.previous, model: model) } label: {
                Image(systemName: "backward.end.fill").font(.system(size: 26)).frame(width: 68, height: 58)
            }
            .disabled(!media.canSkipPrevious)
            .accessibilityLabel(model.ui("MediaPrevious.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"))
            .accessibilityIdentifier("MusicWindowPrevious")
            Button { presentation.request(.playPause, model: model) } label: {
                Image(systemName: media.playing ? "pause.fill" : "play.fill")
                    .contentTransition(reduced ? .identity : .symbolEffect(.replace))
                    .font(.system(size: 38)).frame(width: 68, height: 58)
            }
            .disabled(!media.canPlayPause)
            .accessibilityLabel(model.ui(media.playing ? "MediaPauseLabel" : "MediaPlayLabel"))
            .accessibilityIdentifier("MusicWindowPlayPause")
            Button { presentation.request(.next, model: model) } label: {
                Image(systemName: "forward.end.fill").font(.system(size: 26)).frame(width: 68, height: 58)
            }
            .disabled(!media.canSkipNext)
            .accessibilityLabel(model.ui("MediaNext.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"))
            .accessibilityIdentifier("MusicWindowNext")
        }
        .frame(height: 58)
        .buttonStyle(MusicControlStyle(reduced: reduced))
    }
    private var actions: some View {
        HStack(spacing: 0) {
            action(title: model.ui(presentation.lyricsVisible ? "MusicWindowHideLyrics" : "MusicWindowShowLyrics"),
                   icon: "quote.bubble", selected: presentation.lyricsVisible, identifier: "MusicWindowLyrics") {
                model.musicWindow.setLyricsVisible(!presentation.lyricsVisible)
            }
            action(title: model.ui("MusicWindowTranslation"), icon: "translate",
                   selected: model.settings.lyrics.secondaryLyrics, identifier: "MusicWindowTranslation") {
                let desired = !model.settings.lyrics.secondaryLyrics
                changingTranslation = true
                Task {
                    await model.update { $0.lyrics.secondaryLyrics = desired }.value
                    changingTranslation = false
                    if model.settings.lyrics.secondaryLyrics != desired { presentation.status = "NativeSettingsSaveFailed" }
                    else { presentation.status = nil }
                }
            }.disabled(changingTranslation)
        }
    }
    private func action(title: String, icon: String, selected: Bool, identifier: String,
                        perform: @escaping () -> Void) -> some View {
        Button(action: perform) {
            Image(systemName: icon).font(.system(size: 21, weight: .medium)).frame(width: 44, height: 44)
                .background(.white.opacity(selected ? 0.22 : 0), in: Circle())
                .overlay { if selected { Circle().stroke(.white.opacity(0.35), lineWidth: 1) } }
        }
        .buttonStyle(MusicControlStyle(reduced: reduced))
        .accessibilityLabel(title).accessibilityIdentifier(identifier)
        .accessibilityAddTraits(selected ? .isSelected : [])
        .help(title).frame(maxWidth: .infinity)
    }
}

private struct MusicControlStyle: ButtonStyle {
    var reduced: Bool
    @Environment(\.isEnabled) private var enabled
    @State private var hovering = false
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .foregroundStyle(.white)
            .opacity(!enabled ? 0.34 : configuration.isPressed ? 0.72 : 1)
            .contentShape(Rectangle())
            .scaleEffect(reduced || !enabled ? 1 : configuration.isPressed ? 0.94 : hovering ? 1.045 : 1)
            .animation(reduced ? nil : .easeOut(duration: 0.12), value: configuration.isPressed)
            .animation(reduced ? nil : .easeOut(duration: 0.2), value: hovering)
            .onHover { hovering = $0 }
    }
}

private struct MusicWindowTimeline: View {
    let model: WorkspaceModel
    let presentation: MusicWindowPresentation
    let visible: Bool
    @State private var preview: Double?
    @State private var identity: String?
    private var media: MediaSnapshot { model.media.snapshot }

    var body: some View {
        let running = visible && presentation.active && media.playing && preview == nil &&
            model.media.heldSeek == nil && (media.duration > 0 || media.positionEstimated)
        TimelineView(.animation(minimumInterval: media.duration > 0 ? 1.0 / 15 : 0.25, paused: !running)) { _ in
            let value = preview ?? model.media.heldSeek ?? media.interpolatedPosition()
            let label = model.ui("MediaSeek.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name")
            VStack(spacing: 0) {
                NativeSeekSlider(value: value, duration: media.duration, editing: { editing, value in
                    if editing { identity = media.trackID; preview = value }
                    else { preview = nil }
                }, preview: { preview = $0 }, commit: { seconds in
                    let expected = identity ?? media.trackID
                    identity = nil; preview = nil
                    presentation.request(.seek(seconds), model: model, trackID: expected)
                }, trackID: media.trackID, label: label, identifier: "MusicWindowSeek", trackFillColor: .white)
                .disabled(!media.canSeek || !presentation.active)
                .opacity(media.canSeek ? 1 : 0.5)
                .help(media.canSeek ? label : model.ui("MusicWindowSeekUnavailable"))
                HStack {
                    Text(media.duration > 0 || media.positionEstimated ? Self.time(value) : "–:––")
                    Spacer()
                    let remaining = max(0, media.duration.rounded(.down) - value.rounded(.down))
                    Text(media.duration > 0 ? "−" + Self.time(remaining) : "–:––")
                }
                .font(.system(size: 12).monospacedDigit()).opacity(0.74)
                .accessibilityHidden(true)
            }
        }
        .onChange(of: media.trackID) { _, _ in preview = nil; identity = nil }
        .onChange(of: media.canSeek) { _, enabled in if !enabled { preview = nil; identity = nil } }
        .onChange(of: presentation.active) { _, active in if !active { preview = nil; identity = nil } }
    }
    private static func time(_ value: Double) -> String {
        let seconds = Int(value)
        if seconds >= 3600 { return String(format: "%d:%02d:%02d", seconds / 3600, seconds / 60 % 60, seconds % 60) }
        return String(format: "%d:%02d", seconds / 60, seconds % 60)
    }
}

private struct MusicWindowVolume: View {
    let model: WorkspaceModel
    let presentation: MusicWindowPresentation
    @State private var draft: Int?
    @State private var pending: Task<Void, Never>?
    private var output: NativeVolumeObserver { model.activities.volume }

    var body: some View {
        let enabled = output.canWriteVolume && output.current != nil
        let value = draft ?? output.current?.percent ?? 0
        let label = model.ui(enabled ? "MusicWindowSystemVolume" : "MusicWindowVolumeUnavailable")
        HStack(spacing: 12) {
            Button {
                cancel()
                do { try output.setMuted(output.current?.muted != true); presentation.status = nil }
                catch { presentation.status = "MusicWindowVolumeUnavailable" }
            } label: {
                Image(systemName: output.current?.muted == true ? "speaker.slash.fill" : "speaker.fill")
                    .frame(width: 24, height: 32).contentShape(Rectangle())
            }
            .disabled(!output.canMute).buttonStyle(.plain).opacity(0.8)
            .accessibilityLabel(model.ui(output.current?.muted == true ? "Mac.UnmuteOutput" : "Mac.MuteOutput"))
            Slider(value: controlBinding(get: { Double(value) }, set: { queue(Int($0.rounded())) }), in: 0...100)
                .disabled(!enabled).accessibilityIdentifier("MusicWindowVolume")
                .accessibilityLabel(label).accessibilityValue("\(value)%").help(label)
                .accessibilityAdjustableAction { direction in
                    if direction == .increment { queue(min(100, value + 1)) }
                    if direction == .decrement { queue(max(0, value - 1)) }
                }
            Image(systemName: "speaker.wave.3.fill").opacity(0.8).accessibilityHidden(true)
        }
        .onChange(of: output.outputRevision) { _, _ in cancel() }
        .onChange(of: presentation.active) { _, active in if !active { cancel() } }
        .onDisappear { cancel() }
    }

    private func queue(_ level: Int) {
        pending?.cancel()
        draft = level
        let device = output.outputRevision
        pending = Task {
            do { try await Task.sleep(for: .milliseconds(100)) } catch { return }
            defer { draft = nil; pending = nil }
            guard presentation.active, device == output.outputRevision else { return }
            do { try output.setVolume(percent: level); presentation.status = nil }
            catch { presentation.status = "MusicWindowVolumeUnavailable" }
        }
    }
    private func cancel() { pending?.cancel(); pending = nil; draft = nil }
}

private extension MusicWindowPresentation {
    func request(_ command: MediaCommand, model: WorkspaceModel, trackID: String? = nil) {
        let expected = trackID ?? model.media.snapshot.trackID
        status = nil
        Task {
            do { try await model.media.command(command, expectedTrackIdentity: expected) }
            catch is CancellationError { }
            catch { if model.media.snapshot.trackID == expected { status = "MediaControlFailed" } }
        }
    }
}
