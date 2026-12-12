import Foundation
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

extension AgentCommandHandler {
    func lyrics(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        guard let service = model.lyrics else { throw AgentError.unavailable("Music is unavailable.") }
        switch command {
        case "lyrics.get":
            return lyricsSnapshot(service)
        case "lyrics.clear_cache":
            guard try await confirm(command, model.ui("AiLyricsClearCacheConfirm")) else { return .cancelled }
            guard await service.clearCache() else { throw AgentError.unavailable(model.ui("LyricsCacheClearFailed")) }
            return .done
        case "ai.status":
            return .object([
                "translationState": .string(agentEnumeration(service.translationState.rawValue)), "translationPaused": .bool(service.translationPaused),
                "actualBackend": service.executionStatus.current.map { $0.phase == .executing ? .string($0.backend) : .null } ?? .null,
                "cacheMigrationFailed": .bool(service.cacheMigrationFailed), "cacheBytes": .int(service.cacheBytes),
                "cacheWarning": .bool(service.cacheWarning != nil), "execution": execution(service)
            ])
        case "ai.resume", "ai.retry_gpu":
            guard !model.musicRestart.isRetiring, !service.clearingCache else { throw AgentError.unavailable("Music is restarting.") }
            service.resumeTranslation(retryGPU: command == "ai.retry_gpu")
            if command == "ai.retry_gpu" { return execution(service) }
            return .object(["translationState": .string(agentEnumeration(service.translationState.rawValue)), "translationPaused": .bool(service.translationPaused)])
        case "ai.model_inspect":
            let id = try args.string("id", max: 128)
            guard let models = model.aiModels, models.catalog.contains(where: { $0.id == id }) else { throw AgentError.invalid("Unknown model ID.") }
            let value = try await models.store.inspect(id)
            return .object(["isInstalled": .bool(value.installed), "hasArtifacts": .bool(value.artifactBytes > 0),
                            "installedBytes": .int(value.artifactBytes),
                            "canDownload": .bool(!models.running.contains(id) && !models.removing.contains(id) && !models.cancelling.contains(id) && !value.pendingCleanup),
                            "unavailableReasonResourceKey": value.pendingCleanup ? .string("DlcDeleteFailed") : .null,
                            "canDelete": .bool(!models.removing.contains(id) && (value.artifactBytes > 0 || value.pendingCleanup)),
                            "enabled": .bool(value.enabled), "pendingCleanup": .bool(value.pendingCleanup)])
        case "music.qq_login":
            model.qqMusicLogin.open(model)
            return .object(["status": .string("pending_confirmation"), "nextStep": .string(model.ui("QqMusicLoginHelp"))])
        case "music.qq_status", "music.qq_verify", "music.qq_sign_out":
            if command == "music.qq_verify" { await service.verifyQQMusic() }
            if command == "music.qq_sign_out" {
                model.qqMusicLogin.close()
                guard await service.signOutQQMusic() else { throw AgentError.unavailable(model.ui("QqMusicSaveFailed")) }
            }
            await service.loadQQMusicStatus()
            try Task.checkCancellation()
            guard let status = service.qqStatus else { throw AgentError.unavailable(model.ui("QqMusicStateStorageError")) }
            return .object(["state": .string(agentEnumeration(status.state.rawValue)), "hasSavedSession": .bool(status.hasSavedSession)])
        default: throw AgentError.unknown
        }
    }

