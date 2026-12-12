import SwiftUI
import DropSpaceCore
import DropSpacePlatform

struct MusicView: View {
    let model: WorkspaceModel
    private var media: NativeMediaService { model.media }
    private var playbackHeight: CGFloat {
        if media.snapshot.isBroadcastOnly { return 220 }
        let lyrics = model.settings.lyrics
        let controls: CGFloat = model.settings.islandActivity.showProgress ? 246 : 214
        guard lyrics.enabled, !media.snapshot.title.isEmpty else { return controls }
        let lines = lyrics.secondaryLyrics ? 3.8 : 2.4
        return controls + CGFloat(min(112, max(40, lyrics.fontSize * lines + 6)))
    }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                SettingsCard {
                    VStack(alignment: .leading, spacing: 12) {
                        toolbar
                        if media.snapshot.hasSession {
                            IslandMusicView(model: model, isIsland: false).frame(height: playbackHeight)
                        } else {
                            VStack(spacing: 12) {
                                Image(systemName: "music.note.list").font(.system(size: 32)).foregroundStyle(.secondary)
                                    .accessibilityHidden(true)
                                Text(model.ui("MediaNoSession.Text")).multilineTextAlignment(.center)
                                if let error = media.error {
                                    Text(error).font(.callout).foregroundStyle(.secondary).multilineTextAlignment(.center)
                                }
                                ForEach(media.needsConnection.sorted(), id: \.self) { source in
                                    PlayerConnectionButton(model: model, source: source)
                                }
                            }.frame(maxWidth: .infinity, minHeight: 228).padding(.horizontal, 20).padding(.vertical, 26)
                        }
                        SpectrumStatus(model: model).padding(.horizontal, 28)
                    }
                }
                if model.settings.lyrics.enabled && !media.snapshot.isBroadcastOnly { SettingsCard { LyricsView(model: model).padding(2) } }
                MusicPreferences(model: model)
                SettingsCard {
                    Button(action: model.openComponentSettings) {
                        HStack(spacing: 12) {
                            Image(systemName: "music.note").font(.title2).foregroundStyle(.secondary)
                            VStack(alignment: .leading, spacing: 4) {
                                Text(model.ui("NeteaseEnhancementTitle")).font(.headline)
                                Text(model.ui("Mac.PlayerConnectionHelp")).font(.callout).foregroundStyle(.secondary)
                            }
                            Spacer()
                            Image(systemName: "chevron.forward").foregroundStyle(.tertiary).accessibilityHidden(true)
                        }.contentShape(Rectangle())
                    }.buttonStyle(.plain)
                    .accessibilityLabel(model.ui("NeteaseEnhancementTitle") + " · " + model.ui("DlcManage"))
                    .accessibilityIdentifier("NeteaseEnhancementOpenDlc")
                }
            }.frame(maxWidth: 780, alignment: .leading).padding(24).frame(maxWidth: .infinity, alignment: .leading)
        }.accessibilityIdentifier("music-page-scroll")
    }

    private var toolbar: some View {
        HStack {
            if model.musicRestart.state != .idle {
                Text(model.ui(model.musicRestart.state == .reconnecting ? "MusicReconnecting" :
                    model.musicRestart.state == .succeeded ? "MusicReconnected" : "MusicReconnectFailed"))
                    .font(.caption).foregroundStyle(model.musicRestart.state == .failed ? .red : .secondary)
                    .accessibilityIdentifier("music-reconnect-status")
            }
            Spacer()
            Button { model.musicWindow.show(model) } label: {
                Label(model.ui("MusicWindowOpen"), systemImage: "macwindow")
            }
            .accessibilityIdentifier("MusicWindowOpen")
            .help(model.settings.musicWindowHotkey.isEmpty ? model.ui("MusicWindowOpen") : model.settings.musicWindowHotkey)
            Button { model.reconnectMusic() } label: { Label(model.ui("MusicRefresh"), systemImage: "arrow.clockwise") }
                .help(model.ui("MusicRefreshHelp")).disabled(model.musicRestart.isRetiring)
                .accessibilityIdentifier("music-reconnect")
        }.padding(.vertical, 4)
    }
}
