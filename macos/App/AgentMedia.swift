import Foundation
import DropSpaceCore
import DropSpacePlatform

extension AgentCommandHandler {
    func media(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        let window = model.musicWindow
        switch command {
        case "music.state": return musicState()
        case "music.window_state": return musicWindowState()
        case "music.window_open": window.show(model); return musicWindowState()
        case "music.window_close": window.close(); return musicWindowState()
        case "music.window_lyrics", "music.window_translation":
            guard window.isOpen else { throw AgentError.unavailable("Open the music window first.") }
            if command == "music.window_lyrics" { window.setLyricsVisible(args.bool("visible")) }
            else { try await setSettings { $0.lyrics.secondaryLyrics = args.bool("enabled") } }
            return musicWindowState()
        case "music.play_pause", "music.next", "music.previous", "music.seek":
            let session = model.media.snapshot.connectedSession
            let action: MediaCommand
            switch command {
            case "music.seek":
                guard session.canSeek else { throw AgentError.unavailable("Seeking is unavailable.") }
                action = .seek(try args.double("seconds", range: 0...session.duration))
            case "music.next": action = .next
            case "music.previous": action = .previous
            default: action = .playPause
            }
            do { try await model.media.command(action, expectedTrackIdentity: session.trackID) }
            catch is CancellationError { throw CancellationError() }
            catch { throw AgentError.unavailable(model.ui("MediaControlFailed")) }
            if command == "music.play_pause" { return .object(["status": .string("requested"), "state": musicState()]) }
            return .requested
        case "music.restart":
            if !model.musicRestart.isRetiring { model.reconnectMusic() }
            await model.musicRestart.waitForOperation()
            try Task.checkCancellation()
            guard model.musicRestart.state == .succeeded else {
                throw AgentError.unavailable(model.ui("MusicReconnectFailed"))
            }
            return musicState()
        case "music.netease_inspect", "music.netease_install", "music.netease_remove", "music.netease_update":
            return try await netease(command, args)
        case "volume.state", "volume.set", "volume.mute":
            return try volume(command, args)
        default: throw AgentError.unknown
        }
    }

    private func musicState() -> AgentJSON {
        let media = model.media
        // Local announcement text has no authenticated sender. Do not relay
        // it to command clients or treat it as a controllable session.
        let current = media.snapshot.connectedSession
        let position = media.heldSeek ?? current.interpolatedPosition()
        let updated = current.observedAt.ISO8601Format()
        let timeline: AgentJSON = .object([
            "position": .double(current.position), "start": .int(0), "end": .double(current.duration),
            "duration": .double(current.duration), "playbackRate": .int(current.playing ? 1 : 0),
            "lastUpdated": .string(updated), "hasReportedPosition": .bool(current.duration > 0 && !current.positionEstimated)
        ])
        let session: AgentJSON = .object([
            "sessionId": .string(current.sourceID), "sourceAppUserModelId": .string(current.sourceID),
            "sourceDisplayName": .string(current.sourceName), "trackTitle": .string(current.title),
            "artist": .string(current.artist), "albumTitle": .string(current.album),
            "albumArtist": .string(current.albumArtist), "trackIdentity": .string(current.hasSession ? current.trackID : ""),
            "playbackState": .string(current.hasSession ? current.playing ? "playing" : "paused" : "stopped"),
            "isActive": .bool(current.hasSession), "canPlay": .bool(!current.playing && current.canPlayPause),
            "canPause": .bool(current.playing && current.canPlayPause), "canSkipNext": .bool(current.canSkipNext),
            "canSkipPrevious": .bool(current.canSkipPrevious), "canSeek": .bool(current.canSeek),
            "artwork": .null, "timeline": timeline, "lastUpdated": .string(updated)
        ])
        let sources: [AgentJSON] = media.availablePlayers.map { source in
            .object(["appUserModelId": .string(source), "displayName": .string(NativeMediaService.players[source] ?? source),
                     "allowed": .bool(MediaSourcePolicy.allows(source, settings: model.settings.islandActivity)),
                     "needsConnection": .bool(media.needsConnection.contains(source))])
        }
        return .object([
            "isAvailable": .bool(model.settings.islandActivity.enableMediaActivity && media.error == nil),
            "availabilityReason": media.error.map(AgentJSON.string) ?? .null,
            "availableSources": .array(sources), "session": session,
            "positionSeconds": .double(position), "durationSeconds": .double(current.duration),
            "positionEstimated": .bool(current.positionEstimated), "controlError": media.error.map(AgentJSON.string) ?? .null
        ])
    }

