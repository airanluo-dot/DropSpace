import SwiftUI
import DropSpaceCore
import DropSpacePlatform

struct IslandMusicView: View {
    let model: WorkspaceModel
    var active = true
    var isIsland = true
    @State private var editing = false
    @State private var seek = 0.0
    @State private var capturedIdentity: String?
    private var media: MediaSnapshot { model.media.snapshot }
    private var position: Double { editing ? seek : model.media.heldSeek ?? media.position }
    var body: some View {
        if media.isBroadcastOnly {
            VStack(spacing: 12) {
                Text(media.displayTitle).font(.title2.weight(.semibold)).lineLimit(2)
                Text([media.artist, media.album].filter { !$0.isEmpty }.joined(separator: " · "))
                    .lineLimit(2).foregroundStyle(.secondary)
                Text(model.ui("Mac.PlayerReadOnly")).font(.callout).foregroundStyle(.secondary)
                PlayerConnectionButton(model: model, source: media.sourceID)
            }.multilineTextAlignment(.center).padding(.horizontal, 32).padding(.vertical, 30)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else if media.hasSession {
            playback
        } else {
            VStack(spacing: 14) {
                Image(systemName: "music.note.list")
                    .font(.system(size: 34, weight: .medium)).foregroundStyle(.secondary)
                    .accessibilityHidden(true)
                Text(model.ui(model.settings.islandActivity.enableMediaActivity ? "MediaNoSession.Text" : "Mac.PlayerAccessBlocked"))
                    .multilineTextAlignment(.center)
                if let error = model.media.error { Text(error).font(.caption).foregroundStyle(.secondary).lineLimit(3) }
                HStack(spacing: 12) {
                    Button { model.musicWindow.show(model) } label: {
                        Label(model.ui("MusicWindowOpen"), systemImage: "macwindow")
                    }.buttonStyle(.borderedProminent).accessibilityIdentifier("island-open-music-window")
                    Button { model.island?.collapse(); model.navigate(to: "music") } label: {
                        Label(model.ui("Mac.MusicSettings"), systemImage: "slider.horizontal.3")
                    }
                }.padding(.top, 3)
            }.padding(.horizontal, 32).padding(.vertical, 26)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }
    private var playback: some View {
        VStack(spacing: 12) {
            HStack(spacing: 18) {
                if model.settings.islandActivity.showArtwork { IslandArtwork(model: model, side: 100, radius: 16) }
                VStack(alignment: .leading, spacing: 6) {
                    Text(media.displayTitle).font(.system(size: 22, weight: .semibold)).lineLimit(1)
                    Text([media.artist, media.album].filter { !$0.isEmpty }.joined(separator: " · ")).foregroundStyle(.secondary).lineLimit(1)
                    Text(media.sourceName).font(.system(size: 12)).foregroundStyle(.tertiary).lineLimit(1)
                }.frame(maxWidth: .infinity, alignment: .leading)
                SpectrumView(model: model, active: active, island: isIsland)
                    .padding(.top, isIsland ? 12 : 0)
            }.frame(height: 100)
            ZStack(alignment: .topLeading) { Color.clear; IslandCurrentLyrics(model: model, showsNextLine: isIsland, contributesGlow: isIsland, active: active) }
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            VStack(spacing: 12) {
                if model.settings.islandActivity.showProgress && media.canSeek {
                    HStack(spacing: 12) {
                        Text(time(position)).monospacedDigit().frame(minWidth: 48)
                        NativeSeekSlider(value: position, duration: media.duration, editing: { value, position in
                            if value { capturedIdentity = media.trackID }; editing = value; seek = position
                        }, preview: { seek = $0 }, commit: { value in
                            let identity = capturedIdentity ?? media.trackID; capturedIdentity = nil; command(.seek(value), identity: identity)
                        }, trackID: media.trackID, label: model.ui("MediaSeek.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"))
                        Text("−" + time(max(0, media.duration - position))).monospacedDigit().frame(minWidth: 48)
                    }.font(.system(size: 12))
                }
                else if model.settings.islandActivity.showProgress, media.duration > 0 {
                    HStack {
                        Text(time(position))
                        ProgressView(value: min(max(0, position), media.duration), total: media.duration)
                            .help(model.ui("MusicWindowSeekUnavailable"))
                        Text("−" + time(max(0, media.duration - position)))
                    }.font(.caption).monospacedDigit()
                }
                else if model.settings.islandActivity.showProgress {
                    Text(model.ui("Mac.MediaTimelineUnavailable")).font(.caption).foregroundStyle(.secondary)
                }
                HStack(spacing: 28) {
                    Button { command(.previous) } label: { Image(systemName: "backward.end.fill").frame(width: 48, height: 44) }.disabled(!media.canSkipPrevious).accessibilityLabel(model.ui("MediaPrevious.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"))
                    Button { command(.playPause) } label: { Image(systemName: media.playing ? "pause.fill" : "play.fill").font(.system(size: 28)).frame(width: 56, height: 44) }.disabled(!media.canPlayPause).accessibilityLabel(model.ui(media.playing ? "MediaPauseLabel" : "MediaPlayLabel")).accessibilityIdentifier("media-playpause")
                    Button { command(.next) } label: { Image(systemName: "forward.end.fill").frame(width: 48, height: 44) }.disabled(!media.canSkipNext).accessibilityLabel(model.ui("MediaNext.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"))
                }.buttonStyle(.plain)
                if let error = model.media.error { Text(error).font(.system(size: 11)).foregroundStyle(.red) }
            }
        }.padding(.horizontal, 28).padding(.top, 24).padding(.bottom, 16)
            .onChange(of: media.trackID) { editing = false; capturedIdentity = nil }
            .onChange(of: media.canSeek) { if !media.canSeek { editing = false; capturedIdentity = nil } }
    }
    private func command(_ command: MediaCommand, identity: String? = nil) {
        let expected = identity ?? media.trackID
        Task { do { try await model.media.command(command, expectedTrackIdentity: expected) } catch { model.error = error.localizedDescription } }
    }
    private func time(_ value: Double) -> String { let seconds = value.isFinite ? max(0, Int(value)) : 0; return String(format: "%d:%02d", seconds / 60, seconds % 60) }
}
struct IslandCurrentLyrics: View {
    let model: WorkspaceModel
    var showsNextLine = true
    var contributesGlow = true
    var active = true
    var body: some View {
        if let lyrics = model.lyrics, model.settings.lyrics.enabled {
            TimelineView(.animation(minimumInterval: 1.0 / 30, paused: !model.media.snapshot.playing || !active)) { context in
                let snapshot = model.media.snapshot
                let document = lyrics.document.match?.trackIdentity == snapshot.trackID ? lyrics.document : .init(lines: [], provider: .localLrc)
                let position = snapshot.interpolatedPosition()
                let presentation = LyricsDisplay.presentation(document, position: position, delay: model.settings.lyrics.delayMilliseconds)
                VStack(alignment: .leading, spacing: 8) {
                    ScrollView {
                        VStack(alignment: .leading, spacing: 2) {
                            if presentation.interlude {
                                HStack(spacing: 6) {
                                    ForEach(0..<3, id: \.self) { index in
                                        Circle().frame(width: 5, height: 5)
                                            .opacity(model.settings.overlayMotion == .reduced ? 0.65 :
                                                0.55 + 0.35 * sin(position * .pi - Double(index) * 0.5))
                                    }
                                }.padding(.vertical, 6).accessibilityElement().accessibilityLabel(model.ui("Mac.Interlude"))
                            } else if let index = presentation.lineIndex {
                                let line = document.lines[index]
                                Text(line.text).font(.system(size: model.settings.lyrics.fontSize, weight: .semibold))
                                if let secondary = LyricsDisplay.secondary(line, target: model.settings.lyricsTranslationTarget.rawValue,
                                    enabled: model.settings.lyrics.secondaryLyrics, showAI: model.settings.lyrics.showAiLyricsLabel) {
                                    Text(secondary).font(.system(size: model.settings.lyrics.fontSize * 0.875)).opacity(0.72)
                                        .background { if contributesGlow { GlowTranslationPresence(model: model, line: line, compact: false, active: true) } }
                                }
                            } else {
                                switch lyrics.status {
                                case .loading: Text(model.ui("LyricsLoading")).foregroundStyle(.secondary)
                                case .ambiguous: Text(model.ui("LyricsAmbiguous")).foregroundStyle(.secondary)
                                case .notFound: Text(model.ui("LyricsNotFound")).foregroundStyle(.secondary)
                                case .failed: Text(model.ui("LyricsFailed")).foregroundStyle(.secondary)
                                case .found, .disabled: EmptyView()
                                }
                            }
                            if lyrics.searching { ProgressView().controlSize(.mini) }
                            if lyrics.translationPaused {
                                Text(model.ui("AiLyricsTranslationPaused")).font(.system(size: 11)).foregroundStyle(.secondary)
                            } else if let failure = lyrics.translationFailure {
                                Text(failure).font(.system(size: 11)).foregroundStyle(.secondary)
                            }
                        }.frame(maxWidth: .infinity, alignment: .leading)
                    }.frame(maxHeight: showsNextLine ? .infinity : 112).id("\(snapshot.trackID)|\(presentation.lineIndex ?? -1)")
                    if showsNextLine, let index = LyricsDisplay.nextLine(document, position: position, delay: model.settings.lyrics.delayMilliseconds) {
                        Divider()
                        HStack(spacing: 8) { Image(systemName: "chevron.down").font(.system(size: 10)); Text(document.lines[index].text).font(.system(size: model.settings.lyrics.fontSize * 13 / 16)).lineLimit(1) }.foregroundStyle(.secondary)
                    }
                }
            }
        }
    }
}
