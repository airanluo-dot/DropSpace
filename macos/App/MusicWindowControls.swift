import SwiftUI
import DropSpaceCore
import DropSpacePlatform

/// Transport glyphs and spoken names are shared by the player, island,
/// music page and the individual commands exposed by a connected player.
enum PlaybackAction {
    case previous, play, pause, next

    var symbol: String {
        switch self {
        case .previous: "backward.end.fill"
        case .play: "play.fill"
        case .pause: "pause.fill"
        case .next: "forward.end.fill"
        }
    }
    var titleKey: String {
        switch self {
        case .previous: "MediaPrevious.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"
        case .play: "MediaPlayLabel"
        case .pause: "MediaPauseLabel"
        case .next: "MediaNext.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"
        }
    }
}

struct PlaybackButtons: View {
    let model: WorkspaceModel
    var windowWidth: CGFloat? = nil
    let reduced: Bool
    let perform: (MediaCommand) -> Void

    private var inWindow: Bool { windowWidth != nil }
    private var media: MediaSnapshot { model.media.snapshot }

    var body: some View {
        let spacing = windowWidth.map { min(26, max(6, ($0 - 204) / 2)) } ?? 28
        HStack(spacing: spacing) {
            control(.previous, enabled: media.canSkipPrevious,
                    id: inWindow ? "MusicWindowPrevious" : "media-previous") { perform(.previous) }
            control(media.playing ? .pause : .play, enabled: media.canPlayPause,
                    id: inWindow ? "MusicWindowPlayPause" : "media-playpause") { perform(.playPause) }
            control(.next, enabled: media.canSkipNext,
                    id: inWindow ? "MusicWindowNext" : "media-next") { perform(.next) }
        }
    }

    private func control(_ action: PlaybackAction, enabled: Bool, id: String, perform: @escaping () -> Void) -> some View {
        let title = model.ui(action.titleKey)
        let central = action == .play || action == .pause
        let size: CGFloat = inWindow ? (central ? 38 : 26) : (central ? 28 : 18)
        return Button(action: perform) {
            Label(title, systemImage: action.symbol)
                .labelStyle(.iconOnly)
                .font(.system(size: size))
                .contentTransition(reduced ? .identity : .symbolEffect(.replace))
                .frame(width: inWindow ? 68 : (central ? 56 : 48), height: inWindow ? 58 : 44)
                .contentShape(Rectangle())
        }
        .disabled(!enabled)
        .help(title)
        .accessibilityLabel(title)
        .accessibilityIdentifier(id)
    }
}

struct MusicWindowControls: View {
    let model: WorkspaceModel
    let presentation: MusicWindowPresentation
    let layout: MusicWindowLayout
    let message: String?
    let reduced: Bool
    @State private var changingTranslation = false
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
        PlaybackButtons(model: model, windowWidth: layout.controls.width, reduced: reduced) {
            presentation.request($0, model: model)
        }
        .frame(height: 58)
        .buttonStyle(.plain).foregroundStyle(.white)
    }
    private var actions: some View {
        HStack(spacing: 0) {
            action(title: model.ui(presentation.lyricsVisible ? "MusicWindowHideLyrics" : "MusicWindowShowLyrics"),
                   icon: "quote.bubble", identifier: "MusicWindowLyrics",
                   selected: controlBinding(get: { presentation.lyricsVisible }, set: { model.musicWindow.setLyricsVisible($0) }))
            action(title: model.ui("MusicWindowTranslation"), icon: "translate", identifier: "MusicWindowTranslation",
                   selected: controlBinding(get: { model.settings.lyrics.secondaryLyrics }, set: setTranslation))
                .disabled(changingTranslation)
        }
    }

    private func setTranslation(_ desired: Bool) {
        changingTranslation = true
        Task {
            await model.update { $0.lyrics.secondaryLyrics = desired }.value
            changingTranslation = false
            presentation.status = model.settings.lyrics.secondaryLyrics == desired ? nil : "NativeSettingsSaveFailed"
        }
    }

    private func action(title: String, icon: String, identifier: String, selected: Binding<Bool>) -> some View {
        Toggle(isOn: selected) {
            HStack(spacing: 6) {
                Label(title, systemImage: icon)
                    .labelStyle(.iconOnly)
                    .font(.system(size: 21, weight: .medium))
                if selected.wrappedValue {
                    Image(systemName: "checkmark")
                        .font(.system(size: 13, weight: .bold))
                        .accessibilityHidden(true)
                }
            }
            .frame(width: 56)
        }
        .toggleStyle(.button)
        .buttonBorderShape(.capsule)
        .controlSize(.extraLarge)
        .tint(.white)
        .accessibilityLabel(title)
        .accessibilityIdentifier(identifier)
        .help(title).frame(maxWidth: .infinity)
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
        let hasPosition = media.duration > 0 || media.position > 0 || media.positionEstimated
        let running = visible && presentation.active && media.playing && preview == nil &&
            model.media.heldSeek == nil && hasPosition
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
                    Text(hasPosition ? PlaybackTime.formatted(value) : "–:––")
                    Spacer()
                    Text(media.duration > 0 ? PlaybackTime.remaining(duration: media.duration, position: value) : "–:––")
                }
                .font(.system(size: 12).monospacedDigit()).opacity(0.74)
                .accessibilityHidden(true)
            }
        }
        .onChange(of: media.trackID) { _, _ in preview = nil; identity = nil }
        .onChange(of: media.canSeek) { _, enabled in if !enabled { preview = nil; identity = nil } }
        .onChange(of: presentation.active) { _, active in if !active { preview = nil; identity = nil } }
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
        let muted = output.current?.muted == true
        let muteTitle = model.ui(muted ? "Mac.UnmuteOutput" : "Mac.MuteOutput")
        HStack(spacing: 12) {
            Button {
                cancel()
                do { try output.setMuted(output.current?.muted != true); presentation.status = nil }
                catch { presentation.status = "MusicWindowVolumeUnavailable" }
            } label: {
                Label(muteTitle, systemImage: muted ? "speaker.slash.fill" : "speaker.fill")
                    .labelStyle(.iconOnly)
                    .frame(width: 24, height: 32).contentShape(Rectangle())
            }
            .disabled(!output.canMute).buttonStyle(.plain).opacity(0.8)
            .help(muteTitle).accessibilityLabel(muteTitle).accessibilityIdentifier("MusicWindowMute")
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
