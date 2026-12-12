import SwiftUI
import DropSpaceCore
import DropSpacePlatform

struct LyricsView: View {
    let model: WorkspaceModel
    var body: some View {
        if let service = model.lyrics, model.settings.lyrics.enabled {
            VStack(alignment: .leading, spacing: 8) {
                HStack {
                    Text(model.ui("MusicLyricsSection")).font(.headline)
                    if service.searching && service.status == .found {
                        ProgressView().controlSize(.small).accessibilityLabel(model.ui("Mac.LyricsCheckingSources"))
                    }
                    Spacer()
                    Button(model.ui("Mac.LyricsRefresh"), systemImage: "arrow.clockwise") {
                        service.configure(snapshot: model.media.snapshot, settings: model.settings.lyrics,
                                          target: model.settings.lyricsTranslationTarget, refresh: true)
                    }.disabled(model.musicRestart.isRetiring || service.clearingCache || model.media.snapshot.title.isEmpty)
                }
                switch service.status {
                case .loading: ProgressView(model.ui("LyricsLoading")).controlSize(.small)
                case .disabled: Text(model.ui("MediaNoSession.Text")).foregroundStyle(.secondary)
                case .notFound, .failed: Text(model.lyricsStatus(service)).foregroundStyle(.secondary)
                case .ambiguous:
                    Text(model.lyricsStatus(service)).foregroundStyle(.secondary)
                    Text(service.ambiguitySources.map(model.lyricsProviderName).joined(separator: " · "))
                        .font(.caption).foregroundStyle(.secondary)
                case .found:
                    if service.document.match?.trackIdentity == model.media.snapshot.trackID {
                        lyrics(service)
                    }
                }
                if !service.failures.isEmpty {
                    DisclosureGroup(model.ui("Mac.LyricsSourceDetails")) {
                        ForEach(Array(service.failures.enumerated()), id: \.offset) { Text($0.element).font(.caption).textSelection(.enabled) }
                    }
                }
                if service.translating { ProgressView(model.ui("AiLyricsTranslating")).controlSize(.small) }
                if let backend = service.translationBackend {
                    Text(model.ui("AiLyricsActualBackend", backend.uppercased())).font(.caption).foregroundStyle(.secondary)
                }
                if service.translationPaused {
                    Text(model.ui("AiLyricsTranslationPaused")).font(.caption).foregroundStyle(.secondary)
                } else if service.translationState == .resourcesUnavailable || service.translationState == .unavailable {
                    Text(model.ui(service.translationState == .resourcesUnavailable ? "AiLyricsResourcesUnavailable" : "AiLyricsTemporarilyUnavailable"))
                        .font(.caption).foregroundStyle(.orange)
                    Button(model.ui("Mac.AI.RetryTranslation"), systemImage: "arrow.clockwise") {
                        service.resumeTranslation()
                    }.controlSize(.small)
                        .disabled(model.musicRestart.isRetiring || service.clearingCache)
                        .accessibilityIdentifier("lyrics-retry-translation")
                }
            }
        }
    }

    @ViewBuilder private func lyrics(_ service: NativeLyricsService) -> some View {
        let document = service.document
        if document.bodyQuality == .confirmedInstrumental {
            Text(model.ui("LyricsInstrumental")).foregroundStyle(.secondary)
        } else {
            if !document.hasSynchronizedTiming { Text(model.ui("LyricsUnsynced")).font(.caption).foregroundStyle(.secondary) }
            LyricsFollowList(model: model, document: document, window: false)
                .frame(minHeight: 120, idealHeight: 250, maxHeight: 360)
                .accessibilityIdentifier("music-lyrics-scroll")
            HStack {
                Text([model.lyricsProviderName(document.provider), document.match?.title, document.match?.artist]
                    .compactMap { $0 }.filter { !$0.isEmpty }.joined(separator: " · "))
                    .lineLimit(2).textSelection(.enabled)
                if service.usingCacheFallback {
                    Label(model.ui("Mac.LyricsOfflineCopy"), systemImage: "internaldrive")
                }
            }.font(.caption).foregroundStyle(.secondary)
            if model.settings.lyrics.translationScrollMode == .adaptive,
               let index = LyricsDisplay.presentation(document, position: model.media.snapshot.interpolatedPosition(),
                   delay: model.settings.lyrics.delayMilliseconds).lineIndex,
               document.lines[index].timeBasis != .timed {
                Text(model.ui("Mac.LyricsScrollTimingUnavailable")).font(.caption).foregroundStyle(.secondary)
            }
        }
    }
}