    private func musicWindowState() -> AgentJSON {
        let window = model.musicWindow, session = model.media.snapshot.connectedSession
        let open = window.isOpen, presentation = window.presentation
        let header = open && presentation.portrait && presentation.lyricsVisible
        let scale = !open || header || session.playing ? 1.0 : 0.74
        return .object([
            "isOpen": .bool(open), "isMinimized": .bool(window.isMinimized),
            "lyricsVisible": .bool(!open || presentation.lyricsVisible),
            "translationEnabled": .bool(open && model.settings.lyrics.secondaryLyrics),
            "trackIdentity": .string(open && session.hasSession ? session.trackID : ""),
            "isPlaying": .bool(open && session.playing), "seekEnabled": .bool(open && session.canSeek && model.settings.islandActivity.showProgress),
            "coverScale": .double(scale), "portrait": .bool(open && presentation.portrait),
            "controlsVisible": .bool(!header || !presentation.idle), "backgroundReady": .bool(open && presentation.backgroundReady),
            "isRendering": .bool(open && presentation.backgroundAnimated && presentation.active),
            "audioLeaseActive": .bool(open && presentation.backgroundAnimated && presentation.active),
            "audioSource": .string(open ? String(describing: model.spectrum.state) : ""),
            "audioResponse": .double(open ? model.spectrum.backgroundEnergy : 0),
            "backgroundPulse": .double(open ? model.spectrum.backgroundEnergy : 0)
        ])
    }

    func netease(_ command: String, _ args: AgentArguments, confirmation: String? = nil) async throws -> AgentJSON {
        let controls = model.neteaseControls
        let id = NativeNeteaseControls.bundleID
        switch command {
        case "music.netease_install":
            let details = [model.ui("NeteaseEnhancementTitle"), model.ui("Mac.PlayerConnectionHelp"),
                           model.ui("Mac.MediaCoverHelp")].joined(separator: "\n\n")
            guard try await confirm(confirmation ?? command, details) else { return .cancelled }
            guard model.settings.islandActivity.enableMediaActivity,
                  MediaSourcePolicy.allows(id, settings: model.settings.islandActivity) else {
                throw AgentError.unavailable(model.ui("Mac.PlayerAccessBlocked"))
            }
            let reconnect = args.bool("reinstall") && controls.connected
            try await setSettings { MediaSourcePolicy.setAccessibility(id, enabled: true, settings: &$0.islandActivity) }
            if reconnect { await controls.reconnect() } else { await controls.refresh() }
            if controls.connected && controls.state == .needsPermission { controls.requestPermission() }
        case "music.netease_update":
            guard controls.connected else { throw AgentError.unavailable("Enable the native NetEase connection first.") }
            await controls.reconnect()
        case "music.netease_remove":
            try await setSettings { MediaSourcePolicy.setAccessibility(id, enabled: false, settings: &$0.islandActivity) }
        default: await controls.refresh()
        }
        let enabled = model.settings.islandActivity.accessibilityPlayerIDs.contains(id)
        let commands = controls.commands.map(\.rawValue).sorted().map(AgentJSON.string)
        return .object([
            "isBusy": .bool(controls.busy), "isManaged": .bool(enabled),
            "isEnhanced": .bool(controls.connected && controls.state == .available),
            "adapter": .string("macOSAccessibility"), "status": .string(controls.state.rawValue),
            "version": controls.version.map(AgentJSON.string) ?? .null, "commands": .array(commands),
            "hasMetadata": .bool(controls.hasMetadata), "hasTimeline": .bool(controls.hasTimeline),
            "canSeek": .bool(controls.canSeek), "error": controls.errorCode.map { .int($0) } ?? .null
        ])
    }

    private func volume(_ command: String, _ args: AgentArguments) throws -> AgentJSON {
        let output = model.activities.volume, owner = UUID()
        output.setControl(owner, active: true)
        defer { output.setControl(owner, active: false) }
        func snapshot(_ value: VolumeSnapshot) -> AgentJSON {
            .object(["percent": .int(value.percent), "muted": .bool(value.muted)])
        }
        do {
            switch command {
            case "volume.set": return snapshot(try output.setVolume(percent: args.int("percent", range: 0...100)))
            case "volume.mute": return snapshot(try output.setMuted(args.bool("muted")))
            default:
                return .object(["isAvailable": .bool(output.current != nil), "current": output.current.map(snapshot) ?? .null,
                                "canSetVolume": .bool(output.canWriteVolume), "canMute": .bool(output.canMute)])
            }
        } catch let error as AgentError { throw error }
        catch { throw AgentError.unavailable(model.ui("MusicWindowVolumeUnavailable")) }
    }
}