    private func lyricsSnapshot(_ service: NativeLyricsService) -> AgentJSON {
        let snapshot = model.media.snapshot.connectedSession, settings = model.settings.lyrics
        let source = service.document
        let available = settings.enabled && source.match?.trackIdentity == snapshot.trackID
        let position = snapshot.interpolatedPosition()
        let frame = LyricsTimeline.frame(source, position: position, delayMilliseconds: settings.delayMilliseconds)
        let display = LyricsDisplay.presentation(source, position: position, delay: settings.delayMilliseconds, frame: frame)
        let line = available ? display.lineIndex.map { source.lines[$0] } : nil
        let secondary = line.flatMap { LyricsDisplay.secondary($0, target: model.settings.lyricsTranslationTarget.rawValue,
            enabled: settings.secondaryLyrics, showAI: settings.showAiLyricsLabel) }
        return .object([
            "lyricsStatus": .string(agentEnumeration(service.status.rawValue)), "lyricsStatusText": .string(settings.enabled && !snapshot.title.isEmpty ? model.lyricsStatus(service) : ""),
            "lyricsLines": .array(available ? source.lines.map(lyricRow) : []),
            "currentLyricIndex": .int(available ? frame.lineIndex ?? -1 : -1),
            "currentLyricText": .string(line?.text ?? snapshot.displayTitle),
            "secondaryLyricText": secondary.map(AgentJSON.string) ?? .null
        ])
    }
    private func lyricRow(_ line: LyricLine) -> AgentJSON {
        let words: [AgentJSON] = line.words.map { word in
            .object(["start": timeSpan(word.start), "end": timeSpan(word.end), "text": .string(word.text)])
        }
        return .object([
            "start": timeSpan(line.start), "end": timeSpan(line.end), "text": .string(line.text),
            "secondary": line.secondary.map(AgentJSON.string) ?? .null, "words": .array(words),
            "isBackground": .bool(line.isBackground == true), "sourceLanguage": line.sourceLanguage.map(AgentJSON.string) ?? .null,
            "translationOrigin": .string(line.translationOrigin == .localAI ? "LocalAi" : agentEnumeration(line.translationOrigin.rawValue)),
            "translationLanguage": line.translationLanguage.map(AgentJSON.string) ?? .null,
            "translationLanguageIsExplicit": line.translationLanguageIsExplicit.map(AgentJSON.bool) ?? .null,
            "translationState": .string(agentEnumeration((line.translationState ?? .pending).rawValue)),
            "translationReason": line.translationReason.map(AgentJSON.string) ?? .null
        ])
    }
    /// Windows serializes lyric timestamps as invariant .NET TimeSpan strings.
    private func timeSpan(_ interval: Double) -> AgentJSON {
        guard interval.isFinite, interval >= 0, interval < Double(Int.max / 10_000_000) else { return .null }
        let ticks = Int((interval * 10_000_000).rounded()), seconds = ticks / 10_000_000
        let days = seconds / 86_400, fraction = ticks % 10_000_000
        let clock = String(format: "%02d:%02d:%02d", seconds / 3600 % 24, seconds / 60 % 60, seconds % 60)
        return .string((days == 0 ? "" : "\(days).") + clock + (fraction == 0 ? "" : String(format: ".%07d", fraction)))
    }
    private func agentEnumeration(_ value: String) -> String { value.prefix(1).uppercased() + value.dropFirst() }

    private func execution(_ service: NativeLyricsService) -> AgentJSON {
        let runtime = service.executionStatus, settings = model.settings.lyrics
        func detail(_ modelID: String, _ fields: [String: AgentJSON]) -> AgentJSON {
            let descriptor = model.aiModels?.catalog.first { $0.id == modelID }
            var result = fields
            result["modelId"] = .string(modelID)
            result["modelSha256"] = descriptor.map { .string($0.fullsha) } ?? .null
            result["gpuEnabled"] = .bool(settings.gpuAccelerationEnabled)
            result["backendPreference"] = .string(agentEnumeration(settings.gpuBackend))
            result["preferenceGeneration"] = .int(service.preferenceGeneration)
            return .object(result)
        }
        let current: AgentJSON = runtime.current.map { value in
            detail(value.modelID, ["backend": value.phase == .executing ? .string(value.backend) : .null,
                "phase": .string(value.phase == .starting ? "Starting" : "Executing"), "operation": .string("translation")])
        } ?? .null
        let last: AgentJSON = runtime.last.map { value in
            detail(value.modelID, ["backend": .string(value.backend), "completedAt": .string(value.at.ISO8601Format()),
                "usedCpuFallback": .bool(value.usedCPUFallback), "operation": .string("translation")])
        } ?? .null
        let failure: AgentJSON = runtime.failure.map { value in
            detail(value.modelID, ["requestedBackend": .string(value.requestedBackend), "attemptedBackend": .string(value.attemptedBackend),
                "occurredAt": .string(value.at.ISO8601Format()), "reason": value.reason.map { .string($0.rawValue) } ?? .null,
                "exitCode": value.exit.map { .int($0.status) } ?? .null,
                "terminatedByHost": .bool(value.exit?.terminatedByHost == true), "cpuFallbackAttempted": .bool(value.cpuFallbackAttempted)])
        } ?? .null
        return .object(["current": current, "last": last, "failure": failure, "fromCache": .bool(service.translationFromCache)])
    }
}
